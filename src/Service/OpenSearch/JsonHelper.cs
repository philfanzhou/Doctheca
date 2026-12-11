using System.Text.Json;

namespace Doctheca.Service.OpenSearch;

internal static class JsonHelper
{
    public static float? TryGetFloat(JsonElement source, string fieldName)
    {
        if (TryGetElement(source, fieldName, JsonValueKind.Number, out var el))
            return el.GetSingle();
        return null;
    }

    public static double? TryGetDouble(JsonElement source, string fieldName)
    {
        if (TryGetElement(source, fieldName, JsonValueKind.Number, out var el))
            return el.GetDouble();
        return null;
    }

    public static string? TryGetString(JsonElement source, string fieldName)
    {
        if (TryGetElement(source, fieldName, JsonValueKind.String, out var el))
        {
            var v = el.GetString();
            return string.IsNullOrEmpty(v) ? null : v;
        }
        return null;
    }

    public static int? TryGetInt(JsonElement source, string fieldName)
    {
        if (TryGetElement(source, fieldName, JsonValueKind.Number, out var el))
            return el.GetInt32();
        return null;
    }

    /// <summary>
    /// Reads a JSON property and reports whether it exists with the expected value kind.
    /// </summary>
    private static bool TryGetElement(JsonElement source, string fieldName, JsonValueKind kind, out JsonElement element)
    {
        if (source.TryGetProperty(fieldName, out var found) && found.ValueKind == kind)
        {
            element = found;
            return true;
        }
        element = default;
        return false;
    }
}
