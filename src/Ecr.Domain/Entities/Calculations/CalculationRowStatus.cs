// src/Ecr.Domain/Entities/Calculations/CalculationRowStatus.cs
namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-8, AC-9): what one calculation run did with one row of one table instance for one
/// methodology — counted it, or excluded it by the row exclusion rule (status inactive / status empty).
/// </summary>
/// <remarks>
/// ⛔ One source for three readers: the row inspector («counted by / not counted by»), the calculation results export
/// («Calculation status», inactive rows kept) and <c>rpt.v_CalculationRowStatus</c> (SSRS). Stored during the run, in the
/// same transaction as results and issues; lives and dies with its run like <c>calc.CalculationIssue</c>
/// (<c>CalculationIssueRunCleanup</c>), and a run that does not recalculate a table (approved sheet, B79) re-points the
/// previous rows to itself. A row that no methodology selects (no rule) has no rows here — that is the issue
/// <c>NoMatchingRule</c>, not a status.
/// </remarks>
public sealed class CalculationRowStatus
{
    /// <summary>Column cap of <see cref="RowKey"/> (same as <c>CalculationIssue</c>).</summary>
    public const int MaxRowKeyLength = 100;

    private CalculationRowStatus() { }

    /// <summary>Creates the status of a row for one methodology.</summary>
    /// <param name="calculationRunId">Run.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="methodologyId">Methodology (not version).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the run.</param>
    /// <param name="reason">Counted or excluded, and why.</param>
    public CalculationRowStatus(
        long calculationRunId, long tableInstanceId, string rowKey, int methodologyId, long documentId, int periodKey,
        RowCalculationReason reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(rowKey);
        CalculationRunId = calculationRunId;
        TableInstanceId = tableInstanceId;
        RowKey = rowKey;
        MethodologyId = methodologyId;
        DocumentId = documentId;
        PeriodKey = periodKey;
        Reason = reason;
    }

    public long CalculationRunId { get; private set; }
    public long TableInstanceId { get; private set; }
    public string RowKey { get; private set; } = null!;
    public int MethodologyId { get; private set; }
    public long DocumentId { get; private set; }
    public int PeriodKey { get; private set; }
    public RowCalculationReason Reason { get; private set; }
}

/// <summary>
/// Calculation status of a row over all its methodologies (AC-9 «Calculation status»); the same rule is spelled in SQL in
/// <c>rpt.v_CalculationRowStatus</c>.
/// </summary>
public enum RowCalculationStatus : byte
{
    /// <summary>Every methodology that looked at the row counted it.</summary>
    Calculated = 0,

    /// <summary>No methodology counted it; the status is inactive.</summary>
    NotCalculatedInactive = 1,

    /// <summary>No methodology counted it; the status is empty.</summary>
    NotCalculatedEmptyStatus = 2,

    /// <summary>Counted by some methodologies, excluded by others.</summary>
    Partly = 3,
}

/// <summary>Folds the per-methodology reasons of one row into its <see cref="RowCalculationStatus"/>.</summary>
public static class RowCalculationStatusRule
{
    /// <summary>Status of a row; <c>null</c> — no methodology looked at the row (no rule).</summary>
    /// <param name="reasons">Reasons of the row, one per methodology.</param>
    public static RowCalculationStatus? Of(IEnumerable<RowCalculationReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        int counted = 0, inactive = 0, empty = 0;
        foreach (var reason in reasons)
        {
            switch (reason)
            {
                case RowCalculationReason.Counted: counted++; break;
                case RowCalculationReason.ExcludedInactive: inactive++; break;
                default: empty++; break;
            }
        }

        if (counted + inactive + empty == 0)
        {
            return null;
        }

        return counted > 0
            ? inactive + empty == 0 ? RowCalculationStatus.Calculated : RowCalculationStatus.Partly
            : empty > 0 && inactive == 0 ? RowCalculationStatus.NotCalculatedEmptyStatus : RowCalculationStatus.NotCalculatedInactive;
    }

    /// <summary>English label of the status (export column, rpt view).</summary>
    /// <param name="status">Status; <c>null</c> — no rule.</param>
    public static string Label(RowCalculationStatus? status) => status switch
    {
        RowCalculationStatus.Calculated => "Calculated",
        RowCalculationStatus.NotCalculatedInactive => "Not calculated — inactive",
        RowCalculationStatus.NotCalculatedEmptyStatus => "Not calculated — empty status",
        RowCalculationStatus.Partly => "Partly",
        _ => "",
    };
}

/// <summary>Why a methodology counted or did not count a row (<see cref="CalculationRowStatus"/>).</summary>
public enum RowCalculationReason : byte
{
    /// <summary>The methodology selected and counted the row.</summary>
    Counted = 0,

    /// <summary>Excluded by the row exclusion rule: the status is filled but not counted (e.g. Inactive).</summary>
    ExcludedInactive = 1,

    /// <summary>Excluded by the row exclusion rule: the status column is empty.</summary>
    ExcludedEmptyStatus = 2,
}
