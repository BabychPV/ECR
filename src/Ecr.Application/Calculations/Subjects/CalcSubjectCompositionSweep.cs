using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ integ-flert-ui (AC-4, DESIGN-pi-composition-methodology §4.5): перерахунок розрахунків-суб'єктів за зміною складу газу.
/// Для кожного активного суб'єкта порівнює поточний штамп входів КОЖНОГО періоду (<see cref="ICalcSubjectStore.CompositionStampsAsync"/>:
/// довідники, чинні в місяці, і документи-джерела <c>DOCVALUE</c> за місяць) зі штампом, на якому його пораховано, і ставить
/// прогін кожного ВІДКРИТОГО застарілого періоду. ✎ fx-calc-subject-recalc-triggers: штамп — за періодом, тож правка складу з
/// травня чи правка документа-джерела за травень не чіпає інших місяців (AC-2, AC-3).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>⛔ Погоджений період (B69, AC-3) не ставиться ніколи — лише лічиться як «склад змінився після погодження» (екран
/// показує позначку; правило B79/B80 «усі, крім погоджених»).</item>
/// <item>⛔ project-window (рішення власника 14.12): відкритий застарілий період, чий проєкт-власник під новими правилами
/// потоків поза вікном (<see cref="StreamFreeze.ClosedOwner"/>), теж не ставиться — лише лічиться
/// (<see cref="CalcSubjectSweepResult.SkippedWindowClosed"/>); вікно продовжено — наступний прохід його поставить.</item>
/// <item>Період, ще не порахований жодного разу (<c>LastRunId = null</c>), сюди не потрапляє: його рахує людина кнопкою.</item>
/// <item>Постановка — <c>EnqueueCoalescedAsync</c> з тією самою ціллю, що й кнопка «Перерахувати»
/// (<see cref="CalcSubjectService.TargetKey"/>): повторний прохід до виконання не дублює задачу. Хто запустив — система
/// (<c>UserId = null</c>).</item>
/// <item>Збій постановки одного періоду не зупиняє решту: лічиться в <see cref="CalcSubjectSweepResult.Failed"/>.</item>
/// </list>
/// </remarks>
public sealed class CalcSubjectCompositionSweep(
    ICalcSubjectStore store, IBackgroundJobScheduler jobs, ICalcSubjectSyncStore streamLinks, IClock clock)
{
    /// <summary>
    /// Ціль злиття постановки проходу (<see cref="ICalcSubjectCompositionJob"/>): правка складу газу, зміна чи затвердження
    /// документа-джерела, розклад — одна задача, поки перша чекає.
    /// </summary>
    public const string Target = "calc-subject-composition";

    /// <summary>Один прохід по всіх активних суб'єктах.</summary>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки поставлено, скільки погоджених зі зміненим складом, скільки збоїв постановки.</returns>
    public Task<CalcSubjectSweepResult> RunAsync(CancellationToken ct) => RunAsync(null, ct);

    /// <summary>
    /// ✎ fx-low-followups-1312 (огляд #1100 LOW): прохід у межах <paramref name="scope"/> — лише суб'єкти, що читають змінені
    /// довідники (<see cref="ICalcSubjectStore.ReadsAnyRegistryAsync"/>), і лише періоди в діапазоні правки; <c>null</c> — усі
    /// (розклад кожні 10 хв лишається повним запобіжником).
    /// </summary>
    /// <param name="scope">Межі проходу або <c>null</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Підсумок проходу.</returns>
    public async Task<CalcSubjectSweepResult> RunAsync(CalcSubjectSweepScope? scope, CancellationToken ct)
    {
        var queued = 0;
        var approvedChanged = 0;
        var failed = 0;
        var backfilled = 0;
        var failedSameStamp = 0;
        var windowClosed = 0;
        var now = clock.UtcNow;
        Exception? firstError = null;

        // ✎ PERF-5 (аудит calc-perf): токени довідників — раз на прохід, а не два агрегати по всіх записах і значеннях на кожен
        // суб'єкт (кожні 10 хв). Штамп від цього не змінюється — це лише ключ кешу записів.
        using var shared = store.ShareRegistryTokens();
        foreach (var subject in await store.ListAsync(ct).ConfigureAwait(false))
        {
            if (!subject.IsActive)
            {
                continue;
            }

            var periods = (await store.ListPeriodsAsync(subject.Id, ct).ConfigureAwait(false))
                .Where(p => p.LastRunId is not null && (scope?.Contains(p.PeriodKey) ?? true))
                .ToList();
            if (periods.Count == 0)
            {
                continue;
            }

            if (scope is { RegistryIds.Count: > 0 }
                && !await store.ReadsAnyRegistryAsync(subject.Id, scope.RegistryIds, ct).ConfigureAwait(false))
            {
                continue;
            }

            var stamps = await store
                .CompositionStampsAsync(subject.Id, [.. periods.Select(p => p.PeriodKey)], ct)
                .ConfigureAwait(false);

            // ✎ огляд #1111 №1: штамп старого формату нічого не доводить — питаємо, чи входи змінились ПІСЛЯ прогону.
            // ✎ fx-calc-subject-approve-trigger: вердикт — за значеннями й монотонним «затверджено більше» (CalcSubjectInputStamp.Compare);
            // штамп попереднього формату s2 з тими самими значеннями — вихідна точка (викатка не перераховує все).
            var verdicts = periods
                .Where(p => stamps.ContainsKey(p.PeriodKey))
                .ToDictionary(p => p.PeriodKey, p => CalcSubjectInputStamp.Compare(p.CompositionStamp, stamps[p.PeriodKey]));
            var legacy = verdicts.Where(v => v.Value == CalcSubjectStampVerdict.Legacy).Select(v => v.Key).ToList();
            var changes = legacy.Count == 0
                ? new Dictionary<int, DateTime>()
                : await store.LastInputChangesAsync(subject.Id, legacy, ct).ConfigureAwait(false);

            // fx-methodology-substance-registry-use: stamps older than the record of the implicitly used registries.
            var unknown = verdicts.Where(v => v.Value == CalcSubjectStampVerdict.ImplicitUsesUnknown).Select(v => v.Key).ToList();
            var implicitChanges = unknown.Count == 0
                ? new Dictionary<int, DateTime>()
                : await store.LastImplicitUseChangesAsync(subject.Id, unknown, ct).ConfigureAwait(false);

            // ✎ fx-flert-fg-new-version (AC-2): нова версія методології від тієї ж дати (стара — Deprecated) входів не змінює, але
            // числа відкритих періодів на старій версії застаріли — ставляться так само; погоджені — ні (B69).
            var superseded = await store
                .PeriodsOnSupersededVersionsAsync(subject.Id, [.. periods.Select(p => p.PeriodKey)], ct)
                .ConfigureAwait(false);

            // ✎ project-window (етап 4d, §7.5): місяць «без проєкту» під новими правилами потоків обхід пропускає — не ставить,
            // не лічить і вихідного штампа не пише (прогін усе одно відмовив би).
            var withoutProject = await store
                .PeriodsWithoutProjectAsync(subject.Id, [.. periods.Select(p => p.PeriodKey)], ct)
                .ConfigureAwait(false);

            // Прив'язки суб'єкта — раз на суб'єкт і лише коли є що ставити.
            IReadOnlyList<CalcSubjectProjectLink>? links = null;
            HashSet<int>? dirty = null;
            foreach (var period in periods)
            {
                if (withoutProject.Contains(period.PeriodKey))
                {
                    continue;
                }

                var onSuperseded = superseded.Periods.Contains(period.PeriodKey);
                if (!verdicts.TryGetValue(period.PeriodKey, out var verdict) || verdict == CalcSubjectStampVerdict.Same)
                {
                    if (!onSuperseded || period.Status == CalcSubjectPeriodStatus.Approved)
                    {
                        continue;
                    }

                    verdict = CalcSubjectStampVerdict.Stale;
                }

                if (!stamps.TryGetValue(period.PeriodKey, out var stamp))
                {
                    stamp = period.CompositionStamp ?? string.Empty;
                }

                // Changed after the run: an open month is out of date (queued below), an approved one gets a stamp that shows the change.
                // Not changed: the current stamp becomes the baseline - the upgrade recalculates and marks nothing.
                if (verdict == CalcSubjectStampVerdict.ImplicitUsesUnknown)
                {
                    var outdated = implicitChanges.TryGetValue(period.PeriodKey, out var at)
                                   && (period.CalculatedAt is null || at > period.CalculatedAt);
                    if (outdated && period.Status == CalcSubjectPeriodStatus.Approved)
                    {
                        _ = await store.BackfillCompositionStampAsync(
                                subject.Id, period.PeriodKey, period.CompositionStamp, CalcSubjectInputStamp.WithChangedImplicitUses(stamp), ct)
                            .ConfigureAwait(false);
                    }

                    verdict = outdated ? CalcSubjectStampVerdict.Stale : CalcSubjectStampVerdict.Baseline;
                }

                if (verdict == CalcSubjectStampVerdict.Baseline)
                {
                    if (await store.BackfillCompositionStampAsync(subject.Id, period.PeriodKey, period.CompositionStamp, stamp, ct).ConfigureAwait(false))
                    {
                        backfilled++;
                    }

                    continue;
                }

                // ✎ огляд #1100 №1: пораховано до штампів — склад невідомий; не «змінився». Поточний штамп стає вихідною
                // точкою: без примусового перерахунку всіх відкритих і без хибної позначки на погоджених після викатки.
                // ✎ fx-calc-subject-recalc-triggers: так само штамп старого формату (без префікса): він рахувався з
                // cfg.RegistryUse, якого для скриптів провізії не було, тож нічого не доводить.
                // ✎ огляд #1111 №1: але лише коли входи НЕ змінювались після прогону. Змінились (або момент прогону невідомий)
                // — це саме дефект live (SG пораховано на старому складі): період застарів — далі як звичайна зміна
                // (погоджений — лише «змінено після погодження», без вихідної точки).
                if (verdict == CalcSubjectStampVerdict.Legacy
                    && !(changes.TryGetValue(period.PeriodKey, out var changed)
                         && (period.CalculatedAt is null || changed > period.CalculatedAt)))
                {
                    if (await store.BackfillCompositionStampAsync(subject.Id, period.PeriodKey, period.CompositionStamp, stamp, ct).ConfigureAwait(false))
                    {
                        backfilled++;
                    }

                    continue;
                }

                if (period.Status == CalcSubjectPeriodStatus.Approved)
                {
                    approvedChanged++;
                    continue;
                }

                // ✎ project-window (рішення власника 14.12): вікно проєкту-власника місяця закрите (нові правила) — прогін
                // відмовив би (RunCalcSubjectHandler); не ставимо, лише лічимо — як погоджений.
                links ??= await streamLinks.ProjectsAsync(subject.Id, ct).ConfigureAwait(false);

                // ✎ sync-months-outside-project: a stream month in no linked project is not recalculated (the run would be refused), but
                // its numbers are out of date: the composition changed or the methodology version was superseded. The dirty list is what
                // every reader looks at (rpt.fn_CalcSubjectMonthState); written once, not on every pass.
                if (subject.SourceEntityId is not null && StreamOwner.OutsideProjects(period.PeriodKey, links))
                {
                    dirty ??= [.. (await streamLinks.FindSyncStateAsync(subject.Id, ct).ConfigureAwait(false))?.DirtyPeriods ?? []];
                    if (dirty.Add(period.PeriodKey))
                    {
                        await streamLinks.MarkDirtyAsync(subject.Id, period.PeriodKey, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                if (StreamFreeze.ClosedOwner(period.PeriodKey, links, now) is not null)
                {
                    windowClosed++;
                    continue;
                }

                // ✎ огляд #1100 №2: останній прогін уже впав на ЦЬОМУ складі — не ставити знову кожні 10 хв; новий склад
                // (інший штамп) чи кнопка «Перерахувати» спробують знову.
                // ✎ fx-flert-fg-new-version (MED-1): період на заміщеній версії — так само, але «той самий» означає ще й ту саму
                // позначку версій: прогін, що впав ДО нової версії, повторюється один раз на кожну нову версію, а не щоразу.
                if (string.Equals(
                        await store.FailedAttemptStampAsync(subject.Id, period.PeriodKey, ct).ConfigureAwait(false),
                        stamp,
                        StringComparison.Ordinal)
                    && (!onSuperseded
                        || await store.FailedAttemptVersionMarkAsync(subject.Id, period.PeriodKey, ct).ConfigureAwait(false) >= superseded.VersionMark))
                {
                    failedSameStamp++;
                    continue;
                }

                try
                {
                    // ✎ PERF-1: потік — задачею лейна recalc (стеля важких перерахунків, пул воркера), решта — як доти.
                    await CalcSubjectRuns
                        .EnqueueAsync(jobs, subject.Id, subject.SourceEntityId is not null, period.PeriodKey, null, ct)
                        .ConfigureAwait(false);
                    queued++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    firstError ??= ex;
                }
            }
        }

        return new CalcSubjectSweepResult(queued, approvedChanged, failed, firstError)
        {
            Backfilled = backfilled,
            SkippedFailedSameStamp = failedSameStamp,
            SkippedWindowClosed = windowClosed,
        };
    }
}

/// <summary>
/// ✎ fx-low-followups-1312: межі проходу — довідники, що змінились, і діапазон періодів РРРРММ правки (<c>null</c> — без межі).
/// Межі входять у ціль злиття (<see cref="TargetKey"/>), тож постановки з різними межами не зливаються й не гублять одна одну.
/// </summary>
/// <param name="RegistryIds">Змінені довідники; порожньо — без фільтра за довідниками.</param>
/// <param name="FromPeriod">Перший період правки або <c>null</c>.</param>
/// <param name="ToPeriod">Останній період правки або <c>null</c> (відкритий кінець).</param>
public sealed record CalcSubjectSweepScope(IReadOnlyList<int> RegistryIds, int? FromPeriod, int? ToPeriod)
{
    /// <summary>Чи потрапляє період у межі.</summary>
    /// <param name="periodKey">РРРРММ.</param>
    /// <returns><c>true</c> — період у діапазоні.</returns>
    public bool Contains(int periodKey)
        => (FromPeriod is null || periodKey >= FromPeriod) && (ToPeriod is null || periodKey <= ToPeriod);

    /// <summary>Ціль злиття для цих меж: однакові межі — одна задача.</summary>
    /// <returns>Ключ цілі.</returns>
    public string TargetKey()
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{CalcSubjectCompositionSweep.Target}:r{string.Join(',', RegistryIds.Distinct().Order())}:{FromPeriod}-{ToPeriod}");
}

/// <summary>Підсумок проходу перерахунку за зміною складу.</summary>
/// <param name="Queued">Поставлено прогонів відкритих періодів.</param>
/// <param name="ApprovedChanged">Погоджених періодів, чий склад змінився після погодження (не перераховуються).</param>
/// <param name="Failed">Збоїв постановки.</param>
/// <param name="FirstError">Перший збій постановки; <c>null</c> — збоїв немає.</param>
public sealed record CalcSubjectSweepResult(int Queued, int ApprovedChanged, int Failed, Exception? FirstError)
{
    /// <summary>✎ огляд #1100 №1: періодів, пораховані до штампів, яким поставлено вихідний штамп (без перерахунку).</summary>
    public int Backfilled { get; init; }

    /// <summary>✎ огляд #1100 №2: застарілих відкритих періодів, не поставлених знову — останній прогін упав на цьому складі.</summary>
    public int SkippedFailedSameStamp { get; init; }

    /// <summary>
    /// ✎ project-window (рішення власника 14.12): застарілих відкритих періодів, не поставлених — вікно проєкту-власника
    /// місяця закрите (нові правила потоків).
    /// </summary>
    public int SkippedWindowClosed { get; init; }
}

/// <summary>✎ integ-flert-ui: маркер задачі «перерахувати розрахунки-суб'єкти, чий склад газу змінився».</summary>
public interface ICalcSubjectCompositionJob : IBackgroundJob;
