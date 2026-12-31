// src/Ecr.Application/Ports/ICalculationBindingStore.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>
/// Bindings of methodology results to document columns
/// (<c>cfg.CalculationBinding</c>, <c>D-69</c>).
/// </summary>
/// <remarks>
/// ⛔ The port is separate from <see cref="IMethodologyDraftStore"/> on purpose, and the boundary here
/// is not for convenience but by OWNER. Everything that port can do belongs to the methodology VERSION
/// and lives in the <c>calc</c> schema; a binding belongs to the TEMPLATE — it
/// references <c>cfg.ColumnDef</c>, survives all methodology versions
/// at once (key <c>MethodologyId</c>, not <c>MethodologyVersionId</c>) and
/// is not copied at all when a version is cloned.
///
/// ⛔ Without this port NOTHING created a binding — neither a handler nor a test —
/// and <c>RecalculationJob.BindingsAsync</c> quietly returned an empty list:
/// a document recalculation finished successfully without computing a single number
/// (directive No. 09, <c>W6</c> §3).
/// </remarks>
public interface ICalculationBindingStore
{
    /// <summary>
    /// Binding by its own address — the triple <c>UQ_CalculationBinding</c>;
    /// tracked, <c>null</c> — there is none yet.
    /// </summary>
    /// <param name="columnDefId">Receiver column.</param>
    /// <param name="methodologyId">Source methodology.</param>
    /// <param name="outputCode">Exactly which methodology output.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Binding or <c>null</c>.</returns>
    public Task<CalculationBinding?> FindAsync(
        int columnDefId, int methodologyId, string outputCode, CancellationToken ct);

    /// <summary>Усі прив'язки методології, включно з вимкненими.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Прив'язки в порядку колонки й коду виходу.</returns>
    /// <remarks>
    /// ⚠ Disabled ones too: a binding invisible in the editor is the same answer
    /// "the calculation gave nothing" that cannot be explained.
    /// </remarks>
    public Task<IReadOnlyList<CalculationBinding>> ListAsync(
        int methodologyId, CancellationToken ct);

    /// <summary>
    /// Колонка-приймач так, як її бачить прив'язка; <c>null</c> — колонки
    /// немає або її видалено.
    /// </summary>
    /// <param name="columnDefId">Колонка-приймач.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Таблиця, код і тип колонки — або <c>null</c>.</returns>
    /// <remarks>
    /// ⛔ The binding's <c>TableDefId</c> is NOT accepted from outside, it is derived here.
    /// Both fields are already in the row, and they can diverge only silently:
    /// <c>RecalculationJob.BindingsAsync</c> looks up table instances by
    /// <c>TableDefId</c> and puts the value into the column — a binding with a foreign
    /// <c>TableDefId</c> simply would not work, with no error.
    ///
    /// ⚠ Метод віддає РЯДОК, а не самий <c>TableDefId</c> (як робив
    /// <c>FindTableOfColumnAsync</c> до <c>ECR-TMPL-4227</c>): тип колонки
    /// потрібен на тому самому шляху й у той самий момент, а другий запит про
    /// ту саму колонку був би другою правдою про неї.
    /// </remarks>
    public Task<BoundColumnRef?> FindColumnAsync(int columnDefId, CancellationToken ct);

    /// <summary>
    /// Codes of the columns the methodology is bound to, switched-off bindings included, by <c>ColumnDefId</c>: one command
    /// whatever the number of bindings. A removed column is absent, as in <see cref="FindColumnAsync"/>.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Column id → code.</returns>
    public Task<IReadOnlyDictionary<int, string>> ListBoundColumnCodesAsync(int methodologyId, CancellationToken ct);

    /// <summary>
    /// ms-bindings-summary: all bindings of the methodology, switched-off ones included, with what the automatic rule needs to
    /// know about the column. One command whatever the number of bindings.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bindings by column and output.</returns>
    public Task<IReadOnlyList<BindingFact>> ListBindingFactsAsync(int methodologyId, CancellationToken ct);

    /// <summary>The named tables with their template version, removed ones included; one command.</summary>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<BoundTable>> ListBoundTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Links of the tables (<c>cfg.MonthInputAlias</c>) that say which column holds an output in a month: all links of the outputs and
    /// all links of calculated columns. One command.
    /// </summary>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="outputCodes">Outputs.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<TableMonthLink>> ListOutputMonthLinksAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> outputCodes, CancellationToken ct);

    /// <summary>The current version of each named template: the one published last, as for the tables a publication binds; one command.</summary>
    /// <param name="templateIds">Templates.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<BoundTemplateVersion>> ListCurrentTemplateVersionsAsync(IReadOnlyCollection<int> templateIds, CancellationToken ct);

    /// <summary>
    /// Коди колонок кожної з названих таблиць — для публікаційної перевірки
    /// «аргумент методології відповідає колонці таблиці, до якої вона
    /// прив'язана» (<c>ECR-CALC-0438</c>).
    /// </summary>
    /// <param name="tableDefIds">Tables whose columns are of interest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>TableDefId</c> → codes of its NOT deleted columns; a table without any
    /// column does not appear in the result at all.
    /// </returns>
    /// <remarks>
    /// ⚠ Deleted columns are excluded for the same reason as in
    /// <see cref="FindColumnAsync"/>: <c>CalculationInputBuilder</c>
    /// builds arguments from a live structure snapshot, and a soft-deleted column
    /// will not be taken there.
    /// </remarks>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> ListColumnCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Яку частину названих таблиць звіряти з аргументами формул (<c>ECR-CALC-0438</c>): лише таблиці
    /// «живої» версії шаблону — ОСТАННЬОЇ опублікованої (<c>Status = Published</c>; чернетки й
    /// <c>Deprecated</c> не рахуються) версії того самого шаблону (D-400).
    /// </summary>
    /// <param name="tableDefIds">Tables of the methodology bindings (all template versions, a clone copies the bindings).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Підмножина <paramref name="tableDefIds"/> для звірки. Для кожного шаблону: якщо серед його таблиць є
    /// таблиця найновішої опублікованої версії — лише такі; інакше (прив'язок на живій версії немає) — усі таблиці
    /// цього шаблону, як і до D-400.
    /// </returns>
    /// <remarks>
    /// ⚠ A column added only in a new template version is absent from the TableDef of old versions (they are structurally
    /// immutable), while a clone copies the bindings and there is no API to delete them: without this filter a new argument would be blocked
    /// forever. The price — documents on older versions will not receive such an argument (<c>#ARG</c>) — this is
    /// a consequence of D-400, not an error.
    /// </remarks>
    public Task<IReadOnlyList<int>> ListLiveTableDefIdsAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Код колонки → код довідника, на який вона вказує (<c>Lookup</c>), у названих таблицях — для
    /// типізації аргументів <c>@Col</c> у перевірках довідників публікації (RC14, L2-4/P3).
    /// </summary>
    /// <param name="tableDefIds">Tables of the methodology binding.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Only unambiguous answers: a code that leads to different registries in different tables is skipped.</returns>
    public Task<IReadOnlyDictionary<string, string>> ListLookupRegistryCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// fx-registry-use-complete: every lookup column of the tables with its registry (also a code that leads to different registries in
    /// different tables), and whether a default value is looked up in that registry.
    /// </summary>
    /// <param name="tableDefIds">Tables the methodology is bound to.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<Calculations.RegistryReads.LookupColumn>> ListLookupColumnsAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Calculations.RegistryReads.LookupColumn>>([]);

    /// <summary>
    /// Header fields that hold an entry of a registry, in the template versions of the tables a methodology is bound to and of the given
    /// ones. The code of a field is the one of <see cref="Templates.TemplateRegistryUses.HeaderColumnCode"/>: a header field and a column may share a name.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="tableDefIds">Tables that are not bound yet.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<Calculations.RegistryReads.LookupColumn>> ListHeaderLookupsAsync(
        int methodologyId, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Calculations.RegistryReads.LookupColumn>>([]);

    /// <summary>
    /// Columns of a template VERSION to which an active methodology output is bound —
    /// for the publication check "a computed column has a source"
    /// (<c>ECR-TMPL-4226</c>).
    /// </summary>
    /// <param name="templateVersionId">Version being published.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Column identifiers; an empty set — there are no bindings.</returns>
    /// <remarks>
    /// ⛔ The question is asked of the VERSION, not of the methodology: publication does not know
    /// in advance which methodologies someone bound to its columns, and enumerating them
    /// through <see cref="ListAsync"/> would mean first learning the list of
    /// methodologies — which there is nowhere to get.
    ///
    /// ⚠ Лише <c>IsActive</c>: вимкнена прив'язка нічого не рахує
    /// (<c>RecalculationJob</c> її не бере), тож для колонки вона — не джерело.
    ///
    /// ⚠ <c>cfg.CalculationBinding</c> has no <c>TemplateVersionId</c> of its own:
    /// the version is reached via <c>ColumnDef → TableDef → SheetDef</c> — the same way
    /// as for <c>cfg.TableRelationDef</c>.
    /// </remarks>
    public Task<IReadOnlySet<int>> ListBoundColumnIdsAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Активні прив'язки колонок ВЕРСІЇ шаблону до методологій, що не мають жодної
    /// опублікованої версії — для публікаційної перевірки (D-R2, <c>ECR-CALC-0422</c>).
    /// </summary>
    /// <param name="templateVersionId">Version being published.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Offending bindings; an empty list — all is well.</returns>
    /// <remarks>
    /// ⛔ Така прив'язка валить ВЕСЬ перерахунок документа
    /// (<c>MethodologyResolver.ResolveVersionAsync</c>: «bound to a table but has no
    /// published version"), together with methodologies that are published. Only active ones:
    /// a disabled binding calculates nothing (<c>RecalculationJob</c> does not take it), so
    /// disabling is a way to remove the refusal. Deleted columns do not count.
    /// </remarks>
    public Task<IReadOnlyList<UnpublishedMethodologyBinding>> ListBindingsToUnpublishedMethodologiesAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Код виходу методології → масштаб колонки, у яку цей вихід потрапляє
    /// (<c>cfg.ColumnDef.Scale</c>).
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Коди активно прив'язаних виходів; значення <c>null</c> — колонка
    /// масштабу не оголошує. Виходу без жодної активної прив'язки в результаті
    /// немає взагалі.
    /// </returns>
    /// <remarks>
    /// ⚠ The question is asked of the store, not of the metadata snapshot: how many decimal places
    /// a result carries is the configuration of the receiver column (human decision
    /// 2026-09-20), and the "output → column" link lives only in
    /// <c>cfg.CalculationBinding</c>, which <c>TemplateVersionSnapshot</c>
    /// does not have.
    ///
    /// ⛔ One output can be bound to SEVERAL columns (different tables,
    /// different templates). Rounding by the narrowest of them would mean that a column with
    /// two decimal places silently cuts the number for the one that asked for sixteen —
    /// so the widest scale is taken, and a column without a declared scale
    /// (that is, "all digits") wins over any number.
    /// </remarks>
    public Task<IReadOnlyDictionary<string, byte?>> ListOutputScalesAsync(
        int methodologyId, CancellationToken ct);

    /// <summary>
    /// Код і назва кожної з названих таблиць — щоб перелік прив'язок показував
    /// таблицю людською назвою, а не сирим <c>TableDefId</c>.
    /// </summary>
    /// <param name="tableDefIds">Tables of the bindings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>TableDefId</c> → code and name; an unknown table is absent from the result.</returns>
    /// <remarks>One query for the whole list, not a query per binding.</remarks>
    public Task<IReadOnlyDictionary<int, BoundTableName>> ListTableNamesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// ✎ fx-live-leftovers-2 (AC-2): назви колонок названих таблиць за кодом — щоб «Read by the script» показував назву
    /// колонки, а не код <c>Land_Measure_…</c>. Код у кількох таблицях (версії шаблону) — назва таблиці з більшим Id.
    /// </summary>
    /// <param name="tableDefIds">Tables of the methodology bindings.</param>
    /// <param name="columnCodes">Column codes that are needed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Column code (case-insensitive) → name; an unknown code is absent from the result.</returns>
    /// <remarks>Default implementation (test stubs) — empty: the list shows the code, as before.</remarks>
    public Task<IReadOnlyDictionary<string, Ecr.Domain.ValueObjects.LocalizedText>> ListColumnNamesAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> columnCodes, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, Ecr.Domain.ValueObjects.LocalizedText>>(
            new Dictionary<string, Ecr.Domain.ValueObjects.LocalizedText>(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Довідники <c>Lookup</c>-колонок таблиць, до яких методологію прив'язано (активно чи ні), —
    /// звідки беруться записи аргументів <c>@Arg</c> (аудит L7-06).
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Registry identifiers without repeats; empty — there are no substitutions.</returns>
    /// <remarks>
    /// ⛔ <c>REGFIELD(@Stream, 'NAME')</c> has no registry code as a literal: without this
    /// list the binding snapshot did not contain it, and every row gave <c>#REF</c>.
    ///
    /// ⛔ Inactive bindings count too (D-556): bindings of a not yet published methodology are inactive until its
    /// version is published, while the publication golden set is computed BEFORE that. With the <c>IsActive</c> filter the snapshot of the
    /// golden test had no registry of the Lookup column, and <c>REGFIELD(@Land_TypeFuel, 'NAME')</c> gave
    /// <c>#REF</c> (category rule C12_03). An extra registry in the snapshot harms nothing: it is just an additional
    /// list of records to read.
    /// </remarks>
    public Task<IReadOnlyList<int>> ListLookupRegistryIdsAsync(int methodologyId, CancellationToken ct);

    /// <summary>
    /// ✎ DESIGN-calc-speedup P1: <see cref="ListLookupRegistryIdsAsync(int, CancellationToken)"/> for a set of methodologies —
    /// in one query per recalculation job, not per binding × period.
    /// </summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Methodology → the same as a single call would give (without repeats, ascending); a methodology without lookup registries
    /// is absent from the dictionary.
    /// </returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListLookupRegistryIdsForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>
    /// ✎ DESIGN-calc-speedup P1: <see cref="ListOutputScalesAsync(int, CancellationToken)"/> for a set of methodologies — in one
    /// query; the in-memory grouping is the same (codes case-insensitive, "a column without a scale wins", the
    /// sample ceiling — per EACH methodology, as in a single call).
    /// </summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Methodology → the same as a single call would give; a methodology without bindings is absent from the dictionary.</returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>> ListOutputScalesForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>
    /// The calculated columns that take a result of the methodology in another unit than a version of it declares: their number has to be converted
    /// before it is stored (<see cref="Ecr.Application.Calculations.OutputColumnUnits"/>). Columns without a unit and pairs of the same unit are left out.
    /// A column in the unit of the result is given only when another column of its table takes the same result in another unit: then nothing is converted.
    /// </summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Methodology to its columns; a methodology without such a column is absent.</returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<OutputColumnUnit>>> ListOutputColumnUnitsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<OutputColumnUnit>>>(new Dictionary<int, IReadOnlyList<OutputColumnUnit>>());

    /// <summary>All active bindings of the columns of a template VERSION (P2-1): for the duplicate check on publication.</summary>
    /// <remarks>
    /// The check is only on publication, not on PUT: replacing a source is done with two PUTs ("bind the new →
    /// unbind the old", D-215), and between them a duplicate is legitimate.
    /// </remarks>
    /// <param name="templateVersionId">Version being published.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bindings by ascending <c>Id</c>; deleted columns do not count.</returns>
    public Task<IReadOnlyList<ActiveColumnBinding>> ListActiveBindingsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Queues a binding for insertion; saved by <c>IUnitOfWork</c>.</summary>
    /// <param name="binding">New binding.</param>
    public void Add(CalculationBinding binding);
    /// <summary>
    /// Document periods that the methodology's results reach (active bindings of the methodology or, for a library, of its
    /// importers, transitively), with the period end date — candidates for the recalculation after a methodology version is
    /// published (D-614, template batch AC-3). Every period of such a document in a year with a bound table instance counts
    /// (a year-layout table may live only on the year anchor), if it has results: a run of the document or of its project
    /// that produced them (Succeeded, Current or Superseded). Failed-only, Running-only or never calculated — nothing to refresh.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="endFrom">Lower bound of the period end date (inclusive): the version's EffectiveFrom.</param>
    /// <param name="endBefore">Upper bound of the period end date (exclusive): the next version's EffectiveFrom; null — open.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Distinct (document, period) pairs.</returns>
    /// <remarks>Default — none (test fakes); the real store: one query per import hop plus one set-based query.</remarks>
    public Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundDocumentPeriodsAsync(
        int methodologyId, DateOnly endFrom, DateOnly? endBefore, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<BoundDocumentPeriod>>([]);

    /// <summary>Tables that get results of the methodology: its active bindings or, for a library, those of its importers, transitively.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Tables in order, each once.</returns>
    /// <remarks>Default - none (test fakes); the real store: one query per import hop plus one.</remarks>
    public Task<IReadOnlyList<int>> ListReachedTablesAsync(int methodologyId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// The same document periods, read only for some documents and only where the results are shown now: a Current run of the document
    /// or of its project. Superseded or Succeeded alone shows no numbers, and the store has no index to find such a run cheaply.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="endFrom">Lower bound of the period end date (inclusive).</param>
    /// <param name="endBefore">Upper bound of the period end date (exclusive); null - open.</param>
    /// <param name="documentIds">Documents of interest; <c>null</c> - all.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Distinct (document, period) pairs.</returns>
    /// <remarks>Default - filters the full list (test fakes); the real store narrows its query.</remarks>
    public async Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundDocumentPeriodsAsync(
        int methodologyId, DateOnly endFrom, DateOnly? endBefore, IReadOnlyCollection<long>? documentIds, CancellationToken ct)
    {
        var all = await ListBoundDocumentPeriodsAsync(methodologyId, endFrom, endBefore, ct).ConfigureAwait(false);
        return documentIds is null ? all : [.. all.Where(p => documentIds.Contains(p.DocumentId))];
    }
}

/// <summary>A result, a table and the unit in which the columns of this table show the result.</summary>
/// <param name="OutputCode">Result.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="UnitId">Unit of the column.</param>
public sealed record OutputColumnUnit(string OutputCode, int TableDefId, int UnitId);

/// <summary>Receiver column of a binding: everything that needs to be known about it on write.</summary>
/// <param name="TableDefId">Table that owns the column.</param>
/// <param name="Code">Column code — for diagnostics that name the culprit.</param>
/// <param name="DataType">
/// Column type. A methodology output can be bound only to a COMPUTED
/// column (<c>ColumnDef.IsComputed</c>) — otherwise <c>ECR-TMPL-4227</c>.
/// </param>
/// <param name="Header">✎ ms-script-inputs-names: заголовок колонки (назва для людини); <c>null</c> — не завантажено.</param>
/// <param name="UnitId">Unit of the column; <c>null</c> - it has none.</param>
public sealed record BoundColumnRef(
    int TableDefId,
    string Code,
    Ecr.Domain.Enums.CellDataType DataType,
    Ecr.Domain.ValueObjects.LocalizedText? Header = null,
    int? UnitId = null);

/// <summary>A binding with its column, as the automatic rule sees it.</summary>
/// <param name="Id">Binding.</param>
/// <param name="TableDefId">Table of the column.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="ColumnCode">Column code.</param>
/// <param name="DataType">Column type.</param>
/// <param name="IsMonthColumn">Month column.</param>
/// <param name="MonthNumber">Month of a month column.</param>
/// <param name="IsColumnDeleted">The column was removed from the template.</param>
/// <param name="OutputCode">Output of the methodology.</param>
/// <param name="MatchJson">Row condition.</param>
/// <param name="IsActive">Switched on.</param>
/// <param name="ColumnUnitId">Unit of the column; <c>null</c> - it has none.</param>
public sealed record BindingFact(
    int Id,
    int TableDefId,
    int ColumnDefId,
    string ColumnCode,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsMonthColumn,
    byte? MonthNumber,
    bool IsColumnDeleted,
    string OutputCode,
    string MatchJson,
    bool IsActive,
    int? ColumnUnitId = null);

/// <summary>A link of a template: which column of the table holds the name in the month.</summary>
/// <param name="TableDefId">Table.</param>
/// <param name="Link">Link.</param>
public sealed record TableMonthLink(int TableDefId, Domain.Services.MonthLink Link);

/// <summary>A bound table with its template version.</summary>
/// <param name="TableDefId">Table.</param>
/// <param name="Code">Table code.</param>
/// <param name="NameL10n">Table name.</param>
/// <param name="IsDeleted">The table or its sheet was removed from the template.</param>
/// <param name="Version">Template version of the table.</param>
public sealed record BoundTable(
    int TableDefId, string Code, Ecr.Domain.ValueObjects.LocalizedText NameL10n, bool IsDeleted, BoundTemplateVersion Version);

/// <summary>A template version, as the bindings page names it.</summary>
/// <param name="Id">Template version.</param>
/// <param name="TemplateId">Template.</param>
/// <param name="TemplateCode">Template code.</param>
/// <param name="TemplateNameL10n">Template name.</param>
/// <param name="Version">Version number.</param>
/// <param name="Status">Status.</param>
/// <param name="PublishedAt">When it was published.</param>
public sealed record BoundTemplateVersion(
    int Id,
    int TemplateId,
    string TemplateCode,
    Ecr.Domain.ValueObjects.LocalizedText TemplateNameL10n,
    string Version,
    Ecr.Domain.Enums.TemplateVersionStatus Status,
    DateTime? PublishedAt);

/// <summary>Активна прив'язка колонки до методології без опублікованої версії.</summary>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="MethodologyCode">Її код — для відмови, що називає винуватця.</param>
/// <param name="TableCode">Код таблиці колонки.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="OutputCode">Прив'язаний вихід.</param>
public sealed record UnpublishedMethodologyBinding(
    int MethodologyId, string MethodologyCode, string TableCode, string ColumnCode, string OutputCode);

/// <summary>Активна прив'язка колонки версії шаблону — для перевірки дубля на публікації.</summary>
/// <param name="ColumnDefId">Колонка-приймач.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MethodologyCode">Код методології.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="MatchJson">Предикат рядків.</param>
/// <param name="HasSelectionRules">
/// A published methodology version has active <c>MethodologyRule</c> or <c>MethodologyCategoryRule</c>:
/// the methodology for a row is chosen by rules (RC14, Land).
/// </param>
/// <param name="TableDefId">Table of the column.</param>
/// <param name="ColumnUnitId">Unit of a calculated column; <c>null</c> - it has none, or a formula fills the column.</param>
/// <param name="ColumnUnitCode">Code of that unit.</param>
public sealed record ActiveColumnBinding(
    int ColumnDefId, string TableCode, string ColumnCode, string MethodologyCode, string OutputCode, string MatchJson,
    bool HasSelectionRules = false, int TableDefId = 0, int? ColumnUnitId = null, string? ColumnUnitCode = null);

/// <summary>Таблиця прив'язки так, як її називає конфігуратор.</summary>
/// <param name="Code">Код таблиці.</param>
/// <param name="NameL10n">Назва таблиці мовами каталогу.</param>
public sealed record BoundTableName(string Code, Ecr.Domain.ValueObjects.LocalizedText NameL10n);

/// <summary>A document period bound to a methodology (<see cref="ICalculationBindingStore.ListBoundDocumentPeriodsAsync(int, DateOnly, DateOnly?, CancellationToken)"/>).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period key.</param>
/// <param name="PeriodEnd">Period end date (the methodology version is resolved on it).</param>
public sealed record BoundDocumentPeriod(long DocumentId, int PeriodKey, DateOnly PeriodEnd);
