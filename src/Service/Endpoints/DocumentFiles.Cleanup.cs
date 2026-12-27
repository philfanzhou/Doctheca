using Doctheca.Database;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Doctheca.Service.Endpoints;

public static partial class DocumentFiles
{
    private static async Task<IResult> CleanupSummary([FromServices] DocthecaDbContext db,
        IConfiguration config, CancellationToken ct)
    {
        var scoped = db.Cleanup.AsNoTracking().Where(x => x.Scope == db.CleanupScope);
        var counts = await scoped.GroupBy(x => x.State)
            .Select(g => new { state = g.Key, count = g.Count() }).ToListAsync(ct);
        var attention = await scoped.Where(x => x.State == "review" || x.State == "retry" || x.State == "retiring")
            .OrderBy(x => x.CreatedAt).Take(100)
            .Select(x => new { x.Id, x.Kind, x.State, x.CreatedAt, x.Attempts, x.Due }).ToListAsync(ct);
        return Results.Ok(new { success = true, data = new
        {
            mode = config["Cleanup:Mode"] ?? "Audit", counts, attention,
            excluded = await db.Cleanup.CountAsync(x => x.Scope != db.CleanupScope, ct)
        } });
    }

    private static async Task<IResult> RetryCleanup(Guid id, [FromServices] DocthecaDbContext db, CancellationToken ct)
    {
        var count = await db.Cleanup.Where(x => x.Id == id && x.Scope == db.CleanupScope
            && (x.State == "retry" || x.State == "retiring"))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Due, DateTimeOffset.UtcNow), ct);
        return count == 1 ? Results.Ok(new { success = true }) : Results.NotFound();
    }
}
