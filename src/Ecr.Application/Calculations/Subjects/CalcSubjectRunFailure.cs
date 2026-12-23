using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Application.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ sync-months-outside-project (AC-D): why a subject run gave nothing, as a code in the run summary
/// (<c>calc.CalculationRun.ModulesProfileJson</c>, <c>calcSubject.failure</c>). The stored message is a log text, not something to
/// show or parse. Runs stored before the code have none: the reader says only what is certain.
/// </summary>
public static class CalcSubjectRunFailure
{
    /// <summary>No source project of documents is set for the year of the month.</summary>
    public const string SourceProjectMissing = "sourceProjectMissing";

    /// <summary>The source project of the year is archived.</summary>
    public const string SourceProjectArchived = "sourceProjectArchived";

    /// <summary>Refused: the month was approved while the run was working.</summary>
    public const string PeriodApproved = "periodApproved";

    /// <summary>Refused: a run started later is already current.</summary>
    public const string NewerRunCurrent = "newerRunCurrent";

    /// <summary>
    /// ✎ integ-recalc-self-heal: the window of the month's owner project closed while the run was working. Unlike the two refusals
    /// above it stays visible as the last attempt: the shown numbers may be older than their source.
    /// </summary>
    public const string WindowClosed = "windowClosed";

    private const string Root = "calcSubject";
    private const string FailureName = "failure";

    /// <summary>The code of a known cause; <c>null</c> — the cause is not one the user can act on by name.</summary>
    /// <param name="error">What stopped the run.</param>
    public static string? Of(Exception error)
        => error is EcrException { Details: { } details } && details.TryGetValue("messageKey", out var key)
            ? key switch
            {
                RunCalcSubjectHandler.SourceProjectMissingKey => SourceProjectMissing,
                RunCalcSubjectHandler.SourceProjectArchivedKey => SourceProjectArchived,
                _ => null,
            }
            : null;

    /// <summary>The summary with the code; a run without a summary yet gets one.</summary>
    /// <param name="summaryJson">Run summary or <c>null</c>.</param>
    /// <param name="failure">Code.</param>
    public static string WithCode(string? summaryJson, string failure)
    {
        var summary = summaryJson is null ? [] : JsonNode.Parse(summaryJson)!.AsObject();
        if (summary[Root] is not JsonObject subject)
        {
            summary[Root] = subject = [];
        }

        subject[FailureName] = failure;
        return summary.ToJsonString();
    }

    /// <summary>The code and the full rejected-row count of a stored summary; absent or foreign — <c>null</c>.</summary>
    /// <param name="summaryJson">Stored summary.</param>
    public static (string? Failure, int? RowsRejected) Read(string? summaryJson)
    {
        if (string.IsNullOrWhiteSpace(summaryJson))
        {
            return (null, null);
        }

        try
        {
            using var summary = JsonDocument.Parse(summaryJson);
            if (summary.RootElement.ValueKind != JsonValueKind.Object
                || !summary.RootElement.TryGetProperty(Root, out var subject) || subject.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            return (
                subject.TryGetProperty(FailureName, out var failure) && failure.ValueKind == JsonValueKind.String ? failure.GetString() : null,
                subject.TryGetProperty("rowsRejected", out var rejected) && rejected.TryGetInt32(out var count) ? count : null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
