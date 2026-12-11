namespace Doctheca.Database.Repositories;

/// <summary>
/// The limits the authoring and structure validation paths enforce on document metadata and
/// structure trees. Every error message quotes the same limit it checks.
/// </summary>
internal static class DocumentLimits
{
    /// <summary>Maximum length of a document file name.</summary>
    internal const int MaxFileNameLength = 500;

    /// <summary>Maximum length of the subject metadata value.</summary>
    internal const int MaxSubjectLength = 50;

    /// <summary>Maximum length of the grade metadata value.</summary>
    internal const int MaxGradeLength = 20;

    /// <summary>Maximum length of the year metadata value.</summary>
    internal const int MaxYearLength = 10;

    /// <summary>Maximum number of nodes in one structure tree.</summary>
    internal const int MaxNodes = 5000;

    /// <summary>Maximum length of a structure node name.</summary>
    internal const int MaxNodeNameLength = 500;

    /// <summary>Maximum nesting depth of a structure tree.</summary>
    internal const int MaxDepth = 64;
}
