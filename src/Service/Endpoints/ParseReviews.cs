using System.Text.Json;
using Doctheca.Database;
using Doctheca.Database.Entities;
using Doctheca.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Doctheca.Service.Endpoints;

internal static class ParseReviews
{
    /// <summary>The largest number of blocks one review request may carry.</summary>
    private const int MaxReviewBlockCount = 100000;

    /// <summary>The largest block type one reviewed block may carry.</summary>
    private const int MaxBlockTypeLength = 100;

    /// <summary>The PNG signature the image content is checked against; the content must be longer than it.</summary>
    private const int ImageSignatureLength = 8;

    /// <summary>The largest reviewed image content: eight mebibytes.</summary>
    private const int MaxImageContentBytes = 8 * 1024 * 1024;

    /// <summary>The cursor that means "no sequence was given"; the page then starts at the first block.</summary>
    private const int NoAfterSequence = -1;

    internal sealed record Block(Guid Id, int? PageNumber, string? PageLabel, string BlockType,
        string? SubType, string? Content, string? ContentFormat, Guid? ImageId);
    internal sealed record ImageUpload(Guid Id, string ContentType, byte[] Content);
    internal sealed record SaveRequest(long? BaseRevision, List<Block?>? Items, List<ImageUpload?>? NewImages);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static IResult Conflict() => Results.Conflict(new { success = false, errorCode = "DOCTHECA_REVIEW_CHANGED",
        message = "The reviewed content changed. Reload before continuing." });
    private static IResult Invalid(string message) => Results.BadRequest(new { success = false,
        errorCode = "DOCTHECA_INVALID_REVIEW", message });

    internal static async Task<IResult> Save(Guid parseId, [FromBody] SaveRequest request, [FromServices] DocthecaDbContext db, CancellationToken ct)
    {
        if (request.BaseRevision is null or < 0 || request.Items is not { Count: > 0 and <= MaxReviewBlockCount } items)
            return Invalid("Supply baseRevision and the complete ordered list of blocks.");
        var ids = new HashSet<Guid>();
        var referenced = new HashSet<Guid>();
        foreach (var block in items)
        {
            if (block is null || block.Id == Guid.Empty || !ids.Add(block.Id) || block.PageNumber is <= 0 ||
                string.IsNullOrWhiteSpace(block.BlockType) || block.BlockType.Length > MaxBlockTypeLength ||
                block.BlockType.Contains('\0') || block.PageLabel?.Contains('\0') == true ||
                block.SubType?.Contains('\0') == true || block.Content?.Contains('\0') == true ||
                block.ContentFormat?.Contains('\0') == true || block.ImageId == Guid.Empty ||
                (block.BlockType == "image" && block.ImageId is null))
                return Invalid("Each block needs a unique ID, a type, valid text and a valid image reference for image blocks.");
            if (block.ImageId is Guid imageId) referenced.Add(imageId);
        }

        var uploads = new List<ParseReviewImageEntity>();
        var uploadedIds = new HashSet<Guid>();
        foreach (var image in request.NewImages ?? [])
        {
            if (image is null || !referenced.Contains(image.Id) || !uploadedIds.Add(image.Id) || !ValidImage(image))
                return Invalid("Each new image must be a referenced PNG or JPEG with a unique ID (up to 8 MiB).");
            uploads.Add(new() { ParseId = parseId, Id = image.Id, ContentType = image.ContentType, Content = image.Content });
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Serialize first saves as well as replacements against the owning parse and its deletion.
        var status = await db.Database.SqlQuery<string>(
            $"SELECT status AS \"Value\" FROM document_parses WHERE id = {parseId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (status is null) return StructureHttpResults.ParseNotFound();
        if (status != DocumentParseStatus.Parsed)
            return Results.Conflict(new { success = false, message = "Only a completed parse can be reviewed." });
        var reviews = db.Set<ParseReviewEntity>();
        var current = await reviews.FindAsync([parseId], ct);
        if ((current?.Revision ?? 0) != request.BaseRevision) return Conflict();

        var reviewImages = db.Set<ParseReviewImageEntity>().Where(i => i.ParseId == parseId);
        var existingReviewIds = await reviewImages.Select(i => i.Id).ToListAsync(ct);
        var owned = await db.DocumentParseImages.Where(i => i.ParseId == parseId && referenced.Contains(i.Id))
            .Select(i => i.Id).ToListAsync(ct);
        var available = owned.Concat(existingReviewIds).ToHashSet();
        if (available.Overlaps(uploadedIds)) return Invalid("New image IDs must be unused within this parse.");
        available.UnionWith(uploadedIds);
        if (!referenced.IsSubsetOf(available)) return Invalid("An image does not belong to this parse.");

        var blocks = JsonSerializer.Serialize(items, Json);
        if (current is null)
        {
            current = new() { ParseId = parseId, Blocks = blocks, Revision = 1 };
            reviews.Add(current);
        }
        else
        {
            current.Blocks = blocks;
            current.Revision++;
        }
        await reviewImages.Where(i => !referenced.Contains(i.Id)).ExecuteDeleteAsync(ct);
        db.AddRange(uploads);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(new { success = true, data = new { current.Revision } });
    }

    private static bool ValidImage(ImageUpload image) => image.Content is { Length: > ImageSignatureLength and <= MaxImageContentBytes } bytes &&
        (image.ContentType switch
        {
            "image/png" => bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]),
            "image/jpeg" => bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff,
            _ => false,
        });

    private sealed record Slice(long Revision, int Total, string Items);

    internal static async Task<IResult?> ReadPage(DocthecaDbContext db, Guid parseId, int? after, int? limit,
        long? revision, CancellationToken ct)
    {
        var start = Math.Max(0L, (long)(after ?? NoAfterSequence) + 1);
        var take = Math.Clamp(limit ?? DocumentStructure.DefaultBlockLimit, DocumentStructure.MinBlockLimit, DocumentStructure.MaxBlockLimit);
        // Return just the requested slice and its revision from one PostgreSQL statement.
        var slice = await db.Database.SqlQuery<Slice>($"""
            SELECT revision AS "Revision", jsonb_array_length(blocks) AS "Total",
                (CASE WHEN {start} < jsonb_array_length(blocks)
                      THEN jsonb_path_query_array(blocks, '$[$first to $last]',
                          jsonb_build_object('first', {start}, 'last', {start + take - 1}))
                      ELSE '[]'::jsonb END)::text AS "Items"
            FROM document_parse_reviews WHERE parse_id = {parseId}
            """).SingleOrDefaultAsync(ct);
        if (revision.HasValue && revision != (slice?.Revision ?? 0)) return Conflict();
        if (slice is null) return null;
        var items = JsonSerializer.Deserialize<Block[]>(slice.Items, Json)!;
        var hasMore = start + items.Length < slice.Total;
        return Results.Ok(new { success = true, view = "reviewed", revision = slice.Revision, data = new {
            items = items.Select((b, i) => new { b.Id, sequence = start + i, b.PageNumber, b.PageLabel, b.BlockType,
                b.SubType, b.Content, b.ContentFormat, b.ImageId,
                imageUrl = b.ImageId is Guid id ? $"/admin/document-parses/{parseId}/images/{id}/content" : null }),
            nextAfterSequence = hasMore ? (long?)(start + items.Length - 1) : null, hasMore } });
    }
}
