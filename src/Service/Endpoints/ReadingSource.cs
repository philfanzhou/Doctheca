using Doctheca.Common.ObjectStorage;
using Doctheca.Database;
using Doctheca.Database.Entities;
using Doctheca.Domain.Models;
using Doctheca.Domain.Services;
using Doctheca.Service.Parsing;
using Doctheca.Service.StructaDoc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Doctheca.Service.Endpoints;

public sealed class ReadingSource(DocthecaDbContext db, IStructaDocClient client)
{
    internal static bool Valid(HttpContext context, string? mode) =>
        context.Request.Query["mode"].Count <= 1 && mode is null or "original" or "clean";

    internal static IResult Invalid() =>
        Results.BadRequest(new { success = false, message = "Use original or clean." });

    public async Task<(string Text, IResult? Error)> ResolveAsync(HttpContext context, DocumentParse parse, string? mode)
    {
        var stored = parse.MarkdownContent ?? string.Empty;
        var ct = context.RequestAborted;
        var headers = context.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers["X-Doctheca-Mode"] = "original";
        if (mode != "clean") return (stored, null);

        // An edited book is served by the reviewed-block reader. No stable mapping from an
        // arbitrary review revision back to machine Markdown exists.
        Task<bool> HasReview() => db.Set<ParseReviewEntity>().AsNoTracking().AnyAsync(r => r.ParseId == parse.Id, ct);
        static (string, IResult) Conflict() => ("", Results.Conflict(new
        {
            success = false, errorCode = "DOCTHECA_READING_REVIEWED",
            message = "Open the reviewed content in the structure editor."
        }));
        if (await HasReview()) return Conflict();
        if (parse.StructaDocParseRunId is not Guid run || stored.Length == 0) return (stored, null);
        try
        {
            if (await client.GetMarkdownAsync(run, ct) != stored) return (stored, null);
            var view = await client.GetCleanMarkdownAsync(run, ct);
            if (string.IsNullOrEmpty(view)) return (stored, null);
            if (await HasReview()) return Conflict();
            headers["X-Doctheca-Mode"] = "clean";
            return (view, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is StructaDocException or HttpRequestException or OperationCanceledException or IOException)
        {
            return (stored, null);
        }
    }
}

public static partial class DocumentExport
{
    private static async Task<IResult> PreviewMarkdown(
        Guid parseId, string? mode, HttpContext context, IDocumentParseService parseService,
        IObjectStore objectStore, [FromServices] ReadingSource reading, [FromServices] ILoggerFactory loggerFactory)
    {
        if (!ReadingSource.Valid(context, mode)) return ReadingSource.Invalid();
        var parse = await parseService.GetByIdAsync(parseId);
        if (parse == null) return StructureHttpResults.ParseNotFound();
        if (parse.Status != DocumentParseStatus.Parsed)
            return Results.UnprocessableEntity(new { success = false, message = "Parse record is not parsed yet" });
        var source = await reading.ResolveAsync(context, parse, mode);
        if (source.Error != null) return source.Error;
        var logger = loggerFactory.CreateLogger(nameof(DocumentExport));
        var images = await parseService.GetImagesByParseIdAsync(parse.Id);
        var resolver = ImageUrls.BuildResolver(parse, objectStore, logger);
        var markdownContent = await MarkdownExportHelper.ReplaceImagePathsAsync(source.Text, images, resolver, logger);
        return Results.Ok(new { success = true, markdownContent });
    }
}
