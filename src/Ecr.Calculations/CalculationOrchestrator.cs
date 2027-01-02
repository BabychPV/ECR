using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Calculations;

/// <summary>
/// Оркеструє прогін розрахунку: підбирає методології, будує порядок, виконує
/// модулі, записує результати.
/// </summary>
/// <remarks>
/// **Бюджет повного річного перерахунку — ≤ 10 хвилин** (ПРД-13). Базова лінія
/// чинної системи — 20 хвилин, тому «не гірше» тут не працює: потрібне
/// щонайменше дворазове прискорення. Це і диктує архітектуру нижче.
/// </remarks>
/// <param name="resolver">Резолвер версій методологій.</param>
/// <param name="periods">Сховище періодів.</param>
/// <param name="scopeFactory">Фабрика scope гілок пакета (<c>Q-249</c>).</param>
/// <param name="limits">
/// Ліміти прогону (ФВ-9.8, секція <c>Calculations</c>); <c>null</c> — типові
/// (<see cref="CalculationLimits"/>).
/// </param>
public sealed class CalculationOrchestrator(
    MethodologyResolver resolver,
    IPeriodStore periods,
    IServiceScopeFactory scopeFactory,
    CalculationLimits? limits = null) : ICalculationRunner
{
    /// <summary>
    /// Скільки методологій одного пакета виконувати одночасно і скільки комірок
    /// входу дозволено одній прив'язці (ФВ-9.8, <c>D-205</c>).
    /// </summary>
    /// <remarks>
    /// Обмеження паралелізму обов'язкове: прогін не має з'їдати p95 операторів,
    /// які в цей час заповнюють форми. Ізоляція від інтерактивного піку — вимога,
    /// а не побажання (ПРД-13). ⚠ Перевіряється тут, на створенні, а не на
    /// першому прогоні: недійсний ліміт — вада складання, а не даних.
    /// </remarks>
    private readonly CalculationLimits _limits = (limits ?? new CalculationLimits()).EnsureValid();

    /// <summary>
    /// Кеш знімків довідників за прогоном (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
    /// </summary>
    /// <remarks>
    /// ⚠ За прогоном, а не за викликом: задача перерахунку кличе <see cref="RunAsync(long,
    /// long, PeriodKey, IReadOnlyList{CalculationBindingRef}, IJobProgress, CancellationToken)"/>
    /// на КОЖЕН документ × період того самого прогону, і склад потоку, спільний для
    /// всіх документів, читався б стільки разів, скільки їх. Ключ знімка всередині —
    /// (довідники, бізнес-дата, момент), тож різні періоди не змішуються.
    /// </remarks>
    private readonly ConcurrentDictionary<long, RegistrySnapshotCache> _registries = new();

    /// <summary>Results of the year that an approved month shows, per run (<see cref="HoldResults"/>); taken by the next call of the run.</summary>
    private readonly ConcurrentDictionary<long, IReadOnlyList<HeldYearResults>> _held = new();

    /// <summary>The position of the switch of hidden owners a partial run keeps (<see cref="KeepHiddenGivesReason"/>), per run.</summary>
    private readonly ConcurrentDictionary<long, bool> _keptGivesReason = new();

    /// <summary>Розклади, складені до фази формул (<see cref="EnsureSchedulableAsync"/>), за документом і періодом.</summary>
    private readonly ConcurrentDictionary<(long DocumentId, int PeriodKey), PreparedSchedule> _prepared = new();

    /// <inheritdoc />
    /// <param name="calculationRunId">Прогін, створений use-case.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="bindings">Прив'язки методологій до таблиць документа.</param>
    /// <param name="progress">Канал прогресу для UI.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Профіль по модулях — заповнюється завжди (J-1).</returns>
    /// <remarks>
    /// ⚠ Без моменту довідники читаються на поточний момент (<c>null</c>). Задача
    /// перерахунку кличе перевантаження з моментом і передає
    /// <c>CalculationRun.RegistryAsOfUtc</c> (RT-23a).
    /// </remarks>
    public Task<ModuleProfile> RunAsync(
        long calculationRunId,
        long documentId,
        PeriodKey periodKey,
        IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress,
        CancellationToken ct)
        => RunAsync(calculationRunId, documentId, periodKey, bindings, progress, registryAsOfUtc: null, ct);

    /// <summary>Виконує прогін із заданим моментом знімка довідників.</summary>
    /// <param name="calculationRunId">Прогін, створений use-case.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="bindings">Прив'язки методологій до таблиць документа.</param>
    /// <param name="progress">Канал прогресу для UI.</param>
    /// <param name="registryAsOfUtc">
    /// <c>CalculationRun.RegistryAsOfUtc</c>: усі довідники прогону читаються
    /// <c>FOR SYSTEM_TIME AS OF</c> цього моменту (<c>D-158</c>, AC-7); <c>null</c> —
    /// поточні дані.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Профіль по модулях — заповнюється завжди (J-1).</returns>
    /// <exception cref="ArgumentException">
    /// Той самий прогін уже йшов з іншим моментом: два моменти в одному прогоні дали б
    /// змішаний стан, який не відтворює жоден повтор.
    /// </exception>
    public async Task<ModuleProfile> RunAsync(
        long calculationRunId,
        long documentId,
        PeriodKey periodKey,
        IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress,
        DateTime? registryAsOfUtc,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(progress);

        var held = _held.TryRemove(calculationRunId, out var ofRun) ? ofRun : [];

        var profile = new ModuleProfile();
        if (bindings.Count == 0)
        {
            // Every binding of the document may be gone while an approved month still shows a number.
            var kept = new ConcurrentBag<HeldYearColumn>();
            await WriteHeldAsync(calculationRunId, documentId, held, kept, profile, ct).ConfigureAwait(false);
            profile.RecordHeldYearColumns(kept);
            return profile;
        }

        var registries = _registries.GetOrAdd(calculationRunId, _ => new RegistrySnapshotCache(registryAsOfUtc));
        if (registries.RegistryAsOfUtc != registryAsOfUtc)
        {
            throw new ArgumentException(
                $"Run {calculationRunId} already reads registries as of "
                + $"{registries.RegistryAsOfUtc:O}, not {registryAsOfUtc:O}.",
                nameof(registryAsOfUtc));
        }

        // ✎ b29 recalc-whole-doc (AC-1): розклад (версії за датою, ребра скриптів, перевірка циклу) могла вже скласти
        // задача ДО фази формул (`EnsureSchedulableAsync`) — тоді він береться готовим, без другого читання.
        var prepared = TakePrepared(documentId, periodKey, bindings)
            ?? await PrepareAsync(documentId, periodKey, bindings, ct).ConfigureAwait(false);
        var resolved = prepared.Resolved;

        profile.RecordSkippedUnpublished(prepared.SkippedUnpublished);

        // ✎ D-565 (PERF-03): прапор «трасувати проміжні кроки» — одним читанням на прогін. Без прапора (типово)
        // запис відкидає кроки трейсу; обчислення, результати й входи від прапора не залежать.
        var hiddenOwners = HiddenOwnerRules.Off;
        if (resolved.Count > 0)
        {
            (var traced, hiddenOwners) = await resolver
                .RunSwitchesAsync(documentId, [.. resolved.Select(r => r.Descriptor.MethodologyId).Distinct()], ct)
                .ConfigureAwait(false);
            if (_keptGivesReason.TryGetValue(calculationRunId, out var keptGivesReason))
            {
                hiddenOwners = hiddenOwners with { GivesReason = keptGivesReason };
            }

            profile.RecordHiddenGivesReason(hiddenOwners.GivesReason);
            if (traced.Count > 0)
            {
                for (var i = 0; i < resolved.Count; i++)
                {
                    if (traced.Contains(resolved[i].Descriptor.MethodologyId))
                    {
                        resolved[i] = resolved[i] with { Descriptor = resolved[i].Descriptor with { TraceSteps = true } };
                    }
                }
            }

            // ⛔ Факт ПРОГОНУ, а не поточний прапор: інструменти й панель проблем читають, чи ЦЕЙ прогін записав кроки
            // методології (прапор, увімкнений пізніше, не робить відсутні кроки «нулем помилок»).
            var methodologies = resolved.Select(r => r.Descriptor.MethodologyId).Distinct().ToList();
            profile.RecordTraceSteps(methodologies.Where(traced.Contains), methodologies.Where(id => !traced.Contains(id)));
        }

        // 2. Пакети незалежних методологій. ⛔ Порожні залежності — не
        //    «поки немає в схемі» (`calc.MethodologyDependency` є), а інваріант:
        //    одна методологія може читати іншу лише через `!Code` в імпорт.
        //    ✎ HSE301 L: заборону аудиту A3 (ключ
        //    `publish.problem.importedFormulaNotEvaluated`, прибраний із
        //    каталогу) знято — формулу бібліотеки модуль обчислює в контексті
        //    рядка викликача, тож порядок прогону між методологіями на число
        //    не впливає, а ребра `calc.MethodologyDependency` потрібні лише
        //    для інвалідації (ФВ-9.10). Тому набір лягає в один пакет і йде
        //    паралельно; якщо колись з'явиться залежність за результатом —
        //    сюди мусять прийти реальні ребра.
        // ✎ MS (план §13.9): версія-скрипт, що читає результат іншої методології (колонка `Calculated`), рахується
        // у пізнішій пачці за неї; цикл — відмова всього прогону до першого розрахунку.
        // Вузол розкладу — прив'язка (версія × екземпляр таблиці), а не ціла версія: версія з прив'язками на двох таблицях
        // може стояти в різних пачках, і «A читає B, B читає A» на різних таблицях — не цикл значень.
        var scriptDependencies = prepared.ScriptDependencies;
        var nodes = resolved
            .Select((r, index) => (Key: (Version: r.Descriptor.MethodologyVersionId, Instance: r.TableInstanceId), Index: index, Binding: r))
            .GroupBy(n => n.Key)
            .OrderBy(g => g.Key.Version)
            .ThenBy(g => g.Key.Instance)
            .Select((g, id) => (Id: id, g.Key, Bindings: g.OrderBy(n => n.Index).Select(n => n.Binding).ToList()))
            .ToList();
        var nodeIds = nodes.ToDictionary(n => n.Key, n => n.Id);
        var nodeById = nodes.ToDictionary(n => n.Id);
        var batches = CalculationPlan.Build(
            nodes.Select(n => new CalculationNode(
                n.Id,
                [.. (scriptDependencies.GetValueOrDefault(n.Key) ?? []).Select(d => nodeIds[d])])).ToList());

        var runBindings = resolved
            .Select(r => (r.Descriptor.MethodologyVersionId, r.TableInstanceId))
            .ToHashSet();
        var done = 0;

        // L-4: хто що закрив — для діагностики «No matching rule … row N».
        var rowMatches = new ConcurrentBag<RowMatchSummary>();

        // L2-6: рядки, відхилені правилом категорії (відмова рядка, а не документа).
        var rejected = new ConcurrentBag<RejectedRow>();

        // AN-164: рядки, закриті правилом, але без жодного значення через відсутні аргументи формул.
        var missingInputs = new ConcurrentBag<(RejectedRow Row, IReadOnlyList<string> Arguments)>();

        // B66: рядки, у яких крок методики впав з помилкою (#VALUE, #ARG…), — одна проблема на рядок.
        var stepErrors = new ConcurrentBag<StepErrorRow>();

        // The gas compositions that do not add up to 100 % and were read: once for each binding.
        var compositionReads = new ConcurrentBag<CompositionRead>();
        var hiddenNotes = new ConcurrentBag<HiddenOwnerNote>();

        // ✎ LAND-YEAR L2b: періоди-власники, чиї результати читали скрипти цього періоду (колонки Calculated з чужим власником).
        var foreignOwnerReads = new ConcurrentBag<int>();

        // ✎ PSS-08: екземпляри, рядки й зрізи таблиць — раз на ЦЕЙ виклик (документ × період), спільно для всіх прив'язок,
        // пачок і паралельних гілок; не поле оркестратора й не за Id прогону (межі й безпека — MethodologyPhaseReadCache).
        var phaseReads = MethodologyPhaseReadCache.For(_limits);

        // ✎ calc-speedup-2 (P3a, DESIGN B3): зрізи всіх екземплярів прив'язок — одним пакетом до паралельних гілок
        // (комірки власників «місяців у колонках» — раз на документ, а не на кожен екземпляр).
        // ⛔ AC-7: у ВЛАСНОМУ scope, як і гілки: сховище scope задачі може тримати відкриту сесію власників
        // (`RecalculationSharedLoad`), чий кеш не бачить запису, зробленого після його наповнення.
        IReadOnlyList<long> boundInstances = [.. resolved.Select(r => r.TableInstanceId).Distinct()];
        if (boundInstances.Count > 1)
        {
            using var prefetchScope = scopeFactory.CreateScope();
            HoldRecalcScope(prefetchScope.ServiceProvider);
            await prefetchScope.ServiceProvider.GetRequiredService<MethodologyResolver>()
                .PrefetchSlicesAsync(boundInstances, periodKey, phaseReads, ct)
                .ConfigureAwait(false);
        }

        // A held methodology that computes nothing in this run (no published version for the month, or not bound any more): the approved month
        // still shows its numbers.
        var heldDiffering = new ConcurrentBag<HeldYearColumn>();
        await WriteHeldAsync(
                calculationRunId, documentId,
                [.. held.Where(h => !resolved.Exists(r => r.TableInstanceId == h.TableInstanceId && r.Descriptor.MethodologyId == h.MethodologyId))],
                heldDiffering, profile, ct)
            .ConfigureAwait(false);

        foreach (var batch in batches)
        {
            // 3. ⚠ Усередині пакета — ПАРАЛЕЛЬНО. Послідовний прогін у 10
            //    хвилин не вкладається: методології одного пакета незалежні за
            //    побудовою, і виконувати їх по черзі означає платити сумою там,
            //    де можна платити максимумом.
            var measured = new ConcurrentBag<(string Module, TimeSpan Elapsed, int Rows)>();

            // Прив'язки пачки за версіями: версія в пачці — одна гілка (один scope) на всі свої екземпляри.
            var branches = batch.MethodologyVersionIds
                .Select(id => nodeById[id])
                .GroupBy(n => n.Key.Version)
                .OrderBy(g => g.Key)
                .Select(g => (Version: g.Key, Bindings: g.SelectMany(n => n.Bindings).ToList()))
                .ToList();

            await Parallel.ForEachAsync(
                branches,
                new ParallelOptions { MaxDegreeOfParallelism = _limits.MaxParallelism, CancellationToken = ct },
                async (branch, token) =>
                {
                    // 3a. ⛔ Q-249: `MethodologyResolver`/`CalculationInputBuilder`/
                    //     `CalculationOutputWriter`/`ICalculationModule` — Scoped
                    //     і зрештою обгортають один `EcrDbContext`, який НЕ є
                    //     потокобезпечним. Використання полів оркестратора (з
                    //     батьківського scope запиту) напряму тут означало б, що
                    //     всі паралельні гілки пакета б'ють у той самий
                    //     DbContext одночасно — саме на цьому сценарії
                    //     (≥2 незалежні гілки) падало
                    //     `InvalidOperationException: A second operation
                    //     started on this context before a previous operation
                    //     completed`. Власний scope на гілку → власний
                    //     DbContext на гілку, а паралелізм пакета (заради
                    //     бюджету 10 хв, ПРД-13) лишається як є.
                    using var scope = scopeFactory.CreateScope();

                    // Запис результатів гілки — у ЇЇ контексті: стеля таймауту перерахунку (180 с
                    // замість 60), інакше зупинка I/O на хвилину валила б усі гілки -2 одночасно.
                    HoldRecalcScope(scope.ServiceProvider);

                    var scopedResolver = scope.ServiceProvider.GetRequiredService<MethodologyResolver>();

                    // PSS-08: той самий резолвер (Scoped) бачить і селектор рядків скрипта цієї гілки.
                    scopedResolver.PhaseReads = phaseReads;
                    var scopedInputBuilder = scope.ServiceProvider.GetRequiredService<CalculationInputBuilder>();
                    var scopedOutputWriter = scope.ServiceProvider.GetRequiredService<CalculationOutputWriter>();
                    var scopedModules = scope.ServiceProvider.GetRequiredService<IEnumerable<ICalculationModule>>();

                    // PSS-08: збирач входів (той самий Scoped екземпляр бачить модуль скрипта) і модуль «місяці в колонках».
                    scopedInputBuilder.PhaseReads = phaseReads;
                    foreach (var monthModule in scopedModules.OfType<MonthColumnArgumentsModule>())
                    {
                        monthModule.PhaseReads = phaseReads;
                    }

                    // ✎ MS: модуль скрипта читає результати ЦЬОГО прогону (колонки `Calculated`, §13.9) і вибирає
                    // рядки власним селектором; обидва — зі scope гілки.
                    var scopedSelector = scope.ServiceProvider.GetService<ScriptRowSelector>();
                    var scriptRun = scope.ServiceProvider.GetService<ScriptRunContext>();
                    var compositions = scope.ServiceProvider.GetService<IGasCompositionStore>();
                    if (scriptRun is not null)
                    {
                        scriptRun.CalculationRunId = calculationRunId;
                        scriptRun.RunBindings = runBindings;
                    }

                    foreach (var binding in branch.Bindings)
                    {
                        var stat = await ExecuteAsync(
                            scopedResolver, scopedSelector, scopedModules, scopedInputBuilder, scopedOutputWriter,
                            calculationRunId, documentId, periodKey, prepared.Dates, binding, registries,
                            _limits.MaxInputCellsPerBinding, rowMatches, rejected, missingInputs, stepErrors,
                            held, heldDiffering, compositions, compositionReads, hiddenOwners, hiddenNotes, token).ConfigureAwait(false);

                        measured.Add(stat);
                    }

                    if (scriptRun is not null)
                    {
                        foreach (var owner in scriptRun.ForeignOwnerPeriods)
                        {
                            foreignOwnerReads.Add(owner);
                        }
                    }
                }).ConfigureAwait(false);

            foreach (var (module, elapsed, rowCount) in measured)
            {
                profile.Record(module, elapsed, rowCount);
            }

            done += branches.Sum(b => b.Bindings.Count);

            await progress
                .ReportKeyAsync(
                    done * 100 / resolved.Count,
                    "jobs.batchProgress",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["ordinal"] = (batch.Ordinal + 1).ToString(CultureInfo.InvariantCulture),
                        ["total"] = batches.Count.ToString(CultureInfo.InvariantCulture),
                    },
                    ct)
                .ConfigureAwait(false);
        }

        profile.RecordForeignOwnerReads(foreignOwnerReads);
        profile.RecordHeldYearColumns(heldDiffering);
        profile.RecordCompositionReads(compositionReads);
        profile.RecordHiddenOwners(hiddenNotes);
        profile.RecordUnmatched(UnmatchedRowsOf(rowMatches, documentId));

        // B66: рядки, відсіяні фільтром активності (D-425), — не «непокриті», але й не мовчки: один підсумок на таблицю.
        profile.RecordInactive(InactiveRowsOf(rowMatches, documentId));

        // ✎ R3 F2 (AC-8/AC-9): what each methodology did with each row — stored with the run (calc.CalculationRowStatus).
        profile.RecordRowStatuses(RowStatusesOf(rowMatches, documentId));

        // AN-69: таблиці, чиї рядки зіставлено з правилами (версія без правил рядків не бачить) - їхні попередні
        // проблеми замінюються навіть тоді, коли поточних немає.
        profile.RecordEvaluatedTables(
            rowMatches.Where(s => s.AllRowKeys is not null).Select(s => s.TableInstanceId).Distinct());
        profile.RecordRejected(rejected.OrderBy(r => r.TableInstanceId).ThenBy(r => r.RowNumber));
        var missing = missingInputs.OrderBy(m => m.Row.TableInstanceId).ThenBy(m => m.Row.RowNumber).ToList();
        profile.RecordMissingInputs(missing.Select(m => m.Row));

        // B66: одна проблема на рядок × методологію (дві прив'язки однієї методології на таблицю не дублюють).
        // ⚠ ConcurrentBag без порядку: спершу стабільне впорядкування (вихід і код однакові між прогонами), потім DistinctBy.
        profile.RecordStepErrors(stepErrors
            .OrderBy(e => e.Row.TableInstanceId)
            .ThenBy(e => e.Row.RowNumber)
            .ThenBy(e => e.Row.MethodologyId)
            .ThenBy(e => e.StepCode, StringComparer.Ordinal)
            .ThenBy(e => e.ErrorCode, StringComparer.Ordinal)
            .DistinctBy(e => (e.Row.TableInstanceId, e.Row.RowKey, e.Row.MethodologyId)));

        // AN-164b: які саме аргументи бракували — назве їх читання проблем (не здогад за формулами).
        foreach (var (row, arguments) in missing)
        {
            profile.RecordMissingArguments(row, arguments);
        }

        return profile;
    }

    /// <summary>
    /// ✎ integ-missing-inputs-optional: методологія читає місячні дані (порожній псевдонім серед відсутніх аргументів), а ЖОДНИЙ
    /// місячний псевдонім рядка не має значення - за місяць активності немає.
    /// </summary>
    private static bool HasNoActivity(CalculationInput input, IReadOnlyList<string> missing)
    {
        if (input.ActivityAliases is not { Count: > 0 } activity || !missing.Any(activity.Contains))
        {
            return false;
        }

        return !input.Arguments.Any(a => activity.Contains(a.ArgumentCode)
            && (a.Value is not null || !string.IsNullOrWhiteSpace(a.ValueString) || a.EntryId is not null));
    }

    /// <summary>The position of each key of a row; of equal keys the first.</summary>
    private static Dictionary<string, int> PositionsOf(IReadOnlyList<string> keys)
    {
        var positions = new Dictionary<string, int>(keys.Count, StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            positions.TryAdd(keys[i], i);
        }

        return positions;
    }

    /// <summary>Підсумок зіставлення рядків таблиці з правилами однієї прив'язки.</summary>
    private sealed record RowMatchSummary(
        long TableInstanceId,
        IReadOnlyCollection<string> MatchedKeys,
        IReadOnlyList<string>? AllRowKeys,
        IReadOnlyCollection<string>? ExcludedKeys = null,
        int? MethodologyId = null,
        IReadOnlyCollection<string>? ExcludedEmptyKeys = null,
        IReadOnlyCollection<string>? ExcludedByKeyKeys = null);

    /// <summary>
    /// ✎ R3 F2 (AC-8/AC-9): per row × methodology outcome of every binding that saw the rows of its table: matched →
    /// <see cref="RowCalculationReason.Counted"/>, excluded by the row exclusion rule → inactive / empty status. A row a
    /// methodology does not select (no rule) gets no entry — that is the NoMatchingRule issue, not a status.
    /// </summary>
    private static List<RowStatusInput> RowStatusesOf(IEnumerable<RowMatchSummary> summaries, long documentId)
    {
        var rows = new List<RowStatusInput>();
        foreach (var s in summaries)
        {
            if (s.AllRowKeys is null || s.MethodologyId is not { } methodology)
            {
                continue;
            }

            foreach (var key in s.MatchedKeys)
            {
                rows.Add(new RowStatusInput(documentId, s.TableInstanceId, key, methodology, RowCalculationReason.Counted));
            }

            var empty = s.ExcludedEmptyKeys ?? [];
            foreach (var key in s.ExcludedKeys ?? [])
            {
                rows.Add(new RowStatusInput(
                    documentId, s.TableInstanceId, key, methodology,
                    empty.Contains(key) ? RowCalculationReason.ExcludedEmptyStatus : RowCalculationReason.ExcludedInactive));
            }
        }

        return rows;
    }

    /// <summary>
    /// Рядки, яким не підійшло жодне правило жодної прив'язки своєї таблиці (L-4).
    /// </summary>
    /// <remarks>
    /// ⚠ Саме «жодної прив'язки таблиці»: дві методології з доповняльними правилами на одну
    /// таблицю (CO2 / NOx) не дають діагностики на рядки, які закрила хоч одна. Версія без правил
    /// (<c>AllRowKeys = null</c>) рядків не бачить і діагностики не дає. Номер рядка — позиція
    /// за <c>TableRow.Id</c>, з 1; значень комірок діагностика не містить.
    /// </remarks>
    private static List<UnmatchedRow> UnmatchedRowsOf(IEnumerable<RowMatchSummary> summaries, long documentId)
    {
        var unmatched = new List<UnmatchedRow>();
        foreach (var table in summaries.GroupBy(s => s.TableInstanceId).OrderBy(g => g.Key))
        {
            var all = table.Select(s => s.AllRowKeys).FirstOrDefault(keys => keys is not null);
            if (all is null)
            {
                continue;
            }

            // D-425: рядок, відсіяний фільтром активності, — «виключений», а не «непокритий»: діагностика
            // «не підійшло правило» на нього не видається. ✎ integ-water-v3: те саме — для рядка, виключеного скриптом явно за
            // `row.key` (службовий S3_9): виключено за задумом.
            var matched = table
                .SelectMany(s => s.MatchedKeys.Concat(s.ExcludedKeys ?? []).Concat(s.ExcludedByKeyKeys ?? []))
                .ToHashSet(StringComparer.Ordinal);

            // AN-69: методологія - з найменшим Id серед прив'язок таблиці, що бачили рядки (ConcurrentBag не має порядку).
            int? methodology = table
                .Where(s => s.AllRowKeys is not null && s.MethodologyId is not null)
                .Select(s => s.MethodologyId)
                .Order()
                .FirstOrDefault();
            for (var i = 0; i < all.Count; i++)
            {
                if (!matched.Contains(all[i]))
                {
                    unmatched.Add(new UnmatchedRow(table.Key, i + 1, all[i], documentId, methodology));
                }
            }
        }

        return unmatched;
    }

    /// <summary>
    /// B66: рядки, відсіяні фільтром активності (D-425) хоч однією прив'язкою таблиці й не закриті жодною іншою, — ОДИН
    /// підсумок на таблицю (перший рядок і кількість), а не проблема на рядок.
    /// </summary>
    /// <remarks>
    /// ⚠ Рішення координатора 13.11: у Land неактивні рядки — виключення за задумом (Removed, Stand-by), тож поштучний
    /// список засмітив би перелік проблем; але нуль результатів через них мусить мати названу причину. Рядок, закритий
    /// правилом іншої прив'язки тієї ж таблиці, сюди не входить — його пораховано.
    /// </remarks>
    private static List<InactiveRowsSummary> InactiveRowsOf(IEnumerable<RowMatchSummary> summaries, long documentId)
    {
        var result = new List<InactiveRowsSummary>();
        foreach (var table in summaries.GroupBy(s => s.TableInstanceId).OrderBy(g => g.Key))
        {
            var all = table.Select(s => s.AllRowKeys).FirstOrDefault(keys => keys is not null);
            if (all is null)
            {
                continue;
            }

            var excluded = table.SelectMany(s => s.ExcludedKeys ?? []).ToHashSet(StringComparer.Ordinal);
            if (excluded.Count == 0)
            {
                continue;
            }

            var matched = table.SelectMany(s => s.MatchedKeys).ToHashSet(StringComparer.Ordinal);
            int? methodology = table
                .Where(s => s.AllRowKeys is not null && s.MethodologyId is not null)
                .Select(s => s.MethodologyId)
                .Order()
                .FirstOrDefault();

            var first = -1;
            var count = 0;
            for (var i = 0; i < all.Count; i++)
            {
                if (excluded.Contains(all[i]) && !matched.Contains(all[i]))
                {
                    count++;
                    if (first < 0)
                    {
                        first = i;
                    }
                }
            }

            if (count > 0)
            {
                result.Add(new InactiveRowsSummary(table.Key, first + 1, all[first], count, documentId, methodology));
            }
        }

        return result;
    }

    /// <summary>Writes the held numbers of methodologies that this run does not compute.</summary>
    /// <remarks>Their tables count as passed: the entry about the held column replaces the one of the run before.</remarks>
    private async Task WriteHeldAsync(
        long calculationRunId, long documentId, IReadOnlyList<HeldYearResults> held, ConcurrentBag<HeldYearColumn> differing,
        ModuleProfile profile, CancellationToken ct)
    {
        if (held.Count == 0)
        {
            return;
        }

        var applied = held.Select(h => h.Apply(documentId, [])).ToList();
        foreach (var column in applied.SelectMany(a => a.Differing))
        {
            differing.Add(column);
        }

        profile.RecordEvaluatedTables(held.Where(h => h.Told).Select(h => h.TableInstanceId).Distinct());

        using var scope = scopeFactory.CreateScope();
        HoldRecalcScope(scope.ServiceProvider);
        await scope.ServiceProvider.GetRequiredService<CalculationOutputWriter>()
            .WriteAsync(calculationRunId, [.. applied.SelectMany(a => a.Outputs)], Domain.Enums.TraceLevel.Off, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void HoldResults(long calculationRunId, IReadOnlyList<HeldYearResults> held)
        => _held[calculationRunId] = held;

    /// <inheritdoc />
    public void KeepHiddenGivesReason(long calculationRunId, bool givesReason) => _keptGivesReason[calculationRunId] = givesReason;

    /// <summary>Виконує одну прив'язку і повертає її внесок у профіль.</summary>
    /// <remarks>
    /// Приймає <paramref name="scopedResolver"/>/<paramref name="scopedModules"/>/
    /// <paramref name="scopedInputBuilder"/>/<paramref name="scopedOutputWriter"/>
    /// явними параметрами, а не полями оркестратора: метод викликається
    /// всередині паралельної гілки пакета (`Parallel.ForEachAsync`), і кожна
    /// гілка мусить отримати екземпляри зі СВОГО DI-scope (Q-249) — інакше
    /// кілька гілок паралельно б'ють у той самий Scoped `EcrDbContext`.
    /// </remarks>
    private static async Task<(string Module, TimeSpan Elapsed, int Rows)> ExecuteAsync(
        MethodologyResolver scopedResolver,
        ScriptRowSelector? scopedSelector,
        IEnumerable<ICalculationModule> scopedModules,
        CalculationInputBuilder scopedInputBuilder,
        CalculationOutputWriter scopedOutputWriter,
        long calculationRunId,
        long documentId,
        PeriodKey periodKey,
        PeriodBounds dates,
        ResolvedBinding binding,
        RegistrySnapshotCache registries,
        int maxInputCells,
        ConcurrentBag<RowMatchSummary> rowMatches,
        ConcurrentBag<RejectedRow> rejected,
        ConcurrentBag<(RejectedRow Row, IReadOnlyList<string> Arguments)> missingInputs,
        ConcurrentBag<StepErrorRow> stepErrors,
        IReadOnlyList<HeldYearResults> held,
        ConcurrentBag<HeldYearColumn> heldDiffering,
        IGasCompositionStore? compositions,
        ConcurrentBag<CompositionRead> compositionReads,
        HiddenOwnerRules hiddenOwners,
        ConcurrentBag<HiddenOwnerNote> hiddenNotes,
        CancellationToken ct)
    {
        var module = scopedModules.FirstOrDefault(m => m.CanHandle(binding.Descriptor));
        if (module is null)
        {
            // ⛔ Немає модуля, здатного виконати рівень методології — це
            // помилка конфігурації, а не порожній результат. Найчастіша
            // причина: рівень 2 (скрипти), який не зареєстрований без дозволу
            // ІБ (K-1). Мовчазний нуль тут виглядав би як «викидів немає».
            throw new Domain.Abstractions.DomainException(
                "ECR-CALC-0422",
                $"Немає модуля для методології {binding.Descriptor.Code} "
                + $"рівня {binding.Descriptor.Level}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.noModule",
                    ["code"] = binding.Descriptor.Code,
                    ["level"] = $"{binding.Descriptor.Level}",
                });
        }

        // ✎ MS (план §4.5): версія-скрипт — СПЕРШУ підготовка (вона дає скомпільований скрипт і Id записів `entry()`),
        // потім вибір рядків його реченнями `rows`; формульна версія — як і було.
        CalculationBindingContext? prepared = null;
        RowMatchOutcome outcome;
        if (binding.Descriptor.Engine == MethodologyEngine.Script)
        {
            if (scopedSelector is null)
            {
                throw new Domain.Abstractions.DomainException(
                    "ECR-CALC-0422",
                    $"Немає селектора рядків для версії-скрипта {binding.Descriptor.Code}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-CALC-0422.noModule",
                        ["code"] = binding.Descriptor.Code,
                        ["level"] = $"{binding.Descriptor.Level}",
                    });
            }

            prepared = await module
                .PrepareAsync(binding.Descriptor, documentId, periodKey, registries, ct)
                .ConfigureAwait(false);
            var runtime = prepared.ScriptRuntime as ScriptRuntime;

            // PSS-08: таблиці-псевдоніми й зрізи колонок Calculated — з читань цього виклику, а не заново на прив'язку.
            if (scopedResolver.PhaseReads is { } phaseReads)
            {
                runtime?.UsePhaseReads(phaseReads, scopedResolver);
            }

            outcome = await scopedSelector
                .MatchAsync(prepared.Script!, binding.TableInstanceId, (registry, entry) => runtime?.EntryIdText(registry, entry), ct,
                    allRows: binding.Descriptor.Level == CalculationLevel.Module)
                .ConfigureAwait(false);
        }
        else
        {
            outcome = await scopedResolver
                .MatchRowsDetailedAsync(binding.Descriptor.MethodologyVersionId, binding.TableInstanceId, ct)
                .ConfigureAwait(false);
        }

        IReadOnlyList<string> rowKeys = [.. outcome.Matches.Select(m => m.RowKey)];
        rowMatches.Add(new RowMatchSummary(
            binding.TableInstanceId, rowKeys, outcome.AllRowKeys, outcome.Excluded, binding.Descriptor.MethodologyId,
            outcome.ExcludedEmpty, outcome.ExcludedByKey));

        // 4. Входи ПАКЕТНО: один запит на методологію × період, не N на рядок.
        //    AN-13 D4: зріз і ключі рядків — ті, що вже прочитало зіставлення правил, а не друге читання.
        var inputs = await scopedInputBuilder
            .BuildAsync(binding.TableInstanceId, rowKeys, periodKey, binding.Descriptor, ct, outcome.Read, dates)
            .ConfigureAwait(false);

        // 4a. ⛔ Бюджет обсягу прив'язки (ФВ-9.8, D-205): ДО підготовки модуля і
        //     до першого рядка, тож надмірна прив'язка не породжує ні виходів, ні
        //     трейсу, ні запису — `outputWriter` не викликається. Міра —
        //     кількість комірок входу (аргументів усіх рядків), а не
        //     `GC.GetTotalMemory`: купа — спільна для всього процесу й
        //     недетермінована, а ліміт мусить давати ту саму відповідь на тих
        //     самих даних.
        //
        //     ⚠ Бюджет НЕ рахує знімок довідників (RT-23a): його вантажить
        //     `PrepareAsync` нижче, він кешується на ПРОГІН і спільний між
        //     гілками й прив'язками, тож приписати його одній прив'язці не можна.
        //     Його обсяг лишається без межі — [debt].
        //
        //     ⚠ Зріз таблиці на цей момент уже прочитано (`BuildAsync`): бюджет
        //     обмежує виконання, виходи, трейс і запис, а не саме читання.
        //     Порційне читання за rowKeys — [debt].
        var inputCells = 0L;
        foreach (var input in inputs)
        {
            inputCells += input.Arguments.Count;
        }

        if (inputCells > maxInputCells)
        {
            throw new Domain.Abstractions.DomainException(
                Domain.Errors.ErrorCodes.CalculationInputTooLarge,
                $"Прив'язка методології {binding.Descriptor.Code} до таблиці {binding.TableInstanceId} "
                + $"має {inputCells} комірок входу — більше за бюджет {maxInputCells} "
                + $"({CalculationLimits.SectionName}:{nameof(CalculationLimits.MaxInputCellsPerBinding)}).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-4222.inputCellsOverBudget",
                    ["code"] = binding.Descriptor.Code,
                    ["tableInstanceId"] = binding.TableInstanceId.ToString(CultureInfo.InvariantCulture),
                    ["cells"] = inputCells.ToString(CultureInfo.InvariantCulture),
                    ["limit"] = maxInputCells.ToString(CultureInfo.InvariantCulture),
                });
        }

        var stopwatch = Stopwatch.StartNew();
        var outputs = new List<CalculationOutput>(inputs.Count);

        // 5. ⛔ Склад версії методології і межі періоду читаються РАЗ НА
        //    ПРИВ'ЯЗКУ (`CAL-06`), а не на рядок. Доти кожен виклик
        //    `ExecuteAsync` сам ходив по формули, речовини й виходи версії та
        //    по межі періоду — тобто на 300 рядків таблиці припадало 1200
        //    запитів по відповідь, яка в межах прив'язки не змінюється за
        //    побудовою (версія опублікована, період — той самий).
        //
        //    ⚠ Лише коли є що рахувати: порожній набір рядків не має коштувати
        //    жодного походу в базу — рівно так поводився й цикл до зміни.
        if (inputs.Count > 0)
        {
            // ⚠ RT-23a: знімок довідників — з кешу ПРОГОНУ (§5.7), спільного для
            // всіх прив'язок і паралельних гілок: завантажується один раз на
            // (довідники, бізнес-дата, момент), а не на прив'язку.
            prepared ??= await module
                .PrepareAsync(binding.Descriptor, documentId, periodKey, registries, ct)
                .ConfigureAwait(false);

            CompositionReads? reads = null;
            if (compositions is not null && prepared.Registries is { } snapshot
                && await registries.GasRegistriesAsync(compositions, ct).ConfigureAwait(false) is { } gas)
            {
                reads = new CompositionReads(gas);
                prepared = prepared with { Registries = reads.Watch(snapshot), WatchRegistries = reads.Watch };
            }

            (prepared, var hidden) = HiddenOwnerReasons.Attach(prepared, hiddenOwners);

            // Built with the first problem or note: a table without any pays nothing.
            Dictionary<string, int>? ofAllRows = null, ofMatched = null;

            // Рядок за номером (з 1, за `TableRow.Id`) і ключем — для проблеми рядка; значень комірок не несемо.
            RejectedRow RowOf(CalculationInput input)
            {
                var rowKey = input.SourceRowKey ?? string.Empty;
                if (!(ofAllRows ??= PositionsOf(outcome.AllRowKeys ?? [])).TryGetValue(rowKey, out var position))
                {
                    position = (ofMatched ??= PositionsOf(rowKeys)).GetValueOrDefault(rowKey);
                }

                return new RejectedRow(
                    binding.TableInstanceId, position + 1, rowKey, documentId, binding.Descriptor.MethodologyId);
            }

            foreach (var input in inputs)
            {
                hidden?.Next(input.TableDefId, input.SourceRowKey);

                // 6. Проміжні значення живуть у пам'яті воркера: модуль нічого
                //    не пише і не читає з бази між рядками.
                try
                {
                    // ✎ CALC-ENGINE-PERF (крок 8): без TraceSteps кроки сліду писач однаково відкидає — JSON кроку не будуємо.
                    var output = await module
                        .ExecuteAsync(prepared, binding.Descriptor.TraceSteps ? input : input with { OmitTraceDetail = true }, ct)
                        .ConfigureAwait(false);
                    outputs.Add(output);

                    // AN-164: рядок закрито правилом, але жодного значення — бо формулам бракує аргументів. Без цього
                    // сліду він був тихим нулем: 0 результатів, 0 невдалих кроків (`#NULL` — «немає значення»), 0 проблем.
                    // ✎ D-578 (Q2): і рядок з частиною виходів — модуль називає аргументи лише коли хоч одного виходу немає.
                    // ✎ integ-missing-inputs-optional (P-1203-MISSING-INPUTS-NOT-ERROR): рядок, де ВСІ місячні дані порожні (за
                    // місяць немає активності), - не проблема (ні MissingInputs, ні StepError: його #ARG - той самий наслідок);
                    // результату й так немає, розрахунок не змінюється. Частково заповнені дані - як доти.
                    if (output.MissingArguments is { Count: > 0 } missingArguments && !HasNoActivity(input, missingArguments))
                    {
                        missingInputs.Add((RowOf(input), missingArguments));
                    }

                    // B66: крок методики впав (#VALUE, #ARG…) — проблема рядка, а не лише трейс (doc 96: 64 #VALUE,
                    // 0 проблем). Рядок БЕЗ жодного значення, що вже має MissingInputs, другої проблеми не отримує: його #ARG —
                    // наслідок відсутніх входів, і дія та сама («заповніть комірки»). ✎ Огляд M3 (D-578): рядок з ЧАСТИНОЮ
                    // виходів мав обидві. ✎ b26 land-stationary-arg (doc 96, Stationary Equipment: 3 рядки мали «крок упав» і
                    // «бракує входів» на ті самі порожні Running hours): якщо ВСІ невдалі виходи впали з #ARG, а рядок названий у
                    // MissingInputs, StepError лише повторює її — одна проблема на рядок; StepError лишається, коли є помилка
                    // іншого коду (#VALUE…) чи MissingInputs не названа. Значення без змін.
                    if (output.StepError is { } stepError
                        && !(stepError.AllMissingArgument && output.MissingArguments is { Count: > 0 })
                        && (output.MissingArguments is not { Count: > 0 } || output.Values.Count > 0))
                    {
                        stepErrors.Add(new StepErrorRow(
                            RowOf(input), stepError.StepCode, stepError.ErrorCode, stepError.FailedSteps));
                    }
                }
                catch (Domain.Abstractions.DomainException error)
                    when (GenericCalculationModule.IsCategoryRuleRowFailure(error))
                {
                    // L2-6: правило категорії не дало ключа ЦЬОМУ рядку — відхиляється лише він
                    // (дизайн §5); решта рядків прив'язки рахується. Слід — номер рядка; тексту
                    // правила, значень комірок і назв колонок у діагностику не несемо.
                    // ✎ 10.11 (doc 95): документ і методологія — щоб завершення записало проблему рядка
                    // (`calc.CalculationIssue`, вид CategoryRuleRejected), а не лише повідомлення задачі.
                    rejected.Add(RowOf(input));
                }

                foreach (var (caseEntryId, sum) in reads?.TakeNew() ?? [])
                {
                    compositionReads.Add(new CompositionRead(RowOf(input), caseEntryId, sum));
                }

                foreach (var note in hidden?.TakeNew() ?? [])
                {
                    hiddenNotes.Add(new HiddenOwnerNote(RowOf(input), note));
                }
            }
        }

        stopwatch.Stop();

        // Replaced where the numbers are stored: every later reader of the run gets what the approved month shows.
        IReadOnlyList<CalculationOutput> written = outputs;
        foreach (var ofYear in held.Where(h => h.TableInstanceId == binding.TableInstanceId && h.MethodologyId == binding.Descriptor.MethodologyId))
        {
            (written, var differing) = ofYear.Apply(documentId, written);
            foreach (var column in differing)
            {
                heldDiffering.Add(column);
            }
        }

        await scopedOutputWriter
            .WriteAsync(calculationRunId, written, binding.Descriptor.TraceLevel, ct, recordSteps: binding.Descriptor.TraceSteps)
            .ConfigureAwait(false);

        // Відхилені правилом категорії рядки в обсяг не входять (L2-6).
        return (module.Code, stopwatch.Elapsed, outputs.Count);
    }

    /// <summary>Останній день періоду — дата, на яку резолвиться версія.</summary>
    /// <remarks>
    /// ⛔ Межі беруться з реальних меж періоду документа, а НЕ виводяться
    /// арифметикою з <c>PeriodKey</c>. <c>PeriodKey = Year*100 + Sequence</c>
    /// (R-A6), і для квартального/річного проєкту <c>Sequence</c> — це номер
    /// кварталу/року, не місяць: попередня версія цього методу читала
    /// <c>Sequence % 100</c> як номер місяця (`Math.Clamp(..., 1, 12)`) для
    /// БУДЬ-ЯКОГО <c>PeriodKind</c> — для кварталу 2 це резолвило версію
    /// методології на 28 лютого замість справжнього кінця кварталу (30/31
    /// червня), без жодної помилки, що це впіймала б (D-112, той самий клас
    /// дефекту, якого <c>CalculationSteps.PeriodAsync</c> у
    /// цьому ж проєкті явно уникає тим самим способом — через реальні межі
    /// періоду, а не арифметику ключа).
    /// </remarks>
    /// <inheritdoc />
    /// <remarks>
    /// ✎ b29 recalc-whole-doc (AC-1): складає розклад періоду (версії за датою, ребра скриптів) і кидає
    /// <c>ECR-CALC-0422 scriptResultCycle</c> ДО будь-якого запису. Складений розклад запам'ятовується до
    /// <see cref="RunAsync(long, long, PeriodKey, IReadOnlyList{CalculationBindingRef}, IJobProgress, DateTime?, CancellationToken)"/>
    /// того самого документа й періоду з тими самими прив'язками — версії й ребра не читаються двічі.
    /// </remarks>
    public async Task EnsureSchedulableAsync(
        long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings.Count == 0)
        {
            return;
        }

        _prepared[(documentId, periodKey.Value)] =
            await PrepareAsync(documentId, periodKey, bindings, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Область оркестратора (гілка, попереднє читання зрізів): стеля таймауту перерахунку і (✎ CALC-ENGINE-PERF, крок 7) одне
    /// з'єднання на всю область.
    /// </summary>
    private static void HoldRecalcScope(IServiceProvider services)
    {
        var timeout = services.GetService<IRecalcCommandTimeout>();
        timeout?.Apply();
        timeout?.HoldConnection();
    }

    /// <summary>Розклад, складений <see cref="EnsureSchedulableAsync"/>, якщо прив'язки ті самі; забирається один раз.</summary>
    private PreparedSchedule? TakePrepared(long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings)
        => _prepared.TryRemove((documentId, periodKey.Value), out var prepared) && prepared.Bindings.SequenceEqual(bindings)
            ? prepared
            : null;

    /// <summary>Версії методологій за датою періоду (ФВ-9.3) і ребра скриптів; цикл — відмова.</summary>
    private async Task<PreparedSchedule> PrepareAsync(
        long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, CancellationToken ct)
    {
        var dates = await PeriodDatesAsync(documentId, periodKey, ct).ConfigureAwait(false);
        var onDate = dates.PeriodEnd;

        // 1. Версія методології — за ДАТОЮ ПЕРІОДУ, не за «поточною» (ФВ-9.3).
        // ✎ CALC-ENGINE-PERF 18.12 (крок 5): версії всіх методологій прогону — одним пакетним читанням, не запитом на прив'язку.
        var resolved = new List<ResolvedBinding>(bindings.Count);
        var skippedUnpublished = new SortedSet<int>();
        var resolutions = await resolver
            .ResolveBindingVersionsAsync([.. bindings.Select(b => b.MethodologyId)], onDate, ct)
            .ConfigureAwait(false);
        foreach (var binding in bindings)
        {
            var resolution = resolutions[binding.MethodologyId];

            // ⛔ G14: привʼязана методологія без опублікованої версії пропускається з попередженням,
            // а не валить увесь прогін (раніше — ECR-CALC-0422 на весь документ).
            if (resolution.NoPublishedVersion)
            {
                skippedUnpublished.Add(binding.MethodologyId);
                continue;
            }

            if (resolution.Descriptor is not null)
            {
                resolved.Add(new ResolvedBinding(binding.TableInstanceId, resolution.Descriptor));
            }
        }

        var scriptDependencies = await ScriptDependenciesAsync(resolved, onDate, ct).ConfigureAwait(false);
        return new PreparedSchedule([.. bindings], dates, resolved, skippedUnpublished, scriptDependencies);
    }

    /// <summary>
    /// Залежності прив'язок-скриптів за результатами (MS, план §13.9): прив'язки (версія × екземпляр таблиці) цього
    /// прогону, чиї числа скрипт читає колонками <c>Calculated</c>. Ребро веде до прив'язки (методологія-джерело,
    /// екземпляр), яку прогін справді рахує, — не до цілої версії. Цикл значень — <c>ECR-CALC-0422 scriptResultCycle</c>,
    /// прогін не виконується.
    /// </summary>
    private async Task<IReadOnlyDictionary<(int Version, long Instance), IReadOnlyList<(int Version, long Instance)>>> ScriptDependenciesAsync(
        List<ResolvedBinding> resolved, DateOnly onDate, CancellationToken ct)
    {
        var none = new Dictionary<(int Version, long Instance), IReadOnlyList<(int Version, long Instance)>>();
        var scripts = resolved.Where(r => r.Descriptor.Engine == MethodologyEngine.Script).ToList();
        if (scripts.Count == 0)
        {
            return none;
        }

        using var scope = scopeFactory.CreateScope();
        var module = scope.ServiceProvider.GetServices<ICalculationModule>().OfType<ScriptCalculationModule>().FirstOrDefault();
        if (module is null)
        {
            return none;
        }

        var versionsByMethodology = resolved
            .GroupBy(r => r.Descriptor.MethodologyId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Descriptor.MethodologyVersionId).Distinct().ToList());
        var inRun = resolved
            .Select(r => (Version: r.Descriptor.MethodologyVersionId, Instance: r.TableInstanceId))
            .ToHashSet();
        var labels = resolved
            .GroupBy(r => (Version: r.Descriptor.MethodologyVersionId, Instance: r.TableInstanceId))
            .ToDictionary(
                g => g.Key,
                g => $"методологія {g.First().Descriptor.MethodologyId} (версія {g.First().Descriptor.Code})");

        await module.PrefetchInstancesAsync([.. scripts.Select(s => s.TableInstanceId).Distinct()], ct).ConfigureAwait(false);

        var graph = new SortedDictionary<(int Version, long Instance), SortedSet<(int Version, long Instance)>>();
        foreach (var binding in scripts)
        {
            var node = (Version: binding.Descriptor.MethodologyVersionId, Instance: binding.TableInstanceId);
            var reads = await module
                .ReadsBindingsAsync(binding.Descriptor, binding.TableInstanceId, onDate, ct)
                .ConfigureAwait(false);

            if (!graph.TryGetValue(node, out var edges))
            {
                graph[node] = edges = [];
            }

            foreach (var (methodologyId, instanceId) in reads)
            {
                if (!versionsByMethodology.TryGetValue(methodologyId, out var versions))
                {
                    continue;
                }

                foreach (var version in versions)
                {
                    var target = (Version: version, Instance: instanceId);
                    if (target != node && inRun.Contains(target))
                    {
                        edges.Add(target);
                    }
                }
            }
        }

        var cycle = FindCycle(graph);
        if (cycle is not null)
        {
            var tables = new Dictionary<long, string>();
            var sheets = new Dictionary<long, string>();
            foreach (var instance in cycle.Select(c => c.Instance).Distinct())
            {
                tables[instance] = await module.TableCodeOfInstanceAsync(instance, ct).ConfigureAwait(false);
                sheets[instance] = await module.SheetNameOfInstanceAsync(instance, ct).ConfigureAwait(false);
            }

            var path = string.Join(
                " → ",
                cycle.Select(c => $"{labels.GetValueOrDefault(c, c.Version.ToString(CultureInfo.InvariantCulture))}, аркуш «{sheets[c.Instance]}», таблиця {tables[c.Instance]}"));

            // ✎ b29 recalc-whole-doc (AC-1): людина бачить АРКУШІ циклу (параметр `sheets` ключа каталогу), а не коди таблиць.
            var sheetPath = string.Join(" → ", cycle.Append(cycle[0]).Select(c => sheets[c.Instance]));
            throw new Domain.Abstractions.DomainException(
                "ECR-CALC-0422",
                "Методології читають результати одна одної по колу: " + path,
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.scriptResultCycle",
                    ["methodologyVersionIds"] = cycle.Select(c => c.Version).ToList(),
                    ["tableInstanceIds"] = cycle.Select(c => c.Instance).ToList(),
                    ["tables"] = cycle.Select(c => tables[c.Instance]).ToList(),
                    ["sheets"] = sheetPath,
                    ["cyclePath"] = path,
                });
        }

        return graph.ToDictionary(p => p.Key, p => (IReadOnlyList<(int Version, long Instance)>)[.. p.Value]);
    }

    /// <summary>Знаходить цикл у графі залежностей прив'язок; <c>null</c> — циклу немає.</summary>
    private static List<(int Version, long Instance)>? FindCycle(
        SortedDictionary<(int Version, long Instance), SortedSet<(int Version, long Instance)>> graph)
    {
        // 0 — не бачили, 1 — на стеку, 2 — завершено. Ітеративний обхід: глибина графа не обмежена стеком потоку.
        var state = new Dictionary<(int Version, long Instance), byte>();
        foreach (var start in graph.Keys)
        {
            if (state.GetValueOrDefault(start) != 0)
            {
                continue;
            }

            var path = new List<(int Version, long Instance)> { start };
            var cursors = new Stack<IEnumerator<(int Version, long Instance)>>();
            state[start] = 1;
            cursors.Push(((IEnumerable<(int Version, long Instance)>?)graph.GetValueOrDefault(start) ?? []).GetEnumerator());

            while (cursors.Count > 0)
            {
                var cursor = cursors.Peek();
                if (!cursor.MoveNext())
                {
                    state[path[^1]] = 2;
                    path.RemoveAt(path.Count - 1);
                    cursors.Pop();
                    continue;
                }

                var next = cursor.Current;
                switch (state.GetValueOrDefault(next))
                {
                    case 1:
                        return [.. path.SkipWhile(v => v != next), next];
                    case 0:
                        state[next] = 1;
                        path.Add(next);
                        cursors.Push(((IEnumerable<(int Version, long Instance)>?)graph.GetValueOrDefault(next) ?? []).GetEnumerator());
                        break;
                    default:
                        break;
                }
            }
        }

        return null;
    }

    private async Task<PeriodBounds> PeriodDatesAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⛔ Спершу — чи це взагалі період, і лише потім похід у сховище.
        // Раніше цієї перевірки не було, і `RecalculationJob` для прогону «на
        // весь рік» (`PeriodKey = null`) віддавав сюди `new PeriodKey(0)`.
        // Далі йшов `FindPeriodBoundsAsync(documentId, 0)` → `null` →
        // `ECR-PRD-0404` «періоду 0 для документа N не існує». Правда — і НЕ
        // ПРО ТЕ: суб'єктом помилки виглядав документ із поламаним календарем,
        // тоді як зламаний був викликач, який не розклав рік на періоди. Той,
        // хто розбирав нічне падіння, шукав би дані, а не однорядкову ваду в
        // задачі. Нуль сюди більше не доходить (задача ітерує періоди), але
        // межа мусить бути на боці оркестратора: він єдиний знає, що йому
        // потрібен САМЕ період, а не будь-яке ціле.
        //
        // ⚠ Саме `ArgumentOutOfRangeException`, а не доменний виняток із кодом:
        // це порушення контракту ВИКЛИКАЧЕМ, а не бізнес-відмова, яку показують
        // людині. Доменний код означав би, що така відповідь передбачена
        // сценарієм, — тут передбаченого сценарію немає, є вада в коді.
        if (!periodKey.IsValid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(periodKey),
                periodKey.Value,
                "Прогін методологій отримав ключ, який не є періодом (очікується Рік*100 + Номер, "
                + "напр. 202601). Найімовірніша причина — спроба порахувати методології ОДРАЗУ ЗА "
                + "ВЕСЬ РІК одним викликом: версія методології резолвиться за датою періоду "
                + "(ФВ-9.3), тож рік треба розкласти на періоди й викликати прогін для кожного "
                + "окремо.");
        }

        return await periods
            .FindPeriodBoundsAsync(documentId, periodKey.Value, ct)
            .ConfigureAwait(false)
            ?? throw new Domain.Abstractions.DomainException(
                "ECR-PRD-0404",
                $"Періоду {periodKey.Value} для документа {documentId} не існує: "
                + "дату резолвінгу методології обчислити нема з чого.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0404.periodForDocument",
                    ["periodKey"] = periodKey.Value.ToString(CultureInfo.InvariantCulture),
                    ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                });
    }

    /// <summary>Прив'язка з уже підібраною версією.</summary>
    private sealed record ResolvedBinding(long TableInstanceId, MethodologyDescriptor Descriptor);

    /// <summary>Складений розклад періоду (b29 recalc-whole-doc): прив'язки, дата, версії, пропущені, ребра скриптів.</summary>
    private sealed record PreparedSchedule(
        IReadOnlyList<CalculationBindingRef> Bindings,
        PeriodBounds Dates,
        List<ResolvedBinding> Resolved,
        SortedSet<int> SkippedUnpublished,
        IReadOnlyDictionary<(int Version, long Instance), IReadOnlyList<(int Version, long Instance)>> ScriptDependencies);
}


