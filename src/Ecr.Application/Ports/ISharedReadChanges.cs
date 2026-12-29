// src/Ecr.Application/Ports/ISharedReadChanges.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>What the shared numbers of a year read that changed after a moment.</summary>
/// <param name="Unknown">It can't be told: too many records, or a part of the journal isn't there. Then the two sets are empty and mean nothing.</param>
/// <param name="Cells">Row and column of each asked column whose value is not the one of the moment.</param>
/// <param name="Formulas">Asked formulas that use a registry whose data may be another one than the shown number was calculated with.</param>
public sealed record SharedReadChanges(bool Unknown, IReadOnlySet<(string RowKey, int ColumnDefId)> Cells, IReadOnlySet<int> Formulas);

/// <summary>A sheet whose formulas take part in the shared numbers.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SubmittedAt">When the first month of the sheet was submitted, UTC, which calculates the whole sheet; <c>null</c> - never.</param>
public sealed record SharedReadSheet(int SheetDefId, DateTime? SubmittedAt)
{
    /// <summary>
    /// How much earlier than its moment a calculation may have read. A submission writes its moment after the calculation and records no start; the
    /// start of a job comes from the clock of the worker, a change from that of the API. Too long only keeps a number once more, when its registry
    /// changed shortly before the calculation.
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
}

/// <summary>What is asked about the original sheets (not about their copies) of one year of a document.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="FirstPeriodKey">First month of the year: the shared values are kept under it.</param>
/// <param name="Since">Moment of the approval, UTC. A change in the same millisecond counts as later.</param>
/// <param name="EnteredColumns">Columns that are typed or collected, or typed over: what the calculation writes there is no change.</param>
/// <param name="CalculatedColumns">Columns where a number of the calculation is a change too.</param>
/// <param name="RegistryFormulas">Formulas whose registries count.</param>
/// <param name="SheetDefId">The sheet that holds the numbers.</param>
/// <param name="Sheets">The sheets of the formulas that take part, that one included.</param>
/// <param name="FarSheets">A formula of another sheet that takes part reads one of a third sheet, or of the first one again.</param>
public sealed record SharedReadQuestion(
    long DocumentId, int FirstPeriodKey, DateTime Since, IReadOnlyCollection<int> EnteredColumns, IReadOnlyCollection<int> CalculatedColumns,
    IReadOnlyCollection<int> RegistryFormulas, int SheetDefId, IReadOnlyCollection<SharedReadSheet> Sheets, bool FarSheets);

/// <summary>A calculated cell of the first month that is made of rows some of which were added after the approval.</summary>
/// <param name="Total">The cell.</param>
/// <param name="TableDefId">The table it reads; of several the one whose first late row is the oldest.</param>
/// <param name="FirstLateRow">The late row of that table with the smallest id: the one that was added first.</param>
public sealed record TotalOverLateRows(CellAddress Total, int TableDefId, long FirstLateRow);

/// <summary>
/// Whether what a shared number of a year template reads changed since the oldest approval in force. The number itself is kept while a
/// month is approved, so this decides between "calculate" and "keep it with the mark".
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Cells are compared with the moment of the approval, registries with the moment of the calculation. A changed cell starts a job of formulas at
/// once, and nobody submits or approves while it waits or runs, so an approved number was calculated with the cells of its approval. The exception
/// is a job that was lost (it failed for good or was cancelled): the values stay, and the number is older than they are. Unless every sheet that
/// takes part was calculated after it, the answer is unknown. A changed registry only marks the document: a month can be approved with a number
/// that is older than the registry (the approver confirms it). So a registry is unchanged only if its data are older than a calculation of every
/// sheet that takes part, or than the document.
/// </para>
/// <para>
/// ⛔ A submission, like a calculation of one sheet, calculates that sheet alone and reads what the others hold. So the order counts: another
/// sheet that was calculated after the sheet of the number says nothing about the number, and a number without a month that another sheet got
/// after it is a change, also when it was there before the approval. Through more than two sheets in a row nobody can follow the order: there
/// only a calculation of all of them together counts.
/// </para>
/// <para>
/// Only a calculation from BEFORE the approval counts. A later one works with what is there then, and its number may agree with the approved one
/// by chance: that approves nothing.
/// </para>
/// <para>
/// Two things that a formula can read are not in the answer.
/// A header field counts as not changed: every way that writes the header is refused while any month of the document is approved
/// (<see cref="Documents.HeaderApprovalRule"/>), and a permit "from a date" is refused when an approved month ends on or after it, so it
/// can't reach the first month either. If that rule ever gets softer, this port must ask for the header too.
/// Another document can't be asked here: the caller has to treat such a formula as <see cref="SharedReadChanges.Unknown"/>.
/// </para>
/// </remarks>
public interface ISharedReadChanges
{
    /// <summary>
    /// What changed. A value that was changed back is not a change. A row that was added or deleted changes every asked column of its table:
    /// defaults and counted rows leave no record of a cell.
    /// </summary>
    /// <param name="question">What is asked; the columns are of the template version of the first month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SharedReadChanges> FindAsync(SharedReadQuestion question, CancellationToken ct);

    /// <summary>
    /// Which totals may still count a row that was added after the approval of the first month: the last calculation since their first late row
    /// has written them and doesn't say that such rows are left out (<see cref="Security.LateRows.LeftOutReason"/>). A total that was
    /// not calculated since then doesn't count the row. If the journal no longer knows when the row was added, every total without that word may.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="firstPeriod">First month of the year.</param>
    /// <param name="totals">The totals, each with the late row it is asked about.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default (test doubles) can't tell: every total may.</remarks>
    public Task<IReadOnlySet<CellAddress>> CountedWithLateRowsAsync(
        long documentId, PeriodKey firstPeriod, IReadOnlyCollection<TotalOverLateRows> totals, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<CellAddress>>(totals.Select(t => t.Total).ToHashSet());
}
