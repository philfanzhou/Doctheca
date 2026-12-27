using System.Security.Cryptography;
using Amazon.S3;
using Doctheca.Database;
using Doctheca.Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Doctheca.Service.Cleanup;

internal sealed class LibraryInventory(DocthecaDbContext db, IConfiguration settings, ILogger logger)
{
    private static readonly string[] Legacy = ["documents/mineru/", "documents/doclibrary-files/", "documents/mineru-upload/"];

    public async Task RunAsync(bool automatic, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("USE_LOCAL_OSS") == "1") return;
        var endpoint = settings["Oss:InternalEndpoint"];
        var bucket = settings["Oss:BucketName"];
        var user = settings["Oss:AccessKey"];
        var secret = settings["Oss:SecretKey"];
        if (new[] { endpoint, bucket, user, secret }.Any(string.IsNullOrWhiteSpace)) return;
        var scheme = settings.GetValue<bool>("Oss:InternalSecure") ? "https://" : "http://";
        using var client = new AmazonS3Client(user, secret, new AmazonS3Config
        {
            ServiceURL = scheme + endpoint, AuthenticationRegion = "us-east-1", ForcePathStyle = true
        });
        await ScanAsync(new VersionedBucket(client, bucket!, ""), automatic, DateTimeOffset.UtcNow, ct);
    }

    internal async Task ScanAsync(VersionedBucket store, bool automatic, DateTimeOffset now, CancellationToken ct)
    {
        if (db.CleanupScope == null) return;
        var files = (await store.ListAsync([.. Legacy, "audio/"], ct)).ToDictionary(x => x.Path, StringComparer.Ordinal);
        var live = new HashSet<string>(StringComparer.Ordinal);
        live.UnionWith(await db.DocumentFiles.Where(x => x.FilePath != null).Select(x => x.FilePath!).ToListAsync(ct));
        live.UnionWith(await db.DocumentParses.Where(x => x.ZipPath != null).Select(x => x.ZipPath!).ToListAsync(ct));
        live.UnionWith(await db.DocumentParseImages.Select(x => x.ImagePath).ToListAsync(ct));
        live.UnionWith(await db.DocumentStructureAudio.Select(x => x.ObjectKey).ToListAsync(ct));
        var rows = await db.Cleanup.Where(x => x.Scope == db.CleanupScope && x.Kind == "legacy"
            && (x.State == "pending" || x.State == "waiting")).OrderBy(x => x.CreatedAt)
            .Select(x => new { x.Id, x.ObjectKey }).ToListAsync(ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var due = new List<(CleanupItem Item, InventoryFile File)>();
        foreach (var row in rows)
        {
            var item = await db.Cleanup.SingleAsync(x => x.Id == row.Id, ct);
            var path = row.ObjectKey;
            if (path == null || !Legacy.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)))
            {
                item.State = "review";
                continue;
            }
            if (!seen.Add(path) || live.Contains(path)) { item.State = "protected"; continue; }
            if (!files.TryGetValue(path, out var file)) { item.State = "absent"; continue; }
            if (file.Modified > item.CreatedAt.UtcDateTime || file.Size is <= 0 or > 33554432)
            {
                item.State = "review";
                continue;
            }
            var version = $"{file.ETag}/{file.Size}/{file.Modified.Ticks}";
            if (item.Fingerprint != null && item.Fingerprint != version)
            {
                item.State = "review";
                continue;
            }
            item.State = "waiting";
            item.Fingerprint = version;
            item.Observed ??= now;
            if (automatic && now - item.Observed >= TimeSpan.FromDays(7)) due.Add((item, file));
        }
        var review = await db.Cleanup.Where(x => x.Scope == db.CleanupScope && x.Kind == "unknown"
            && x.State == "review").ToListAsync(ct);
        var unknown = files.Keys.Where(k => !live.Contains(k) && !seen.Contains(k)).ToHashSet(StringComparer.Ordinal);
        var count = unknown.Count;
        foreach (var item in review)
            if (!unknown.Remove(item.ObjectKey!)) item.State = "resolved";
        foreach (var path in unknown.Take(1000))
            db.Cleanup.Add(new CleanupItem { Kind = "unknown", ObjectKey = path, Scope = db.CleanupScope, State = "review" });
        await db.SaveChangesAsync(ct);

        long budget = 64 * 1024 * 1024;
        var removed = 0;
        foreach (var (item, file) in due.Take(32))
        {
            if (file.Size > budget) continue;
            budget -= file.Size;
            if (await RetireAsync(store, item, file, ct)) removed++;
        }
        logger.LogInformation("Library inventory: {Count} listed, {Unknown} unclaimed, {Removed} retired",
            files.Count, count, removed);
    }

    private async Task<bool> ReferencedAsync(string path, CancellationToken ct) =>
        await db.DocumentFiles.AnyAsync(x => x.FilePath == path, ct)
        || await db.DocumentParses.AnyAsync(x => x.ZipPath == path, ct)
        || await db.DocumentParseImages.AnyAsync(x => x.ImagePath == path, ct)
        || await db.DocumentStructureAudio.AnyAsync(x => x.ObjectKey == path, ct);

    private async Task<bool> RetireAsync(VersionedBucket store, CleanupItem item, InventoryFile file, CancellationToken ct)
    {
        if (await ReferencedAsync(file.Path, ct)) return false;
        var (bytes, media) = await store.ReadAsync(file, ct);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (item.Backup == null)
        {
            item.Backup = bytes;
            item.MediaType = media;
            item.Digest = hash;
            await db.SaveChangesAsync(ct);
        }
        // The backup is already committed. Never roll it back with a failed DELETE.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var valid = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT FROM document_cleanup WHERE id={item.Id}
                AND state='waiting' AND kind='legacy' AND object_key={file.Path} AND scope={db.CleanupScope}
                AND fingerprint={item.Fingerprint} AND sha256={hash} AND encode(sha256(backup),'hex')={hash}
                AND media_type={media} AND observed <= clock_timestamp()-interval '7 days' FOR UPDATE) AS "Value"
            """).SingleAsync(ct);
        if (!valid) return false;
        // Legacy sources are read-only in the application. Fence concurrent
        // maintenance imports as well, with no wait behind an active writer.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        await db.Database.ExecuteSqlRawAsync(
            "LOCK TABLE document_files, document_parses, document_parse_images, document_structure_audio IN SHARE MODE NOWAIT", limit.Token);
        if (await ReferencedAsync(file.Path, limit.Token)) return false;
        await store.DeleteAsync(file, limit.Token);
        item.State = "removed";
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
