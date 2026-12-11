namespace Doctheca.Service.OpenSearch;

/// <summary>
/// The block fields a search queries, highlights and reads back. The query builder and the
/// response parser must name the same fields, so the shared names live here.
/// </summary>
internal static class SearchFields
{
    /// <summary>The searchable text fields: body text, caption and footnote.</summary>
    internal static readonly string[] Searchable = ["text", "caption", "footnote"];

    /// <summary>The suffix of the exact-phrase sub-field of a searchable text field.</summary>
    internal const string ExactSuffix = ".exact";
}
