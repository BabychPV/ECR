using System.Globalization;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Localization;

/// <summary>
/// fx-names-in-refusals: a message about a sheet, a table or a column calls it by the name the person knows, in the language of the
/// person. Whoever refuses puts the name beside the code (<see cref="SheetName"/> beside <c>sheetDefId</c>); the text of the
/// catalogue keeps its placeholder, and the name is what is put into it.
/// </summary>
/// <remarks>
/// ⛔ The codes and numbers stay in the answer as they were: the client and scripts read them. Only the sentence for a person changes.
/// ⛔ A name is given only to somebody who may see the thing: who refuses decides that before it adds the name; without a name the text
/// shows the code as before.
/// </remarks>
public static class MessageNames
{
    /// <summary>Name of the sheet, beside <c>sheetDefId</c> or <c>sheetCode</c>.</summary>
    public const string SheetName = "sheetName";

    /// <summary>Name of the table, beside <c>tableDefId</c> or <c>tableCode</c>.</summary>
    public const string TableName = "tableName";

    /// <summary>Name of the column, beside <c>columnDefId</c> or <c>columnCode</c>.</summary>
    public const string ColumnName = "columnName";

    /// <summary>Name of the column a value is written to, beside <c>targetColumn</c>.</summary>
    public const string TargetColumnName = "targetColumnName";

    /// <summary>List of sheets by name, beside <c>sheets</c> (the same list by code).</summary>
    public const string SheetNames = "sheetNames";

    /// <summary>Months of sheets by name, beside <c>months</c> (the same months with the codes of the sheets).</summary>
    public const string SheetMonths = "sheetMonths";

    /// <summary>Fields of the header by their labels, beside <c>headerFieldCodes</c>.</summary>
    public const string HeaderFieldNames = "headerFieldNames";

    /// <summary>Name of the project, beside <c>projectId</c> (<see cref="ReadableNames"/>).</summary>
    public const string ProjectName = "projectName";

    /// <summary>Key of the document, beside <c>documentId</c>.</summary>
    public const string DocumentKey = "documentKey";

    /// <summary>List of documents by key, beside <c>documentIds</c>.</summary>
    public const string DocumentKeys = "documentKeys";

    /// <summary>Name of the source entity, beside <c>sourceEntityId</c>.</summary>
    public const string SourceEntityName = "sourceEntityName";

    /// <summary>Name of the data source, beside <c>dataSourceId</c>.</summary>
    public const string DataSourceName = "dataSourceName";

    /// <summary>Code of the unit a mapping declares, beside <c>declaredUnitId</c>.</summary>
    public const string DeclaredUnitCode = "declaredUnitCode";

    /// <summary>Which name stands in the sentence instead of which code or number.</summary>
    public static readonly IReadOnlyDictionary<string, string> NameOf = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["sheetDefId"] = SheetName,
        ["sheetCode"] = SheetName,
        ["tableDefId"] = TableName,
        ["tableCode"] = TableName,
        ["columnDefId"] = ColumnName,
        ["columnCode"] = ColumnName,
        ["targetColumn"] = TargetColumnName,
        ["sheets"] = SheetNames,
        ["months"] = SheetMonths,
        ["headerFieldCodes"] = HeaderFieldNames,
        ["projectId"] = ProjectName,
        ["documentId"] = DocumentKey,
        ["documentIds"] = DocumentKeys,
        ["sourceEntityId"] = SourceEntityName,
        ["dataSourceId"] = DataSourceName,
        ["declaredUnitId"] = DeclaredUnitCode,
    };

    /// <summary>Between the parameter and the language of a stored name; no parameter has this character.</summary>
    private const char LanguageMark = '@';

    private const string FirstLanguage = "en";

    /// <summary>How many items of a list a sentence names; the others are counted.</summary>
    public const int MaxListed = 20;

    /// <summary>
    /// A list as a part of a sentence: the first <see cref="MaxListed"/> items and the number of the others (<c>A, B … (+3)</c>).
    /// </summary>
    /// <param name="items">Items as the person knows them.</param>
    /// <param name="total">How many there are when <paramref name="items"/> is already a part of them; <c>null</c> - these are all.</param>
    public static string Listed(IReadOnlyCollection<string> items, int? total = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var more = Math.Max(total ?? 0, items.Count) - Math.Min(items.Count, MaxListed);
        return string.Join(", ", items.Take(MaxListed))
               + (more > 0 ? string.Create(CultureInfo.InvariantCulture, $" … (+{more})") : string.Empty);
    }

    /// <summary>A sentence part built in each language the names have, e.g. a list of sheets with their months.</summary>
    /// <param name="names">Names in the sentence part.</param>
    /// <param name="text">The part in one language.</param>
    public static LocalizedText Compose(IEnumerable<LocalizedText?> names, Func<string, string> text)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(text);

        return new LocalizedText(names
            .SelectMany(n => n?.Values.Keys ?? [])
            .Append(FirstLanguage)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(language => language, text, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The name in the language, or the code when there is none.</summary>
    /// <param name="name">Name.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="code">Code.</param>
    public static string Text(LocalizedText? name, string language, string code)
        => name?.Get(language) is { } text && !string.IsNullOrWhiteSpace(text) ? text : code;

    /// <summary>The details of a refusal as the answer carries them: each name in the language of the person.</summary>
    /// <param name="details">Details.</param>
    /// <param name="language">Language.</param>
    public static IReadOnlyDictionary<string, object?>? InLanguage(IReadOnlyDictionary<string, object?>? details, string? language)
        => details is null || !details.Values.Any(v => v is LocalizedText)
            ? details
            : details
                .Select(d => (d.Key, Value: d.Value is LocalizedText name ? name.Get(language ?? FirstLanguage) : d.Value))
                .Where(d => !IsEmptyName(details[d.Key], d.Value))
                .ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);

    /// <summary>Parameters for the sentence: a name replaces its code.</summary>
    /// <param name="parameters">Parameters.</param>
    public static IReadOnlyDictionary<string, string> ForSentence(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        Dictionary<string, string>? named = null;
        foreach (var (code, name) in NameOf)
        {
            if (parameters.ContainsKey(code) && parameters.TryGetValue(name, out var text) && !string.IsNullOrWhiteSpace(text))
            {
                named ??= new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                named[code] = text;
            }
        }

        return named ?? parameters;
    }

    /// <summary>
    /// Text parameters of a message that is stored now and read later, by somebody with another language: a name is kept in all its
    /// languages (<c>sheetName</c>, <c>sheetName@ru</c>).
    /// </summary>
    /// <param name="details">Details of the refusal.</param>
    public static Dictionary<string, string> ForStorage(IReadOnlyDictionary<string, object?> details)
    {
        ArgumentNullException.ThrowIfNull(details);
        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            if (value is string text)
            {
                stored[key] = text;
            }
            else if (value is LocalizedText name)
            {
                Store(stored, key, name);
            }
            else if (RowKeyText.ListOf(key, value) is { } rows)
            {
                stored[key] = rows;
            }
        }

        return stored;
    }

    /// <summary>Puts a name into parameters that are stored now and read later, in all its languages; an empty one is not put.</summary>
    /// <param name="stored">Parameters.</param>
    /// <param name="key">Parameter.</param>
    /// <param name="name">Name.</param>
    /// <returns>The same parameters.</returns>
    public static Dictionary<string, string> Store(Dictionary<string, string> stored, string key, LocalizedText name)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(name);
        if (name.Get(FirstLanguage) is { } first && !string.IsNullOrWhiteSpace(first))
        {
            stored[key] = first;
            foreach (var (language, translated) in name.Values.Where(v => !string.Equals(v.Value, first, StringComparison.Ordinal)))
            {
                stored[$"{key}{LanguageMark}{language}"] = translated;
            }
        }

        return stored;
    }

    /// <summary>Stored parameters for a reader: each name in the language of the reader.</summary>
    /// <param name="stored">Parameters made by <see cref="ForStorage"/>; without names they come back unchanged.</param>
    /// <param name="language">Language of the reader.</param>
    public static IReadOnlyDictionary<string, string> FromStorage(IReadOnlyDictionary<string, string> stored, string? language)
    {
        ArgumentNullException.ThrowIfNull(stored);

        return stored.Keys.Any(k => k.Contains(LanguageMark, StringComparison.Ordinal))
            ? stored
                .Where(p => !p.Key.Contains(LanguageMark, StringComparison.Ordinal))
                .ToDictionary(
                    p => p.Key, p => stored.GetValueOrDefault($"{p.Key}{LanguageMark}{language}") ?? p.Value, StringComparer.Ordinal)
            : stored;
    }

    private static bool IsEmptyName(object? original, object? text) => original is LocalizedText && string.IsNullOrWhiteSpace(text as string);
}
