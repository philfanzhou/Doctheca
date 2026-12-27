using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Doctheca.Database.Entities;
using Doctheca.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Doctheca.Database.Repositories;

public sealed partial class InternalStructureRepository
{
    private static IQueryable<DocumentParseBlockEntity> InRange(DocthecaDbContext context, InternalCurrentStructureNode node) =>
        context.DocumentParseBlocks.AsNoTracking().Where(block => node.ParseId != null && node.StartSequence != null && node.EndSequence != null && block.ParseId == node.ParseId &&
            block.Sequence >= node.StartSequence && block.Sequence <= node.EndSequence);

    private static async Task<string> RevisionAsync(DocthecaDbContext context, InternalCurrentStructureNode node, CancellationToken cancellationToken)
    {
        // Canonical property and row order; never expose the hash input or use coarse timestamps alone.
        var tree = await context.DocumentStructureNodes.AsNoTracking().Where(item => item.TreeId == node.TreeId)
            .OrderBy(item => item.Id).Select(item => new { item.Id, item.ParseId, item.LevelId, item.ParentId, item.Name,
                item.StartSequence, item.EndSequence, item.SortOrder, item.CreatedAt, item.UpdatedAt,
                item.Level!.DefinitionId, LevelName = item.Level.Name }).ToListAsync(cancellationToken);
        var blocks = InRange(context, node).OrderBy(block => block.Sequence)
            .Select(block => new { block.Id, block.Sequence, block.ImageId }).AsAsyncEnumerable();
        // Finish the tree reader first. Npgsql cannot keep two readers open on one connection.
        // Stream the unbounded block sequence into the existing canonical revision format.
        using var hash = SHA256.Create();
        await using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        await JsonSerializer.SerializeAsync(sink,
            new { node.DocumentFileId, node.TreeId, node.ParseId, tree, blocks }, cancellationToken: cancellationToken);
        await sink.FlushFinalBlockAsync(cancellationToken);
        return Convert.ToHexStringLower(hash.Hash!);
    }

    public async Task<InternalContentRead> ReadContentAsync(Guid nodeId, InternalContentQuery query, CancellationToken cancellationToken)
    {
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var node = await CurrentNodeAsync(context, nodeId, cancellationToken);
        if (node is null) return new(InternalContentStatus.NotFound);
        var revision = await RevisionAsync(context, node, cancellationToken);
        if (query.Revision is not null && !string.Equals(query.Revision, revision, StringComparison.OrdinalIgnoreCase))
            return new(InternalContentStatus.Changed);
        if (query.AfterSequence is { } after && (node.ParseId == null || after < node.StartSequence || after > node.EndSequence))
            return new(InternalContentStatus.InvalidCursor);
        var rows = await InRange(context, node).Where(block => query.AfterSequence == null || block.Sequence > query.AfterSequence)
            .OrderBy(block => block.Sequence).Take(query.Limit + 1)
            .Select(block => new InternalContentItem(block.Id, block.Sequence!.Value, block.BlockType, block.SubType,
                block.TextContent, block.TextFormat == "" ? null : block.TextFormat, block.PageId + 1,
                block.ImageId, null)).ToListAsync(cancellationToken);
        var hasMore = rows.Count > query.Limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var items = rows.Select(block => block with { ImageUrl = block.ImageId is { } imageId
            ? $"/internal/v1/structure-nodes/{nodeId:D}/images/{imageId:D}/content?revision={revision}" : null }).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return new(InternalContentStatus.Found, new(node.ParseId, nodeId, revision, items, hasMore ? items[^1].Sequence : null, hasMore));
    }

    public async Task<InternalImageRead> ReadImageAsync(Guid nodeId, Guid imageId, string revision, CancellationToken cancellationToken)
    {
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var node = await CurrentNodeAsync(context, nodeId, cancellationToken);
        if (node is null) return new(InternalContentStatus.NotFound);
        if (!string.Equals(revision, await RevisionAsync(context, node, cancellationToken), StringComparison.OrdinalIgnoreCase))
            return new(InternalContentStatus.Changed);
        var blocks = InRange(context, node);
        var result = await (from image in context.DocumentParseImages.AsNoTracking()
                            join parse in context.DocumentParses.AsNoTracking() on image.ParseId equals parse.Id
                            where image.Id == imageId && image.ParseId == node.ParseId &&
                                blocks.Any(block => block.ImageId == image.Id)
                            select new
                            {
                                Image = new DocumentParseImage
                                {
                                    Id = image.Id,
                                    ParseId = image.ParseId,
                                    ImagePath = image.ImagePath,
                                    ContentType = image.ContentType
                                },
                                Parse = new DocumentParse { Id = parse.Id, StructaDocParseRunId = parse.StructaDocParseRunId }
                            }).SingleOrDefaultAsync(cancellationToken);
        if (result is null) return new(InternalContentStatus.NotFound);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return new(InternalContentStatus.Found, result.Parse, result.Image);
    }
}
