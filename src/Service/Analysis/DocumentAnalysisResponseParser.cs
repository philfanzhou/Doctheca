using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Doctheca.Domain.Models;

namespace Doctheca.Service;

/// <summary>
/// Parses LLM responses for document metadata analysis.
/// </summary>
internal static class DocumentAnalysisResponseParser
{
    /// <summary>
    /// Parse LLM metadata analysis response into DocumentMetadataAnalysis.
    /// Returns null on parse failure.
    /// </summary>
    internal static DocumentMetadataAnalysis? Parse(
        string response,
        ILogger<DocumentAnalysisService> logger,
        JsonSerializerOptions jsonOptions)
    {
        try
        {
            var json = ExtractJson(response);
            var parsed = JsonSerializer.Deserialize<MetadataAnalysisResponse>(json, jsonOptions);

            if (parsed == null)
            {
                logger.LogWarning("Failed to parse LLM metadata analysis response");
                return null;
            }

            // Treat empty strings as null, and skip "null" string literals some LLMs return.
            var subject = NormalizeField(parsed.Subject);
            var grade = NormalizeField(parsed.Grade);
            var year = NormalizeField(parsed.Year);

            return new DocumentMetadataAnalysis
            {
                Subject = subject,
                Grade = grade,
                Year = year
            };
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to parse LLM metadata analysis response as JSON");
            return null;
        }
    }

    private static string? NormalizeField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed == "null" ? null : trimmed;
    }

    /// <summary>
    /// Extract JSON from response, handling markdown code blocks.
    /// </summary>
    internal static string ExtractJson(string response)
    {
        var trimmed = response.Trim();

        // Remove markdown code block wrapper if present
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var start = trimmed.IndexOf('\n');
            var end = trimmed.LastIndexOf("```");
            if (start >= 0 && end > start)
            {
                trimmed = trimmed[(start + 1)..end].Trim();
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Model info returned by the OpenAI-compatible /models endpoint.
    /// </summary>
    internal record ModelInfoResponse
    {
        [JsonPropertyName("context_length")]
        public int ContextLength { get; init; }
    }

    /// <summary>
    /// LLM response for metadata-only analysis (subject, grade, year).
    /// All fields nullable — LLM returns null when it cannot determine the value.
    /// </summary>
    internal record MetadataAnalysisResponse
    {
        [JsonPropertyName("subject")]
        public string? Subject { get; init; }

        [JsonPropertyName("grade")]
        public string? Grade { get; init; }

        [JsonPropertyName("year")]
        public string? Year { get; init; }
    }
}
