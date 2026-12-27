using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Doctheca.Domain.Models;
using Doctheca.Domain.Services;
using Doctheca.Service.Parsing;

namespace Doctheca.Service.Endpoints;

public static partial class DocumentExport
{
    public static WebApplication MapDocumentExport(this WebApplication app)
    {
        var fileGroup = app.MapGroup("/admin/document-files")
            .RequireAuthorization(AuthorizationPolicies.Admin);

        fileGroup.MapGet("/{id:guid}/export/markdown", ExportMarkdown);
        fileGroup.MapGet("/{id:guid}/export/html", ExportHtml);

        var parseGroup = app.MapGroup("/admin/document-parses")
            .RequireAuthorization(AuthorizationPolicies.Admin);

        parseGroup.MapGet("/{parseId:guid}/markdown", PreviewMarkdown);
        parseGroup.MapGet("/{parseId:guid}/export/markdown", ExportParseMarkdown);
        parseGroup.MapGet("/{parseId:guid}/export/html", ExportParseHtml);

        return app;
    }

    private static async Task<IResult> ExportMarkdown(
        Guid id,
        IDocumentFileService fileService,
        IDocumentParseService parseService,
        ImageContentSource imageSource,
        HttpContext context,
        string? mode,
        [FromServices] ReadingSource reading,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!ReadingSource.Valid(context, mode)) return ReadingSource.Invalid();
        var logger = loggerFactory.CreateLogger(nameof(DocumentExport));

        var file = await fileService.GetByIdAsync(id);
        if (file == null)
            return StructureHttpResults.FileNotFound();

        var parse = await parseService.GetLatestByFileIdAsync(id);
        if (parse == null || parse.Status != DocumentParseStatus.Parsed)
            return Results.Json(new { success = false, message = "File is not parsed yet", errorCode = "DOCTHECA_FILE_NOT_PARSED" }, statusCode: StatusCodes.Status422UnprocessableEntity);

        var source = await reading.ResolveAsync(context, parse, mode);
        if (source.Error != null) return source.Error;
        return await ExportMarkdownCore(file.FileName, parse, source.Text, parseService, imageSource, logger);
    }

    private static async Task<IResult> ExportHtml(
        Guid id,
        IDocumentFileService fileService,
        IDocumentParseService parseService,
        ImageContentSource imageSource,
        HttpContext context,
        string? mode,
        [FromServices] ReadingSource reading,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!ReadingSource.Valid(context, mode)) return ReadingSource.Invalid();
        var logger = loggerFactory.CreateLogger(nameof(DocumentExport));

        var file = await fileService.GetByIdAsync(id);
        if (file == null)
            return StructureHttpResults.FileNotFound();

        var parse = await parseService.GetLatestByFileIdAsync(id);
        if (parse == null || parse.Status != DocumentParseStatus.Parsed)
            return Results.Json(new { success = false, message = "File is not parsed yet", errorCode = "DOCTHECA_FILE_NOT_PARSED" }, statusCode: StatusCodes.Status422UnprocessableEntity);

        var source = await reading.ResolveAsync(context, parse, mode);
        if (source.Error != null) return source.Error;
        return await ExportHtmlCore(file.FileName, parse, source.Text, parseService, imageSource, logger);
    }

    private static async Task<IResult> ExportParseMarkdown(
        Guid parseId,
        IDocumentParseService parseService,
        IDocumentFileService fileService,
        ImageContentSource imageSource,
        HttpContext context,
        string? mode,
        [FromServices] ReadingSource reading,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!ReadingSource.Valid(context, mode)) return ReadingSource.Invalid();
        var logger = loggerFactory.CreateLogger(nameof(DocumentExport));

        var parse = await parseService.GetByIdAsync(parseId);
        if (parse == null)
            return StructureHttpResults.ParseNotFound();

        if (parse.Status != DocumentParseStatus.Parsed)
            return Results.Json(new { success = false, message = "Parse record is not parsed yet", errorCode = "DOCTHECA_PARSE_NOT_PARSED" }, statusCode: StatusCodes.Status422UnprocessableEntity);

        var file = await fileService.GetByIdAsync(parse.DocumentFileId);
        var fileName = file?.FileName ?? "document";

        var source = await reading.ResolveAsync(context, parse, mode);
        if (source.Error != null) return source.Error;
        return await ExportMarkdownCore(fileName, parse, source.Text, parseService, imageSource, logger);
    }

    private static async Task<IResult> ExportParseHtml(
        Guid parseId,
        IDocumentParseService parseService,
        IDocumentFileService fileService,
        ImageContentSource imageSource,
        HttpContext context,
        string? mode,
        [FromServices] ReadingSource reading,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!ReadingSource.Valid(context, mode)) return ReadingSource.Invalid();
        var logger = loggerFactory.CreateLogger(nameof(DocumentExport));

        var parse = await parseService.GetByIdAsync(parseId);
        if (parse == null)
            return StructureHttpResults.ParseNotFound();

        if (parse.Status != DocumentParseStatus.Parsed)
            return Results.Json(new { success = false, message = "Parse record is not parsed yet", errorCode = "DOCTHECA_PARSE_NOT_PARSED" }, statusCode: StatusCodes.Status422UnprocessableEntity);

        var file = await fileService.GetByIdAsync(parse.DocumentFileId);
        var fileName = file?.FileName ?? "document";

        var source = await reading.ResolveAsync(context, parse, mode);
        if (source.Error != null) return source.Error;
        return await ExportHtmlCore(fileName, parse, source.Text, parseService, imageSource, logger);
    }

    // ── Shared core logic ──

    private static async Task<IResult> ExportMarkdownCore(
        string fileName,
        DocumentParse parse,
        string source,
        IDocumentParseService parseService,
        ImageContentSource imageSource,
        ILogger logger)
    {
        var images = await parseService.GetImagesByParseIdAsync(parse.Id);
        var markdownContent = MarkdownExportHelper.ReplaceImagePathsRelative(
            source, images);

        var zipStream = await MarkdownExportHelper.BuildMarkdownZipAsync(
            fileName, markdownContent, images, img => imageSource.OpenAsync(parse, img), logger);

        var zipFileName = $"{Path.GetFileNameWithoutExtension(fileName)}_markdown.zip";
        return Results.Stream(zipStream, "application/zip", zipFileName);
    }

    private static async Task<IResult> ExportHtmlCore(
        string fileName,
        DocumentParse parse,
        string source,
        IDocumentParseService parseService,
        ImageContentSource imageSource,
        ILogger logger)
    {
        var images = await parseService.GetImagesByParseIdAsync(parse.Id);
        var markdownContent = await MarkdownExportHelper.ReplaceImagePathsBase64Async(
            source, images, img => imageSource.OpenAsync(parse, img), logger);

        var htmlStream = MarkdownExportHelper.BuildHtmlStream(fileName, markdownContent);
        var htmlFileName = $"{Path.GetFileNameWithoutExtension(fileName)}.html";
        return Results.Stream(htmlStream, "text/html", htmlFileName);
    }
}
