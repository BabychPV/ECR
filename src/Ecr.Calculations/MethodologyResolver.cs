using Ecr.Domain.Entities.Calculations;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;

namespace Ecr.Calculations;

/// <summary>
/// Підбирає версію методології, чинну на дату періоду, і зіставляє її з
/// рядками документа за правилами (ФВ-13.3).
/// </summary>
/// <param name="store">Конфігурація методологій.</param>
/// <param name="cells">Комірки документа.</param>
/// <param name="rows">Рядки й екземпляри таблиць.</param>
/// <param name="columnMapper">
/// C1: переклад Id колонок із правил на колонки версії шаблону документа. <c>null</c> — Id вважаються локальними
/// (лише прямий конструктор у тестах; контейнер передає завжди).
/// </param>
/// <param name="rowExclusion">
/// ✎ R3 F1: провайдер виключення рядків (D-425 для legacy-версій — «лише Running» для Land). <c>null</c> — фільтра немає
/// (прямий конструктор у тестах; контейнер передає завжди).
/// </param>
/// <param name="defaults">✎ C-5: дефолти колонок для незаповнених комірок; <c>null</c> — без них (тести).</param>
public sealed class MethodologyResolver(
    IMethodologyStore store,
    ICellStore cells,
    IRowStore rows,
    IColumnPathMapper? columnMapper = null,
    IRowExclusion? rowExclusion = null,
    Application.Recalculation.ColumnDefaultValues? defaults = null)
{
    /// <summary>Знаходить чинну версію методології на дату.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="onDate">Дата періоду, а не «сьогодні» (ФВ-9.3).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Дескриптор чинної версії; <c>null</c> — методологія на цю дату ЩЕ НЕ
    /// ДІЄ (усі опубліковані версії починаються пізніше).
    /// </returns>
    /// <exception cref="DomainException">
    /// Немає жодної опублікованої версії взагалі — <c>ECR-CALC-0422</c>.
    /// </exception>
    /// <remarks>
    /// ⛔ F-04 (четвертий раунд UX), рішення: період РАНІШЕ за першу чинну
    /// версію — не помилка, а «методологія тут не застосовується». Доти він
    /// валив ВЕСЬ перерахунок документа («Методологія 2 не має версії, чинної на
    /// 2025-12-31»), разом із методологіями, які для цього періоду чинні, і
    /// разом із формулами шаблону — тобто один новий метод робив неможливим
    /// перерахунок кожного історичного періоду. Чинна на дату версія —
    /// властивість ЧАСУ (ФВ-9.3): методологія, запроваджена з 2026-01-01, для
    /// грудня 2025 просто ще не існувала, і правильний результат там —
    /// відсутність числа, а не відмова. Оркестратор уже пропускає <c>null</c>
    /// (<c>CalculationOrchestrator.RunAsync</c>), а сітка показує порожню
    /// комірку, не нуль (D-69: результат читається за посиланням).
    ///
    /// ⚠ Методологія, прив'язана до таблиці, але без ЖОДНОЇ опублікованої
    /// версії, — інше: це незавершена конфігурація, і мовчазний пропуск сховав
    /// би її назавжди. Там відмова лишається, але англійським текстом і з
    /// ключем (текст винятку потрапляє в журнал задачі як є).
    /// </remarks>
    public async Task<MethodologyDescriptor?> ResolveVersionAsync(
        int methodologyId, DateOnly onDate, CancellationToken ct)
    {
        var resolution = await ResolveBindingVersionAsync(methodologyId, onDate, ct).ConfigureAwait(false);

        if (resolution.NoPublishedVersion)
        {
            throw NoPublishedVersion(methodologyId);
        }

        return resolution.Descriptor;
    }

    /// <summary>
    /// Те саме, що <see cref="ResolveVersionAsync"/>, але методологію БЕЗ жодної опублікованої версії
    /// не відмовляє, а позначає прапором — для перерахунку документа (G14).
    /// </summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="onDate">Дата періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Дескриптор чинної версії; <c>Descriptor = null</c> і <c>NoPublishedVersion = false</c> — ще не діє;
    /// <c>NoPublishedVersion = true</c> — публікацій немає взагалі.
    /// </returns>
    /// <remarks>
    /// ⛔ G14: одна привʼязана неопублікована методологія валила ВЕСЬ прогін (<c>ECR-CALC-0422</c>) разом
    /// з опублікованими методологіями тієї ж таблиці — на шаблоні Land (десятки привʼязок) це робило
    /// неможливим перерахунок, доки вручну не зніме кожну чернетку. Тепер оркестратор пропускає таку
    /// привʼязку й називає її в повідомленні задачі (<c>jobs.recalcMethodologyUnpublished</c>), решта
    /// рахується. Публікаційна перевірка (D-R2) лишається відмовою — там це помилка конфігурації шаблону.
    /// </remarks>
    public async Task<VersionResolution> ResolveBindingVersionAsync(
        int methodologyId, DateOnly onDate, CancellationToken ct)
    {
        var versions = await store.GetPublishedVersionsAsync(methodologyId, ct).ConfigureAwait(false);
        return Resolve(methodologyId, versions, onDate);
    }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 5): <see cref="ResolveBindingVersionAsync"/> для всіх методологій прогону — опубліковані
    /// версії одним запитом (<see cref="IMethodologyStore.GetPublishedVersionsOfAsync"/>), а не запитом на кожну прив'язку.
    /// Правило вибору те саме. Методологію, якої в пакетній відповіді немає, ще раз питають поштучно — відповідь «публікацій
    /// немає» (G14) тоді та сама, що й доти.
    /// </summary>
    /// <param name="methodologyIds">Методології прив'язок (повтори допустимі).</param>
    /// <param name="onDate">Дата періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Методологія → результат вибору версії.</returns>
    public async Task<IReadOnlyDictionary<int, VersionResolution>> ResolveBindingVersionsAsync(
        IReadOnlyCollection<int> methodologyIds, DateOnly onDate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        var ids = methodologyIds.Distinct().ToList();
        var result = new Dictionary<int, VersionResolution>(ids.Count);
        if (ids.Count == 0)
        {
            return result;
        }

        var batch = ids.Count == 1
            ? []
            : await store.GetPublishedVersionsOfAsync(ids, ct).ConfigureAwait(false) ?? [];
        var byMethodology = batch
            .GroupBy(v => v.MethodologyId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<MethodologyVersion>)[.. g]);
        foreach (var id in ids)
        {
            var versions = byMethodology.TryGetValue(id, out var found)
                ? found
                : await store.GetPublishedVersionsAsync(id, ct).ConfigureAwait(false);
            result[id] = Resolve(id, versions, onDate);
        }

        return result;
    }

    /// <summary>Чинна на дату версія серед опублікованих (спільне правило поштучного й пакетного шляху).</summary>
    private static VersionResolution Resolve(int methodologyId, IReadOnlyList<MethodologyVersion> versions, DateOnly onDate)
    {

        // ⛔ Правило вибору береться з домену
        // (`MethodologyVersionKey.Currency`), а не повторюється тут. Тут
        // стояло `OrderByDescending(v => v.EffectiveFrom).FirstOrDefault()`,
        // тобто за рівних дат відповідь визначав порядок рядків, який поверне
        // SQL Server, — рівно дефект чинної системи (`H-24d-4`), відтворений
        // у нашому коді. Правило: пізніша дата → старша версія → більший Id.
        var version = versions
            .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= onDate)
            .OrderByDescending(
                v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id),
                MethodologyVersionKey.Currency)
            .FirstOrDefault();

        // ⛔ Опублікованої версії немає ЗОВСІМ — помилка конфігурації:
        // методологію прив'язали до таблиці, але вона не має чим рахувати.
        if (!versions.Any(v => v.EffectiveFrom is not null))
        {
            return new VersionResolution(null, NoPublishedVersion: true);
        }

        // ⚠ F-04: версії є, але всі починаються ПІЗНІШЕ — на цю дату
        // методологія ще не діє, і цей період вона не рахує (див. remarks).
        if (version is null)
        {
            return new VersionResolution(null, NoPublishedVersion: false);
        }

        return new VersionResolution(
            new MethodologyDescriptor(
                methodologyId,
                version.Id,
                version.Version,
                version.Version,
                version.Level,
                version.NumericMode,
                version.CalendarMode,
                version.TraceLevel,
                version.Engine),
            NoPublishedVersion: false);
    }

    /// <summary>
    /// What a run asks before it calculates: the methodologies that record their steps (D-565) and what stands for the rows of a hidden owner (F400).
    /// </summary>
    /// <param name="documentId">Document of the run.</param>
    /// <param name="methodologyIds">Методології прогону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>The methodologies whose runs write <c>calc.CalculationStep</c>, and the rules of hidden owners; a store that has no switches gives them off.</returns>
    /// <remarks>Одне звернення на прогін, а не на прив'язку: прапор — властивість контейнера, однакова для всіх його версій.</remarks>
    public async Task<(IReadOnlySet<int> Traced, HiddenOwnerRules HiddenOwners)> RunSwitchesAsync(
        long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return (new HashSet<int>(), HiddenOwnerRules.Off);
        }

        if (store is IRunSwitchReader switches)
        {
            var read = await switches.ReadRunSwitchesAsync(documentId, methodologyIds, ct).ConfigureAwait(false);
            return (read.TracedMethodologies.ToHashSet(), read.HiddenOwners);
        }

        var traced = await store.GetTraceStepMethodologyIdsAsync(methodologyIds, ct).ConfigureAwait(false);
        return ((traced ?? []).ToHashSet(), HiddenOwnerRules.Off);
    }

    private static DomainException NoPublishedVersion(int methodologyId)
        => new(
            "ECR-CALC-0422",
            $"Methodology {methodologyId.ToString(System.Globalization.CultureInfo.InvariantCulture)} "
            + "is bound to a table but has no published version to calculate with.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.noPublishedVersion",
                ["methodologyId"] = methodologyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>Визначає, які рядки документа обробляє методологія.</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ключі рядків, що підпали під правила.</returns>
    /// <remarks>
    /// ⚠ <c>MatchJson</c> — **структурований** предикат, а не вираз. Діалект
    /// методологій посилань на комірки документів не має (02b §3.4), а третій
    /// діалект не створюється (D-92). Тому предикат обчислюється в пам'яті над
    /// значеннями рядка (Q-026).
    /// <para>
    /// Правила впорядковані за <c>Priority</c>, і **перший збіг виграє**
    /// (ФВ-13.4). Матриця покриття будується на тому самому механізмі: рядки,
    /// що не закрилися жодним правилом, — це те, що вона показує.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<string>> MatchRowsAsync(
        int methodologyVersionId, long tableInstanceId, CancellationToken ct)
    {
        var matches = await MatchRowsWithRulesAsync(methodologyVersionId, tableInstanceId, ct)
            .ConfigureAwait(false);

        return [.. matches.Select(m => m.RowKey)];
    }

    /// <summary>
    /// Те саме, але з <b>назвою правила</b>, яке рядок закрило.
    /// </summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Саме тут «перший збіг виграє» (<c>ФВ-13.4</c>) стає <b>видимим</b>.
    /// Доки метод повертав самі ключі рядків, правило-переможець ніде не
    /// з'являлося: порядок за <c>Priority</c> не міняв відповіді, і вимогу
    /// неможливо було ані перевірити, ані порушити. Тепер видно, ЯКЕ
    /// правило спрацювало, і це те, що показує матриця покриття
    /// (<c>ФВ-13.9</c>) і чого бракує в поясненні розрахунку.
    /// </remarks>
    /// <returns>Пари «рядок → код правила», що його закрило.</returns>
    public async Task<IReadOnlyList<RowRuleMatch>> MatchRowsWithRulesAsync(
        int methodologyVersionId, long tableInstanceId, CancellationToken ct)
    {
        var outcome = await MatchRowsDetailedAsync(methodologyVersionId, tableInstanceId, ct).ConfigureAwait(false);

        return outcome.Matches;
    }

    /// <summary>
    /// PSS-08: прочитане фазою методологій поточного виклику оркестратора, спільне для прив'язок і гілок;
    /// <c>null</c> — кожне читання йде в сховище (перегляд, матриця покриття, тести).
    /// </summary>
    /// <remarks>
    /// ⚠ Ставить оркестратор на екземпляр зі scope ГІЛКИ (Scoped: той самий екземпляр бачить і
    /// <see cref="ScriptRowSelector"/> цієї гілки) і лише на час виклику <c>RunAsync</c>.
    /// </remarks>
    internal MethodologyPhaseReadCache? PhaseReads { get; set; }

    /// <summary>Читає екземпляр таблиці, ключі його рядків і зріз комірок (з дефолтами колонок).</summary>
    /// <param name="tableInstanceId">Екземпляр таблиці документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ✎ PSS-08: з <see cref="PhaseReads"/> — раз на екземпляр за виклик оркестратора, а не раз на прив'язку (п'ять
    /// методологій на одній таблиці читали той самий зріз п'ять разів).
    /// </remarks>
    internal Task<TableRead> ReadTableAsync(long tableInstanceId, CancellationToken ct)
        => PhaseReads is { } reads
            ? reads.TableAsync(tableInstanceId, () => ReadTableCoreAsync(tableInstanceId, reads, ct))
            : ReadTableCoreAsync(tableInstanceId, reads: null, ct);

    /// <summary>
    /// ✎ calc-speedup-2 (P3a, DESIGN B3): зрізи екземплярів прив'язок виклику — ОДНИМ пакетним читанням сховища, а не
    /// по одному на екземпляр. Для таблиць «місяці в колонках» кожне поодиноке читання робило власні запити комірок
    /// власників (<c>MonthRoutedCellStore.OwnerCellsQuery</c>/<c>OwnerComputedCellsQuery</c>) — 83 екземпляри × 2
    /// запити × період; пакет робить їх раз на документ.
    /// </summary>
    /// <param name="tableInstanceIds">Екземпляри прив'язок виклику.</param>
    /// <param name="period">Період виклику оркестратора.</param>
    /// <param name="reads">Кеш виклику, куди кладуться зрізи.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки зрізів покладено в кеш.</returns>
    /// <remarks>
    /// <para>
    /// ⛔ Той самий зміст, що й поодинокі <c>ReadSliceAsync(id, period)</c>: пакет <c>ReadSlicesAsync(ids, period)</c> —
    /// та сама маршрутизація й той самий відбір за період (екземпляр іншого періоду в результат не потрапляє, як і з
    /// поодиноким читанням з чужим ключем). ✎ AC-5: екземпляр, якого в результаті немає, — це за контрактом
    /// <see cref="ICellStore.ReadSlicesAsync(IReadOnlyList{long}, PeriodKey, CancellationToken)"/> «жодної непорожньої
    /// комірки», тобто той самий порожній зріз, що дало б поодиноке читання; він теж кладеться в кеш (doc 96: 24
    /// прив'язані порожні екземпляри × 2 запити власників на період — поодинці, повз пакет).
    /// </para>
    /// <para>
    /// ⛔ MED-1: спершу ключі рядків усіх екземплярів, потім зрізи — як і поодинокий шлях. Рядок, закомічений між двома
    /// читаннями, у фазі не з'являється; у зворотному порядку він був би рядком без комірок (статус «порожній»).
    /// </para>
    /// <para>
    /// ⛔ MED-2, пам'ять: розмір порції — за ВЖЕ відомими рядками: рядки × <see cref="MaxCellsPerRow"/> ×
    /// <see cref="BatchCopies"/> (фізичний зріз, введені й обчислені комірки власників одночасно в пам'яті) не більше за
    /// решту бюджету. Таблицю, що сама не вміщається, прив'язка читає поодинці, як до пакета.
    /// </para>
    /// <para>
    /// ⛔ Свіжість: кеш виклику живе один виклик <c>RunAsync</c>, у якому <c>doc.CellValue</c> ніхто не пише
    /// (<see cref="MethodologyPhaseReadCache"/>); наступний виклик (після формул наступного періоду) читає знову.
    /// ✎ AC-7: оркестратор кличе це у ВЛАСНОМУ scope, а не в scope задачі: там може бути відкрита сесія власників
    /// (<see cref="IOwnerReadSession"/>), і пакет отримав би прочитане до запису.
    /// </para>
    /// </remarks>
    internal async Task<int> PrefetchSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey period, MethodologyPhaseReadCache reads, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        ArgumentNullException.ThrowIfNull(reads);

        // Одна таблиця — поодиноке читання не дорожче за пакет.
        if (tableInstanceIds.Count < 2)
        {
            return 0;
        }

        // F429: what the tables are, one command for all: a year of a large document asked 1,268 times.
        foreach (var instance in (await rows.ResolveTableInstancesAsync(tableInstanceIds, ct).ConfigureAwait(false)).Values)
        {
            reads.SeedInstance(instance);
        }

        var rowIds = await rows.GetRowIdsBatchAsync(tableInstanceIds, period, ct).ConfigureAwait(false);
        foreach (var id in tableInstanceIds)
        {
            // Контракт пакета: екземпляра немає в результаті — рядків у нього немає.
            reads.SeedRowIds(id, period, RowsOf(id));
        }

        var seeded = 0;
        var next = 0;
        while (next < tableInstanceIds.Count)
        {
            var chunk = new List<long>();
            var cost = 0L;
            for (; next < tableInstanceIds.Count && chunk.Count < PrefetchChunk; next++)
            {
                var bound = (long)RowsOf(tableInstanceIds[next]).Count * MaxCellsPerRow * BatchCopies;
                if (cost + bound > reads.RemainingCells)
                {
                    if (chunk.Count > 0)
                    {
                        break;
                    }

                    continue;   // сама більша за решту бюджету — прочитає прив'язка
                }

                chunk.Add(tableInstanceIds[next]);
                cost += bound;
            }

            if (chunk.Count == 0)
            {
                break;
            }

            var slices = await cells.ReadSlicesAsync(chunk, period, ct).ConfigureAwait(false);
            reads.NoteBatch(slices.Values.Sum(s => (long)s.Count) * BatchCopies);
            foreach (var id in chunk)
            {
                var slice = slices.TryGetValue(id, out var found) && found is not null ? found : [];
                if (reads.TrySeedSlice(id, period, slice))
                {
                    seeded++;
                }
            }
        }

        return seeded;

        IReadOnlyDictionary<string, long> RowsOf(long id)
            => rowIds.TryGetValue(id, out var found) && found is not null ? found : NoRows;
    }

    private static readonly IReadOnlyDictionary<string, long> NoRows = new Dictionary<string, long>();

    /// <summary>✎ MED-2: стеля комірок одного рядка — колонок у таблиці (найширша річна таблиця Land — 590).</summary>
    internal const int MaxCellsPerRow = 600;

    /// <summary>✎ MED-2: скільки копій комірки водночас у пам'яті під час пакета (зріз, введені й обчислені власників).</summary>
    internal const int BatchCopies = 3;

    /// <summary>✎ calc-speedup-2 AC-6: найбільше екземплярів в одній порції пакетного читання.</summary>
    internal const int PrefetchChunk = 64;

    private async Task<TableRead> ReadTableCoreAsync(long tableInstanceId, MethodologyPhaseReadCache? reads, CancellationToken ct)
    {
        var instance = reads is null
            ? await rows.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false)
            : await reads.InstanceAsync(tableInstanceId, () => rows.ResolveTableInstanceAsync(tableInstanceId, ct)).ConfigureAwait(false);
        var period = new PeriodKey(instance.PeriodKey);
        var rowIds = reads is null
            ? await rows.GetRowIdsAsync(tableInstanceId, period, ct).ConfigureAwait(false)
            : await reads.RowIdsAsync(tableInstanceId, period, () => rows.GetRowIdsAsync(tableInstanceId, period, ct)).ConfigureAwait(false);

        // O3c: період екземпляра вже відомий — ключ партиції замість пошуку по всіх.
        // ✎ PSS-08: сирий зріз (без дефолтів) — той самий запис кешу, що читає ScriptRuntime для колонок Calculated.
        var slice = reads is null
            ? await cells.ReadSliceAsync(tableInstanceId, period, ct).ConfigureAwait(false)
            : await reads.SliceAsync(tableInstanceId, period, () => cells.ReadSliceAsync(tableInstanceId, period, ct)).ConfigureAwait(false);

        // ✎ C-5 (рішення PO 11.11, 02b §6.3): правило бачить дефолт незаповненої комірки; той самий доповнений зріз іде
        // у входи (`Read` нижче → CalculationInputBuilder), тож зіставлення й аргументи не розходяться.
        if (defaults is not null)
        {
            slice = await InputDefaults.CompleteAsync(defaults, rows, reads, instance, slice, rowIds, ct).ConfigureAwait(false);
        }

        return new TableRead(instance, period, rowIds, slice);
    }

    /// <summary>
    /// Те саме, що <see cref="MatchRowsWithRulesAsync"/>, плюс <b>усі</b> живі рядки таблиці
    /// в порядку створення — щоб оркестратор міг назвати рядки, яким не підійшло жодне правило (L-4).
    /// </summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Збіги й ключі всіх рядків за зростанням <c>TableRow.Id</c>; ключів <c>null</c>, коли в версії
    /// немає жодного правила (рядки тоді не читаються, а «не підійшло правило» не має сенсу —
    /// про версію без правил кажуть <c>methodologies.noRules</c> і попередження публікації).
    /// </returns>
    public async Task<RowMatchOutcome> MatchRowsDetailedAsync(
        int methodologyVersionId, long tableInstanceId, CancellationToken ct)
    {
        // ✎ CALC-ENGINE-PERF (крок 5): правила опублікованої версії незмінні — у задачі перерахунку раз на версію.
        var rules = CalculationJobCache.Current is { } job
            ? await job.GetOrAddAsync("resolver|rules|" + methodologyVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    () => store.GetRulesAsync(methodologyVersionId, ct), ct)
                .ConfigureAwait(false)
            : await store.GetRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);
        if (rules.Count == 0)
        {
            return new RowMatchOutcome([], null);
        }

        // ✎ MS: читання екземпляра, рядків і зрізу (з дефолтами колонок) — спільне зі `ScriptRowSelector`.
        var table = await ReadTableAsync(tableInstanceId, ct).ConfigureAwait(false);
        var instance = table.Instance;
        var period = table.Period;
        var rowIds = table.RowIds;
        var slice = table.Slice;

        // ⛔ C1: ключі правил — Id колонок тієї версії шаблону, у якій правило писали; документ може бути на
        // клон-версії. Без перекладу правило на клоні не збігається ні з чим.
        var localized = await MethodologyKeyLocalizer
            .LocalizeAsync(columnMapper, instance.TemplateVersionId, rules, requiredInputs: null, ct)
            .ConfigureAwait(false);

        // Значення рядка: колонка → рядкове подання. Порівняння в предикаті
        // текстове навмисно — MatchJson описує коди довідників і ознаки, а не
        // числові діапазони.
        var byRow = slice
            .GroupBy(c => c.Address.TableRowId)
            .ToDictionary(
                g => g.Key,
                g => g.ToDictionary(
                    c => c.Address.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    c => MethodologyRuleMatcher.Text(c.Value),
                    StringComparer.Ordinal));

        var compiled = MethodologyRuleMatcher.Compile(localized.Predicates);
        var matched = new List<RowRuleMatch>();
        var excluded = new List<string>();
        var excludedEmpty = new List<string>();

        // ⛔ D-425: фільтр активності ДО правил. Рядок, статус якого не активний (або порожній), не рахується
        // жодним правилом методології з прапорцем — так само, як у легасі (`R_Land_RuleMatcher`, `RS_Land`).
        // Умова `Status = Running` у самому правилі лишається і нічого не подвоює: Running ∧ Running ≡ Running.
        // ✎ R3 F1: правило — ЛИШЕ через провайдер (IRowExclusion); legacy-версія → прапорець D-425, як і доти.
        var activity = rowExclusion is null
            ? null
            : (await rowExclusion
                .ForVersionsAsync(
                    instance.TemplateVersionId, instance.TableDefId,
                    [new RowExclusionVersion(methodologyVersionId, Engine: Domain.Enums.MethodologyEngine.Formulas)], ct)
                .ConfigureAwait(false))[methodologyVersionId];

        foreach (var (rowKey, rowId) in rowIds)
        {
            var values = byRow.TryGetValue(rowId, out var found)
                ? found
                : new Dictionary<string, string?>(StringComparer.Ordinal);

            var rowOutcome = activity is { HasActivity: true }
                ? activity.ClassifyRow(
                    column => values.GetValueOrDefault(
                        column.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    rowKey)
                : RowExclusionOutcome.Included;
            if (RowExclusionRule.IsExcluded(rowOutcome))
            {
                excluded.Add(rowKey);
                if (rowOutcome == RowExclusionOutcome.ExcludedEmpty)
                {
                    excludedEmpty.Add(rowKey);
                }

                continue;
            }

            // ⛔ ПЕРШИЙ збіг, а не «будь-який»: правила вже впорядковані
            // сховищем за `Priority`, і перебирати далі означало б
            // дозволити загальному правилу «вся таблиця» мовчки перекрити
            // точніше, поставлене перед ним.
            // Класифікація спільна з матрицею покриття (ФВ-13.9).
            var winner = MethodologyRuleMatcher.Classify(compiled, values).Winner;

            if (winner is not null)
            {
                matched.Add(new RowRuleMatch(rowKey, winner.Code));
            }
        }

        return new RowMatchOutcome(
            matched,
            [.. rowIds.OrderBy(r => r.Value).Select(r => r.Key)],
            excluded,
            FilterInert: activity is { IsInert: true })
        {
            // AN-13 D4: прочитане вже — збирачу входів (CalculationInputBuilder), щоб не читати вдруге.
            Read = new TableSliceRead(tableInstanceId, period, slice, rowIds),
            ExcludedEmpty = excludedEmpty,
        };
    }
}

/// <summary>
/// Екземпляр таблиці, його рядки (ключ → Id) і зріз комірок з дефолтами колонок — спільне читання старого
/// зіставлення правил і <see cref="ScriptRowSelector"/> (MS).
/// </summary>
/// <param name="Instance">Екземпляр таблиці.</param>
/// <param name="Period">Період екземпляра.</param>
/// <param name="RowIds">Ключ рядка → <c>TableRow.Id</c>.</param>
/// <param name="Slice">Комірки зрізу, доповнені дефолтами колонок.</param>
internal sealed record TableRead(
    TableInstanceRef Instance,
    PeriodKey Period,
    IReadOnlyDictionary<string, long> RowIds,
    IReadOnlyList<CellRecord> Slice);

/// <summary>
/// Зріз екземпляра таблиці й ключі його рядків, уже прочитані зіставленням правил (AN-13 D4).
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період, за яким читали (період самого екземпляра).</param>
/// <param name="Cells">Комірки зрізу.</param>
/// <param name="RowIds">Ключ рядка → <c>TableRow.Id</c>.</param>
/// <remarks>
/// ⛔ Фаза методологій читала той самий зріз двічі на прив'язку: <see cref="MethodologyResolver.MatchRowsDetailedAsync"/>
/// для правил і <see cref="CalculationInputBuilder.BuildAsync"/> для входів (I2-1: ≈450 викликів, 25 % ЦП SQL).
/// Між двома читаннями прогін нічого в цю таблицю не пише (фаза формул уже завершилась, лок документа
/// тримає задача), тож друге читання повертало те саме.
/// </remarks>
public sealed record TableSliceRead(
    long TableInstanceId,
    PeriodKey PeriodKey,
    IReadOnlyList<CellRecord> Cells,
    IReadOnlyDictionary<string, long> RowIds);

/// <summary>Результат підбору версії методології для привʼязки (G14).</summary>
/// <param name="Descriptor">Чинна на дату версія; <c>null</c> — немає (ще не діє або не опублікована).</param>
/// <param name="NoPublishedVersion">Опублікованих версій немає взагалі.</param>
public sealed record VersionResolution(MethodologyDescriptor? Descriptor, bool NoPublishedVersion);

/// <summary>Результат зіставлення рядків таблиці з правилами версії.</summary>
/// <param name="Matches">Рядки, що їх закрило правило.</param>
/// <param name="AllRowKeys">
/// Ключі всіх живих рядків за зростанням <c>TableRow.Id</c> (номер рядка = позиція + 1);
/// <c>null</c> — у версії немає правил.
/// </param>
/// <param name="ExcludedRowKeys">
/// D-425: рядки, відсіяні фільтром активності (статус не активний або порожній); у <see cref="AllRowKeys"/> вони
/// лишаються (номер рядка = позиція + 1), але діагностикою «не підійшло правило» не вважаються.
/// </param>
/// <param name="FilterInert">
/// Прапорець фільтра стоїть, але в таблиці немає жодної колонки статусу — фільтр не діє (відмітка для трейсу).
/// </param>
public sealed record RowMatchOutcome(
    IReadOnlyList<RowRuleMatch> Matches,
    IReadOnlyList<string>? AllRowKeys,
    IReadOnlyList<string>? ExcludedRowKeys = null,
    bool FilterInert = false)
{
    /// <summary>Відсіяні фільтром активності; ніколи не <c>null</c>.</summary>
    public IReadOnlyList<string> Excluded => ExcludedRowKeys ?? [];

    /// <summary>Прочитаний зріз (AN-13 D4); <c>null</c> — у версії немає правил, зріз не читався.</summary>
    public TableSliceRead? Read { get; init; }

    /// <summary>
    /// ✎ R3 F2 (AC-8/AC-9): the part of <see cref="Excluded"/> excluded because the status is EMPTY (the rest — inactive);
    /// stored per row in <c>calc.CalculationRowStatus</c>. Never <c>null</c>.
    /// </summary>
    public IReadOnlyCollection<string> ExcludedEmpty { get; init; } = [];

    /// <summary>
    /// ✎ integ-water-v3: rows the script excluded explicitly by identity (a <c>where</c> conjunct on <c>row.key</c> only, e.g.
    /// <c>row.key != "S3_9"</c>) — excluded by design: neither NoMatchingRule nor inactive. Not in <see cref="Excluded"/>.
    /// </summary>
    public IReadOnlyCollection<string> ExcludedByKey { get; init; } = [];
}

/// <summary>Рядок і правило, яке його закрило.</summary>
/// <param name="RowKey">Ключ рядка документа.</param>
/// <param name="RuleCode">Код правила-переможця (<c>ФВ-13.4</c>).</param>
public sealed record RowRuleMatch(string RowKey, string RuleCode);
