using Doctheca.Domain.Repositories;
using Doctheca.Service.InternalApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Doctheca.Service.Endpoints;

/// <summary>
/// Anonymous read-only catalogs under <c>/internal/v1</c>: structure definitions and the documents
/// that downstream services may list.
/// </summary>
public static class InternalCatalog
{
    public static WebApplication MapInternalCatalog(this WebApplication app)
    {
        var group = app.MapGroup("/internal/v1").AllowAnonymous()
            .WithMetadata(new EndpointMetadata()).RequireServiceMantleSecurityResponseHeaders();
        group.MapGet("/structure-definitions", Definitions);
        group.MapGet("/documents", Documents);
        return app;
    }

    private static IResult Invalid() => Results.BadRequest(new
        { success = false, errorCode = "DOCTHECA_INTERNAL_INVALID", message = "Invalid internal API request." });

    private static async Task<IResult> Definitions(HttpRequest request, IInternalCatalogRepository repository, CancellationToken cancellationToken)
    {
        if (!CatalogInput.TryRead(request.Query, false, out var query, out var identity)) return Invalid();
        var rows = await repository.ReadDefinitionsAsync(query, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Page(rows, query.PageSize, identity, row => row.Id);
    }

    private static async Task<IResult> Documents(HttpRequest request, IInternalCatalogRepository repository, CancellationToken cancellationToken)
    {
        if (!CatalogInput.TryRead(request.Query, true, out var query, out var identity)) return Invalid();
        var page = await repository.ReadDocumentsAsync(query, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!page.DefinitionExists) return Results.NotFound(new
            { success = false, errorCode = "DOCTHECA_INTERNAL_DEFINITION_NOT_FOUND", message = "Structure definition not found." });
        return Page(page.Items, query.PageSize, identity, item => item.Id);
    }

    /// <summary>Slices a catalog page and adds a continuation token when more rows exist.</summary>
    private static IResult Page<T>(IReadOnlyList<T> rows, int pageSize, string identity, Func<T, Guid> id) =>
        Results.Ok(new
        {
            success = true,
            data = new
            {
                items = rows.Take(pageSize),
                nextPageToken = rows.Count > pageSize ? CatalogInput.Encode(id(rows[pageSize - 1]), identity) : null,
            },
        });
}
