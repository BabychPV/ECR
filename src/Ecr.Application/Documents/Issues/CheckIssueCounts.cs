// src/Ecr.Application/Documents/Issues/CheckIssueCounts.cs
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.Issues;

/// <summary>
/// fx-doc-list-year-issue-counts: how many issues a saved check has on each sheet, so that the document list does not read the text of
/// the check. Counted once, when the check is saved.
/// </summary>
/// <remarks>
/// <para>
/// Per sheet, not per document: which sheets count depends on their state (submitted, excluded), and that changes without a new check.
/// Not counted here: formula errors (the list reads them from <c>calc.FormulaError</c>), the gates about the source document (the list
/// reads the source as it is now), the short-lived gates and the note «the check is out of date» (they are not issues).
/// </para>
/// <para>
/// Saved as the first two elements of the array in <c>wf.ValidationResult.MessagesJson</c>: the list reads only the start of the text.
/// The store adds them and takes them off (<see cref="AddTo"/>, <see cref="Strip"/>), so no reader of the
/// findings sees them. A check without them (older, or with too many sheets) is counted from its findings.
/// </para>
/// </remarks>
/// <param name="Sheets">Counts of the sheets that have issues.</param>
/// <param name="EmptyRequired">Rows with an empty required cell: a calculation problem of such a row is its consequence.</param>
public sealed record CheckIssueCounts(
    IReadOnlyList<CheckSheetCount> Sheets, IReadOnlyList<CheckEmptyRequiredRow> EmptyRequired)
{
    /// <summary>What the check found about the source document; <c>null</c> — the document reads none.</summary>
    public CheckSourceNote? Source { get; init; }

    /// <summary>
    /// Version of the saved counts. The first one had no number and counted the gates about the source document too: the list does not
    /// use it for a document that reads a source.
    /// </summary>
    public const int Version = 2;

    /// <summary>How a check saved with counts of this version starts, after the bracket of the array.</summary>
    public static readonly string SavedStart = $"{CountsMarker}{{\"v\":{Version},";

    /// <summary>Gates of a check that the list never counts from it: they pass, or are read live.</summary>
    public static readonly IReadOnlyList<string> LiveGateKeys =
        [.. SheetMonthState.ShortLivedGateKeys, SourceMonthApprovalCheck.MessageKey, SourceMonthApprovalCheck.HiddenMessageKey,
            SourceMonthApprovalCheck.ProjectMissingMessageKey];

    /// <summary>Rule «a required cell is empty».</summary>
    public const string EmptyRequiredCellRule = "ECR-CELL-0422";

    /// <summary>Rule «a required input of a methodology is empty».</summary>
    public const string EmptyRequiredInputRule = "ECR-CALC-0437";

    /// <summary>Start of the counts element; a quote inside a value is escaped, so no finding can contain it.</summary>
    public const string CountsMarker = "{\"IssueCounts\":";

    /// <summary>Start of the rows element.</summary>
    public const string RowsMarker = "{\"IssueRows\":";

    /// <summary>The list looks for the counts in this many first characters.</summary>
    public const int HeadLength = 4000;

    /// <summary>Counts the findings of a check.</summary>
    /// <param name="messages">All findings, before the reader's filter.</param>
    /// <param name="sheetOfTable">Sheet of a template table; a table that is not here counts for the document (sheet 0).</param>
    /// <param name="source">What the check found about the source document; <c>null</c> — the document reads none.</param>
    public static CheckIssueCounts Of(
        IReadOnlyCollection<ValidationMessage> messages, IReadOnlyDictionary<int, int> sheetOfTable, CheckSourceNote? source = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(sheetOfTable);

        var counted = messages
            .Where(m => m.RuleCode is not (FormulaErrorIssues.RuleCode or SheetMonthState.OutdatedRuleCode)
                        && (m.MessageKey is null || !LiveGateKeys.Contains(m.MessageKey)))
            .ToList();
        return new CheckIssueCounts(
            [
                .. counted
                    .GroupBy(m => sheetOfTable.GetValueOrDefault(m.TableDefId))
                    .OrderBy(g => g.Key)
                    .Select(g => new CheckSheetCount(
                        g.Key,
                        g.Count(m => m.Severity == ValidationSeverity.Error),
                        g.Count(m => m.Severity != ValidationSeverity.Error),
                        g.Count(m => m.Severity == ValidationSeverity.Error && m.RuleCode == EmptyRequiredInputRule),
                        g.Count(m => m.Severity != ValidationSeverity.Error && m.RuleCode == EmptyRequiredInputRule))
                    {
                        SharedErrors = g.Count(m => m.Severity == ValidationSeverity.Error && UnitLimitIssues.SharedSheetOf(m) is not null),
                        SharedWarnings = g.Count(m => m.Severity != ValidationSeverity.Error && UnitLimitIssues.SharedSheetOf(m) is not null),
                    }),
            ],
            [
                .. counted
                    .Where(m => m.RowKey is not null && m.RuleCode is (EmptyRequiredCellRule or EmptyRequiredInputRule))
                    .GroupBy(m => (m.TableDefId, RowKey: m.RowKey!))
                    .Select(g => new CheckEmptyRequiredRow(
                        g.Key.TableDefId, g.Key.RowKey, g.All(m => m.RuleCode == EmptyRequiredInputRule) ? 1 : 0)),
            ])
        {
            Source = source is not null && messages.Any(SheetMonthState.IsShortLivedGate)
                ? source with { RunId = CheckSourceNote.Awaited }
                : source is null
                    ? null
                    : source with { Outdated = messages.Count(m => m.MessageKey == SourceCascadePendingCheck.SourceDataChangedMessageKey) },
        };
    }

    /// <summary>Quotes are escaped, other letters stay as they are: the list looks a row up in the text by its key.</summary>
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The findings with the counts at the start.</summary>
    /// <param name="messagesJson">Array of findings.</param>
    public string AddTo(string messagesJson)
    {
        ArgumentNullException.ThrowIfNull(messagesJson);

        var rows = RowsMarker + JsonSerializer.Serialize(EmptyRequired, Readable) + "}";
        var counts = CountsMarker + JsonSerializer.Serialize(new Head(Version, Source, rows.Length, Sheets)) + "}";
        if (!messagesJson.StartsWith('[') || counts.Length + RowsMarker.Length + 2 > HeadLength)
        {
            return messagesJson;
        }

        var findings = messagesJson[1..].TrimStart();
        return $"[{counts},{rows}{(findings.StartsWith(']') ? string.Empty : ",")}{findings}";
    }

    /// <summary>The findings alone; a text without the counts comes back as it is.</summary>
    /// <param name="saved">Saved text.</param>
    public static string Strip(string saved)
    {
        ArgumentNullException.ThrowIfNull(saved);

        if (!saved.StartsWith("[" + CountsMarker, StringComparison.Ordinal))
        {
            return saved;
        }

        // Skip two elements whatever their length: the text may have been rewritten since.
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(saved));
        reader.Read();
        for (var i = 0; i < 2; i++)
        {
            reader.Read();
            reader.Skip();
        }

        var findings = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(saved).AsSpan((int)reader.BytesConsumed)).TrimStart();
        return "[" + (findings.StartsWith(',') ? findings[1..] : findings);
    }

    private sealed record Head(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("src")] CheckSourceNote? Source,
        [property: JsonPropertyName("rows")] int RowsLength,
        [property: JsonPropertyName("sheets")] IReadOnlyList<CheckSheetCount> Sheets);
}

/// <summary>
/// Months of the source document without data, or with an ambiguous condition, that the document read, and closed months calculated from
/// source data that has changed since. Found from the results and cells of the document, so they are counted with the check, not by the list.
/// </summary>
/// <param name="Count">How many the Issues panel shows.</param>
/// <param name="State">State of the source it was counted on.</param>
/// <param name="RunId">The newest current run of the month it was counted on; 0 — none.</param>
public sealed record CheckSourceNote(
    [property: JsonPropertyName("n")] int Count,
    [property: JsonPropertyName("st")] string State,
    [property: JsonPropertyName("run")] long RunId)
{
    /// <summary>
    /// <see cref="RunId"/> of a check made while a recalculation was awaited. It leaves out what that recalculation should clear, and a
    /// recalculation that fails clears nothing; no run has this number, so the list says «at least» until the next check.
    /// </summary>
    public const long Awaited = -1;

    /// <summary>
    /// How many findings of the check say that the source has changed since the calculation. They are among the counts of the sheets too:
    /// the list takes them off when it counts them anew. <c>null</c> - not known (a check saved before this, or one made while a
    /// recalculation was awaited), and then nothing is counted anew.
    /// </summary>
    [JsonPropertyName("o")]
    [JsonPropertyOrder(-1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Outdated { get; init; }
}

/// <summary>Issues of one sheet in a saved check.</summary>
/// <param name="SheetDefId">Template sheet; 0 — the document itself (header, submission gates).</param>
/// <param name="Errors">Errors.</param>
/// <param name="Warnings">The rest.</param>
/// <param name="InputErrors">Of the errors: empty inputs of methodologies.</param>
/// <param name="InputWarnings">Of the rest: empty inputs of methodologies.</param>
public sealed record CheckSheetCount(
    [property: JsonPropertyName("s")] int SheetDefId,
    [property: JsonPropertyName("e")] int Errors,
    [property: JsonPropertyName("w")] int Warnings,
    [property: JsonPropertyName("ie")] int InputErrors,
    [property: JsonPropertyName("iw")] int InputWarnings)
{
    /// <summary>Of the errors: numbers shared by the year (<see cref="UnitLimitIssues.SharedParameter"/>). Every month has them, a year counts them once.</summary>
    [JsonPropertyName("se")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SharedErrors { get; init; }

    /// <summary>Of the rest: numbers shared by the year.</summary>
    [JsonPropertyName("sw")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SharedWarnings { get; init; }
}

/// <summary>Row with an empty required cell.</summary>
/// <param name="TableDefId">Template table.</param>
/// <param name="RowKey">Row.</param>
/// <param name="InputOnly">1 — only inputs of methodologies are empty in it.</param>
public sealed record CheckEmptyRequiredRow(
    [property: JsonPropertyName("t")] int TableDefId,
    [property: JsonPropertyName("r")] string RowKey,
    [property: JsonPropertyName("i")] int InputOnly);
