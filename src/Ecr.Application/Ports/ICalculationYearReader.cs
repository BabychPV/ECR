// src/Ecr.Application/Ports/ICalculationYearReader.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Raw facts for the "Calculation results — all months of the year" overview (CALC-RESULTS.md §3): numbers of current runs
/// and calculated template formula cells for several periods of a document, in one set of queries.
/// </summary>
/// <remarks>
/// ⛔ Набір запитів на ДОКУМЕНТ × РІК (або документ × рік × таблицю), а не на місяць і не на рядок.
/// Вибір актуального прогону — те саме правило, що й у <see cref="ICalculationResultStore.ReadCurrentAsync"/>
/// (власний документний прогін періоду має перевагу над проєктним), застосоване до кожного періоду окремо.
/// <para>
/// ✎ project-window §10.4 (P6): periods moved to the archive (<c>itg.ArchiveRun</c>) read rows, labels and formula
/// cells from <c>arc.*</c>, and periods with a snapshot marker (<c>arc.CalcSnapshotPeriod</c>) — the runs and numbers of the snapshot (before P6 —
/// the hot schema only: the archived-year overview had no row labels and no template formulas).
/// </para>
/// </remarks>
public interface ICalculationYearReader
{
    /// <summary>Reads the year facts.</summary>
    /// <exception cref="Errors.BusinessRuleException">
    /// <c>ECR-CALC-0422</c>: чисел понад стелю — показати їх частково означало б показати хибні суми.
    /// </exception>
    public Task<CalculationYearFacts> ReadYearAsync(CalculationYearReadRequest request, CancellationToken ct);

    /// <summary>Table instance rows (key, order) — owners of numbers before D-401 in single-table mode.</summary>
    /// <param name="periodKeys">Periods (partition pruning).</param>
    /// <param name="tableInstanceIds">Instances.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<YearRow>> ReadRowsAsync(
        IReadOnlyList<int> periodKeys, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct);

    /// <summary>
    /// Table instances of a document for all <paramref name="periodKeys"/> in one query — the same as
    /// <see cref="IRowStore.GetTableInstancesAsync"/> for each period (including the F-13 archive fallback for a period
    /// without hot instances), in period order, within a period — originals before sheet copies, then by Id.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Періоди (відсікання партицій).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<TableInstanceRef>> ReadTableInstancesAsync(
        long documentId, IReadOnlyList<int> periodKeys, CancellationToken ct);
}

/// <summary>Що читати.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKeys">Періоди року (місяці), для відсікання партицій.</param>
/// <param name="TableInstanceIds">
/// Table instances from which rows, labels and formula cells are read; in <paramref name="SliceResults"/> mode — also
/// methodology numbers (plus numbers without an instance, before D-401).
/// </param>
/// <param name="LabelColumnIds">Label columns of a dynamic row (name, code); empty — labels are not read.</param>
/// <param name="IncludeRows">Whether to read instance rows (equipment order, owners of numbers before D-401).</param>
/// <param name="SliceResults">Methodology numbers — only of the <paramref name="TableInstanceIds"/> instances (and without an instance).</param>
/// <param name="Aggregate">
/// Only the presence of a number in a month, without values (summary): SQL groups numbers and formula cells into an output with a month mask
/// instead of thousands of rows per month; <c>Value</c> in the facts is then = 0 and is not included in the response.
/// </param>
/// <param name="IncludeFormulaCells">
/// Whether to read calculated template formula cells. <c>false</c> - for a caller that needs methodology numbers only:
/// <see cref="CalculationYearFacts.FormulaCells"/> and <see cref="CalculationYearFacts.FormulaCellMonths"/> stay empty.
/// </param>
public sealed record CalculationYearReadRequest(
    long DocumentId,
    IReadOnlyList<int> PeriodKeys,
    IReadOnlyCollection<long> TableInstanceIds,
    IReadOnlyCollection<int> LabelColumnIds,
    bool IncludeRows,
    bool SliceResults,
    bool Aggregate,
    bool IncludeFormulaCells = true);

/// <summary>Факти року.</summary>
/// <param name="Runs">Актуальний прогін кожного періоду, що має числа документа (власний документний або проєктний).</param>
/// <param name="ResultKeys">
/// Ключі чисел методологій УСЬОГО документа (без значень і рядків): для стану прогону місяця вузькому читачу — він не
/// залежить від того, яку таблицю читає запит.
/// </param>
/// <param name="Results">Methodology numbers of current runs (outputs only, no intermediate ones).</param>
/// <param name="FormulaCells">Calculated template formula cells (<c>IsCalculated = 1</c>, numeric).</param>
/// <param name="Rows">Table instance rows (key, definition, order).</param>
/// <param name="LabelCells">Values of row label columns.</param>
/// <param name="Entries">Registry entries referenced by substances and labels.</param>
/// <param name="Versions">Methodology versions that produced the numbers.</param>
public sealed record CalculationYearFacts(
    IReadOnlyList<YearRun> Runs,
    IReadOnlyList<YearResultKey> ResultKeys,
    IReadOnlyList<YearResult> Results,
    IReadOnlyList<YearFormulaCell> FormulaCells,
    IReadOnlyList<YearRow> Rows,
    IReadOnlyList<YearLabelCell> LabelCells,
    IReadOnlyList<YearEntry> Entries,
    IReadOnlyList<YearMethodologyVersion> Versions)
{
    /// <summary>Empty facts.</summary>
    public static CalculationYearFacts Empty { get; } = new([], [], [], [], [], [], [], []);

    /// <summary>
    /// Лише зведення (<see cref="CalculationYearReadRequest.Aggregate"/>): виходи методологій з екземпляром — один рядок
    /// на вихід із маскою місяців (біт 0 — січень), у порядку, у якому їх розгортало б читання по місяцях; значення 0.
    /// <see cref="Results"/> тоді несе лише числа без екземпляра (до D-401).
    /// </summary>
    /// <remarks>
    /// CRY04: expanding the mask into a row per month (240 thousand facts on synthetic data) and the builder's pass over them took up to
    /// a second; the builder expands the mask itself, without creating facts.
    /// </remarks>
    public IReadOnlyList<YearResultMonths> ResultMonths { get; init; } = [];

    /// <summary>
    /// Summary only: formula cells — one row per (table, row, column) with a month mask, value 0.
    /// <see cref="FormulaCells"/> is then empty.
    /// </summary>
    public IReadOnlyList<YearFormulaCellMonths> FormulaCellMonths { get; init; } = [];
}

/// <summary>Вихід методології зведення з маскою місяців (біт <c>m − 1</c> — місяць <c>m</c>).</summary>
/// <param name="Months">Маска місяців.</param>
/// <param name="MethodologyVersionId">Версія методології.</param>
/// <param name="TableInstanceId">Екземпляр-представник таблиці; <c>-1</c> — екземпляр поза переліком запиту.</param>
/// <param name="SourceRowKey">Ключ рядка.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="SubstanceEntryId">Речовина.</param>
/// <param name="UnitId">Одиниця.</param>
public sealed record YearResultMonths(
    int Months, int MethodologyVersionId, long TableInstanceId, string? SourceRowKey, string OutputCode, long? SubstanceEntryId, int UnitId);

/// <summary>Комірка формули зведення з маскою місяців.</summary>
/// <param name="Months">Маска місяців.</param>
/// <param name="TableInstanceId">Екземпляр-представник таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnDefId">Колонка.</param>
public sealed record YearFormulaCellMonths(int Months, long TableInstanceId, string RowKey, int ColumnDefId);

/// <summary>Актуальний прогін періоду.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="RunId">Прогін.</param>
/// <param name="FinishedAt">Коли завершився (UTC).</param>
public sealed record YearRun(int PeriodKey, long RunId, DateTime? FinishedAt);

/// <summary>Methodology number key (period, instance, version, output) — what access narrowing depends on.</summary>
public sealed record YearResultKey(int PeriodKey, long? TableInstanceId, int MethodologyVersionId, string OutputCode);

/// <summary>Methodology number.</summary>
public sealed record YearResult(
    int PeriodKey,
    int MethodologyVersionId,
    long? TableInstanceId,
    string? SourceRowKey,
    string OutputCode,
    long? SubstanceEntryId,
    int UnitId,
    decimal Value);

/// <summary>Calculated template formula cell.</summary>
public sealed record YearFormulaCell(int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, decimal Value);

/// <summary>Table instance row.</summary>
public sealed record YearRow(long TableInstanceId, string RowKey, int? RowDefId, int Ordinal);

/// <summary>Значення колонки-підпису рядка.</summary>
public sealed record YearLabelCell(
    int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, string? Text, long? EntryId, decimal? Number);

/// <summary>Запис довідника.</summary>
public sealed record YearEntry(long Id, string Code, LocalizedText DisplayL10n);

/// <summary>Версія методології.</summary>
public sealed record YearMethodologyVersion(
    int MethodologyVersionId, int MethodologyId, string MethodologyCode, LocalizedText NameL10n, string Version);
