// src/Ecr.Application/Ports/IFieldMapConversionStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603 step 10: store for converting single-cell field mappings (<c>ext.EntityFieldMap</c> with a row target —
/// "legacy") to cell-to-PI bindings (<c>ext.CellSourceBinding</c>).
/// </summary>
/// <remarks>
/// ⚠ A separate port, not new methods of <see cref="ICellSourceBindingStore"/>: the conversion is a one-off administrator action over
/// many mappings, and its queries (candidates with all refusal flags in one query, a person's cells across all
/// documents of the table) must not burden the store that the slice and the sync read.
/// </remarks>
public interface IFieldMapConversionStore
{
    /// <summary>Maximum mappings the conversion takes in one query (protection against "all mappings of the installation").</summary>
    public const int MaxCandidates = 2000;

    /// <summary>Чи є версія шаблону (будь-якого стану).</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> TemplateVersionExistsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Field mappings to a column with a row target (<c>TargetRowKey</c> set) within <paramref name="scope"/> with
    /// the column, table and refusal flags — ONE query, at most <see cref="MaxCandidates"/> + 1 rows (the extra row
    /// tells the caller that the limit was exceeded). Order — table, column, row, mapping.
    /// </summary>
    /// <param name="scope">Source entity, table or template version (exactly one).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<FieldMapConversionCandidate>> FindCandidatesAsync(FieldMapConversionScope scope, CancellationToken ct);

    /// <summary>
    /// Tables from the list whose period instances "before X" lie on a table of ANOTHER version (B2, migration "from a month"), and at least
    /// one such period is not closed: the mapping writes there via the table correspondence, while the binding lives on the table of its own
    /// version and would not write there.
    /// </summary>
    /// <param name="tableDefIds">Mapping tables.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlySet<int>> VersionSplitTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// How many numbers of people each target holds: an entered value that is not empty, whose newest entry in the journal is that of a person
    /// (<c>CellChangeOrigins.HumanOriginsSql</c>, the rule by which the sync of mappings leaves them alone), or that has the mark of a manual value
    /// already. In a table kept once a year the month that keeps the number counts, and the journal of all months of the year. Original instances,
    /// all periods; one command.
    /// </summary>
    /// <param name="cells">Targets (table, column, row).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>(column, row) → count; a target without such cells is not in the dictionary.</returns>
    public Task<IReadOnlyDictionary<(int ColumnDefId, string RowKey), int>> CountHumanCellsAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, CancellationToken ct);

    /// <summary>
    /// Sets the "manual value instead of PI" mark (<c>doc.CellFormulaOverride</c>, <c>SourceKind = Pi</c>) on every
    /// cell counted by <see cref="CountHumanCellsAsync"/> that has none yet — the cell value does not change. One command, in
    /// the caller's transaction.
    /// </summary>
    /// <param name="cells">Targets with a binding that now fills them.</param>
    /// <param name="reason">System reason of the mark.</param>
    /// <param name="userId">Who converts.</param>
    /// <param name="at">When (UTC, from <c>IClock</c>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Binding → how many numbers of people stay, those marked before included.</returns>
    public Task<IReadOnlyDictionary<int, int>> KeepHumanCellsAsManualAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int userId, DateTime at, CancellationToken ct);

    /// <summary>
    /// F190: <see cref="KeepHumanCellsAsManualAsync"/> after a move of one project to a version that binds these cells: only in its documents, not in a
    /// submitted or approved month, and with the entries people made under the former columns.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="cells">Targets only the new version binds.</param>
    /// <param name="monthColumns">When this move gives each month a column of its own: which one. Otherwise <c>null</c>.</param>
    /// <param name="reason">System reason of the mark.</param>
    /// <param name="userId">Who moves.</param>
    /// <param name="at">When (UTC, from <c>IClock</c>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many numbers have got a mark.</returns>
    public Task<int> KeepHumanCellsOfProjectAsync(
        int projectId, IReadOnlyCollection<ConvertedCellTarget> cells,
        IReadOnlyCollection<Documents.VersionMigration.VersionMigrationMonthColumn>? monthColumns, string reason, int userId, DateTime at, CancellationToken ct);

    /// <summary>
    /// <see cref="KeepHumanCellsAsManualAsync"/> for months that have come back from the archive. A connection made meanwhile, by a person or by the move of
    /// a project, has not found their numbers there, and into the archive itself nothing is written. A submitted or approved month gets its marks too:
    /// they change no number, and keep it when the month is opened again. The mark names the one who made the connection.
    /// </summary>
    /// <param name="projectId">Only the documents of this project; <c>null</c> - of all, as the archive returns a year for all of them.</param>
    /// <param name="fromPeriodKey">First month.</param>
    /// <param name="toPeriodKey">Last month.</param>
    /// <param name="at">When (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    public Task KeepHumanCellsOfReturnedMonthsAsync(int? projectId, int fromPeriodKey, int toPeriodKey, DateTime at, CancellationToken ct);

    /// <summary>
    /// <see cref="KeepHumanCellsAsManualAsync"/> for the months that a fold is about to write: only in the documents of its project. Two folds may
    /// do it at once: a mark is set once. The mark names the one who made the connection.
    /// </summary>
    /// <param name="cells">Targets with a binding that now fills them.</param>
    /// <param name="projectId">Project of the fold.</param>
    /// <param name="fromPeriodKey">First month.</param>
    /// <param name="toPeriodKey">Last month.</param>
    /// <param name="at">When (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    public Task KeepHumanCellsOfFoldAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, int projectId, int fromPeriodKey, int toPeriodKey, DateTime at, CancellationToken ct);
}

/// <summary>Conversion bounds: exactly one of three.</summary>
/// <param name="SourceEntityId">All mappings of a source entity.</param>
/// <param name="TableDefId">All mappings to columns of a template table.</param>
/// <param name="TemplateVersionId">All mappings to columns of the tables of a template version.</param>
public sealed record FieldMapConversionScope(int? SourceEntityId, int? TableDefId, int? TemplateVersionId);

/// <summary>Candidate mapping with everything needed for the decision, in one row.</summary>
/// <param name="Map">Mapping (untracked).</param>
/// <param name="Column">Target column (may be deleted).</param>
/// <param name="Table">Column table (may be deleted).</param>
/// <param name="SheetDeleted">The table's sheet is deleted.</param>
/// <param name="TemplateVersionId">Template version of the table.</param>
/// <param name="SharedCount">How many mappings (of any state and entity) address the same cell, including this one.</param>
/// <param name="CellTaken">The cell is already occupied by an active binding.</param>
/// <param name="TemplateRowExists">The table template has a live <c>RowDef</c> with this key.</param>
public sealed record FieldMapConversionCandidate(
    EntityFieldMap Map,
    ColumnDef Column,
    TableDef Table,
    bool SheetDeleted,
    int TemplateVersionId,
    int SharedCount,
    bool CellTaken,
    bool TemplateRowExists);

/// <summary>Комірка шаблону (таблиця, колонка, рядок) і прив'язка, що її наповнює (у пробному запуску — <c>0</c>).</summary>
/// <param name="BindingId">Прив'язка.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="RowKey">Ключ рядка.</param>
public sealed record ConvertedCellTarget(int BindingId, int TableDefId, int ColumnDefId, string RowKey);
