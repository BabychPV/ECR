// src/Ecr.Application/Documents/CalculationYear/CalculationYearViewBuilder.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.CalculationYear;

/// <summary>
/// Будує огляд «Calculation results — усі місяці року» для профілю читача (CALC-RESULTS.md §1, §3).
/// </summary>
/// <remarks>
/// ⚠ Права тут НЕ перевіряються — це робить викликач (<see cref="GetCalculationYearHandler"/> для запиту,
/// задача експорту для замовника). Тут — лише межі читання: рядки схованих аркушів, таблиць і колонок не потрапляють
/// у відповідь узагалі (ні число, ні підпис рядка).
/// <para>
/// ⛔ Числа методологій звужуються тим самим правилом, що й <see cref="GetCalculationResultsHandler"/>: вихід
/// видно, лише коли читаються ВСІ колонки, до яких він прив'язаний у таблиці, що дала число; без прив'язки —
/// не видно (закрито за замовчуванням). Формули шаблону — за колонкою комірки в межах читання ЇЇ місяця.
/// </para>
/// <para>
/// ✎ P6b (project-window §10.4): місяць із маркером знімка архіву звужується прив'язками ЗНІМКА (<c>snapshot</c>), як і
/// його числа (<c>ICalculationYearReader</c>): зміна прив'язки після перенесення не відкриває й не ховає архівних чисел.
/// </para>
/// </remarks>
public sealed class CalculationYearViewBuilder(
    ICalculationYearReader reader,
    IMetadataCache metadata,
    IMethodologyStore methodologies,
    IPeriodStore periods,
    IUnitCatalog units,
    IAccessDecisionService access,
    IArchivedCalculationSnapshot? snapshot = null,
    IMonthColumnRouter? monthRouter = null,
    IRowStore? rowStore = null)
{
    /// <summary>Розмірності, для яких сума за рік має сенс. Решта (і невідоме) — не сумується.</summary>
    public static readonly IReadOnlySet<string> AdditiveDimensions =
        new HashSet<string>(["Mass", "Energy", "Volume", "StdVolume", "Amount"], StringComparer.OrdinalIgnoreCase);

    /// <summary>State of a month that was approved before the column was added: it has no number there, and the total does without it.</summary>
    public const char WithoutColumn = 'l';

    /// <summary>Будує огляд усього документа зі значеннями (експорт).</summary>
    /// <param name="profile">Профіль читача (права вже перевірено).</param>
    /// <param name="documentId">Документ (видимість уже перевірено).</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalculationYearViewDto> BuildAsync(AccessProfile profile, long documentId, int year, CancellationToken ct)
        => BuildAsync(profile, documentId, year, CalculationYearScope.Full, ct);

    /// <summary>Будує огляд у межах <paramref name="extent"/> (увесь документ, зведення без значень або одна таблиця).</summary>
    /// <param name="profile">Профіль читача (права вже перевірено).</param>
    /// <param name="documentId">Документ (видимість уже перевірено).</param>
    /// <param name="year">Рік.</param>
    /// <param name="extent">Що читати.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Межі читання однакові в усіх режимах: той самий будівник, ті самі звуження; режим змінює лише ОБСЯГ читання
    /// (одна таблиця, без значень), а не правила. Стан прогону місяця для вузького читача рахується з ключів чисел
    /// УСЬОГО документа (<see cref="CalculationYearFacts.ResultKeys"/>) — однаково для зведення і будь-якої сторінки.
    /// </remarks>
    public async Task<CalculationYearViewDto> BuildAsync(
        AccessProfile profile, long documentId, int year, CalculationYearScope extent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(extent);

        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw DocumentVisibility.DocumentNotFound(documentId);
        var states = (await periods.GetPeriodStatesAsync(projectId, null, ct).ConfigureAwait(false))
            .Where(p => p.PeriodKey / 100 == year)
            .ToDictionary(p => p.PeriodKey, p => p.State);
        var kind = await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false);
        var keys = PeriodsOfYear(year, kind, states.Keys);

        // Екземпляри всіх періодів року — одним запитом (а не GetTableInstancesAsync на місяць: до 23 звернень разом з
        // архівним фолбеком порожніх місяців); порядок і фолбек F-13 — ті самі.
        var instances = await reader
            .ReadTableInstancesAsync(documentId, [.. keys.Select(k => k.Value)], ct)
            .ConfigureAwait(false);

        var snapshots = new Dictionary<int, TemplateVersionSnapshot>();
        foreach (var versionId in instances.Select(i => i.TemplateVersionId).Distinct())
        {
            snapshots[versionId] = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
        }

        var tableDefs = snapshots.Values
            .SelectMany(s => s.Sheets.SelectMany(sheet => sheet.Tables.Select(t => (Sheet: sheet, Table: t))))
            .GroupBy(x => x.Table.Id)
            .ToDictionary(g => g.Key, g => g.Last());
        var columns = snapshots.Values.SelectMany(s => s.ColumnsById.Values).GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.Last());

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);

        // ⛔ Межі читання — по МІСЯЦЯХ: область без періоду не бачить заборон, звужених періодами (AppliesTo без
        // періоду їх пропускає), тож і колонки підпису, і читаність таблиць рахуються в межах місяця комірки.
        var monthScopes = keys.ToDictionary(k => k.Value, scope.InPeriod);
        var labels = new Dictionary<(int TableDefId, int PeriodKey), LabelColumns>();
        foreach (var (tableId, def) in tableDefs)
        {
            foreach (var (periodKey, monthScope) in monthScopes)
            {
                labels[(tableId, periodKey)] = LabelColumns.Of(def.Table, monthScope);
            }
        }

        var readableInstances = instances
            .Where(i => monthScopes.TryGetValue(i.PeriodKey, out var s) && s.CanReadTable(i.TableDefId))
            .Select(i => i.TableInstanceId)
            .ToHashSet();

        // Екземпляри, з яких читаються рядки, підписи й комірки формул: таблиця сторінки або увесь документ.
        var read = extent.Table is { } slice
            ? instances.Where(i => i.TableDefId == slice.TableDefId && i.SheetCopyId == slice.SheetCopyId).ToList()
            : [.. instances];
        var readDefs = read.Select(i => i.TableDefId).ToHashSet();
        var labelColumnIds = extent.Labels
            ? labels.Where(kv => readDefs.Contains(kv.Key.TableDefId)).SelectMany(kv => kv.Value.Ids).ToHashSet()
            : [];
        var keyValues = keys.Select(k => k.Value).ToList();

        var facts = await reader
            .ReadYearAsync(
                new CalculationYearReadRequest(
                    documentId, keyValues, [.. read.Select(i => i.TableInstanceId)], labelColumnIds,
                    IncludeRows: !extent.Aggregate, SliceResults: extent.Table is not null, Aggregate: extent.Aggregate),
                ct)
            .ConfigureAwait(false);

        // Числа до D-401 (без екземпляра) шукають господаря серед УСІХ читаних таблиць місяця — у режимі однієї таблиці
        // чи зведення рядків інших таблиць у фактах немає, тож вони дочитуються (лише коли такі числа є).
        IReadOnlyList<YearRow>? hostRows = null;
        if ((extent.Aggregate || extent.Table is not null) && facts.Results.Any(r => r.TableInstanceId is null))
        {
            hostRows = await reader.ReadRowsAsync(keyValues, readableInstances, ct).ConfigureAwait(false);
        }

        var narrowed = monthScopes.Values.Any(s => DocumentSheetVisibility.Restricts(profile, s));
        IReadOnlyList<YearResult> results = facts.Results;
        IReadOnlyList<YearResultMonths> resultMonths = facts.ResultMonths;
        IReadOnlySet<int>? visibleRunMonths = null;
        if (narrowed)
        {
            var visible = await NarrowingAsync(documentId, instances, monthScopes, ct).ConfigureAwait(false);
            results = [.. results.Where(r => visible(r.PeriodKey, r.TableInstanceId, r.MethodologyVersionId, r.OutputCode))];
            resultMonths = [.. resultMonths
                .Select(r => r with { Months = Narrow(r.Months, keys, p => visible(p, r.TableInstanceId, r.MethodologyVersionId, r.OutputCode)) })
                .Where(r => r.Months != 0)];

            // ⛔ Вузькому читачу стан прогону місяця віддається лише там, де він бачить бодай одне число методології
            // (як панель одного місяця: усе сховане — порожньо, без часу прогону). Рахується по ключах УСЬОГО
            // документа, а не по прочитаній таблиці — інакше сторінка й зведення розійшлися б у станах місяців.
            visibleRunMonths = facts.ResultKeys
                .Where(k => visible(k.PeriodKey, k.TableInstanceId, k.MethodologyVersionId, k.OutputCode))
                .Select(k => k.PeriodKey)
                .ToHashSet();
        }

        var copies = await CopiesOfOtherMonthsAsync(projectId, read, facts, tableDefs, ct).ConfigureAwait(false);
        var formulaCells = facts.FormulaCells
            .Where(c => monthScopes[c.PeriodKey].CanReadColumn(c.ColumnDefId) && !copies.Contains((c.PeriodKey, c.ColumnDefId)))
            .ToList();
        var formulaMonths = facts.FormulaCellMonths
            .Select(c => c with { Months = Narrow(c.Months, keys, p => monthScopes[p].CanReadColumn(c.ColumnDefId) && !copies.Contains((p, c.ColumnDefId))) })
            .Where(c => c.Months != 0)
            .ToList();
        var months = await MonthsAsync(documentId, keys, states, facts.Runs, visibleRunMonths, ct).ConfigureAwait(false);
        var catalog = await units.GetAsync(ct).ConfigureAwait(false);

        var late = await LateMonthsAsync(documentId, keyValues, states.Keys, monthScopes, columns, ct).ConfigureAwait(false);
        var context = new Pivot(
            documentId, year, keys, months, instances, readableInstances, snapshots, tableDefs, columns, labels, facts,
            hostRows ?? facts.Rows, catalog, late);
        return context.Build(results, resultMonths, formulaCells, formulaMonths, narrowed) with { PeriodKind = kind?.ToString() };
    }

    /// <summary>
    /// The periods the project has in the year, the first one first: twelve months, four quarters, the year itself. A calendar of the project's
    /// own has as many as it lists; the number of a period is its place in the year, so the ones before the first listed keep theirs.
    /// </summary>
    private static List<PeriodKey> PeriodsOfYear(int year, PeriodKind? kind, IEnumerable<int> known)
    {
        var count = kind switch
        {
            PeriodKind.Quarterly => 4,
            PeriodKind.Yearly => 1,
            PeriodKind.Custom => known.Select(k => new PeriodKey(k).Sequence).DefaultIfEmpty(1).Max(),
            _ => 12,
        };
        return [.. Enumerable.Range(1, count).Select(n => PeriodKey.Create(year, n))];
    }

    /// <summary>
    /// fx-common-column-added-mid-year: the months approved before a column was added, as far as the reader sees the column there. One command,
    /// and a second one for the bindings of the methodologies only when such a column shows their results.
    /// </summary>
    private async Task<LateMonths?> LateMonthsAsync(
        long documentId, List<int> keys, IEnumerable<int> monthsOfProject, Dictionary<int, DocumentReadScope> monthScopes,
        Dictionary<int, ColumnDef> columns, CancellationToken ct)
    {
        if (rowStore is null)
        {
            return null;
        }

        var late = (await rowStore.GetLateColumnsOfMonthsAsync(documentId, keys, ct).ConfigureAwait(false))
            .Where(l => monthScopes[l.PeriodKey].CanReadColumn(l.ColumnDefId))
            .ToList();
        if (late.Count == 0)
        {
            return null;
        }

        var bound = late
            .Where(l => columns.TryGetValue(l.ColumnDefId, out var c) && c.DataType == CellDataType.Calculated)
            .Select(l => l.TableDefId)
            .Distinct()
            .ToList();
        var bindings = bound.Count == 0
            ? null
            : await ResultBindings.ReadWithoutVersionsAsync(methodologies, documentId, keys, bound, ct).ConfigureAwait(false);
        return new LateMonths(late.ToLookup(l => (l.TableDefId, l.SheetCopyId)), bindings, [.. monthsOfProject.Order()]);
    }

    /// <summary>Months approved before a column was added.</summary>
    /// <param name="Columns">Such columns by table and sheet copy.</param>
    /// <param name="Bindings">Bindings of the tables where a methodology fills such a column; <c>null</c> - there are none.</param>
    /// <param name="MonthsOfProject">Months of the year the project has, in order.</param>
    private sealed record LateMonths(
        ILookup<(int TableDefId, long? SheetCopyId), LateColumnOfMonth> Columns, ResultBindings? Bindings, IReadOnlyList<int> MonthsOfProject);

    /// <summary>
    /// fx-one-cell-two-numbers: (month, column) pairs whose stored cells no month shows: in a year sheet a computed column belongs to one
    /// month (<see cref="ForeignColumn.OwnerComputes"/>). No command per table: the router keeps the calendar of the year.
    /// </summary>
    private async Task<HashSet<(int PeriodKey, int ColumnDefId)>> CopiesOfOtherMonthsAsync(
        int projectId,
        IReadOnlyList<TableInstanceRef> read,
        CalculationYearFacts facts,
        Dictionary<int, (SheetDef Sheet, TableDef Table)> tableDefs,
        CancellationToken ct)
    {
        var copies = new HashSet<(int PeriodKey, int ColumnDefId)>();
        if (monthRouter is not { Enabled: true } || (facts.FormulaCells.Count == 0 && facts.FormulaCellMonths.Count == 0))
        {
            return copies;
        }

        // A copy of a sheet keeps every cell in its own month; its table is the table of the original.
        var copied = read.Where(i => i.SheetCopyId is not null).Select(i => i.TableDefId).ToHashSet();
        foreach (var (tableDefId, periodKey) in read.Where(i => !copied.Contains(i.TableDefId)).Select(i => (i.TableDefId, i.PeriodKey)).Distinct())
        {
            if (tableDefs.TryGetValue(tableDefId, out var def))
            {
                var foreign = await monthRouter
                    .ForeignColumnsOfTableAsync(projectId, def.Table, new PeriodKey(periodKey), ct).ConfigureAwait(false);
                copies.UnionWith(foreign.Where(f => f.OwnerComputes).Select(f => (periodKey, f.Column.Id)));
            }
        }

        return copies;
    }

    /// <summary>Маска місяців лише з тих місяців, де <paramref name="keep"/> (за ключем періоду) дозволяє.</summary>
    private static int Narrow(int months, List<PeriodKey> keys, Func<int, bool> keep)
    {
        var kept = 0;
        for (var m = 0; m < keys.Count; m++)
        {
            if ((months & (1 << m)) != 0 && keep(keys[m].Value))
            {
                kept |= 1 << m;
            }
        }

        return kept;
    }

    /// <summary>
    /// Правило звуження чисел методологій (те саме, що в <see cref="GetCalculationResultsHandler"/>), по місяцях: вихід
    /// видно, лише коли читаються ВСІ колонки, до яких він прив'язаний у таблиці, що дала число; без прив'язки — ні.
    /// </summary>
    /// <remarks>
    /// Рішення залежить лише від (період, таблиця екземпляра, версія, вихід) — тож рахується раз на такий ключ, а не на
    /// кожне число (раніше — перебір прив'язок на кожне з сотень тисяч чисел).
    /// </remarks>
    private async Task<Func<int, long?, int, string, bool>> NarrowingAsync(
        long documentId,
        IReadOnlyList<TableInstanceRef> instances,
        IReadOnlyDictionary<int, DocumentReadScope> monthScopes,
        CancellationToken ct)
    {
        var tableIds = monthScopes.Values.SelectMany(s => s.TableIds()).Distinct().ToList();


        // R4: an approved month - the bindings of its approval, read for all months in one command.
        var bindings = await ResultBindings.ReadAsync(methodologies, documentId, [.. monthScopes.Keys], tableIds, ct).ConfigureAwait(false);

        // ✎ P6b: прив'язки знімка — лише для місяців із маркером (маркери кешовані; запит прив'язок — на такий місяць).
        var snapshotBindings = new Dictionary<int, ResultBindings>();
        if (snapshot is not null)
        {
            foreach (var period in monthScopes.Keys)
            {
                if (await snapshot.IsSnapshotPeriodAsync(period, ct).ConfigureAwait(false))
                {
                    snapshotBindings[period] = bindings.WithPresent(
                        await snapshot.GetColumnResultBindingsAsync(period, tableIds, ct).ConfigureAwait(false));
                }
            }
        }

        var byInstance = instances.ToDictionary(i => i.TableInstanceId);
        var decided = new Dictionary<(int Period, int? TableDefId, long? SheetCopyId, int Version, string Output), bool>();

        return (period, instanceId, version, output) =>
        {
            var instance = instanceId is { } id ? byInstance.GetValueOrDefault(id) : null;
            var key = (period, instance?.TableDefId, instance?.SheetCopyId, version, output);
            if (decided.TryGetValue(key, out var known))
            {
                return known;
            }

            var scope = monthScopes[period];
            var ofPeriod = snapshotBindings.GetValueOrDefault(period, bindings);
            var candidates = instance is null
                ? ofPeriod.OfMonth(period)
                : ofPeriod.Of(period, instance.SheetCopyId, instance.TableDefId);
            var matching = candidates.Where(b =>
                string.Equals(b.OutputCode, output, StringComparison.OrdinalIgnoreCase)
                && b.VersionIds.Contains(version)).ToList();
            var visible = matching.Count > 0 && matching.All(b => scope.CanReadColumn(b.ColumnDefId));
            decided.Add(key, visible);
            return visible;
        };
    }

    private async Task<IReadOnlyList<CalculationYearMonthDto>> MonthsAsync(
        long documentId,
        List<PeriodKey> keys,
        Dictionary<int, PeriodState> states,
        IReadOnlyList<YearRun> runs,
        IReadOnlySet<int>? visibleRunMonths,
        CancellationToken ct)
    {
        var runOf = runs.ToDictionary(r => r.PeriodKey);
        var months = new List<CalculationYearMonthDto>(keys.Count);
        for (var m = 1; m <= keys.Count; m++)
        {
            var key = keys[m - 1].Value;
            var periodState = states.TryGetValue(key, out var s)
                ? s switch
                {
                    PeriodState.Closed => "closed",
                    PeriodState.Open or PeriodState.Grace => "open",
                    _ => "notOpened",
                }
                : "notOpened";

            string runState;
            DateTime? calculatedAt = null;
            // ⚠ «noRun» — і тоді, коли прогін був, але не дав документу жодного числа (прогін місяця береться з чисел).
            if (runOf.TryGetValue(key, out var run) && (visibleRunMonths is null || visibleRunMonths.Contains(key)))
            {
                // ⛔ Н-2: свіжість і час прогону рахуються по ВСЬОМУ документу — вузькому читачу вони не віддаються
                // (як у панелі одного місяця: CalculatedAt = null).
                var narrowed = visibleRunMonths is not null;
                calculatedAt = narrowed ? null : run.FinishedAt;
                var stale = !narrowed && (await Issues.SheetMonthState
                    .FreshnessAsync(methodologies, documentId, key, tableDefIds: null, ct)
                    .ConfigureAwait(false)).IsStale;
                runState = stale ? "outOfDate" : "current";
            }
            else
            {
                runState = periodState == "notOpened" ? "notOpened" : "noRun";
            }

            months.Add(new CalculationYearMonthDto(m, key, periodState, runState, calculatedAt));
        }

        return months;
    }

    /// <summary>Колонки підпису динамічного рядка таблиці.</summary>
    /// <param name="Code">Колонка бізнес-ключа (IDCode): перша за порядком.</param>
    /// <param name="Name">Колонка назви: перша текстова або довідникова, що не є кодом.</param>
    internal sealed record LabelColumns(ColumnDef? Code, ColumnDef? Name)
    {
        public IEnumerable<int> Ids => new[] { Code?.Id, Name?.Id }.Where(id => id is not null).Select(id => id!.Value);

        /// <summary>
        /// ⚠ Окремої ознаки «колонка-підпис» у шаблоні немає: назва — перша видима текстова/довідникова колонка, код —
        /// перша колонка бізнес-ключа. Колонка, яку читач не бачить, підписом не стає.
        /// </summary>
        public static LabelColumns Of(TableDef table, DocumentReadScope scope)
        {
            var visible = table.Columns
                .Where(c => !c.IsDeleted && !c.IsHidden && scope.CanReadColumn(c.Id))
                .OrderBy(c => c.Ordinal)
                .ToList();
            var code = visible.FirstOrDefault(c => c.IsBusinessKey);
            var name = visible.FirstOrDefault(c =>
                c.Id != code?.Id && (c.DataType == CellDataType.String || c.DataType == CellDataType.Lookup));
            return new LabelColumns(code, name);
        }
    }

    /// <summary>Зведення фактів у рядки огляду.</summary>
    private sealed class Pivot(
        long documentId,
        int year,
        IReadOnlyList<PeriodKey> keys,
        IReadOnlyList<CalculationYearMonthDto> months,
        IReadOnlyList<TableInstanceRef> instances,
        IReadOnlySet<long> readableInstances,
        IReadOnlyDictionary<int, TemplateVersionSnapshot> snapshots,
        IReadOnlyDictionary<int, (SheetDef Sheet, TableDef Table)> tableDefs,
        IReadOnlyDictionary<int, ColumnDef> columns,
        IReadOnlyDictionary<(int TableDefId, int PeriodKey), LabelColumns> labels,
        CalculationYearFacts facts,
        IReadOnlyList<YearRow> hostRows,
        UnitCatalogSnapshot catalog,
        LateMonths? late)
    {
        private readonly Dictionary<long, TableInstanceRef> instanceById = instances.ToDictionary(i => i.TableInstanceId);
        private Dictionary<(int PeriodKey, string RowKey), TableInstanceRef?>? legacyHosts;
        private readonly Dictionary<int, int> monthOfKey = keys.Select((k, i) => (k.Value, i)).ToDictionary(x => x.Value, x => x.i);
        private readonly Dictionary<(int TableDefId, long? CopyId), int> tableIndex = [];
        private readonly List<CalculationYearTableDto> tables = [];
        private readonly List<(int SheetOrdinal, int TableOrdinal)> tableOrder = [];
        private readonly Dictionary<(int Table, string? RowKey), int> equipmentIndex = [];
        private readonly List<CalculationYearEquipmentDto> equipment = [];
        private readonly List<int> equipmentOrder = [];
        private readonly List<string?> tableKeys = [];
        private readonly Dictionary<int, int> methodologyIndex = [];
        private readonly List<CalculationYearMethodologyDto> methodologyList = [];
        private readonly Dictionary<long, int> substanceIndex = [];
        private readonly List<CalculationYearSubstanceDto> substances = [];
        private readonly Dictionary<int, int> unitIndex = [];
        private readonly List<CalculationYearUnitDto> unitList = [];
        private readonly Dictionary<int, int> columnIndex = [];
        private readonly List<CalculationYearColumnDto> columnList = [];

        public CalculationYearViewDto Build(
            IReadOnlyList<YearResult> results,
            IReadOnlyList<YearResultMonths> resultMonths,
            IReadOnlyList<YearFormulaCell> formulaCells,
            IReadOnlyList<YearFormulaCellMonths> formulaMonths,
            bool narrowed)
        {
            var versions = facts.Versions.ToDictionary(v => v.MethodologyVersionId);
            var entries = facts.Entries.ToDictionary(e => e.Id);
            // ⚠ Ключ виходу — кортеж, а рядок-ідентифікатор складається раз на вихід, а не на кожне число місяця (сотні
            // тисяч рядків на документ Land).
            var lines = new Dictionary<(int Table, string? Row, int Methodology, string Output, long? Substance, int Unit), Line>();

            // Версія методології рядка — останнього місяця з числом. Порядок обробки — місяць за місяцем (у місяці — спершу
            // виходи з маскою зведення, потім окремі числа), тож перша поява виходу, а з нею й порядок довідників, той самий,
            // що й при читанні по місяцях.
            Line ResultLine(YearMethodologyVersion version, int meth, long? instanceId, int periodKey, string? rowKey, string output, long? substanceId, int unitId)
            {
                var table = TableOf(instanceId, periodKey, rowKey);
                var key = (table, rowKey, version.MethodologyId, output, substanceId, unitId);
                if (!lines.TryGetValue(key, out var line))
                {
                    var eq = EquipmentOf(table, rowKey);
                    int? substance = substanceId is { } sid ? SubstanceOf(sid, entries) : null;
                    var unit = UnitOf(unitId);
                    var id = string.Join('|', "m", TableKey(table), rowKey ?? "", version.MethodologyId.ToString(CultureInfo.InvariantCulture),
                        output, substanceId?.ToString(CultureInfo.InvariantCulture) ?? "", unitId.ToString(CultureInfo.InvariantCulture));
                    line = new Line(keys.Count, id, eq, meth, output, null, substance, unit,
                        (version.MethodologyCode, 0, output, substance is { } s ? substances[s].Code : ""));
                    lines.Add(key, line);
                }

                return line;
            }

            var singleByMonth = results.ToLookup(r => r.PeriodKey);
            var resultLines = new Line?[resultMonths.Count];
            for (var m = 0; m < keys.Count; m++)
            {
                var periodKey = keys[m].Value;
                for (var i = 0; i < resultMonths.Count; i++)
                {
                    var r = resultMonths[i];
                    if ((r.Months & (1 << m)) == 0 || !versions.TryGetValue(r.MethodologyVersionId, out var version))
                    {
                        continue;
                    }

                    // Вихід маски лише розгортається: його рядок однаковий у кожному місяці, тож шукається раз.
                    var meth = MethodologyOf(version);
                    var line = resultLines[i] ??= ResultLine(version, meth, r.TableInstanceId, periodKey, r.SourceRowKey, r.OutputCode, r.SubstanceEntryId, r.UnitId);
                    line.Add(m, 0m);
                }

                foreach (var r in singleByMonth[periodKey])
                {
                    if (!versions.TryGetValue(r.MethodologyVersionId, out var version))
                    {
                        continue;
                    }

                    var meth = MethodologyOf(version);
                    ResultLine(version, meth, r.TableInstanceId, r.PeriodKey, r.SourceRowKey, r.OutputCode, r.SubstanceEntryId, r.UnitId)
                        .Add(m, r.Value);
                }
            }

            Line FormulaLine(ColumnDef column, long instanceId, int periodKey, string rowKey)
            {
                var table = TableOf(instanceId, periodKey, rowKey);

                // Ключ формули: «методологія» — мінус колонка (ідентифікатори методологій додатні), без одиниці в ключі.
                var key = (table, (string?)rowKey, -column.Id, column.Code, (long?)null, -1);
                if (!lines.TryGetValue(key, out var line))
                {
                    var eq = EquipmentOf(table, rowKey);
                    var col = ColumnOf(column);
                    int? unit = column.UnitId is { } uid ? UnitOf(uid) : null;
                    var id = string.Join('|', "f", TableKey(table), rowKey, column.Id.ToString(CultureInfo.InvariantCulture));

                    // Формули шаблону — після методологій рядка, у порядку колонок.
                    line = new Line(keys.Count, id, eq, null, column.Code, col, null, unit, ("￿", column.Ordinal, column.Code, ""));
                    lines.Add(key, line);
                }

                return line;
            }

            foreach (var c in formulaCells)
            {
                if (columns.TryGetValue(c.ColumnDefId, out var column))
                {
                    FormulaLine(column, c.TableInstanceId, c.PeriodKey, c.RowKey).Add(monthOfKey[c.PeriodKey], c.Value);
                }
            }

            foreach (var c in formulaMonths)
            {
                if (!columns.TryGetValue(c.ColumnDefId, out var column))
                {
                    continue;
                }

                Line? line = null;
                for (var m = 0; m < keys.Count; m++)
                {
                    if ((c.Months & (1 << m)) != 0)
                    {
                        line ??= FormulaLine(column, c.TableInstanceId, keys[m].Value, c.RowKey);
                        line.Add(m, 0m);
                    }
                }
            }

            FillLabels(entries);
            if (late is not null)
            {
                MarkLateMonths(late, lines);
            }

            var noValue = months.Select(m => m.RunState is "noRun" or "notOpened" ? 'n' : 'a').ToArray();
            // Порядок: аркуш → копія → таблиця → рядок (порядковий номер, ключ) → методологія → колонка → вихід →
            // речовина → ідентифікатор виходу. Останній ключ — ідентифікатор: порядок повний, незалежний від порядку
            // фактів із бази, тож відбиток курсора сторінки (CalculationYearCursor) між запитами той самий.
            // ⚠ CRY04: ключі рахуються раз на вихід і порівнюються одним компаратором — ланцюжок OrderBy/ThenBy з
            // десяти ключів займав до 0.4 с на 30 тис. виходів.
            var sorted = Array.ConvertAll(lines.Values.ToArray(), l =>
            {
                var e = equipment[l.Equipment];
                var (sheetOrdinal, tableOrdinal) = tableOrder[e.Table];
                return new LineOrder(sheetOrdinal, tables[e.Table].SheetCopyId ?? 0, tableOrdinal, equipmentOrder[l.Equipment], e.RowKey, l);
            });
            Array.Sort(sorted, LineOrder.Compare);
            var rows = Array.ConvertAll(sorted, o => o.Line.ToDto(noValue, o.Line.Unit is { } u && unitList[u].Additive)).ToList();

            return new CalculationYearViewDto(
                documentId, year, months, tables, equipment, methodologyList, substances, unitList, columnList, rows, narrowed);
        }

        /// <summary>
        /// Marks the months approved before the column of an output was added. The number of a formula that stands once for the year stands in
        /// the first month; when that month is one of them, the first month that has the column shows it, so the total counts it once.
        /// </summary>
        private void MarkLateMonths(
            LateMonths of, Dictionary<(int Table, string? Row, int Methodology, string Output, long? Substance, int Unit), Line> lines)
        {
            var known = new Dictionary<(int Table, int Methodology, string Output), (int Months, int? ShownIn)>();
            foreach (var (key, line) in lines)
            {
                var source = (key.Table, key.Methodology, key.Output);
                if (!known.TryGetValue(source, out var found))
                {
                    var table = tables[key.Table];
                    var columnsOfTable = of.Columns[(table.TableDefId, table.SheetCopyId)].ToList();
                    found = key.Methodology < 0
                        ? OfFormula(of, columnsOfTable.FindAll(l => l.ColumnDefId == -key.Methodology))
                        : (OfMethodology(of, columnsOfTable, table, key.Methodology, key.Output), null);
                    known.Add(source, found);
                }

                if (found.Months != 0)
                {
                    line.WithoutColumnIn(found.Months, isFormula: key.Methodology < 0, found.ShownIn);
                }
            }
        }

        private (int Months, int? ShownIn) OfFormula(LateMonths of, List<LateColumnOfMonth> late)
        {
            var periods = late.Select(l => l.PeriodKey).ToHashSet();
            var open = late.Exists(l => l.IsOncePerYear) ? of.MonthsOfProject.Where(p => !periods.Contains(p)).ToList() : [];
            return (MaskOf(periods), open.Count > 0 ? monthOfKey[open[0]] : null);
        }

        /// <summary>
        /// The months whose approval has no column for the output: the only one it is bound to was added later. A month where an older column
        /// shows the output is not one of them.
        /// </summary>
        private int OfMethodology(LateMonths of, List<LateColumnOfMonth> late, CalculationYearTableDto table, int methodologyId, string output)
        {
            if (of.Bindings is null || late.Count == 0)
            {
                return 0;
            }

            bool Gives(ColumnResultBinding b)
                => b.MethodologyId == methodologyId && string.Equals(b.OutputCode, output, StringComparison.OrdinalIgnoreCase);

            var showing = of.Bindings.OfAnyMonth(table.TableDefId).Where(Gives).Select(b => b.ColumnDefId).ToHashSet();
            var periods = new HashSet<int>();
            foreach (var month in late.GroupBy(l => l.PeriodKey))
            {
                var added = month.Select(l => l.ColumnDefId).ToHashSet();
                if (added.Overlaps(showing)
                    && !of.Bindings.Of(month.Key, table.SheetCopyId, table.TableDefId).Any(b => Gives(b) && !added.Contains(b.ColumnDefId)))
                {
                    periods.Add(month.Key);
                }
            }

            return MaskOf(periods);
        }

        private int MaskOf(IEnumerable<int> periods) => periods.Aggregate(0, (mask, p) => mask | (1 << monthOfKey[p]));

        /// <summary>
        /// Стійкий ключ таблиці в ідентифікаторі виходу (визначення + копія, а не індекс у переліку): ідентифікатор того
        /// самого виходу однаковий у зведенні, на сторінці таблиці й в експорті.
        /// </summary>
        private string TableKey(int table)
        {
            // Ключ таблиці — раз на таблицю, а не новий рядок на кожен вихід.
            while (tableKeys.Count <= table)
            {
                tableKeys.Add(null);
            }

            return tableKeys[table] ??= CalculationYearPages.KeyOf(tables[table]);
        }

        private int TableOf(long? instanceId, int periodKey, string? rowKey)
        {
            TableInstanceRef? instance = null;
            if (instanceId is { } id)
            {
                instanceById.TryGetValue(id, out instance);
            }
            else if (rowKey is not null)
            {
                // Число до D-401 не знає свого екземпляра: таблиця — ЄДИНА читана того ж місяця, де є такий рядок.
                // ⛔ Схована таблиця кандидатом не є (інакше її аркуш і назва потрапили б у відповідь); кілька
                // кандидатів чи жодного — число без таблиці (рядок 0), а не здогад.
                LegacyHosts().TryGetValue((periodKey, rowKey), out instance);
            }

            var key = instance is null ? (0, null) : (instance.TableDefId, instance.SheetCopyId);
            if (tableIndex.TryGetValue(key, out var index))
            {
                return index;
            }

            index = tables.Count;
            tableIndex.Add(key, index);
            if (instance is not null && tableDefs.TryGetValue(instance.TableDefId, out var def))
            {
                tables.Add(new CalculationYearTableDto(
                    def.Sheet.Id, def.Sheet.Code, def.Sheet.NameL10n, instance.SheetCopyId, def.Table.Id, def.Table.Code, def.Table.NameL10n));
                tableOrder.Add((def.Sheet.Ordinal, def.Table.Ordinal));
            }
            else
            {
                tables.Add(new CalculationYearTableDto(0, "", new LocalizedText(), null, 0, "", new LocalizedText()));
                tableOrder.Add((int.MaxValue, int.MaxValue));
            }

            return index;
        }

        /// <summary>
        /// Господар рядка за (місяць, ключ рядка) серед ЧИТАНИХ екземплярів; <c>null</c> — кілька кандидатів.
        /// Один прохід по рядках замість пошуку на кожне число.
        /// </summary>
        private Dictionary<(int PeriodKey, string RowKey), TableInstanceRef?> LegacyHosts()
        {
            if (legacyHosts is not null)
            {
                return legacyHosts;
            }

            legacyHosts = [];
            foreach (var row in hostRows)
            {
                if (!readableInstances.Contains(row.TableInstanceId)
                    || !instanceById.TryGetValue(row.TableInstanceId, out var instance))
                {
                    continue;
                }

                var key = (instance.PeriodKey, row.RowKey);
                if (!legacyHosts.TryGetValue(key, out var known))
                {
                    legacyHosts.Add(key, instance);
                }
                else if (known is not null && known.TableInstanceId != instance.TableInstanceId)
                {
                    legacyHosts[key] = null;
                }
            }

            return legacyHosts;
        }

        private int EquipmentOf(int table, string? rowKey)
        {
            if (equipmentIndex.TryGetValue((table, rowKey), out var index))
            {
                return index;
            }

            index = equipment.Count;
            equipmentIndex.Add((table, rowKey), index);
            equipment.Add(new CalculationYearEquipmentDto(table, rowKey, null, null, null));
            equipmentOrder.Add(rowKey is null ? -1 : int.MaxValue);
            return index;
        }

        /// <summary>
        /// Підписи рядків: фіксований — з шаблону, динамічний — з колонок назви й коду (останній місяць, де колонка
        /// підпису читається в межах ЦЬОГО місяця).
        /// </summary>
        private void FillLabels(Dictionary<long, YearEntry> entries)
        {
            var defOfTable = tables.Select(t => t.TableDefId).ToList();
            var tableOfInstance = instances.ToDictionary(i => i.TableInstanceId, i => (i.TableDefId, i.SheetCopyId));
            var rowsByKey = facts.Rows
                .Where(r => tableOfInstance.ContainsKey(r.TableInstanceId))
                .GroupBy(r => (tableOfInstance[r.TableInstanceId], r.RowKey))
                .ToDictionary(g => g.Key, g => g.Last());

            // ⛔ Комірка підпису береться лише тоді, коли її колонка — колонка підпису (назви чи коду) в межах читання
            // місяця комірки: заборона, звужена періодами, ховає підпис саме в тих місяцях.
            char? RoleOf(YearLabelCell c)
            {
                var tableDefId = tableOfInstance[c.TableInstanceId].TableDefId;
                if (!labels.TryGetValue((tableDefId, c.PeriodKey), out var label))
                {
                    return null;
                }

                return label.Name?.Id == c.ColumnDefId ? 'n' : label.Code?.Id == c.ColumnDefId ? 'c' : null;
            }

            var cellsByKey = facts.LabelCells
                .Where(c => tableOfInstance.ContainsKey(c.TableInstanceId))
                .Select(c => (Cell: c, Role: RoleOf(c)))
                .Where(x => x.Role is not null)
                .OrderBy(x => x.Cell.PeriodKey)
                .GroupBy(x => (tableOfInstance[x.Cell.TableInstanceId], x.Cell.RowKey, x.Role!.Value))
                .ToDictionary(g => g.Key, g => g.Last().Cell);
            var copyOfTable = tableIndex.ToDictionary(kv => kv.Value, kv => kv.Key);

            for (var i = 0; i < equipment.Count; i++)
            {
                var e = equipment[i];
                if (e.RowKey is null || defOfTable[e.Table] == 0)
                {
                    continue;
                }

                var tableKey = copyOfTable[e.Table];
                if (rowsByKey.TryGetValue((tableKey, e.RowKey), out var row))
                {
                    equipmentOrder[i] = row.Ordinal;
                }

                var fixedLabel = snapshots.Values
                    .Select(s => s.RowsByKey.TryGetValue((tableKey.TableDefId, e.RowKey), out var def) ? def : null)
                    .LastOrDefault(def => def is not null);
                if (fixedLabel is not null)
                {
                    equipment[i] = e with { LabelL10n = fixedLabel.LabelL10n };
                    continue;
                }

                string? name = null, code = null;
                LocalizedText? nameL10n = null;
                if (cellsByKey.TryGetValue((tableKey, e.RowKey, 'n'), out var nameCell))
                {
                    name = nameCell.Text;
                    if (nameCell.EntryId is { } entryId && entries.TryGetValue(entryId, out var entry))
                    {
                        nameL10n = entry.DisplayL10n;
                        code = entry.Code;
                    }
                }

                if (cellsByKey.TryGetValue((tableKey, e.RowKey, 'c'), out var codeCell))
                {
                    code = codeCell.Text
                           ?? (codeCell.EntryId is { } id && entries.TryGetValue(id, out var codeEntry) ? codeEntry.Code : null)
                           ?? codeCell.Number?.ToString(CultureInfo.InvariantCulture);
                }

                equipment[i] = e with { LabelL10n = nameL10n, Name = name, IdCode = code };
            }
        }

        private int MethodologyOf(YearMethodologyVersion version)
        {
            if (methodologyIndex.TryGetValue(version.MethodologyId, out var index))
            {
                // Перелік іде від раннього місяця до пізнього: версія — останнього. Новий запис — лише коли версія інша
                // (раніше — на кожне число: сотні тисяч копій запису).
                if (!string.Equals(methodologyList[index].Version, version.Version, StringComparison.Ordinal))
                {
                    methodologyList[index] = methodologyList[index] with { Version = version.Version };
                }
                return index;
            }

            index = methodologyList.Count;
            methodologyIndex.Add(version.MethodologyId, index);
            methodologyList.Add(new CalculationYearMethodologyDto(version.MethodologyId, version.MethodologyCode, version.NameL10n, version.Version));
            return index;
        }

        private int SubstanceOf(long id, Dictionary<long, YearEntry> entries)
        {
            if (substanceIndex.TryGetValue(id, out var index))
            {
                return index;
            }

            index = substances.Count;
            substanceIndex.Add(id, index);
            substances.Add(entries.TryGetValue(id, out var e)
                ? new CalculationYearSubstanceDto(id, e.Code, e.DisplayL10n)
                : new CalculationYearSubstanceDto(id, id.ToString(CultureInfo.InvariantCulture), new LocalizedText()));
            return index;
        }

        private int UnitOf(int id)
        {
            if (unitIndex.TryGetValue(id, out var index))
            {
                return index;
            }

            index = unitList.Count;
            unitIndex.Add(id, index);
            var unit = catalog.Units.Values.FirstOrDefault(u => u.Id == id);
            unitList.Add(unit is null
                ? new CalculationYearUnitDto(id, id.ToString(CultureInfo.InvariantCulture), null, "", Additive: false)
                : new CalculationYearUnitDto(
                    id,
                    unit.Code,
                    unit.SymbolL10n is null ? null : new LocalizedText(unit.SymbolL10n),
                    unit.DimensionCode,
                    AdditiveDimensions.Contains(unit.DimensionCode)));
            return index;
        }

        private int ColumnOf(ColumnDef column)
        {
            if (columnIndex.TryGetValue(column.Id, out var index))
            {
                return index;
            }

            index = columnList.Count;
            columnIndex.Add(column.Id, index);
            columnList.Add(new CalculationYearColumnDto(column.Id, column.Code, column.HeaderL10n));
            return index;
        }
    }

    /// <summary>Ключі порядку виходу (рахуються раз) — див. сортування в <c>Pivot.Build</c>.</summary>
    private readonly record struct LineOrder(int SheetOrdinal, long SheetCopyId, int TableOrdinal, int RowOrdinal, string? RowKey, Line Line)
    {
        public static int Compare(LineOrder a, LineOrder b)
        {
            int c;
            if ((c = a.SheetOrdinal.CompareTo(b.SheetOrdinal)) != 0)
            {
                return c;
            }

            if ((c = a.SheetCopyId.CompareTo(b.SheetCopyId)) != 0)
            {
                return c;
            }

            if ((c = a.TableOrdinal.CompareTo(b.TableOrdinal)) != 0)
            {
                return c;
            }

            if ((c = a.RowOrdinal.CompareTo(b.RowOrdinal)) != 0)
            {
                return c;
            }

            if ((c = string.CompareOrdinal(a.RowKey, b.RowKey)) != 0)
            {
                return c;
            }

            if ((c = string.CompareOrdinal(a.Line.Sort.Methodology, b.Line.Sort.Methodology)) != 0)
            {
                return c;
            }

            if ((c = a.Line.Sort.ColumnOrdinal.CompareTo(b.Line.Sort.ColumnOrdinal)) != 0)
            {
                return c;
            }

            if ((c = string.CompareOrdinal(a.Line.Sort.Output, b.Line.Sort.Output)) != 0)
            {
                return c;
            }

            if ((c = string.CompareOrdinal(a.Line.Sort.Substance, b.Line.Sort.Substance)) != 0)
            {
                return c;
            }

            return string.CompareOrdinal(a.Line.Id, b.Line.Id);
        }
    }

    /// <summary>Вихід у процесі зведення.</summary>
    private sealed class Line(
        int count, string id, int equipment, int? methodology, string output, int? column, int? substance, int? unit,
        (string Methodology, int ColumnOrdinal, string Output, string Substance) sort)
    {
        private readonly decimal?[] values = new decimal?[count];
        private int withoutColumn;

        public string Id => id;

        public int Equipment => equipment;

        public int? Unit => unit;

        public (string Methodology, int ColumnOrdinal, string Output, string Substance) Sort => sort;

        /// <summary>Кілька чисел одного виходу в місяці (кілька екземплярів-копій не розрізнено) — сумуються, як у накладенні.</summary>
        public void Add(int month, decimal value) => values[month] = (values[month] ?? 0m) + value;

        /// <summary>Names the months approved before the column was added.</summary>
        /// <param name="late">These months, a bit each.</param>
        /// <param name="isFormula">
        /// The number belongs to the column alone and is no part of such a month. A result of a methodology stays: it is a number of the run.
        /// </param>
        /// <param name="shownIn">The month that shows the number of the year instead; <c>null</c> - none.</param>
        public void WithoutColumnIn(int late, bool isFormula, int? shownIn)
        {
            withoutColumn = late;
            for (var m = 0; isFormula && m < count; m++)
            {
                if ((late & (1 << m)) == 0 || values[m] is not { } v)
                {
                    continue;
                }

                values[m] = null;
                if (shownIn is { } open)
                {
                    Add(open, v);
                }
            }
        }

        public CalculationYearRowDto ToDto(char[] noValue, bool additive)
        {
            var states = new char[count];
            decimal total = 0m;
            var included = 0;
            for (var m = 0; m < count; m++)
            {
                if (values[m] is { } v)
                {
                    states[m] = 'v';
                    total += v;
                    included++;
                }
                else
                {
                    states[m] = (withoutColumn & (1 << m)) != 0 ? WithoutColumn : noValue[m];
                }
            }

            return new CalculationYearRowDto(
                id, equipment, methodology, output, column, substance, unit, Array.ConvertAll(values, Trim), new string(states),
                additive && included > 0 ? Trim(total) : null, additive ? included : 0);
        }

        /// <summary>
        /// Без хвостових нулів масштабу <c>decimal(34,16)</c>: «2.5», а не «2.5000000000000000» — значення те саме (D-30
        /// рядком без втрати знаків), а відповідь у кілька разів менша.
        /// </summary>
        private static decimal? Trim(decimal? value) => value / 1.0000000000000000000000000000m;
    }
}
