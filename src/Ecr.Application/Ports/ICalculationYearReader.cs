// src/Ecr.Application/Ports/ICalculationYearReader.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Raw facts for the "Calculation results — all months of the year" overview (CALC-RESULTS.md §3): numbers of current runs
/// and calculated template formula cells for several periods of a document, in one set of queries.
/// </summary>
/// <remarks>
/// ⛔ A set of queries per DOCUMENT × YEAR (or document × year × table), not per month and not per row.
/// Choosing the current run — the same rule as in <see cref="ICalculationResultStore.ReadCurrentAsync"/>
/// (the document's own period run takes priority over the project's), applied to each period separately.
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
    /// <c>ECR-CALC-0422</c>: numbers above the ceiling — showing them partially would mean showing wrong totals.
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
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods (partition pruning).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<TableInstanceRef>> ReadTableInstancesAsync(
        long documentId, IReadOnlyList<int> periodKeys, CancellationToken ct);
}

/// <summary>What to read.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKeys">Periods of the year (months), for partition pruning.</param>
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
public sealed record CalculationYearReadRequest(
    long DocumentId,
    IReadOnlyList<int> PeriodKeys,
    IReadOnlyCollection<long> TableInstanceIds,
    IReadOnlyCollection<int> LabelColumnIds,
    bool IncludeRows,
    bool SliceResults,
    bool Aggregate);

/// <summary>Year facts.</summary>
/// <param name="Runs">Current run of each period that has numbers for the document (the document's own or the project's).</param>
/// <param name="ResultKeys">
/// Keys of methodology numbers of the WHOLE document (without values and rows): for the month's run state for a narrow reader — it does not
/// depend on which table the query reads.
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
    /// Summary only (<see cref="CalculationYearReadRequest.Aggregate"/>): methodology outputs with an instance — one row
    /// per output with a month mask (bit 0 — January), in the order in which a month-by-month read would expand them; value 0.
    /// <see cref="Results"/> then carries only the numbers without an instance (before D-401).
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

/// <summary>Summary methodology output with a month mask (bit <c>m − 1</c> — month <c>m</c>).</summary>
/// <param name="Months">Month mask.</param>
/// <param name="MethodologyVersionId">Methodology version.</param>
/// <param name="TableInstanceId">Representative table instance; <c>-1</c> — an instance outside the query's list.</param>
/// <param name="SourceRowKey">Row key.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="SubstanceEntryId">Substance.</param>
/// <param name="UnitId">Unit.</param>
public sealed record YearResultMonths(
    int Months, int MethodologyVersionId, long TableInstanceId, string? SourceRowKey, string OutputCode, long? SubstanceEntryId, int UnitId);

/// <summary>Summary formula cell with a month mask.</summary>
/// <param name="Months">Month mask.</param>
/// <param name="TableInstanceId">Representative table instance.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="ColumnDefId">Column.</param>
public sealed record YearFormulaCellMonths(int Months, long TableInstanceId, string RowKey, int ColumnDefId);

/// <summary>Current run of a period.</summary>
/// <param name="PeriodKey">Period.</param>
/// <param name="RunId">Run.</param>
/// <param name="FinishedAt">When it finished (UTC).</param>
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

/// <summary>Value of a row label column.</summary>
public sealed record YearLabelCell(
    int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, string? Text, long? EntryId, decimal? Number);

/// <summary>Запис довідника.</summary>
public sealed record YearEntry(long Id, string Code, LocalizedText DisplayL10n);

/// <summary>Версія методології.</summary>
public sealed record YearMethodologyVersion(
    int MethodologyVersionId, int MethodologyId, string MethodologyCode, LocalizedText NameL10n, string Version);
