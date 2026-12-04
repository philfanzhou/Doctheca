using Doctheca.Common.ObjectStorage;
using Doctheca.Domain.Services;
using Doctheca.Service.StructaDoc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Minio.Exceptions;

namespace Doctheca.Service.Endpoints;

public static partial class DocumentFiles
{
    internal static RouteHandlerBuilder MapSourceDownload(this WebApplication app) =>
        app.MapGet("/admin/document-files/{id:guid}/source", DownloadSource)
            .RequireAuthorization(AuthorizationPolicies.Admin);

    private static async Task DownloadSource(Guid id, HttpContext context, IDocumentFileService files,
        IStructaDocClient upstream, IOptions<StructaDocOptions> options, IObjectStore store, ILoggerFactory logs,
        CancellationToken ct)
    {
        var file = await files.GetByIdAsync(id);
        if (file is null || !file.HasSource)
        {
            await SourceMissing().ExecuteAsync(context);
            return;
        }
        if (file.StructaDocDocumentId.HasValue && !options.Value.IsConfigured)
        {
            await Results.Json(new { success = false, errorCode = "DOCTHECA_STRUCTADOC_NOT_CONFIGURED" }, statusCode: 503).ExecuteAsync(context);
            return;
        }

        var response = context.Response;
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(file.FileName);
        response.Headers.ContentDisposition = disposition.ToString();
        response.Headers.CacheControl = "private, no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.ContentType = MimeTypes.Contains(file.ContentType) ? file.ContentType : "application/octet-stream";
        try
        {
            if (file.StructaDocDocumentId is Guid sourceId)
            {
                await using var stream = await upstream.GetDocumentContentAsync(sourceId, ct);
                await stream.CopyToAsync(response.Body, ct);
            }
            else if (store is LocalFileStore local)
            {
                await using var stream = await local.DownloadAsync(file.FilePath!);
                await stream.CopyToAsync(response.Body, ct);
            }
            else
            {
                await store.CopyToAsync(file.FilePath!, response.Body, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            context.Abort();
            throw;
        }
        catch (Exception ex)
        {
            logs.CreateLogger(nameof(DocumentFiles)).LogWarning("Source transfer failed for document {DocumentId}", id);
            if (response.HasStarted) { context.Abort(); return; }
            response.Headers.Remove(HeaderNames.ContentDisposition);
            response.ContentType = null;
            var missing = ex is FileNotFoundException or DirectoryNotFoundException or ObjectNotFoundException
                or StructaDocException { StatusCode: 404 };
            await (missing ? SourceMissing() : Results.Json(new { success = false, errorCode = "DOCTHECA_SOURCE_UNAVAILABLE" },
                statusCode: 502)).ExecuteAsync(context);
        }
    }

    private static IResult SourceMissing() =>
        Results.NotFound(new { success = false, errorCode = "DOCTHECA_SOURCE_NOT_FOUND" });
}
