using Microsoft.AspNetCore.Http;

namespace Doctheca.Service.Endpoints;

internal static class DocumentListPaging
{
    internal static IResult? Validate(int page, int pageSize)
    {
        if (page < 1 || pageSize < 1 || (long)(page - 1) * pageSize > int.MaxValue)
            return Results.BadRequest(new { success = false, message = "Invalid pagination" });

        return null;
    }

    internal static int TotalPages(int total, int pageSize) =>
        total == 0 ? 0 : 1 + (total - 1) / pageSize;

    /// <summary>The JSON envelope shared by the paged list endpoints.</summary>
    internal static IResult Page<T>(T data, int total, int page, int pageSize) =>
        Results.Ok(new
        {
            success = true,
            data,
            total,
            page,
            pageSize,
            totalPages = TotalPages(total, pageSize)
        });
}
