using System;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Doctheca.Domain.Models;
using Doctheca.Domain.Services;

namespace Doctheca.Service.Endpoints;

public static partial class DocumentFiles
{

    private static async Task<IResult> List(
        IDocumentFileService fileService,
        CancellationToken ct,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? parseStatus = null,
        [FromQuery] string? fileName = null,
        [FromQuery] string? sourceState = null)
    {
        if (sourceState is not null && sourceState is not "structure-only" and not "with-source")
            return Results.BadRequest(new { success = false, message = "Invalid sourceState" });
        if (DocumentListPaging.Validate(page, pageSize) is { } error) return error;

        var (paged, totalFiltered) = await fileService.GetSummaryPageAsync(
            page, pageSize, fileName, parseStatus, sourceState, ct);

        var data = paged.Select(f => new
        {
            id = f.File.Id.ToString(),
            fileName = f.File.FileName,
            contentType = f.File.ContentType,
            subject = f.File.Subject, grade = f.File.Grade, year = f.File.Year,
            structureDefinitionId = f.File.StructureDefinitionId,
            hasSource = f.File.HasSource, sourceState = f.File.SourceState,
            parseStatus = f.ParseStatus,
            errorMessage = f.ErrorMessage,
            createdBy = f.File.CreatedBy?.ToString(),
            createdAt = f.File.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            parsedAt = f.ParsedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        }).ToList();

        return DocumentListPaging.Page(data, totalFiltered, page, pageSize);
    }
}
