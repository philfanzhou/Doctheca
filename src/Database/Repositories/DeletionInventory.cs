using Doctheca.Database.Entities;
using Microsoft.EntityFrameworkCore;

namespace Doctheca.Database.Repositories;

// Always called inside the repository deletion transaction, after locking the owning file.
internal static class DeletionInventory
{
    internal static async Task CaptureAsync(DocthecaDbContext db, DocumentFileEntity file,
        Guid? parseId, IReadOnlyList<DocumentStructureAudioEntity>? audio = null)
    {
        var parses = await db.DocumentParses.AsNoTracking()
            .Where(p => p.DocumentFileId == file.Id && (!parseId.HasValue || p.Id == parseId))
            .Select(p => new { p.Id, p.StructaDocParseRunId, p.ZipPath }).ToListAsync();
        if (parseId.HasValue && parses.Count == 0) return;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        void Add(string kind, Guid target, string? key = null) => db.Cleanup.Add(new CleanupItem
        {
            Kind = kind, TargetId = target, OwnerId = file.Id, ObjectKey = key, Scope = db.CleanupScope
        });
        if (parseId == null)
        {
            Add("file-index", file.Id);
            if (file.StructaDocDocumentId is Guid remote) Add("document", remote);
            if (!string.IsNullOrWhiteSpace(file.FilePath)) paths.Add(file.FilePath);
            foreach (var track in audio ?? [])
                db.Cleanup.Add(new CleanupItem
                {
                    Kind = "audio", OwnerId = file.Id, TargetId = track.Id, Due = DateTimeOffset.UtcNow.AddMinutes(2),
                    Scope = db.CleanupScope, ObjectKey = track.ObjectKey, MediaType = track.ContentType,
                    Fingerprint = track.ParseId?.ToString("N")
                });
        }
        else Add("parse-index", parseId.Value);

        foreach (var parse in parses)
        {
            if (parse.StructaDocParseRunId is Guid run)
            {
                if (parseId != null || file.StructaDocDocumentId == null) Add("run", run);
                else Add("cancel", run, file.StructaDocDocumentId.Value.ToString("D"));
            }
            if (!string.IsNullOrWhiteSpace(parse.ZipPath)) paths.Add(parse.ZipPath);
        }
        var legacy = parses.Where(p => p.StructaDocParseRunId == null).Select(p => p.Id).ToArray();
        if (legacy.Length > 0)
            paths.UnionWith(await db.DocumentParseImages.Where(x => legacy.Contains(x.ParseId))
                .Select(x => x.ImagePath).ToListAsync());
        foreach (var path in paths) Add("legacy", parseId ?? file.Id, path);
    }

    internal static async Task FenceAsync(DocthecaDbContext db, Guid target, CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql()) return;
        var key = BitConverter.ToInt64(target.ToByteArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
        await BindAsync(db, target, "upload", ct);
    }

    internal static async Task FenceRunAsync(DocthecaDbContext db, Guid? run, CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql() || run is not Guid target) return;
        var key = BitConverter.ToInt64(target.ToByteArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
        await BindAsync(db, target, "submission", ct);
    }

    private static async Task BindAsync(DocthecaDbContext db, Guid target, string kind, CancellationToken ct)
    {
        if (await db.Cleanup.AnyAsync(x => x.TargetId == target && x.Scope == db.CleanupScope &&
            (x.State == "retiring" || x.State == "removed" || x.RemoteJob != null
             || (x.State == "review" && x.Attempts > 0)), ct))
            throw new InvalidOperationException("Remote identity is retiring or unavailable.");
        await db.Cleanup.Where(x => x.Kind == kind && x.TargetId == target && x.Scope == db.CleanupScope
            && (x.State == "pending" || x.State == "retry"))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, "attached"), ct);
    }
}
