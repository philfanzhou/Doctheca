using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Doctheca.Service.InternalApi;

internal sealed record SearchInput(string Query, bool Phrase, Guid? StructureNodeId, int PageSize, string? PageToken)
{
    // Limits and defaults of one internal search request: the default and accepted page sizes,
    // the query and page-token length limits, the GUID text form and the shape of the
    // administrative search_after token.
    private const int DefaultPageSize = 20;
    private const int MinPageSize = 1;
    private const int MaxPageSize = 100;
    private const int MaxQueryLength = 200;
    private const int GuidTextLength = 36;
    private const int MaxPageTokenLength = 4096;
    private const int PageTokenJsonMaxDepth = 3;
    private const int PageTokenArrayLength = 2;
    private const int MaxBlockIdLength = 256;

    internal static bool TryRead(IQueryCollection input, out SearchInput query)
    {
        query = new("", false, null, DefaultPageSize, null);
        string[] allowed = ["query", "phrase", "structureNodeId", "pageSize", "pageToken"];
        if (input.Any(item => !allowed.Contains(item.Key, StringComparer.Ordinal) || item.Value.Count != 1)) return false;
        var text = input["query"].ToString().Trim();
        if (text.Length is 0 or > MaxQueryLength) return false;
        var phrase = false;
        if (input.TryGetValue("phrase", out var phraseValue))
        {
            var value = phraseValue.ToString();
            if (!value.Equals("true", StringComparison.OrdinalIgnoreCase) && !value.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            phrase = value.Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        Guid? node = null;
        if (input.TryGetValue("structureNodeId", out var nodeValue))
        {
            var value = nodeValue.ToString();
            if (value.Length != GuidTextLength || !Guid.TryParseExact(value, "D", out var id)) return false;
            node = id;
        }
        var size = DefaultPageSize;
        if (input.TryGetValue("pageSize", out var sizeValue))
        {
            var value = sizeValue.ToString();
            if (value.Length == 0 || value.Any(c => c is < '0' or > '9') ||
                !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size is < MinPageSize or > MaxPageSize) return false;
        }
        string? token = null;
        if (input.TryGetValue("pageToken", out var tokenValue))
        {
            token = tokenValue.ToString();
            if (!ValidToken(token)) return false;
        }
        query = new(text, phrase, node, size, token);
        return true;
    }

    // Keep the administrative search_after format, but reject invalid input before it can
    // reach the administrative decoder's intentional first-page fallback.
    internal static bool ValidToken(string token)
    {
        if (token.Length is 0 or > MaxPageTokenLength) return false;
        try
        {
            var bytes = Convert.FromBase64String(token);
            if (Convert.ToBase64String(bytes) != token) return false;
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = PageTokenJsonMaxDepth });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != PageTokenArrayLength) return false;
            if (root[0].ValueKind != JsonValueKind.Number || !root[0].TryGetDouble(out var score) || !double.IsFinite(score) ||
                root[1].ValueKind != JsonValueKind.String) return false;
            string blockId;
            try { blockId = root[1].GetString()!; }
            // JsonDocument can retain invalid surrogate escapes until string decoding.
            catch (InvalidOperationException) { return false; }
            return !string.IsNullOrWhiteSpace(blockId) && blockId.Length <= MaxBlockIdLength && !blockId.Any(char.IsControl);
        }
        catch (Exception exception) when (exception is FormatException or JsonException) { return false; }
    }
}
