using Microsoft.AspNetCore.Http;
using Doctheca.Domain.Services;
using Doctheca.Database;
using Doctheca.Service.Cleanup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Doctheca.Service.Endpoints;

public static partial class DocumentFiles
{
    private static async Task<IResult> Delete(Guid id, IDocumentFileService fileService,
        IServiceScopeFactory scopes, ILoggerFactory loggers)
    {
        // The repository snapshots every resource and unlinks content in one transaction.
        // A successful response acknowledges the local delete, never a remote purge.
        var keys = await fileService.DeleteWithAudioAsync(id);
        if (keys == null) return StructureHttpResults.FileNotFound();
        // Keep immediate audio removal for small documents. The committed outbox
        // retries independently if storage fails, the process exits or the budget expires.
        if (keys.Count > 0)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var ct = timeout.Token;
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DocthecaDbContext>();
                var tracks = await db.Cleanup.Where(x => x.Scope == db.CleanupScope && x.Kind == "audio"
                    && x.OwnerId == id && x.State == "pending").Take(64).ToListAsync(ct);
                foreach (var item in tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    var state = await CleanupWorker.ProcessAsync(db, scope.ServiceProvider, item, ct);
                    await db.Cleanup.Where(x => x.Id == item.Id && x.State == "pending")
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, state)
                            .SetProperty(x => x.Attempts, 1), ct);
                }
            }
            catch (Exception error)
            {
                loggers.CreateLogger(nameof(DocumentFiles)).LogWarning("Audio cleanup deferred ({Reason})", error.GetType().Name);
            }
        }
        return Results.Ok(new
        {
            success = true,
            data = new
            {
                id = id.ToString(), deleted = true, cleanupPending = true,
                ossDeleted = 0, ossFailed = 0, structaDocDeleted = false
            }
        });
    }
}
