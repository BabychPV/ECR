// src/Ecr.Application/Calculations/ColumnLeftForYear.cs
using Ecr.Application.Localization;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>A column that has the name of a result but is kept once for the year, so a publication leaves it alone.</summary>
/// <param name="OutputCode">Result.</param>
/// <param name="TableCode">Table.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="TemplateVersion">Version of the template.</param>
public sealed record ColumnLeftForYear(string OutputCode, string TableCode, string ColumnCode, string TemplateVersion)
{
    /// <summary>Key of the text.</summary>
    public const string TextKey = "publish.warning.columnOfYear";

    private const string Text =
        "Output {output} is not connected to column {table}.{column} of template version {version}: the column keeps one value for the whole year, and "
        + "a result belongs to a month. Connect the output to month columns in a new template version.";

    /// <summary>The values of the text.</summary>
    public IReadOnlyDictionary<string, string> Values()
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["output"] = OutputCode,
            ["table"] = TableCode,
            ["column"] = ColumnCode,
            ["version"] = TemplateVersion,
        };

    /// <summary>What the publication says about it.</summary>
    /// <param name="strings">Texts of the language of the person; <c>null</c> - English.</param>
    public string Describe(UiStringCatalog? strings)
        => UiStringResolver.Format(strings is null ? Text : UiStringResolver.Resolve(strings, TextKey), Values());
}
