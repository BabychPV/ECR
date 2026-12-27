using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-461: «ручне значення замість формули» — прапорець формули шаблону (<c>cfg.FormulaDef.AllowManualOverride</c>)
/// і позначки комірок документа (<c>doc.CellFormulaOverride</c>).
/// </summary>
/// <remarks>
/// ⚠ Writes (<see cref="ApplyAsync"/>, <see cref="SetAllowManualOverrideAsync"/>) go into the CURRENT transaction
/// of the caller's context: the mark, the value and the log are committed together.
/// </remarks>
public interface IFormulaOverrideStore
{
    /// <summary>Формула версії шаблону; <c>null</c> — у версії такої немає (або вона видалена).</summary>
    public Task<FormulaOverrideTarget?> FindFormulaAsync(int templateVersionId, int formulaId, CancellationToken ct);

    /// <summary>Sets the "Allow manual value" flag — also in a published version (without a new version).</summary>
    public Task SetAllowManualOverrideAsync(int formulaId, bool allow, CancellationToken ct);

    /// <summary>Скільки комірок (і в скількох документах) зараз мають ручне значення замість цієї формули.</summary>
    public Task<FormulaOverrideCounts> CountAsync(FormulaOverrideTarget target, CancellationToken ct);

    /// <summary>Чи є позначки ручних значень у документах версії шаблону (EXISTS; кешує викликач на ревізію знімка).</summary>
    public Task<bool> AnyForVersionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Those of the columns that neither a rollup nor a methodology fills (<see cref="ColumnFillers"/>).</summary>
    /// <param name="columns">Columns without a formula.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<ColumnWithoutFormula>> WithoutFillerAsync(IReadOnlyList<ColumnWithoutFormula> columns, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ColumnWithoutFormula>>([]);

    /// <summary>
    /// The calculated numbers of a month that stand in such columns, by the rule of the move of a project: not a typed one, and none of a submitted or an
    /// approved sheet. Whether the month is closed the caller knows. One command.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="approvals"><c>false</c> - the version has no approval, so an old one holds nothing.</param>
    /// <param name="columns">Columns.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<NumberWithoutFormula>> ReadNumbersWithoutFormulaAsync(
        long documentId, PeriodKey periodKey, bool approvals, IReadOnlyList<ColumnWithoutFormula> columns, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<NumberWithoutFormula>>([]);

    /// <summary>The parts by permit that divided the numbers of these cells of a month go, as in the move of a project. One command.</summary>
    /// <param name="periodKey">Month.</param>
    /// <param name="cells">Cells that were emptied.</param>
    /// <param name="ct">Cancellation.</param>
    public Task ForgetPermitPartsAsync(PeriodKey periodKey, IReadOnlyCollection<CellAddress> cells, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Позначки екземпляра таблиці (лише наявних рядків) з іменем автора — для підказки в сітці.</summary>
    public Task<IReadOnlyList<FormulaOverrideMark>> ReadInstanceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Row and column of every mark of a table instance, deleted rows included: only the index of the marks is read.</summary>
    /// <remarks>A row and a column only: a table may have tens of thousands of marks, and their reasons are long.</remarks>
    public Task<IReadOnlyList<(long RowId, int ColumnId)>> ReadInstanceCellsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Row key and column of the marks <see cref="ReadRoutedInstanceAsync"/> gives, without their contents. One command.
    /// </summary>
    /// <param name="tableInstanceId">Instance of the opened month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="periodKey">The opened month.</param>
    /// <param name="ownerPeriods">Column → the month its cells are kept in; columns of the opened month are not named.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<(string RowKey, int ColumnId)>> ReadRoutedInstanceCellsAsync(
        long tableInstanceId, long documentId, int tableDefId, PeriodKey periodKey,
        IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct);

    /// <summary>
    /// Marks of a table of the year layout as the opened month shows it, in one command: its own ones, and for the columns
    /// kept in other months the ones that lie at the owner.
    /// </summary>
    /// <param name="tableInstanceId">Instance of the opened month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="periodKey">The opened month.</param>
    /// <param name="ownerPeriods">Column → the month its cells are kept in; columns of the opened month are not named.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<RoutedOverrideMark>> ReadRoutedInstanceAsync(
        long tableInstanceId, long documentId, int tableDefId, PeriodKey periodKey,
        IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct);

    /// <summary>Marks at addresses (batch write: what was manual before the edit).</summary>
    public Task<IReadOnlyDictionary<CellAddress, CellFormulaOverride>> ReadAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);

    /// <summary>Addresses with a manual value in table instances of one period (document recalculation).</summary>
    public Task<IReadOnlySet<CellAddress>> ReadKeysAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Блокує (до кінця поточної транзакції) і повертає позначки на адресах — ПЕРЕД записом перерахунку: правка, що
    /// ставить позначку паралельно, або вже закомічена (позначку видно), або чекає на коміт перерахунку.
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

/// <summary>Формула шаблону з погляду «ручного значення»: де вона рахує і чи дозволяє ручне значення.</summary>
/// <param name="FormulaId">Формула.</param>
/// <param name="TemplateVersionId">Версія шаблону.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="Scope">Область (Column/Row/Cell).</param>
/// <param name="ColumnDefId">Колонка цілі; <c>null</c> — формула рядка «у всіх колонках».</param>
/// <param name="RowKey">Ключ рядка цілі (Row/Cell); <c>null</c> — формула колонки.</param>
/// <param name="AllowManualOverride">Прапорець зараз.</param>
public sealed record FormulaOverrideTarget(
    int FormulaId,
    int TemplateVersionId,
    int TableDefId,
    Domain.Enums.FormulaScope Scope,
    int? ColumnDefId,
    string? RowKey,
    bool AllowManualOverride);

/// <summary>Позначка ручного значення для зрізу.</summary>
/// <param name="TableRowId">Рядок.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="Reason">Чинна причина.</param>
/// <param name="SetByUserId">Хто поставив.</param>
/// <param name="SetByDisplayName">Ім'я автора; <c>null</c> — користувача вже немає.</param>
/// <param name="SetAt">Коли (UTC).</param>
/// <param name="SourceKind">✎ D-603: що замінено — формулу чи значення PI.</param>
/// <param name="BindingId">✎ D-603: прив'язка до PI (лише для <see cref="CellOverrideSourceKind.Pi"/>).</param>
public sealed record FormulaOverrideMark(
    long TableRowId, int ColumnDefId, string Reason, int SetByUserId, string? SetByDisplayName, DateTime SetAt,
    CellOverrideSourceKind SourceKind = CellOverrideSourceKind.Formula, int? BindingId = null);

/// <summary>A mark by the key of its row: the row of the owner's month has another id than the row on screen.</summary>
/// <param name="RowKey">Key of the row.</param>
/// <param name="Mark">The mark (its row id is of the month the cell is kept in).</param>
public sealed record RoutedOverrideMark(string RowKey, FormulaOverrideMark Mark);

/// <summary>Позначка ручного значення в документі проєкту (перенос версії).</summary>
/// <param name="Address">Комірка.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Value">Поточне значення текстом (для журналу); <c>null</c> — комірки немає.</param>
/// <param name="SourceKind">✎ D-603: що замінено — формулу чи значення PI (перенос версії лишає позначку PI як є).</param>
public sealed record ProjectFormulaOverride(
    CellAddress Address, long DocumentId, string RowKey, string? Value,
    CellOverrideSourceKind SourceKind = CellOverrideSourceKind.Formula);

/// <summary>How many manual values instead of a formula.</summary>
/// <param name="Documents">Documents that have at least one.</param>
/// <param name="Cells">Cells in total.</param>
public sealed record FormulaOverrideCounts(int Documents, int Cells);
