using Microsoft.AspNetCore.Http;

namespace Doctheca.Service.InternalApi;

/// <summary>The fixed JSON error envelope shared by the internal API endpoints.</summary>
internal static class InternalHttpResults
{
    internal static IResult Error(int status, string code, string message) => Results.Json(new
        { success = false, errorCode = code, message }, statusCode: status);

    internal static IResult Invalid() => Error(400, "DOCTHECA_INTERNAL_INVALID", "Invalid internal API request.");
}
