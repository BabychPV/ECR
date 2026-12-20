using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-461: "manual value instead of a formula" — a flag of the template formula (<c>cfg.FormulaDef.AllowManualOverride</c>)
/// and marks of document cells (<c>doc.CellFormulaOverride</c>).
/// </summary>
/// <remarks>
/// ⚠ Writes (<see cref="ApplyAsync"/>, <see cref="SetAllowManualOverrideAsync"/>) go into the CURRENT transaction
/// of the caller's context: the mark, the value and the log are committed together.
/// </remarks>
public interface IFormulaOverrideStore
{
    /// <summary>Formula of a template version; <c>null</c> — the version has no such formula (or it is deleted).</summary>
    public Task<FormulaOverrideTarget?> FindFormulaAsync(int templateVersionId, int formulaId, CancellationToken ct);

    /// <summary>Sets the "Allow manual value" flag — also in a published version (without a new version).</summary>
    public Task SetAllowManualOverrideAsync(int formulaId, bool allow, CancellationToken ct);

    /// <summary>How many cells (and in how many documents) currently have a manual value instead of this formula.</summary>
    public Task<FormulaOverrideCounts> CountAsync(FormulaOverrideTarget target, CancellationToken ct);

    /// <summary>Whether there are manual value marks in documents of the template version (EXISTS; cached by the caller per snapshot revision).</summary>
    public Task<bool> AnyForVersionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Marks of a table instance (existing rows only) with the author's name — for the grid hint.</summary>
    public Task<IReadOnlyList<FormulaOverrideMark>> ReadInstanceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Marks at addresses (batch write: what was manual before the edit).</summary>
    public Task<IReadOnlyDictionary<CellAddress, CellFormulaOverride>> ReadAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);

    /// <summary>Addresses with a manual value in table instances of one period (document recalculation).</summary>
    public Task<IReadOnlySet<CellAddress>> ReadKeysAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Locks (until the end of the current transaction) and returns marks at addresses — BEFORE the recalculation write: an edit that
    /// sets a mark in parallel is either already committed (the mark is visible) or waits for the recalculation commit.
    /// </summary>
    public Task<IReadOnlySet<CellAddress>> LockKeysAsync(IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);

    /// <summary>Marks of all project documents (existing rows only) with the cell value — version migration.</summary>
    public Task<IReadOnlyList<ProjectFormulaOverride>> ReadProjectAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// Clears marks and makes cells computed again (<c>IsCalculated = 1</c>: the recalculation will overwrite them per the
    /// formula) — in the current transaction. Version migration when the target version's formula does not allow a manual value.
    /// </summary>
    public Task ReleaseAsync(IReadOnlyList<CellAddress> addresses, CancellationToken ct);

    /// <summary>Sets/updates marks and clears them — in the current transaction.</summary>
    /// <param name="upserts">Marks being set/updated.</param>
    /// <param name="removals">Marks being cleared.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="allowingFormulaIds">
    /// ✎ Audit 31.10 (F3): formulas that must NOW (per the database, not the cached snapshot) allow a manual value so that
    /// <paramref name="upserts"/> can land; their <c>cfg.FormulaDef</c> rows are locked shared until commit — the flag switch
    /// either waits for the edit's commit or the edit sees the already disabled flag. <c>null</c> — without a check.
    /// </param>
    /// <returns><c>false</c> — at least one formula no longer allows it: NOTHING was written (the caller refuses).</returns>
    public Task<bool> ApplyAsync(
        IReadOnlyList<CellFormulaOverride> upserts, IReadOnlyList<CellAddress> removals, CancellationToken ct,
        IReadOnlyCollection<int>? allowingFormulaIds = null);
}

/// <summary>Template formula from the "manual value" point of view: where it computes and whether it allows a manual value.</summary>
/// <param name="FormulaId">Formula.</param>
/// <param name="TemplateVersionId">Template version.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="Scope">Scope (Column/Row/Cell).</param>
/// <param name="ColumnDefId">Target column; <c>null</c> — a row formula "in all columns".</param>
/// <param name="RowKey">Target row key (Row/Cell); <c>null</c> — a column formula.</param>
/// <param name="AllowManualOverride">Flag now.</param>
public sealed record FormulaOverrideTarget(
    int FormulaId,
    int TemplateVersionId,
    int TableDefId,
    Domain.Enums.FormulaScope Scope,
    int? ColumnDefId,
    string? RowKey,
    bool AllowManualOverride);

/// <summary>Manual value mark for the slice.</summary>
/// <param name="TableRowId">Row.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="Reason">Current reason.</param>
/// <param name="SetByUserId">Who set it.</param>
/// <param name="SetByDisplayName">Author's name; <c>null</c> — the user no longer exists.</param>
/// <param name="SetAt">When (UTC).</param>
/// <param name="SourceKind">✎ D-603: what was replaced — a formula or a PI value.</param>
/// <param name="BindingId">✎ D-603: PI binding (only for <see cref="CellOverrideSourceKind.Pi"/>).</param>
public sealed record FormulaOverrideMark(
    long TableRowId, int ColumnDefId, string Reason, int SetByUserId, string? SetByDisplayName, DateTime SetAt,
    CellOverrideSourceKind SourceKind = CellOverrideSourceKind.Formula, int? BindingId = null);

/// <summary>Manual value mark in a project document (version migration).</summary>
/// <param name="Address">Cell.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="Value">Current value as text (for the log); <c>null</c> — no cell.</param>
/// <param name="SourceKind">✎ D-603: what was replaced — a formula or a PI value (version migration leaves the PI mark as is).</param>
public sealed record ProjectFormulaOverride(
    CellAddress Address, long DocumentId, string RowKey, string? Value,
    CellOverrideSourceKind SourceKind = CellOverrideSourceKind.Formula);

/// <summary>How many manual values instead of a formula.</summary>
/// <param name="Documents">Documents that have at least one.</param>
/// <param name="Cells">Cells in total.</param>
public sealed record FormulaOverrideCounts(int Documents, int Cells);
