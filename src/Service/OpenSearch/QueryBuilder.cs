using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Doctheca.Domain.Models;

namespace Doctheca.Service.OpenSearch;

internal static class QueryBuilder
{
    /// <summary>
    /// Builds the OpenSearch search request body (pure logic, testable).
    /// </summary>
    internal static Dictionary<string, object> BuildSearchBody(
        string query, bool phrase, SearchFilter? filter, int pageSize, string? pageToken, ILogger? logger = null)
    {
        // Each phrase stays inside one field; never concatenate body and annotations.
        // All three fields use the same analyzer and have no field-specific boost.
        var clauses = SearchFields.Searchable.Select(field =>
            new Dictionary<string, object>
            {
                [phrase ? "match_phrase" : "match"] = new Dictionary<string, object>
                {
                    [phrase ? field + SearchFields.ExactSuffix : field] = new { query }
                }
            }).ToArray();
        object mainQuery = new { @bool = new { should = clauses, minimum_should_match = 1 } };

        // Build filter clauses
        var filterClauses = new List<object>();
        if (filter != null)
        {
            // V1 filters (unchanged — zero regression)
            AddTermFilter(filterClauses, "subject", filter.Subject);
            AddTermFilter(filterClauses, "grade", filter.Grade);
            AddTermFilter(filterClauses, "year", filter.Year);
            // file_name is a keyword field; use term for exact matching
            AddTermFilter(filterClauses, "file_name", filter.DocumentTitle);

            // [Gen-2] minerU block-level filters (all term+filter; null → not added → zero regression)
            AddTermFilter(filterClauses, "block_type", filter.BlockType);
            AddTermFilter(filterClauses, "sub_type", filter.BlockSubType);
            AddTermFilter(filterClauses, "page_number", filter.PageNumber);
            AddTermFilter(filterClauses, "text_level", filter.TextLevel);
            AddTermFilter(filterClauses, "text_format", filter.TextFormat);
            AddTermFilter(filterClauses, "parse_id", filter.ParseId?.ToString());
            AddTermFilter(filterClauses, "document_file_id", filter.DocumentFileId?.ToString());
            AddTermFilter(filterClauses, "has_image", filter.HasImage);
            // Ancestors are indexed with every block, so a node matches its whole subtree.
            AddTermFilter(filterClauses, "structure_node_ids", filter.StructureNodeId?.ToString());
        }

        object queryObj = filterClauses.Count > 0
            ? new { @bool = new { must = mainQuery, filter = filterClauses } }
            : mainQuery;

        // Decode page token for search_after
        List<object>? searchAfter = null;
        if (!string.IsNullOrEmpty(pageToken))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(pageToken));
                searchAfter = JsonSerializer.Deserialize<List<object>>(decoded);
            }
            catch (Exception)
            {
                // pageToken is opaque client input; invalid tokens are expected occasionally
                logger?.LogDebug("Invalid search page token; starting from first page");
                searchAfter = null;
            }
        }

        var searchBody = new Dictionary<string, object>
        {
            ["size"] = pageSize,
            ["query"] = queryObj,
            ["sort"] = new object[]
            {
                new { _score = new { order = "desc" } },
                new { block_id = new { order = "asc" } }
            },
            ["highlight"] = new
            {
                // Highlight the field actually queried; OpenSearch does not treat a base
                // field as a match on its .exact multi-field when require_field_match is true.
                fields = SearchFields.Searchable.ToDictionary(
                    field => phrase ? field + SearchFields.ExactSuffix : field, _ => new { }),
                pre_tags = new[] { "<em>" },
                post_tags = new[] { "</em>" }
            }
        };

        if (searchAfter != null)
        {
            searchBody["search_after"] = searchAfter;
        }

        return searchBody;
    }

    private static void AddTermFilter(List<object> clauses, string field, string? value)
    {
        if (!string.IsNullOrEmpty(value)) clauses.Add(TermFilter(field, value));
    }

    private static void AddTermFilter<T>(List<object> clauses, string field, T? value) where T : struct
    {
        if (value.HasValue) clauses.Add(TermFilter(field, value.Value));
    }

    private static object TermFilter<T>(string field, T value) =>
        new { term = new Dictionary<string, object> { [field] = new { value } } };
}
