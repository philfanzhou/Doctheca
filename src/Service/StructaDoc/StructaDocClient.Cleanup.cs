using System.Net;
using Doctheca.Database;
using Doctheca.Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Doctheca.Service.StructaDoc;

public sealed partial class StructaDocClient
{
    private readonly IServiceScopeFactory? _scopes;

    // Reserve before sending the request. Even a lost HTTP response leaves a caller-scoped
    // lookup key. A callback never creates another document to discover its identity.
    private async Task<CleanupItem?> ReserveAsync(string kind, Guid owner, CancellationToken ct, Guid? parent = null)
    {
        if (_scopes == null) return null;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocthecaDbContext>();
        if (kind == "submission")
        {
            var existing = await db.Cleanup.AsNoTracking().SingleOrDefaultAsync(x => x.Id == owner, ct);
            if (existing != null)
            {
                if (existing.Kind != kind || existing.Scope != db.CleanupScope || existing.OwnerId != owner
                    || existing.ObjectKey != parent?.ToString("D") || existing.State is not ("pending" or "attached" or "retry"))
                    throw new InvalidOperationException("Submission identity conflict.");
                return existing;
            }
        }
        var row = new CleanupItem
        {
            Id = kind == "submission" ? owner : Guid.NewGuid(), Kind = kind, OwnerId = owner, Scope = db.CleanupScope,
            ObjectKey = parent?.ToString("D"), Due = DateTimeOffset.UtcNow.AddDays(1)
        };
        db.Cleanup.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    private async Task ReceivedAsync(CleanupItem? row, Guid remote, CancellationToken ct)
    {
        if (row == null) return;
        if (remote == Guid.Empty) throw new InvalidDataException("Invalid remote identity.");
        await using var scope = _scopes!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocthecaDbContext>();
        var changed = await db.Cleanup.Where(x => x.Id == row.Id && (x.State == "pending" || x.State == "retry" || x.State == "attached")
            && (x.TargetId == Guid.Empty || x.TargetId == remote))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.TargetId, remote), ct);
        if (changed != 1) throw new InvalidOperationException("Expired attachment.");
    }

    private sealed record Receipt(string? Status, Guid? DocumentId, Guid? ParseRunId, Guid? CleanupJobId);

    private async Task<Receipt?> LookupAsync(string route, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v1/" + route);
        using var response = await SendAsync(request, "lookup-receipt", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode != HttpStatusCode.OK) throw await BuildErrorAsync(response, "lookup-receipt", ct);
        return await ReadJsonAsync<Receipt>(response, "lookup-receipt", ct);
    }

    internal async Task<Guid?> ResolveAsync(CleanupItem item, CancellationToken ct)
    {
        if (item.Kind == "upload")
        {
            var receipt = await LookupAsync($"uploads/{item.Id:D}", ct);
            return receipt?.Status == "attached" ? receipt.DocumentId : null;
        }
        var parent = Guid.Parse(item.ObjectKey!);
        return (await LookupAsync($"documents/{parent:D}/submissions/{item.OwnerId:D}", ct))?.ParseRunId;
    }

    internal async Task<string> RetireAsync(CleanupItem item, CancellationToken ct)
    {
        var run = item.Kind is "run" or "cancel" or "submission";
        var path = (run ? "parse-runs/" : "documents/") + item.TargetId.ToString("D");
        if (item.Kind == "cancel")
        {
            var current = await GetParseRunAsync(item.TargetId, ct);
            if (current == null)
                return await LookupAsync(path + "/cleanup", ct) == null ? "review" : "completed";
            if (current.Status is ParseRunStatus.Cancelled or ParseRunStatus.Failed or ParseRunStatus.Succeeded)
                return "completed";
            using var cancel = new HttpRequestMessage(HttpMethod.Post, $"api/v1/{path}/cancel");
            cancel.Headers.Add("X-Require-Exclusive", "true");
            using var response = await SendAsync(cancel, "request-cancellation", ct);
            if (response.StatusCode is HttpStatusCode.NotFound) return "review";
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict)
                throw await BuildErrorAsync(response, "request-cancellation", ct);
            return "retiring";
        }

        var receipt = await LookupAsync(path + "/cleanup", ct);
        if (receipt == null)
        {
            if (item.RemoteJob.HasValue) return "review";
            if (run)
            {
                var current = await GetParseRunAsync(item.TargetId, ct);
                if (current != null && current.Status is not (ParseRunStatus.Cancelled or ParseRunStatus.Succeeded or ParseRunStatus.Failed))
                {
                    using var cancel = new HttpRequestMessage(HttpMethod.Post, $"api/v1/{path}/cancel");
                    cancel.Headers.Add("X-Require-Exclusive", "true");
                    using var requested = await SendAsync(cancel, "request-cancellation", ct);
                    if (requested.StatusCode == HttpStatusCode.NotFound) return "review";
                    if (!requested.IsSuccessStatusCode && requested.StatusCode != HttpStatusCode.Conflict)
                        throw await BuildErrorAsync(requested, "request-cancellation", ct);
                    return "retiring";
                }
            }
            using var delete = new HttpRequestMessage(HttpMethod.Delete, "api/v1/" + path);
            delete.Headers.Add("X-Require-Exclusive", item.Kind == "upload" ? "unattached" : "true");
            using var response = await SendAsync(delete, "request-cleanup", ct);
            if (response.StatusCode == HttpStatusCode.Conflict) return "retiring";
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Missing and inaccessible are indistinguishable without a receipt.
                receipt = await LookupAsync(path + "/cleanup", ct);
                if (receipt == null) return "review";
            }
            else if (response.StatusCode == HttpStatusCode.Accepted)
                receipt = await ReadJsonAsync<Receipt>(response, "request-cleanup", ct);
            else throw await BuildErrorAsync(response, "request-cleanup", ct);
        }
        if (receipt.CleanupJobId is not Guid job || job == Guid.Empty
            || (item.RemoteJob != null && item.RemoteJob != job)) return "review";
        item.RemoteJob = job;
        return receipt.Status == "completed" ? "removed" : "retiring";
    }
}
