using Microsoft.AspNetCore.Http;
using Doctheca.Domain.Services;

namespace Doctheca.Service.Endpoints;

public static partial class DocumentFiles
{
    private static async Task<IResult> Delete(Guid id, IDocumentFileService fileService)
    {
        // The repository snapshots every resource and unlinks content in one transaction.
        // A successful response acknowledges the local delete, never a remote purge.
        var keys = await fileService.DeleteWithAudioAsync(id);
        if (keys == null) return StructureHttpResults.FileNotFound();
        return Results.Ok(new
        {
            success = true,
            data = new
            {
                id = id.ToString(), deleted = true, cleanupPending = true,
                ossDeleted = 0, ossFailed = 0, structaDocDeleted = false
            }
        });
    }
}
