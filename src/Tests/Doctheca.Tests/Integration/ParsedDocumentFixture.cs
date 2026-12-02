using Doctheca.Database;
using Doctheca.Database.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Doctheca.Tests.Integration;

internal static class ParsedDocumentFixture
{
    internal static async Task<(string FileId, string ParseId)> SeedAsync(WebApplicationFactory<Program> factory, int blockCount)
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DocthecaDbContext>();
        var file = new DocumentFileEntity { Id = Guid.NewGuid(), FileName = $"book-{Guid.NewGuid():N}.pdf", ContentType = "application/pdf" };
        var parse = new DocumentParseEntity { Id = Guid.NewGuid(), DocumentFileId = file.Id, Status = "parsed" };
        context.DocumentFiles.Add(file);
        context.DocumentParses.Add(parse);
        context.DocumentParseBlocks.AddRange(Enumerable.Range(0, blockCount).Select(i => new DocumentParseBlockEntity
        {
            ParseId = parse.Id,
            PageId = i / 10,
            SortIndex = i % 10,
            Sequence = i,
            BlockType = "text",
            TextContent = $"block {i}",
            TextFormat = "plain",
            BlockData = $"{{\"sequence\":{i}}}",
        }));
        await context.SaveChangesAsync();
        return (file.Id.ToString(), parse.Id.ToString());
    }
}
