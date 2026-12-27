using System.Security.Cryptography;
using System.Text.Json;
using Doctheca.Database;
using Doctheca.Database.Entities;
using Doctheca.Domain.Repositories;
using Doctheca.Service.Audio;
using Doctheca.Service.StructaDoc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Doctheca.Service.Cleanup;

public sealed class CleanupWorker(IServiceScopeFactory scopes, IConfiguration config,
    ILogger<CleanupWorker> logger) : BackgroundService
{
    public static CleanupNamespace Namespace(IConfiguration c) => new(Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            c["Database:Name"], c["Cleanup:Namespace"], c["StructaDoc:BaseUrl"], c["Oss:InternalEndpoint"], c["Oss:InternalSecure"], c["Oss:BucketName"],
            c["OpenSearch:Url"], c["OpenSearch:IndexName"], Environment.GetEnvironmentVariable("USE_LOCAL_OSS"),
            Environment.GetEnvironmentVariable("OSS_LOCAL_PATH")
        }))));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var mode = config["Cleanup:Mode"] ?? "Audit";
        var nextScan = DateTimeOffset.UtcNow.AddMinutes(2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<DocthecaDbContext>();
                if (!db.Database.IsNpgsql() || db.CleanupScope == null) return;
                await db.Database.OpenConnectionAsync(ct);
                try
                {
                    const long gate = 743892304167;
                    if (await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({gate}) AS \"Value\"").SingleAsync(ct))
                    {
                        try
                        {
                            await DrainAsync(db, services, mode, ct);
                            if (mode != "Off" && DateTimeOffset.UtcNow >= nextScan)
                            {
                                nextScan = DateTimeOffset.UtcNow.AddMinutes(15);
                                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                                await new LibraryInventory(db, config, logger).RunAsync(mode == "Automatic", timeout.Token);
                                if (services.GetRequiredService<ISearchIndexService>() is OpenSearch.IndexService search)
                                    await ReconcileIndexAsync(db, search, mode == "Automatic", timeout.Token);
                                nextScan = DateTimeOffset.UtcNow.AddDays(1);
                            }
                        }
                        finally
                        {
                            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({gate})", CancellationToken.None);
                        }
                    }
                }
                finally { await db.Database.CloseConnectionAsync(); }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Cleanup pass deferred ({Reason})", e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    // An indexing request can finish after an acknowledged delete. Only requeue
    // known tombstones. The regular drain checks for a restored owner again.
    private async Task ReconcileIndexAsync(DocthecaDbContext db, OpenSearch.IndexService search, bool automatic, CancellationToken ct)
    {
        foreach (var kind in new[] { "file-index", "parse-index" })
        {
            var ids = await db.Cleanup.Where(x => x.Scope == db.CleanupScope && x.Kind == kind && x.State == "completed")
                .Select(x => x.TargetId).Distinct().ToListAsync(ct);
            foreach (var batch in ids.Chunk(500))
            {
                var found = (await search.FindRemainingAsync(kind == "file-index", batch, ct)).ToArray();
                if (found.Length == 0) continue;
                logger.LogWarning("Found {Count} late search targets for {Kind}", found.Length, kind);
                if (automatic)
                    await db.Cleanup.Where(x => x.Scope == db.CleanupScope && x.Kind == kind
                        && x.State == "completed" && found.Contains(x.TargetId))
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, "pending")
                            .SetProperty(x => x.Due, DateTimeOffset.UtcNow), ct);
            }
        }
    }

    internal async Task DrainAsync(DocthecaDbContext db, IServiceProvider services, string mode, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var ids = await db.Cleanup.Where(x => x.Scope == db.CleanupScope && x.Due <= now
            && (x.State == "pending" || x.State == "retiring" || x.State == "retry")
            && x.Kind != "legacy" && x.Kind != "unknown"
            && (mode == "Automatic" || (x.Kind != "upload" && x.Kind != "submission")))
            .OrderBy(x => x.Due).Take(32).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in ids)
        {
            db.ChangeTracker.Clear();
            var item = await db.Cleanup.SingleAsync(x => x.Id == id, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                item.State = await ProcessAsync(db, services, item, timeout.Token);
                item.Attempts++;
                item.Due = now.AddSeconds(Math.Min(3600, 5 << Math.Min(9, item.Attempts)));
                if (item.State == "review" || (item.State == "retiring" && item.Attempts >= 8))
                    logger.LogWarning("Cleanup {Id} needs attention ({State})", id, item.State);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                var retry = await db.Cleanup.SingleAsync(x => x.Id == id, ct);
                retry.Attempts++;
                retry.Due = now.AddSeconds(Math.Min(3600, 5 << Math.Min(9, retry.Attempts)));
                if (retry.State != "retiring") retry.State = "retry";
                await db.SaveChangesAsync(ct);
                logger.LogWarning("Cleanup {Id} deferred on attempt {Attempts} ({Reason})",
                    id, retry.Attempts, error.GetType().Name);
            }
        }
    }

    internal static async Task<string> ProcessAsync(DocthecaDbContext db, IServiceProvider services,
        CleanupItem item, CancellationToken ct)
    {
        if (item.Scope == null || item.Scope != db.CleanupScope) return "review";
        var target = item.TargetId;
        switch (item.Kind)
        {
            case "file-index":
                if (await db.DocumentFiles.AnyAsync(x => x.Id == target, ct)) return "protected";
                await services.GetRequiredService<ISearchIndexService>().DeleteDocumentFileIndexAsync(target);
                return "completed";
            case "parse-index":
                if (await db.DocumentParses.AnyAsync(x => x.Id == target, ct)) return "protected";
                await services.GetRequiredService<ISearchIndexService>().DeleteParseIndexAsync(target);
                return "completed";
            case "audio":
                if (item.ObjectKey == null || !item.ObjectKey.StartsWith("audio/", StringComparison.Ordinal))
                    return "review";
                if (await db.DocumentStructureAudio.AnyAsync(x => x.ObjectKey == item.ObjectKey || x.Id == target, ct)
                    || await db.DocumentFiles.AnyAsync(x => x.Id == item.OwnerId || x.FilePath == item.ObjectKey, ct)
                    || await db.DocumentParses.AnyAsync(x => x.ZipPath == item.ObjectKey, ct)
                    || await db.DocumentParseImages.AnyAsync(x => x.ImagePath == item.ObjectKey, ct)) return "protected";
                Guid? origin = Guid.TryParseExact(item.Fingerprint, "N", out var parse) ? parse : null;
                if (item.MediaType == null || item.OwnerId == Guid.Empty || target == Guid.Empty ||
                    !StructureAudioStore.MatchesIdentity(item.OwnerId, origin, target, item.ObjectKey, item.MediaType))
                    return "review";
                if (await services.GetRequiredService<StructureAudioService>()
                    .DeleteUnreferencedObjectsAsync([item.ObjectKey]) != 0) throw new IOException("Audio cleanup deferred.");
                return "completed";
            case "document": case "run": case "cancel": case "upload": case "submission":
                break;
            default: return "review";
        }
        if (item.Kind == "document" && await db.DocumentFiles.AnyAsync(x => x.StructaDocDocumentId == target, ct))
            return "protected";
        if (services.GetRequiredService<IStructaDocClient>() is not StructaDocClient remote) return "review";
        if ((item.Kind is "upload" or "submission") && (item.State != "retiring" || target == Guid.Empty))
        {
            var confirmed = await remote.ResolveAsync(item, ct);
            if (confirmed == null || confirmed == Guid.Empty || (target != Guid.Empty && confirmed != target))
                return "review";
            target = item.TargetId = confirmed.Value;
        }
        if (target == Guid.Empty) return "review";

        // Persist the fence before an irreversible request. The same lock guards binding
        // an uploaded document, including a writer resolving a lost commit acknowledgement.
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var key = BitConverter.ToInt64(target.ToByteArray());
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
            if (item.Kind == "document" && await db.Cleanup.AnyAsync(x => x.OwnerId == item.OwnerId
                && x.Kind == "cancel" && x.Scope == item.Scope && (x.State == "pending" || x.State == "retry"
                || x.State == "retiring"), ct)) return "retry";
            if (item.Kind == "document" && await db.Cleanup.AnyAsync(x => x.OwnerId == item.OwnerId
                && x.Kind == "cancel" && x.Scope == item.Scope && x.State == "protected", ct)) return "protected";
            if (item.Kind is "document" or "upload")
            {
                if (await db.DocumentFiles.AnyAsync(x => x.StructaDocDocumentId == target, ct))
                    return "protected";
            }
            else
            {
                if (await db.DocumentParses.AnyAsync(x => x.StructaDocParseRunId == target
                    || (item.Kind == "submission" && x.Id == item.OwnerId), ct)) return "protected";
                if (item.Kind == "cancel" && Guid.TryParse(item.ObjectKey, out var parent)
                    && await db.DocumentFiles.AnyAsync(x => x.StructaDocDocumentId == parent, ct)) return "protected";
            }
            item.State = "retiring";
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return await remote.RetireAsync(item, ct);
    }
}
