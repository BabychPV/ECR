using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Після зміни періоду ставить перерахунок у ІНШІ періоди року, чиї формули читають змінені
/// колонки (<c>[Period:-N]</c>, <c>[Period:#k]</c>) — WW-03, закриття G2.
/// </summary>
/// <remarks>
/// <para>
/// ✎ L2 (recalc-latency): <see cref="FindReadersAsync"/> віддає читачів БЕЗ постановки — задача документа
/// (<c>FormulaRecalculationJob</c>) дописує їх у власний перелік періодів і обробляє в тому самому проході під
/// одним локом. <see cref="EnqueueReadersAsync"/> лишився для повного перерахунку року (<c>RecalculationJob</c>):
/// ціль тепер одна на документ, а період-читач стоїть у кожному елементі <c>cells</c> (<c>DirtyCell.PeriodKey</c>).
/// </para>
/// ⛔ Постановка — лише <see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/> на ціль
/// «документ × період-читач» (<see cref="FormulaRecalculationTarget.Of"/>): серія правок і
/// ланцюжок читачів зливаються в одну задачу періоду, а не множаться; <c>EnqueueExclusive</c>
/// витіснив би задачу, що виконується. Стеля — один запис у чергу на період-читач за прогін
/// (≤ 11 для місячного року).
/// <para>
/// ⛔ RS (копії аркушів): читачі шукаються за «таблиця × колонка» і не залежать від копії; «види» (оригінал, кожна
/// копія) розрізняє прогін періоду-читача (<c>RecalculationService.RecalculateFromOtherPeriodsAsync</c>): копія читає ту
/// саму копію іншого періоду, решта аркушів — оригінали. <see cref="MonthVersionsAsync"/> бере лише різні періоди,
/// тож копії його не спотворюють.
/// </para>
/// <para>
/// ⚠ Закриті періоди й періоди без стану не ставляться — «закриті автоматично не перераховуються
/// ніколи» (ТЗ 05-engines); подані аркуші відсікає сам запис прогону (<c>EnterSheetsAsync</c>).
/// Ланцюжок завершується сам: прогін-читач записує лише ЗМІНЕНЕ, а без змін далі нічого не ставиться.
/// </para>
/// </remarks>
public sealed class CrossPeriodFanOut(
    IRowStore rowStore,
    ITemplateVersionStore versions,
    IPeriodStore periods,
    IBackgroundJobScheduler jobs,
    EcrDbContext db,
    // Q-17: необов'язкові — прямі `new CrossPeriodFanOut(...)` у тестах їх не передають (правило власності вимкнено);
    // DI підставляє обидва, а роутер без прапора повертає «не застосовується».
    IMonthColumnRouter? router = null,
    IMetadataCache? metadata = null,
    IColumnRenameMap? columnRenames = null)
{
    /// <summary>
    /// Стеля довжини ланцюжка читачів. Місячний рік дає не більше 12 ланок у ациклічному графі;
    /// 24 лишає запас, а розбіжний цикл (`x = [Period:#2].x + 1` у парі періодів) зупиняється.
    /// </summary>
    public const int MaxHops = 24;

    private const int MonthsOfYear = 12;

    /// <summary>Ставить перерахунок у періоди-читачі.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="source">Період, у якому змінилися колонки.</param>
    /// <param name="changed">
    /// Змінені колонки цього періоду: пари «таблиця, колонка». Тип записано як <c>ValueTuple&lt;int, int&gt;</c>, а не
    /// кортежем у дужках: сторож <c>ForbiddenApiTests</c> читає сигнатури регексом до першої закривної дужки.
    /// </param>
    /// <param name="onlyEarlierReaders">
    /// Лише читачі РАНІШЕ за джерело: після повного перерахунку року за зростанням пізніші
    /// читачі вже пораховані від остаточного джерела, а ранні (<c>[Period:#k]</c> з k пізніше) — ні.
    /// </param>
    /// <param name="hops">Номер ланки ланцюжка (0 — перша постановка після правки/повного прогону).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="inputChanged">
    /// Q-17: підмножина <paramref name="changed"/> — колонки, змінені ВВЕДЕННЯМ (насіння правки), не похідні. Лише вони
    /// можуть бути стовпцями з чужим власником (прапор <c>Collection:MonthColumnRouting</c>); <c>null</c> — правило
    /// власності не застосовується.
    /// </param>
    /// <param name="readerPasses">The passes of reader months that led here (<see cref="ReaderPassHistory"/>).</param>
    /// <param name="yearVersions">What this job has read of <see cref="RecalculationSharedLoad.YearVersions"/>; <c>null</c> - it is asked.</param>
    /// <returns>Скільки періодів-читачів поставлено.</returns>
    public async Task<int> EnqueueReadersAsync(
        long documentId,
        PeriodKey source,
        IReadOnlyCollection<ValueTuple<int, int>> changed,
        bool onlyEarlierReaders,
        int hops,
        CancellationToken ct,
        IReadOnlyCollection<ValueTuple<int, int>>? inputChanged = null,
        int[]? readerPasses = null,
        Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>>? yearVersions = null)
    {
        var found = await FindReadersAsync(
                documentId, source, changed, onlyEarlierReaders, hops, ct, inputChanged, shared: null, yearVersions)
            .ConfigureAwait(false);

        var enqueued = 0;
        foreach (var (readerKey, sources) in found)
        {
            // Елемент масиву `cells` — «джерело зміни», а не адреса комірки: `RowId = 0` його відрізняє,
            // а злиття задач (`JobPayloadMerge`) об'єднує масив і прибирає повтори. L2: задача одна на документ,
            // тож період-читач стоїть у кожному елементі (`PeriodKey`), а не лише в тілі.
            var cells = sources
                .Select(s => new DirtyCell(
                    0, s.ColumnDefId, s.TableDefId, s.SourceSequence, hops,
                    OwnerInput: s.OwnerInput ? true : null, PeriodKey: readerKey.Value, ReaderPasses: readerPasses))
                .ToList();

            await jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                    FormulaRecalculationTarget.Of(documentId, readerKey.Value, createdByUserId: null),
                    new { DocumentId = documentId, TableInstanceId = 0L, PeriodKey = readerKey.Value, Cells = cells },
                    ct)
                .ConfigureAwait(false);
            enqueued++;
        }

        return enqueued;
    }

    /// <summary>
    /// D-8: ставить у чергу період-читач із ВЖЕ знайденими джерелами — задача документа, що відкладається, не може
    /// віддати їх у власний payload (повтор бачить лише насіння). Той самий формат елемента, що
    /// <see cref="EnqueueReadersAsync"/>.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="reader">Період-читач.</param>
    /// <param name="sources">Джерела зміни, які він має врахувати.</param>
    /// <param name="hops">Номер ланки ланцюжка.</param>
    /// <param name="ofEdit">The sources come from an edit (<see cref="DirtyCell.OfEdit"/>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="readerPasses">The passes of reader months that led here (<see cref="ReaderPassHistory"/>).</param>
    public async Task EnqueueSourcesAsync(
        long documentId, PeriodKey reader, IReadOnlyCollection<CrossPeriodSource> sources, int hops, bool ofEdit, CancellationToken ct,
        int[]? readerPasses = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return;
        }

        var cells = sources
            .Select(s => new DirtyCell(
                0, s.ColumnDefId, s.TableDefId, s.SourceSequence, hops,
                OwnerInput: s.OwnerInput ? true : null, PeriodKey: reader.Value, OfEdit: ofEdit ? true : null,
                ReaderPasses: readerPasses))
            .ToList();

        await jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                FormulaRecalculationTarget.Of(documentId, reader.Value, createdByUserId: null),
                new { DocumentId = documentId, TableInstanceId = 0L, PeriodKey = reader.Value, Cells = cells },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// fx-year-needs-no-second-press: the formulas of a recalculation changed numbers that the methodologies of <paramref name="readers"/> have
    /// read before: each of these months gets the pass that reads them again. Nothing else would, only the job of an edit asks for one.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="changed">Month the formulas wrote.</param>
    /// <param name="readers">Months that were marked, with an open sheet, and the passes that led to each (<see cref="ReaderPassHistory"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The months that stay out of date, because they read each other in a circle.</returns>
    internal async Task<IReadOnlyList<int>> EnqueueReaderPassesAsync(
        long documentId, int changed, IReadOnlyDictionary<int, int[]?> readers, CancellationToken ct)
    {
        if (readers.Count == 0)
        {
            return [];
        }

        var inCircle = new List<int>();
        var states = await periods.FindPeriodStatesAsync(documentId, [.. readers.Keys], ct).ConfigureAwait(false);
        var window = await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        foreach (var reader in ReaderPassHistory.InOrder(readers.Keys, changed))
        {
            if (states.GetValueOrDefault(reader) is not { } state
                || Ecr.Application.Calculations.RecalculationWritePolicy.Check(window, state, hasSubmittedSheets: false)
                != Ecr.Application.Calculations.RecalculationWriteDenial.None)
            {
                continue; // The pass would only be refused; the mark stands.
            }

            if (!ReaderPassHistory.Allows(readers[reader], reader))
            {
                inCircle.Add(reader);
                continue;
            }

            await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                    Ecr.Application.Documents.RecalculateDocumentHandler.TargetOf(documentId, new PeriodKey(reader)),
                    new RecalculationRequest(
                        ProjectId: 0, documentId, reader, TriggeredByUserId: null, ForeignOwnerPass: true,
                        ReaderPasses: ReaderPassHistory.With(readers[reader], reader)),
                    ct)
                .ConfigureAwait(false);
        }

        return inCircle;
    }

    /// <summary>
    /// L2: ті самі читачі, що їх ставить <see cref="EnqueueReadersAsync"/>, але БЕЗ постановки — задача документа
    /// дописує їх у власний перелік періодів і обробляє в тому самому проході.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="source">Період, у якому змінилися колонки.</param>
    /// <param name="changed">Змінені колонки періоду-джерела (див. <see cref="EnqueueReadersAsync"/>).</param>
    /// <param name="onlyEarlierReaders">Лише читачі раніше за джерело.</param>
    /// <param name="hops">Номер ланки ланцюжка; понад <see cref="MaxHops"/> читачів немає.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="inputChanged">Підмножина <paramref name="changed"/> — введені (не похідні) колонки (Q-17).</param>
    /// <param name="shared">Спільні читання проходу (екземпляри/залежності); <c>null</c> — читати напряму.</param>
    /// <param name="yearVersions">As in <see cref="EnqueueReadersAsync"/>, for a job without <paramref name="shared"/>.</param>
    /// <returns>Періоди-читачі за зростанням і «джерела зміни», які кожен з них має врахувати.</returns>
    public async Task<IReadOnlyList<(PeriodKey Reader, IReadOnlyList<CrossPeriodSource> Sources)>> FindReadersAsync(
        long documentId,
        PeriodKey source,
        IReadOnlyCollection<ValueTuple<int, int>> changed,
        bool onlyEarlierReaders,
        int hops,
        CancellationToken ct,
        IReadOnlyCollection<ValueTuple<int, int>>? inputChanged = null,
        RecalculationSharedLoad? shared = null,
        Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>>? yearVersions = null)
    {
        ArgumentNullException.ThrowIfNull(changed);

        var result = new List<(PeriodKey Reader, IReadOnlyList<CrossPeriodSource> Sources)>();
        if (changed.Count == 0 || hops > MaxHops)
        {
            return result;
        }

        var instances = await InstancesAsync(shared, documentId, source, ct).ConfigureAwait(false);
        router?.RememberUnrouted(instances);
        var readers = new SortedSet<int>();
        var sources = new ReaderSources(source, [.. instances.Select(t => t.TemplateVersionId).Distinct()], [.. changed], [.. inputChanged ?? []]);

        IReadOnlyList<(int Sequence, int TemplateVersionId)>? months = null;
        IReadOnlyCollection<int>? neverOpened = null;
        foreach (var versionId in sources.Versions)
        {
            await AddReadersOfVersionAsync(versionId).ConfigureAwait(false);
        }

        // The months of a year may stand on several versions, and a formula over months may be in one of them only. The months are asked when a formula
        // reads across them; without one, only when the scale of the project says that the year has another version.
        if (metadata is not null
            && (months is not null
                || !await IsYearOnAsync(documentId, source, sources.Versions, shared?.YearVersions ?? yearVersions, ct).ConfigureAwait(false)))
        {
            months ??= await MonthVersionsAsync(shared, documentId, source.Year, ct).ConfigureAwait(false);
            foreach (var versionId in months.Select(m => m.TemplateVersionId).Distinct().Except(sources.Versions).ToList())
            {
                await AddReadersOfVersionAsync(versionId).ConfigureAwait(false);
            }
        }

        async Task AddReadersOfVersionAsync(int versionId)
        {
            var read = await OfVersionAsync(documentId, sources, versionId, shared, ct).ConfigureAwait(false);
            if (read.Columns.Count == 0)
            {
                return;
            }

            months ??= await MonthVersionsAsync(shared, documentId, source.Year, ct).ConfigureAwait(false);
            var existing = months
                .Where(m => sources.Versions.Contains(versionId) || m.TemplateVersionId == versionId)
                .Select(m => m.Sequence)
                .ToHashSet();

            // F441: the tables of a month are created when somebody opens it. A month nobody has opened reads the change too; left out here, it stayed
            // empty, without a mark, until a person recalculated it on its own page.
            if (metadata is not null && sources.Versions.Contains(versionId) && months.Select(m => m.Sequence).Distinct().Count() < MonthsOfYear)
            {
                neverOpened ??= await NeverOpenedAsync(shared, documentId, source.Year, ct).ConfigureAwait(false);
                existing.UnionWith(neverOpened);
            }

            readers.UnionWith(CrossPeriodReaders.ReaderSequences(read.Dependencies, read.Relevant, read.Routed, source.Sequence, existing));
            foreach (var (_, writer) in read.Summed)
            {
                readers.UnionWith(existing.Where(month => month != source.Sequence && (writer is null || writer == month)));
            }
        }

        foreach (var reader in readers)
        {
            if (onlyEarlierReaders && reader > source.Sequence)
            {
                continue;
            }

            var readerKey = PeriodKey.Create(source.Year, reader);
            var state = await periods.FindPeriodStateAsync(documentId, readerKey.Value, ct).ConfigureAwait(false);

            // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 1 і 5): читач у місяці, закритому для
            // вводу, рахується ЦІЛИМ, доки відкрите вікно проєкту; поза вікном закритий читач — ні. Виняток «закритий якір
            // річної розкладки — лише не-місячні цілі» (B58/B24) прибрано. Вікно — з пам'яті сховища (після стану, без запиту).
            if (state is not { } readerState
                || Ecr.Application.Calculations.RecalculationWritePolicy.Check(
                    await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false), readerState,
                    hasSubmittedSheets: false)
                != Ecr.Application.Calculations.RecalculationWriteDenial.None)
            {
                continue;
            }

            // ✎ D-575: формули не відкритого періоду не обчислюються (прогін повернув би 0) — читача не будимо. Зайвий
            // запит — лише для Scheduled (стан чернетки — так само Scheduled, але там D-575 не діє: її читач рахується).
            if (state == Ecr.Domain.Enums.PeriodState.Scheduled
                && (await periods.FindEvaluationStateAsync(documentId, readerKey.Value, ct).ConfigureAwait(false))
                    is { AwaitingOpen: true })
            {
                continue;
            }

            if (metadata is not null && neverOpened?.Contains(reader) == true)
            {
                // Its tables will be those of the month of the change. Nothing to calculate there - nothing is created.
                if (await SourcesWithWorkAsync(documentId, readerKey, sources, shared, ct, instances).ConfigureAwait(false) is null)
                {
                    continue;
                }

                await Ecr.Application.Documents.SheetNameRecalculation
                    .OpenMonthAsync(rowStore, metadata, jobs, documentId, readerKey, userId: null, ct)
                    .ConfigureAwait(false);
                shared?.ForgetMonth(documentId, readerKey);
            }

            // L1: не ставимо задачу, яка б повернулася з `written = 0` (порожні цілі в періоді-читачі).
            if (await SourcesWithWorkAsync(documentId, readerKey, sources, shared, ct).ConfigureAwait(false) is { } ofReader)
            {
                result.Add((readerKey, ofReader));
            }
        }

        return result;
    }

    private Task<IReadOnlyList<TableInstanceRef>> InstancesAsync(
        RecalculationSharedLoad? shared, long documentId, PeriodKey period, CancellationToken ct)
        => shared is null ? rowStore.GetTableInstancesAsync(documentId, period, ct) : shared.InstancesAsync(documentId, period, ct);

    private Task<IReadOnlyList<Ecr.Domain.Entities.Configuration.FormulaDependency>> DependenciesAsync(
        RecalculationSharedLoad? shared, int versionId, CancellationToken ct)
        => shared is null ? versions.ListFormulaDependenciesAsync(versionId, ct) : shared.DependenciesAsync(versionId, ct);

    /// <summary>
    /// L1: чи має період-читач хоч одну ціль для переданих змін — той самий відбір, що зробить задача
    /// (<see cref="CrossPeriodReaders.Targets"/> за залежностями ВЕРСІЇ ПЕРІОДУ-ЧИТАЧА), без плану й без запису.
    /// </summary>
    /// <remarks>
    /// ⛔ Помилитися можна лише в бік «так»: немає метаданих (<c>metadata is null</c>) — так; версія з активним
    /// Rollup/Check — так (<c>RecalculationService</c> йде далі й за порожніх цілей); у періоді немає екземплярів — ні
    /// (задача повернула б 0). Таблиця формули без екземпляра в періоді-читачі цілі не дає: сервіс її пропускає.
    /// <para>
    /// A month on another template version has its own ids of the same tables and columns, and its formulas are looked up by them: it gets the changed
    /// columns with those ids. A column it has no counterpart of is read by none of its formulas.
    /// </para>
    /// </remarks>
    /// <returns>The changed columns by the ids of the month that reads them; <c>null</c> - nothing to calculate there.</returns>
    private async Task<IReadOnlyList<CrossPeriodSource>?> SourcesWithWorkAsync(
        long documentId,
        PeriodKey reader,
        ReaderSources changed,
        RecalculationSharedLoad? shared,
        CancellationToken ct,
        IReadOnlyList<TableInstanceRef>? expected = null)
    {
        if (metadata is null)
        {
            // Every month counts as one on the version of the change.
            return [.. changed.OfVersions.Values.SelectMany(v => v.Columns).Distinct()];
        }

        var found = new List<CrossPeriodSource>();
        var hasWork = false;
        var instances = expected ?? await InstancesAsync(shared, documentId, reader, ct).ConfigureAwait(false);
        foreach (var group in instances.GroupBy(i => i.TemplateVersionId))
        {
            var snapshot = await metadata.GetAsync(group.Key, ct).ConfigureAwait(false);
            var sources = (await OfVersionAsync(documentId, changed, group.Key, shared, ct).ConfigureAwait(false)).Columns;
            found.AddRange(sources.Except(found).ToList());
            if (hasWork || snapshot.HasActiveRollupOrCheck)
            {
                hasWork = true;
                continue;
            }

            var dependencies = await DependenciesAsync(shared, group.Key, ct).ConfigureAwait(false);
            var elsewhere = instances.Any(i => i.SheetCopyId is not null)
                ? null // A copy of a sheet has no owners: each of its months calculates the whole table.
                : await WrittenElsewhereAsync(documentId, changed.Month, snapshot, reader, ct).ConfigureAwait(false);
            var liveFormulaTables = snapshot.Sheets
                .SelectMany(s => s.Tables)
                .SelectMany(t => t.Formulas
                    .Where(f => !f.IsDeleted && !(f.Scope != FormulaScope.Row && f.ColumnDefId is { } column && elsewhere?.Contains(column) == true))
                    .Select(f => (Formula: f.Id, Table: t.Id)))
                .GroupBy(p => p.Formula)
                .ToDictionary(g => g.Key, g => g.First().Table);
            var presentTables = group.Select(i => i.TableDefId).ToHashSet();

            hasWork = CrossPeriodReaders.HasTargets(dependencies, sources, reader.Sequence, liveFormulaTables, presentTables);
        }

        return hasWork && found.Count > 0 ? found : null;
    }

    /// <summary>
    /// I18: the calculated columns that another month of the year writes. A formula of such a column is no work for this month: the job leaves it out
    /// (<c>RecalculationService</c>, <c>ownedElsewhere</c>). What this month calculates from that number is asked for by the month that writes it, when the
    /// number has changed. Without this an edit of a month in a table of the year, where each month reads the one before, loaded all the other months.
    /// </summary>
    /// <remarks>No command of its own: the document and the calendar of the year are in the router already.</remarks>
    private async Task<HashSet<int>?> WrittenElsewhereAsync(
        long documentId, PeriodKey source, TemplateVersionSnapshot snapshot, PeriodKey reader, CancellationToken ct)
    {
        if (router is not { Enabled: true } || !router.RoutesComputedVersion(snapshot.TemplateVersionId)
            || await router.GetDocumentAsync(documentId, source, ct).ConfigureAwait(false) is not { } document)
        {
            return null;
        }

        var ofVersion = document with { TemplateVersionId = snapshot.TemplateVersionId };
        var result = new HashSet<int>();
        foreach (var table in snapshot.Sheets.SelectMany(s => s.Tables).Where(router.AppliesToTable))
        {
            var foreign = await router.ForeignColumnsAsync(ofVersion, table, reader, ct).ConfigureAwait(false);
            result.UnionWith(foreign.Where(f => f.OwnerComputes).Select(f => f.Column.Id));
        }

        return result;
    }

    /// <summary>What a version of the template reads of the change across months; worked out once, however many months stand on it.</summary>
    private async Task<ReadByVersion> OfVersionAsync(
        long documentId, ReaderSources sources, int versionId, RecalculationSharedLoad? shared, CancellationToken ct)
    {
        if (sources.OfVersions.TryGetValue(versionId, out var known))
        {
            return known;
        }

        var (changed, inputChanged) = sources.Versions.Contains(versionId)
            ? (sources.Changed, sources.InputChanged)
            : await ByIdsOfAsync(documentId, sources, versionId, ct).ConfigureAwait(false);
        if (changed.Count == 0)
        {
            return sources.OfVersions[versionId] = new ReadByVersion([], [], [], [], []);
        }

        var month = sources.Month;
        var dependencies = await DependenciesAsync(shared, versionId, ct).ConfigureAwait(false);
        var relevant = CrossPeriodReaders.ReadAcrossPeriods(dependencies, changed);
        var inputs = await RoutedInputsAsync(documentId, month, versionId, inputChanged, changed, ct).ConfigureAwait(false);
        var routed = CrossPeriodReaders.ReadsRoutedInput(dependencies, inputs);
        var summed = await SummedInputsAsync(documentId, month, versionId, inputs, ct).ConfigureAwait(false);

        return sources.OfVersions[versionId] = new ReadByVersion(
            dependencies, relevant, routed, summed,
            [
                .. relevant
                    .Distinct()
                    .OrderBy(c => c.TableDefId).ThenBy(c => c.ColumnDefId)
                    .Select(c => new CrossPeriodSource(month.Sequence, c.TableDefId, c.ColumnDefId)),
                .. routed.Concat(summed.Select(s => s.Input))
                    .Distinct()
                    .OrderBy(c => c.TableDefId).ThenBy(c => c.ColumnDefId)
                    .Select(c => new CrossPeriodSource(month.Sequence, c.TableDefId, c.ColumnDefId, OwnerInput: true)),
            ]);
    }

    /// <summary>The changed columns by the ids of another template version; those it doesn't have are left out.</summary>
    private async Task<(List<(int TableDefId, int ColumnDefId)> Changed, List<(int TableDefId, int ColumnDefId)> InputChanged)> ByIdsOfAsync(
        long documentId, ReaderSources sources, int versionId, CancellationToken ct)
    {
        sources.Renames ??= await VersionCounterpart.RenamesAsync(columnRenames, documentId, ct).ConfigureAwait(false);
        var renames = sources.Renames.Value;
        var version = await metadata!.GetAsync(versionId, ct).ConfigureAwait(false);
        var counterparts = new List<(int TableDefId, VersionCounterpart Of)>();
        foreach (var from in sources.Versions)
        {
            var snapshot = await metadata.GetAsync(from, ct).ConfigureAwait(false);
            foreach (var tableDefId in sources.Changed.Concat(sources.InputChanged).Select(c => c.TableDefId).Distinct())
            {
                if (VersionCounterpart.Of(snapshot, tableDefId, version, renames) is { } counterpart)
                {
                    counterparts.Add((tableDefId, counterpart));
                }
            }
        }

        List<(int TableDefId, int ColumnDefId)> Translated(List<(int TableDefId, int ColumnDefId)> columns)
            =>
            [
                .. columns.SelectMany(c => counterparts
                    .Where(p => p.TableDefId == c.TableDefId && p.Of.Columns.ContainsKey(c.ColumnDefId))
                    .Select(p => (p.Of.TableDefId, p.Of.Columns[c.ColumnDefId]))),
            ];

        return (Translated(sources.Changed), Translated(sources.InputChanged));
    }

    /// <summary>What changed in a month, for the months that read it.</summary>
    /// <param name="Month">The month.</param>
    /// <param name="Versions">Its template versions; the columns have their ids.</param>
    /// <param name="Changed">The changed columns.</param>
    /// <param name="InputChanged">Those of them that were typed in.</param>
    private sealed record ReaderSources(
        PeriodKey Month, IReadOnlyList<int> Versions, List<(int TableDefId, int ColumnDefId)> Changed,
        List<(int TableDefId, int ColumnDefId)> InputChanged)
    {
        /// <summary>What each version reads of it.</summary>
        public Dictionary<int, ReadByVersion> OfVersions { get; } = [];

        /// <summary>The kept renames; read when the first month on another version comes.</summary>
        public (IReadOnlyDictionary<int, int> Forward, IReadOnlyDictionary<int, int> Backward)? Renames { get; set; }
    }

    /// <summary>What the formulas of one version read of a change across months, by the ids of that version.</summary>
    /// <param name="Dependencies">What its formulas read.</param>
    /// <param name="Relevant">Changed columns that a formula reads in another month.</param>
    /// <param name="Routed">Changed columns that every month of the year reads.</param>
    /// <param name="Summed">Changed columns of a relation, with the month that writes its number.</param>
    /// <param name="Columns">All of them, for the job of the month.</param>
    private sealed record ReadByVersion(
        IReadOnlyList<Ecr.Domain.Entities.Configuration.FormulaDependency> Dependencies,
        List<(int TableDefId, int ColumnDefId)> Relevant,
        List<(int TableDefId, int ColumnDefId, int? MonthNumber)> Routed,
        List<((int TableDefId, int ColumnDefId, int? MonthNumber) Input, int? Writer)> Summed,
        IReadOnlyList<CrossPeriodSource> Columns);

    /// <summary>
    /// Q-17: з насіння правки — введені (не похідні) стовпці таблиць «місяці в колонках» місячного проєкту, чиї
    /// значення живуть в екземплярі-власнику й читаються з усіх екземплярів року. Прапор вимкнено, проєкт не
    /// <c>Monthly</c> або таблиця поза маршрутизацією — порожньо (поведінка не змінюється).
    /// </summary>
    /// <remarks>
    /// ✎ LAND-YEAR L1: у версії YearWithMonthColumns (<see cref="IMonthColumnRouter.RoutesComputedVersion"/>) обчислювані
    /// стовпці теж мають власника (C_Mm — період m, не-місячні — якір), і їхні значення читаються з усіх екземплярів
    /// року. Тому ЗМІНЕНІ обчислювані стовпці (<paramref name="changed"/>, похідні прогону) — такий самий «вхід
    /// власника»: формула іншого періоду, що читає C_M09 (наприклад, підсумок року в якорі), перераховується. Поза
    /// річною розкладкою — без змін і без нових звернень до бази (перевірка — реєстр у пам'яті).
    /// </remarks>
    private async Task<List<(int TableDefId, int ColumnDefId, int? MonthNumber)>> RoutedInputsAsync(
        long documentId,
        PeriodKey period,
        int templateVersionId,
        IReadOnlyCollection<ValueTuple<int, int>>? inputChanged,
        List<(int TableDefId, int ColumnDefId)> changed,
        CancellationToken ct)
    {
        var result = new List<(int TableDefId, int ColumnDefId, int? MonthNumber)>();
        var computedRouted = router is not null && router.RoutesComputedVersion(templateVersionId) && changed.Count > 0;
        if ((inputChanged is not { Count: > 0 } && !computedRouted) || router is not { Enabled: true } || metadata is null
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is null)
        {
            return result;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var tables = snapshot.Sheets
            .Where(s => !s.IsDeleted)
            .SelectMany(s => s.Tables)
            .GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var (tableDefId, columnDefId) in inputChanged ?? [])
        {
            if (!tables.TryGetValue(tableDefId, out var table) || !router.AppliesToTable(table))
            {
                continue;
            }

            var column = table.Columns.FirstOrDefault(c => c.Id == columnDefId);
            if (column is null || column.IsDeleted || column.IsComputed)
            {
                continue;
            }

            result.Add((tableDefId, columnDefId, column.IsMonthColumn ? column.MonthNumber : null));
        }

        if (computedRouted)
        {
            foreach (var (tableDefId, columnDefId) in changed)
            {
                if (!tables.TryGetValue(tableDefId, out var table) || !router.AppliesToTable(table))
                {
                    continue;
                }

                var column = table.Columns.FirstOrDefault(c => c.Id == columnDefId);
                if (column is { IsDeleted: false }
                    && (column.IsComputed || FormulaOutputs.ColumnsOf(table).Contains(columnDefId)))
                {
                    result.Add((tableDefId, columnDefId, column.IsMonthColumn ? column.MonthNumber : null));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The changed columns that an active Rollup reads, and the month that writes its number: no dependency of a formula knows about it.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month with the change.</param>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="inputs">The changed columns that every month of the year reads (<see cref="RoutedInputsAsync"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A column and the month; without a month every month has a number of its own.</returns>
    /// <remarks>One read of the relations, and only for a version that has some and a change that other months read.</remarks>
    private async Task<List<((int TableDefId, int ColumnDefId, int? MonthNumber) Input, int? Writer)>> SummedInputsAsync(
        long documentId, PeriodKey period, int templateVersionId,
        List<(int TableDefId, int ColumnDefId, int? MonthNumber)> inputs, CancellationToken ct)
    {
        var result = new List<((int TableDefId, int ColumnDefId, int? MonthNumber) Input, int? Writer)>();
        if (inputs.Count == 0 || router is null || metadata is null)
        {
            return result;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        if (!snapshot.HasActiveRollupOrCheck
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return result;
        }

        var tables = snapshot.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        foreach (var relation in await versions.ListTableRelationsAsync(templateVersionId, ct).ConfigureAwait(false))
        {
            if (!relation.IsActive || relation.RelationKind != TableRelationKind.Rollup
                || RelationSpecParser.ParseRollup(relation.MapJson) is not { IsOk: true, Value: { } spec }
                || RelationSpecParser.ParseMatch(relation.MatchJson) is not { IsOk: true, Value: { } match }
                || !tables.TryGetValue(relation.TargetTableDefId, out var target)
                || target.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == spec.TargetColumn) is not { } column)
            {
                continue;
            }

            var read = inputs.FindAll(i => i.TableDefId == relation.SourceTableDefId
                                           && snapshot.ColumnsById.TryGetValue(i.ColumnDefId, out var changed)
                                           && (changed.Code == spec.SourceColumn || match.Keys.Any(k => k.Source == changed.Code)));
            if (read.Count == 0)
            {
                continue;
            }

            int? writer = router.AppliesToTable(target)
                ? (await router.OwnerPeriodAsync(document, target, column, period, ct).ConfigureAwait(false)).Sequence
                : null;
            result.AddRange(read.Select(i => (i, writer)));
        }

        return result;
    }

    /// <summary>The whole year stands on the one version the month with the change has: one small command, whatever the document holds.</summary>
    /// <remarks>
    /// ⛔ Asked once by a job (<see cref="RecalculationSharedLoad.YearVersions"/>) and never kept longer: a move writes the scale of the project in the transaction of
    /// the tables, but it runs in another process than the jobs. With a scale kept for some seconds a change of a month took the year for one version, a formula over months of the new version got no job, and
    /// nothing marked its number later.
    /// </remarks>
    private async Task<bool> IsYearOnAsync(
        long documentId, PeriodKey source, IReadOnlyList<int> versionsOfMonth,
        Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>>? known, CancellationToken ct)
    {
        if (versionsOfMonth.Count != 1)
        {
            return false;
        }

        if (known?.TryGetValue((documentId, source.Year), out var ofYear) != true || ofYear is null)
        {
            ofYear = await VersionsOfYearAsync(documentId, source.Year, ct).ConfigureAwait(false);
            if (known is not null)
            {
                known[(documentId, source.Year)] = ofYear;
            }
        }

        return ofYear.Count == 1 && ofYear[0] == versionsOfMonth[0];
    }

    private async Task<IReadOnlyList<int?>> VersionsOfYearAsync(long documentId, int year, CancellationToken ct)
    {
        var (first, last) = ((year * 100) + 1, (year * 100) + 99);
        return await db.Database
            .SqlQuery<int?>($"""
                SELECT january.VersionId AS Value
                  FROM doc.Document AS d
                 CROSS APPLY (SELECT CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, {first})
                                          ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, {first}) END AS VersionId) AS january
                 WHERE d.Id = {documentId}
                UNION
                SELECT later.TemplateVersionId
                  FROM doc.Document AS d
                 CROSS APPLY (SELECT CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, {first})
                                          ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, {first}) END AS VersionId) AS january
                  JOIN cfg.TemplateVersion AS v ON v.Id = january.VersionId
                  JOIN doc.ProjectTemplateVersion AS later
                    ON later.ProjectId = d.ProjectId AND later.TemplateId = v.TemplateId AND later.FromPeriodKey > {first} AND later.FromPeriodKey <= {last}
                 WHERE d.Id = {documentId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>The months of the year nobody has opened, kept with the pass until one of them is opened.</summary>
    private async Task<IReadOnlyCollection<int>> NeverOpenedAsync(
        RecalculationSharedLoad? shared, long documentId, int year, CancellationToken ct)
    {
        if (shared?.NeverOpened.TryGetValue((documentId, year), out var known) == true)
        {
            return known;
        }

        IReadOnlyCollection<int> months =
            [.. (await MonthsOfDocument.NeverOpenedAsync(db, documentId, year, ct).ConfigureAwait(false)).Select(key => key % 100)];
        if (shared is not null)
        {
            shared.NeverOpened[(documentId, year)] = months;
        }

        return months;
    }

    /// <summary>
    /// The months of the year with tables of the document, each with the versions it stands on: one command, kept for the pass.
    /// </summary>
    private async Task<IReadOnlyList<(int Sequence, int TemplateVersionId)>> MonthVersionsAsync(
        RecalculationSharedLoad? shared, long documentId, int year, CancellationToken ct)
    {
        if (shared?.MonthVersions.TryGetValue((documentId, year), out var known) == true)
        {
            return known;
        }

        var rows = await MonthsOfDocument.ReadAsync(db, documentId, year, ct).ConfigureAwait(false);
        IReadOnlyList<(int Sequence, int TemplateVersionId)> months = [.. rows.Select(r => (r.PeriodKey % 100, r.TemplateVersionId))];
        if (shared is not null)
        {
            shared.MonthVersions[(documentId, year)] = months;
        }

        return months;
    }
}
