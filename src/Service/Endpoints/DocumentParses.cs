using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Doctheca.Common.ObjectStorage;
using Doctheca.Domain.Repositories;
using Doctheca.Domain.Services;
using Doctheca.Service.Audio;
using Doctheca.Service.Parsing;
using Doctheca.Service.StructaDoc;
using Doctheca.Database;
using Doctheca.Database.Entities;
using Microsoft.EntityFrameworkCore;

namespace Doctheca.Service.Endpoints;

public static class DocumentParses
{
    public static WebApplication MapDocumentParses(this WebApplication app)
    {
        var group = app.MapGroup("/admin/document-parses")
            .RequireAuthorization(AuthorizationPolicies.Admin);

        // The two JSON endpoints carry the ServiceMantle security response-header baseline;
        // the image content endpoint below deliberately does not (binary rendering contract).
        group.MapGet("/", ListDocumentParses).RequireServiceMantleSecurityResponseHeaders();
        group.MapDelete("/{parseId:guid}", DeleteDocumentParse)
            .RequireServiceMantleSecurityResponseHeaders();
        group.MapGet("/{parseId:guid}/images/{imageId:guid}/content", GetParseImageContent);

        return app;
    }

    private static async Task<IResult> ListDocumentParses(
        IDocumentParseService parseService,
        IDocumentFileService fileService,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null)
    {
        if (DocumentListPaging.Validate(page, pageSize) is { } error) return error;

        var (items, totalCount) = await parseService.GetListAsync(page, pageSize, search);

        var data = new List<object>();
        foreach (var p in items)
        {
            var file = await fileService.GetByIdAsync(p.DocumentFileId);
            data.Add(new
            {
                id = p.Id.ToString(),
                fileId = p.DocumentFileId.ToString(),
                fileName = file?.FileName ?? "Unknown",
                modelVersion = p.ModelVersion,
                status = p.Status,
                parsedAt = p.ParsedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                errorMessage = p.ErrorMessage,
            });
        }

        return DocumentListPaging.Page(data, totalCount, page, pageSize);
    }

    private static async Task<IResult> DeleteDocumentParse(Guid parseId, IDocumentParseService parseService)
    {
        if (!await parseService.DeleteParseAsync(parseId)) return StructureHttpResults.ParseNotFound();
        return Results.Ok(new
        {
            success = true,
            data = new { id = parseId.ToString(), deleted = true, cleanupPending = true }
        });
    }

    /// <summary>
    /// Proxy image bytes of a StructaDoc-backed parse. Browsers authenticate with the
    /// admin cookie fallback, so the URL can be used directly in img tags.
    /// </summary>
    private static async Task<IResult> GetParseImageContent(
        Guid parseId,
        Guid imageId,
        IDocumentParseService parseService,
        ImageContentSource imageSource,
        [FromServices] DocthecaDbContext db,
        CancellationToken cancellationToken)
    {
        var parse = await parseService.GetByIdAsync(parseId);
        if (parse == null)
            return StructureHttpResults.ParseNotFound();

        var images = await parseService.GetImagesByParseIdAsync(parseId);
        var image = images.Find(img => img.Id == imageId);
        if (image == null)
        {
            var reviewed = await db.Set<ParseReviewImageEntity>().AsNoTracking()
                .SingleOrDefaultAsync(i => i.ParseId == parseId && i.Id == imageId, cancellationToken);
            return reviewed == null
                ? Results.NotFound(new { success = false, message = "Image not found", errorCode = "DOCTHECA_IMAGE_NOT_FOUND" })
                : Results.File(reviewed.Content, reviewed.ContentType, enableRangeProcessing: true);
        }

        try
        {
            var stream = await imageSource.OpenAsync(parse, image, cancellationToken);
            if (stream == null)
                return Results.NotFound(new { success = false, message = "Image content not found", errorCode = "DOCTHECA_IMAGE_NOT_FOUND" });

            return Results.File(stream, image.ContentType, enableRangeProcessing: true);
        }
        catch (StructaDocException ex) when (ex.StatusCode == 404)
        {
            return Results.NotFound(new { success = false, message = "Image content not found in StructaDoc", errorCode = "DOCTHECA_IMAGE_NOT_FOUND" });
        }
        catch (StructaDocException ex)
        {
            return Results.Json(new { success = false, message = ex.Message, errorCode = "DOCTHECA_STRUCTADOC_ERROR" }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
