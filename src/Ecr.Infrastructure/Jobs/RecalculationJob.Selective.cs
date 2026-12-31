// src/Ecr.Infrastructure/Jobs/RecalculationJob.Selective.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ PERF-01/02 (аудит PERF1000 21.11, рішення людини §6 п. 1; <c>D-564a</c>, <c>D-564b</c>): план ланцюжка перерахунку
/// документа — які місяці рахувати.
/// </summary>
/// <remarks>
/// <para>
/// <b>Кнопка «Перерахувати» документа річної розкладки</b> (<see cref="RecalculationRequest.SkipUnchanged"/>) рахує лише місяці,
/// чиї входи змінились після їхнього актуального прогону, і ЗАВЖДИ місяць на екрані; незмінні місяці лишають свій актуальний
/// прогін (підсумок <see cref="SkippedUnchangedKey"/>). «Повний перерахунок» (<see cref="RecalculationRequest.ForceFull"/>) і
/// системні ланцюжки (нічний, розклад проєкту) — усі відкриті місяці, як доти.
/// </para>
/// <para>
/// <b>Злите натискання</b> (<see cref="RecalculationRequest.ChainRecheck"/>, PERF-02) не повертає ланцюжок на перший місяць:
/// решта плану лишається, а зроблені й пропущені місяці перевіряються тим самим правилом і дописуються лише змінені.
/// </para>
/// <para>
/// ⛔ Правило «місяць змінився» (<see cref="ChangedMonthsAsync"/>) — надмножина того, що міг би змінити повний перерахунок
/// місяця; помилка тут — тихо неправильні числа, тож кожна гілка консервативна:
/// <list type="number">
///   <item>немає актуального прогону документа за місяць або новіший за нього прогін документа — <c>Failed</c>;</item>
///   <item>вхід місяця (<see cref="NightlyInputChangeQuery.MonthCellChangesAsync"/>): правка комірки ПЕРІОДУ місяця, не-місячної
///   комірки якоря (загальні дані року), будь-якого рядка документа — від <c>COALESCE(InputsAsOfUtc, StartedAt)</c> мінус
///   <see cref="NightlyInputsSkew"/> (той самий запас, що в D-562);</item>
///   <item>похідні комірки місяця (чи не-місячні якоря) переписав ХТОСЬ ІНШИЙ після його прогону — каскад формул з іншого
///   місяця (<c>[Period:-1]</c>, <c>[Period:#k]</c>, читання введених місячних колонок, річні підсумки якоря): міжперіодну
///   залежність, що вже спрацювала, доводять дані;</item>
///   <item>документні входи D-562 (екземпляри, довідники, публікації, журнал структури, стани періодів і винятки місяця,
///   повернення затвердженого аркуша, документи-джерела, дотик документа) — тим самим запитом
///   (<see cref="NightlyInputChangeQuery.FirstChangeAsync(Persistence.EcrDbContext, NightlyInputProbe, CancellationToken)"/>
///   без гілки комірок);</item>
///   <item>читач результатів іншого місяця (колонка <c>Calculated</c> з чужим власником, L2b/MS), чий власник має новіший
///   актуальний прогін, — прохід читача загубився (скасовано до старту).</item>
/// </list>
/// А в самому ланцюжку — пізніші місяці, чиї формули читають змінене кроком (<see cref="ExtendWithLaterReadersAsync"/>), і
/// проходи читачів результатів поза планом (<c>EnqueueOwnerPeriodReadersAsync</c> з рештою ПЛАНУ, як доти з рештою року).
/// </para>
/// <para>
/// ⚠ Лише ланцюжок черги в базі. Режим Quartz (одна задача на всі місяці) рахує весь рік, як доти: там правка, що прийшла
/// поруч із натисканням, могла ще не дати каскаду формул (claim не поступається задачі формул документа).
/// </para>
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>Підсумок задачі: місяці пропущено як незмінні.</summary>
    public const string SkippedUnchangedKey = "jobs.recalcSkippedUnchanged";

    /// <summary>Те саме з підсумком журналу аркушів (<c>{message}</c>).</summary>
    public const string SkippedUnchangedWithLogKey = "jobs.recalcSkippedUnchangedWithLog";

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RecalculationJob: документ {DocumentId}: план ланцюжка {Plan}; пропущено незмінні {Skipped}; дописано злиттям {Appended} (PERF-01/02, D-564a/D-564b).")]
    private static partial void LogChainPlan(ILogger logger, long documentId, string plan, string skipped, string appended);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RecalculationJob: документ {DocumentId}: ланцюжок завершено; незмінні місяці лишили актуальний прогін: {Skipped}.")]
    private static partial void LogSkippedUnchanged(ILogger logger, long documentId, string skipped);

    /// <summary>Лише тести: періоди-читачі результатів власника (гілка 5) замість роутера місяців.</summary>
    internal Func<int, Task<IReadOnlyList<int>>>? OwnerReadersProbe { get; init; }

    /// <summary>Рішення плану ланцюжка.</summary>
    /// <param name="Plan">Періоди до розрахунку (з цим кроком), за зростанням.</param>
    /// <param name="Skipped">Відкриті місяці, пропущені як незмінні.</param>
    internal sealed record ChainPlanDecision(IReadOnlyList<int> Plan, IReadOnlyList<int> Skipped);

    /// <summary>Відкриті періоди <paramref name="open"/>, що є в плані, за зростанням.</summary>
    private static IReadOnlyList<int> Planned(IReadOnlyList<int> open, ChainPlanDecision decision)
        => [.. open.Where(decision.Plan.Contains)];

    /// <summary>План кроку ланцюжка: перше рішення, решта плану або перевірка злиття.</summary>
    /// <param name="request">Завдання документа (кроку).</param>
    /// <param name="open">Відкриті періоди скоупу ланцюжка за зростанням (для плану — усі відкриті року).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="stepwise">A cascade starts with its own months only; those that read a change join after each step.</param>
    private async Task<ChainPlanDecision> PlanChainAsync(
        RecalculationRequest request, IReadOnlyList<int> open, CancellationToken ct, bool stepwise = false)
    {
        // The months that read them join after each step; another job calculates the seeds, so what they change is not known here.
        stepwise = stepwise && request.CascadeSeeds is null or { Length: 0 };
        ChainPlanDecision decision;
        IReadOnlyList<int> appended = [];
        if (request.ChainAfter is null)
        {
            if (request.CascadePeriods is { } cascade && !request.ForceFull)
            {
                // ✎ PERF-06 (D-566): каскад від правки джерела — лише періоди, що читають змінені місяці джерела, і їхні
                // пізніші читачі; решта відкритих місяців не пропускається «як незмінна» (підсумку пропуску немає).
                var touched = stepwise
                    ? [.. cascade]
                    : await CascadeMonthsAsync(request, open, cascade, [], request.CascadeSeeds ?? [], ct).ConfigureAwait(false);
                decision = new ChainPlanDecision([.. open.Where(touched.Contains)], []);
                LogPlan(request, decision, appended);
                return decision;
            }

            if (!request.SkipUnchanged || request.ForceFull)
            {
                return new ChainPlanDecision(open, []);
            }

            var flagged = await ChangedMonthsAsync(request, open, open, request.ScreenPeriods ?? [], ct)
                .ConfigureAwait(false);
            decision = new ChainPlanDecision([.. open.Where(flagged.Contains)], [.. open.Where(p => !flagged.Contains(p))]);
        }
        else
        {
            IReadOnlyList<int> rest = request.ChainPlan is { } planned
                ? [.. open.Where(planned.Contains)]
                : [.. open.Where(p => p > request.ChainAfter)];
            IReadOnlyList<int> skipped = [.. (request.ChainSkipped ?? []).Where(open.Contains)];
            // ✎ Огляд F2: злита правка, усі періоди якої покриті «з затвердженими», дає порожній, але не відсутній
            // cascadeAppend — її затравки однаково будять пізніших читачів.
            var cascadeAppend = request.CascadeAppend ?? [];
            if (!request.ChainRecheck && request.CascadeAppend is null)
            {
                return new ChainPlanDecision(rest, skipped);
            }

            var candidates = open.Where(p => !rest.Contains(p)).ToList();
            if (!request.ChainRecheck)
            {
                // ✎ PERF-06 (D-566): у ланцюжок каскаду злилася нова правка джерела — її періоди дописуються ЗАВЖДИ (і вже
                // зроблені: їхній крок читав старе джерело) разом із пізнішими читачами, без детектора й без повернення на
                // перший місяць. Детектор тут хибив би в бік «увесь рік»: гілка джерел B179 у ньому — рівня документа.
                var touched = stepwise
                    ? [.. cascadeAppend]
                    : await CascadeMonthsAsync(request, candidates, cascadeAppend, rest, request.CascadeSeeds ?? [], ct).ConfigureAwait(false);
                appended = [.. candidates.Where(touched.Contains)];
            }
            else
            {
                // ✎ PERF-02: злите натискання — зроблені й пропущені місяці тим самим правилом; місяць на екрані — завжди, якщо
                // його ще не зроблено (зроблений і незмінний повтору не потребує: його прогін уже бачив входи натискання).
                // ✎ PERF-06: періоди каскаду, що злилися поруч, — завжди (і зроблені).
                var done = (request.ChainDone ?? []).ToHashSet();
                var forced = (request.ScreenPeriods ?? []).Where(p => !done.Contains(p)).Concat(cascadeAppend).ToList();
                var flagged = await ChangedMonthsAsync(request, candidates, open, forced, ct, alsoRecomputed: rest)
                    .ConfigureAwait(false);
                appended = [.. candidates.Where(flagged.Contains)];
            }

            decision = new ChainPlanDecision(
                [.. rest.Union(appended).Order()],
                [.. skipped.Where(p => !appended.Contains(p))]);
        }

        LogPlan(request, decision, appended);
        return decision;
    }

    private void LogPlan(RecalculationRequest request, ChainPlanDecision decision, IReadOnlyList<int> appended)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            var planText = string.Join(',', decision.Plan);
            var skippedText = string.Join(',', decision.Skipped);
            var appendedText = string.Join(',', appended);
            LogChainPlan(logger, request.DocumentId, planText, skippedText, appendedText);
        }
    }

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): які з <paramref name="candidates"/> рахує каскад від правки документа-джерела — періоди каскаду
    /// <paramref name="cascade"/> (їх уже звузило відображення «місяць джерела → періоди споживача»,
    /// <c>RegistryImpactRecalculationJob</c>) і,
    /// транзитивно, пізніші місяці, що читають ОБЧИСЛЕНІ числа будь-якого з них чи місяців <paramref name="alsoRecomputed"/>
    /// (<see cref="CrossReadsAsync"/>, те саме правило, що в плані кнопки): ворота подання міжмісячної застарілості не бачать.
    /// </summary>
    /// <param name="request">Завдання документа.</param>
    /// <param name="candidates">Місяці, про які вирішуємо (відкриті, поза рештою плану).</param>
    /// <param name="cascade">Періоди каскаду.</param>
    /// <param name="alsoRecomputed">Місяці, які ланцюжок порахує й так (решта плану).</param>
    /// <param name="seeds">
    /// ✎ Огляд F2: затравки (<see cref="RecalculationRequest.CascadeSeeds"/>) — їх рахує задача «з затвердженими», а пізніших
    /// читачів їхніх чисел — ця задача; самі затравки не рахуються (хіба що вони ж читають місяць, який рахує ця).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    internal async Task<HashSet<int>> CascadeMonthsAsync(
        RecalculationRequest request, IReadOnlyList<int> candidates, IReadOnlyCollection<int> cascade,
        IReadOnlyCollection<int> alsoRecomputed, IReadOnlyCollection<int> seeds, CancellationToken ct)
    {
        var touched = candidates.Where(p => cascade.Contains(p)).ToHashSet();
        if (touched.Count == 0 && !alsoRecomputed.Any(cascade.Contains) && seeds.Count == 0)
        {
            return touched;
        }

        var reads = await CrossReadsAsync(request.DocumentId, ct).ConfigureAwait(false);
        var sources = touched.Concat(alsoRecomputed).Concat(seeds).ToHashSet();
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var reader in candidates.Where(q => !touched.Contains(q)).ToList())
            {
                if (sources.Any(owner => reads(owner, reader)))
                {
                    touched.Add(reader);
                    sources.Add(reader);
                    grew = true;
                }
            }
        }

        return touched;
    }

    /// <summary>
    /// Місяці з <paramref name="candidates"/>, які треба рахувати (див. правило в описі класу).
    /// </summary>
    /// <param name="request">Завдання документа.</param>
    /// <param name="candidates">Місяці, про які вирішуємо.</param>
    /// <param name="yearOpen">Усі відкриті місяці скоупу (власники результатів для гілки читачів).</param>
    /// <param name="forced">Місяці, що рахуються завжди (місяць на екрані).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="alsoRecomputed">Місяці, які цей ланцюжок порахує й так (решта плану): їхні пізніші читачі — теж у план.</param>
    internal async Task<HashSet<int>> ChangedMonthsAsync(
        RecalculationRequest request, IReadOnlyList<int> candidates, IReadOnlyList<int> yearOpen, IEnumerable<int> forced,
        CancellationToken ct, IReadOnlyCollection<int>? alsoRecomputed = null)
    {
        var reads = await CrossReadsAsync(request.DocumentId, ct).ConfigureAwait(false);

        // ✎ S1 (SQL profile 19.12): the screen month is always computed, but by itself it does NOT wake later readers — only if
        // its inputs really changed (then it is among the changed months). Numbers changed by the step itself without input
        // changes are handled by the step (ExtendWithLaterReadersAsync only when the step's numbers change). So the detector
        // measures the screen month too.
        // The same for a month whose present run left out what the press calculates: no change is known, only that nobody can tell.
        var leftOut = new HashSet<int>();
        var changed = await ChangedMonthsCoreAsync(request, candidates, yearOpen, [], reads, ct, leftOut: leftOut)
            .ConfigureAwait(false);

        // ✎ Review H1: a changed month (or one already in the plan) changes numbers that LATER months read (formulas with
        // [Period:-k], [Period:#k], another month's computed month column) — they join the plan, transitively.
        var sources = changed.Concat(alsoRecomputed ?? []).ToHashSet();
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var reader in candidates.Where(q => !changed.Contains(q)).ToList())
            {
                if (sources.Any(owner => reads(owner, reader)))
                {
                    changed.Add(reader);
                    sources.Add(reader);
                    grew = true;
                }
            }
        }

        changed.UnionWith(candidates.Intersect(forced));
        changed.UnionWith(leftOut);
        return changed;
    }

    /// <summary>The months that changed after their present run; the rule is in the remarks of the class.</summary>
    /// <param name="request">The press.</param>
    /// <param name="candidates">The months asked about.</param>
    /// <param name="yearOpen">All open months, as owners of what is read.</param>
    /// <param name="forced">Months that count as changed without a question.</param>
    /// <param name="reads">Whether the second month reads numbers of the first.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="probe">The question for one month as it was before its new run.</param>
    /// <param name="leftOut">
    /// Filled with the months whose present run left out what the press calculates. They have to be calculated too, and are in the result only if a change is
    /// found all the same. <c>null</c> - they are all in the result.
    /// </param>
    private async Task<HashSet<int>> ChangedMonthsCoreAsync(
        RecalculationRequest request, IReadOnlyList<int> candidates, IReadOnlyList<int> yearOpen, IEnumerable<int> forced,
        Func<int, int, bool> reads, CancellationToken ct, MonthProbe? probe = null, HashSet<int>? leftOut = null)
    {
        // A probe asks what the plan would be with months left out, for one month as it was before its new run.
        var skip = LaterMonths == UnreadChanges.Skip || probe is not null;
        var probedRun = probe?.RunId;
        var forcedSet = forced.ToHashSet();
        var flagged = candidates.Where(forcedSet.Contains).ToHashSet();
        var measured = candidates.Where(p => !flagged.Contains(p)).ToList();
        if (measured.Count == 0)
        {
            return flagged;
        }

        var documentId = request.DocumentId;
        var projectId = request.ProjectId > 0
            ? request.ProjectId
            : await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId).FirstAsync(ct)
                .ConfigureAwait(false);
        var keys = yearOpen.Union(candidates).ToList();

        // The switch is read by the command of the runs: a subquery, not one more command.
        var setting = db.Database.SqlQuery<string>($"SELECT s.Value AS [Value] FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {HiddenOwnerRules.SettingKey}");

        // (1) Актуальний прогін місяця (документний або всього проєкту — найбільший Id) і новіший провалений документа.
        var known = db.CalculationRuns.AsNoTracking();
        var runs = await (probe is null
                ? known.Where(r => r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus
                                   || (r.Status == "Failed" && r.DocumentId == documentId))
                : known.Where(r => (r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus && r.PeriodKey != probe.Period)
                                   || r.Id == probe.RunId
                                   || (r.Status == "Failed" && r.DocumentId == documentId)))
            .Where(r => r.ProjectId == projectId
                        && r.PeriodKey != null
                        && keys.Contains(r.PeriodKey.Value)
                        && (r.DocumentId == null || r.DocumentId == documentId))
            .Select(r => new
            {
                r.Id,
                Period = r.PeriodKey!.Value,
                r.Status,
                r.StartedAt,
                r.FinishedAt,
                Inputs = r.InputsAsOfUtc ?? r.StartedAt,
                Full = r.FullAsOfUtc == r.StartedAt,
                r.DocumentId,
                r.CellChangeWatermark,

                // ✎ S1: the run whose numbers this run carries (an unchanged rerun points at the earlier one); NULL - itself.
                Numbers = r.NumbersChangedRunId ?? r.Id,
                Setting = setting.FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var current = runs
            .Where(r => r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus || r.Id == probedRun)
            .GroupBy(r => r.Period)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.Id)!);

        // The profile is a large text. ⛔ Not in the command above: it would be read there even where the switch has no row, so where it was never turned on.
        List<long> gaveReason = [];
        if (current.Count > 0 && runs[0].Setting is not null)
        {
            var ofMonths = current.Values.Select(r => r.Id).ToList();
            gaveReason = await db.CalculationRuns.AsNoTracking()
                .Where(r => ofMonths.Contains(r.Id) && r.ModulesProfileJson != null && r.ModulesProfileJson.Contains(ModuleProfile.HiddenGivesReasonOn))
                .Select(r => r.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        // ✎ Огляд H2: актуальний прогін усього ПРОЄКТУ (DocumentId IS NULL) чи прогін без межі журналу (до D-564) — межі
        // «записано після прогону» без годинників немає: місяць рахується.
        // F400: numbers calculated with the other position of the switch are not those the document would have now. Approved months are no candidates.
        var givesReason = runs.Count > 0
                          && await MethodologyStore.OfJobAsync(HiddenOwnerRules.IsOn(runs[0].Setting), ct).ConfigureAwait(false);
        foreach (var month in measured)
        {
            if (!current.TryGetValue(month, out var run)
                || run.DocumentId is null
                || run.CellChangeWatermark is null
                || gaveReason.Contains(run.Id) != givesReason
                || runs.Exists(r => r.Period == month && r.Status == "Failed" && r.Id > run.Id))
            {
                flagged.Add(month);
            }
        }

        var open = measured.Where(p => !flagged.Contains(p)).ToList();
        if (open.Count == 0)
        {
            return flagged;
        }

        var planningInputs = await PlanningInputsAsync(
                request, [.. open.Select(m => (current[m].Id, current[m].StartedAt, current[m].Inputs, current[m].Full))], ct)
            .ConfigureAwait(false);

        // What the press calculates may be from before the present run: neither its start nor its number says what that run left out.
        (leftOut ?? flagged).UnionWith(open.Where(m => planningInputs[current[m].Id] is null));
        open = [.. open.Where(m => !flagged.Contains(m))];
        if (open.Count == 0)
        {
            return flagged;
        }

        DateTime InputsOf(int month) => DateTime.SpecifyKind(planningInputs[current[month].Id] ?? current[month].Inputs, DateTimeKind.Utc);
        DateTime Since(int month) => InputsOf(month) - NightlyInputsSkew;

        // (2)+(3) Входи місяця і похідні, переписані після прогону.
        var year = request.Year ?? open[0] / 100;
        var anchor = await db.Periods
                         .AsNoTracking()
                         .Where(p => p.ProjectId == projectId && p.PeriodKeyValue > year * 100 && p.PeriodKeyValue <= (year * 100) + 99)
                         .MinAsync(p => (int?)p.PeriodKeyValue, ct)
                         .ConfigureAwait(false)
                     ?? keys.Min();
        var yearWide = await ScriptsReadMonthColumnsAsync(documentId, ct).ConfigureAwait(false);
        var codes = await NightlyInputChangeQuery
            .MonthCellChangesAsync(
                db, documentId, anchor,
                [.. open.Select(m => new MonthInputProbe(
                    m, Since(m), current[m].CellChangeWatermark!.Value,
                    DateTime.SpecifyKind(current[m].FinishedAt ?? current[m].StartedAt, DateTimeKind.Utc), InputsOf(m)))],
                ct,
                yearWideInputs: yearWide,
                yearFrom: (year * 100) + 1,
                yearTo: (year * 100) + 99,
                derivedUpTo: probe?.SeenUpTo)
            .ConfigureAwait(false);
        flagged.UnionWith(open.Where(m => codes.GetValueOrDefault(m) is not 0 and var code
                                          && (probe is not { OwnChangesOnly: true }
                                              || code is NightlyInputChangeQuery.MonthInputCode or NightlyInputChangeQuery.MonthMarkedCode)));
        if (probe is not null && codes.GetValueOrDefault(probe.Period) == NightlyInputChangeQuery.MonthMarkedCode)
        {
            probe.ReadsAChange = true;
        }

        open = [.. open.Where(m => !flagged.Contains(m))];
        if (open.Count == 0)
        {
            return flagged;
        }

        // ✎ Огляд H1 (стан, а не пам'ять ланцюжка): місяць q читає обчислені числа ранішого місяця p, а прогін p НОВІШИЙ за
        // прогін q (порядок Id — без годинників) — q рахувався зі старих чисел p: ланцюжок, що мав дописати q, скасували чи він
        // упав, або p порахував системний прогін одного періоду (авто, залежні B179). Без цього правила q не прокинувся б ніколи.
        // ✎ S1: "newer" means the owner's NUMBERS are newer (NumbersChangedRunId) — an unchanged rerun of p does not count.
        // H20: a month whose last calculation gave the same numbers kept its older run; asked only where an owner is newer than that run.
        var newest = yearOpen.Where(current.ContainsKey).Select(p => current[p].Numbers).DefaultIfEmpty(0L).Max();
        var lastCalculations = await LastCalculationsAsync([.. open.Select(m => current[m].Id).Where(id => id < newest)], ct).ConfigureAwait(false);
        long LastCalculationOf(int month) => lastCalculations.GetValueOrDefault(current[month].Id, current[month].Id);

        var behind = open.Where(q => probe is not { OwnChangesOnly: true } && yearOpen.Any(p => p < q
                                                        && current.TryGetValue(p, out var owner)
                                                        && owner.Numbers > LastCalculationOf(q)
                                                        && reads(p, q))).ToHashSet();
        if (skip && behind.Count > 0)
        {
            // A month left out on purpose is older than its owner for ever; it is behind only if it reads what the owner changed.
            behind = await ReallyBehindAsync(documentId, behind, yearOpen, reads, ct, probe).ConfigureAwait(false);
            if (probe is not null && behind.Count > 0)
            {
                probe.ReadsAChange = true;
            }
        }

        flagged.UnionWith(behind);
        open = [.. open.Where(m => !flagged.Contains(m))];
        if (open.Count == 0)
        {
            return flagged;
        }

        // (4) Документні входи D-562: зміна в момент T будить місяці з межею ≤ T — межі за зростанням, двійковий пошук.
        var bySince = open.OrderBy(Since).ToList();
        // Only a press for the whole document says that nothing has changed for all sheets of a month; a probe looks at a run that is over.
        var oldQuarters = probe is null && request.SheetDefId is null ? new Dictionary<int, QuarterRecord>() : null;
        var (docLevel, sourceMonths) = await DocumentLevelProbeAsync(projectId, documentId, year, ct, probe, oldQuarters).ConfigureAwait(false);
        int lo = 0, hi = bySince.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (await docLevel(Since(bySince[mid])).ConfigureAwait(false))
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        flagged.UnionWith(bySince.Take(lo));
        open = [.. bySince.Skip(lo)];
        if (open.Count == 0)
        {
            return flagged;
        }

        // ✎ PERF-06b (D-572): гілка джерел B179 — ПОМІСЯЧНО: місяць споживача будить лише зміна (правка, актуальний прогін,
        // погодження) періоду джерела, що покриває місяць, який він читає за обсягом ребра графа; не «усі місяці, новіші за
        // прогін джерела» (доти рівень документа будив і місяці, які каскад уже порахував).
        if (sourceMonths is not null)
        {
            var woken = await sourceMonths([.. open.Select(m => (m, Since(m)))]).ConfigureAwait(false);
            flagged.UnionWith(woken);
            open = [.. open.Where(m => !woken.Contains(m))];
            if (open.Count == 0)
            {
                return flagged;
            }

            // A month whose run left out what the press calculates is still ahead of the press: its step records the state, or nothing does.
            // One whose run does not say what it calculated can't be given the quarters: it is calculated, and its new run records them.
            var unsaid = await KeepQuartersAsync(
                    documentId,
                    [.. open.Where(m => leftOut?.Contains(m) != true && oldQuarters?.ContainsKey(m) == true).Select(m => oldQuarters![m])], ct)
                .ConfigureAwait(false);
            flagged.UnionWith(unsaid);
            open = [.. open.Where(m => !unsaid.Contains(m))];
            if (open.Count == 0)
            {
                return flagged;
            }
        }

        // (5) Читач результатів місяця-власника (скрипт, колонка Calculated з чужим власником) з новішим прогоном власника —
        // прохід читача загубився. Порядок прогонів — за Id (без годинників).
        Func<int, Task<IReadOnlyList<int>>>? readersOf = OwnerReadersProbe;
        // ✎ B2 L4: маршрут — версії РОКУ власника (не чинна версія документа); лише коли власник справді перевіряється,
        // один запит маршрутизатора на рік, спільний з проходом читачів після кроків.
        if (readersOf is null && monthRouter is { Enabled: true })
        {
            readersOf = owner => ReaderPeriodsByYearAsync(documentId, [owner], ct);
        }

        if (readersOf is not null && probe is not { OwnChangesOnly: true })
        {
            foreach (var owner in yearOpen.Where(current.ContainsKey))
            {
                if (!open.Exists(m => m != owner && LastCalculationOf(m) < current[owner].Numbers))
                {
                    continue;
                }

                foreach (var reader in (await readersOf(owner).ConfigureAwait(false))
                             .Where(r => open.Contains(r) && LastCalculationOf(r) < current[owner].Numbers))
                {
                    if (skip && owner < reader
                        && (await ReallyBehindAsync(documentId, [reader], [owner], static (_, _) => true, ct, probe).ConfigureAwait(false))
                            .Count == 0)
                    {
                        continue;
                    }

                    if (probe is not null)
                    {
                        probe.ReadsAChange = true;
                    }

                    flagged.Add(reader);
                }
            }
        }

        return flagged;
    }

    /// <summary>
    /// ✎ integ-recalc-chain (AC-1, рішення людини B79 «перерахунок усіх, крім погоджених»): межа входів місяця для плану — від
    /// чого міряти «вхід змінився після прогону».
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>InputsAsOfUtc</c> знижує перенесення (D-324, N2-03): числа затвердженого аркуша й аркушів поза областю лишаються на
    /// даних прогону-джерела. Для позначки свіжості це правильно, а для плану — ні: затверджений аркуш B79 не перераховує
    /// ніколи, тож його давній момент щоразу показував місяць «зміненим» (копія live b88, doc 96: лютий із затвердженим аркушем
    /// тягнув 11 кроків на кожне натискання; так само область аркуша — кожен місяць після натискання «цей аркуш»).
    /// </para>
    /// <para>
    /// Тому межа — старт прогону, якщо він перерахував усе, що перерахує й це натискання: документний прогін
    /// (<see cref="ModuleProfile.DocumentInputsScope"/>) — для будь-якого натискання; прогін області аркуша — для натискання того
    /// самого аркуша. Інакше (натискання документа після прогону аркуша, прохід читача, старий прогін без ключа) — як доти,
    /// <c>COALESCE(InputsAsOfUtc, StartedAt)</c>: перенесене поза областю те натискання перерахує.
    /// </para>
    /// <para>
    /// ⛔ A run of one sheet that carried nothing over (the other sheets have no results of methodologies) has not lowered the moment, and its start is newer
    /// than what the others hold; so are the numbers it is told by in the journal and among the runs. If what the press calculates is known only from before
    /// that run (<see cref="Persistence.FullCalculation.HeldSince"/>), there is nothing to measure from: the month is calculated, and that ends it.
    /// </para>
    /// <para>
    /// The profile is read only of runs that carried something over or did not calculate the whole month: usually none.
    /// </para>
    /// <para>
    /// ⚠ Огляд L #1342: перенесений затверджений аркуш, який ПІСЛЯ старту прогону повернули з «погоджено» (повернення лише
    /// матеріалізує), окремої перевірки тут не потребує: повернення — документний вхід D-562 (<c>wf.ApprovalEvent.FromStatus =
    /// Approved</c>, код 7 <c>NightlyInputChangeQuery.FirstChangeAsync</c>; перевідкриття періоду — код 6), а подія пізніша за
    /// старт прогону, тож і за цю межу — місяць рахується (наскрізний тест <c>Затверджений_аркуш_повернули_після_прогону…</c>).
    /// </para>
    /// </remarks>
    /// <param name="request">Натискання.</param>
    /// <param name="runs">Актуальні прогони місяців: Id, старт, <c>COALESCE(InputsAsOfUtc, StartedAt)</c>, whether it calculated the whole month.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Id прогону → межа входів (UTC без запасу); <c>null</c> - none: the month is to be calculated.</returns>
    internal async Task<Dictionary<long, DateTime?>> PlanningInputsAsync(
        RecalculationRequest request, IReadOnlyList<(long Id, DateTime StartedAt, DateTime Inputs, bool Full)> runs, CancellationToken ct)
    {
        var result = runs.DistinctBy(r => r.Id).ToDictionary(r => r.Id, r => (DateTime?)r.Inputs);
        var partial = runs.Where(r => r.Inputs < r.StartedAt || !r.Full).Select(r => r.Id).Distinct().ToList();
        if (partial.Count == 0)
        {
            return result;
        }

        var sameSheet = request.SheetDefId is { } sheet ? ModuleProfile.SheetInputsScope(sheet) : null;
        foreach (var run in await db.CalculationRuns
                     .AsNoTracking()
                     .Where(r => partial.Contains(r.Id))
                     .Select(r => new { r.Id, r.StartedAt, r.FullAsOfUtc, r.ModulesProfileJson })
                     .ToListAsync(ct)
                     .ConfigureAwait(false))
        {
            var scope = ModuleProfile.ReadInputsScope(run.ModulesProfileJson);
            if (scope == ModuleProfile.DocumentInputsScope || (sameSheet is not null && scope == sameSheet))
            {
                result[run.Id] = run.StartedAt;
            }
            else if (scope is not null
                     && !(Persistence.FullCalculation.HeldSince(run.FullAsOfUtc, run.ModulesProfileJson, request.SheetDefId) >= run.StartedAt))
            {
                result[run.Id] = null;
            }
        }

        return result;
    }

    private sealed record LastCalculation(long Id, long? Confirmed);

    /// <summary>The runs whose last calculation left no run of its own (<see cref="ModuleProfile.LastCalculationOf"/>), by run.</summary>
    /// <param name="runIds">Present runs of one document.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<Dictionary<long, long>> LastCalculationsAsync(IReadOnlyCollection<long> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
        {
            return [];
        }

        var asked = System.Text.Json.JsonSerializer.Serialize(runIds);
        return (await db.Database
                .SqlQuery<LastCalculation>(
                    $"""
                     SELECT r.Id, CAST(CASE WHEN ISJSON(r.ModulesProfileJson) = 1 THEN JSON_VALUE(r.ModulesProfileJson, '$.confirmedRun') END AS bigint) AS Confirmed
                       FROM calc.CalculationRun AS r
                      WHERE r.Id IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON({asked}) AS j)
                     """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(r => r.Confirmed is not null)
            .ToDictionary(r => r.Id, r => Math.Max(r.Id, r.Confirmed!.Value));
    }

    /// <summary>What a script reads of other months.</summary>
    /// <param name="Others">A month column by the number of another month, or it could not be told.</param>
    /// <param name="Plain">The columns it names without a month: one of them may be the code of a month column.</param>
    private readonly record struct MonthReads(bool Others, string[] Plain);

    /// <summary>Кеш «скрипт читає місячні колонки» за версією методології і її текстом (процес).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int VersionId, int TextHash), MonthReads> MonthReadCache = new();

    /// <summary>Script texts remembered at most; then the cache starts anew, and a text is compiled once more.</summary>
    private const int MaxMonthReadCache = 2_000;

    private static string[] PlainColumns(Ecr.Scripting.CompiledScript script)
        =>
        [
            .. script.RowFields.Concat(script.TableColumns.Values.SelectMany(c => c))
                .Where(f => !f.IsMonthly)
                .Select(f => f.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];

    /// <summary>
    /// Whether a script names a month column of the tables by its code and may take it in another month
    /// (<see cref="MonthColumnReads.TakesInOtherMonth"/>).
    /// </summary>
    /// <param name="plain">Columns by methodology; methodology 0 - a library, whoever imports it.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefIds">Its tables.</param>
    /// <param name="keptOnceOnly">
    /// F179: ask only of tables kept once a year (<see cref="YearSharedTables"/>). For who asks which periods of the document read a change: with a
    /// table per month each reads its own. Not for the months of one table, which are all on one page.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>One command, and a second one only if such a column is named. Without a router nobody can say how a table is kept: every one counts.</remarks>
    private async Task<bool> ReadsMonthColumnByCodeAsync(
        List<(int MethodologyId, string Column)> plain, long documentId, List<int> tableDefIds, bool keptOnceOnly, CancellationToken ct)
    {
        if (plain.Count == 0)
        {
            return false;
        }

        var names = plain.Select(p => p.Column).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var namedColumns = db.ColumnDefs
            .AsNoTracking()
            .Where(c => tableDefIds.Contains(c.TableDefId) && c.IsMonthColumn && c.MonthNumber != null && !c.IsDeleted && names.Contains(c.Code));
        if (keptOnceOnly && monthRouter is not null)
        {
            var keptOnce = YearSharedTables.Of(db, monthRouter.AllVersions).Select(t => t.Id);
            namedColumns = namedColumns.Where(c => keptOnce.Contains(c.TableDefId));
        }

        var months = (await namedColumns
                .Select(c => new { c.Code, c.MonthNumber })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(c => c.Code, c => c.MonthNumber!.Value, StringComparer.OrdinalIgnoreCase);
        var named = plain.Where(p => months.Contains(p.Column)).ToList();
        if (named.Count == 0 || named.Exists(p => p.MethodologyId == 0))
        {
            return named.Count > 0;
        }

        var methodologyIds = named.Select(p => p.MethodologyId).Distinct().ToList();
        var filled = (await MonthColumnReads.OnlyMonthsQuery(db, documentId, tableDefIds, methodologyIds)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(b => b.MethodologyId, b => b.Month);
        return named.Exists(p => filled[p.MethodologyId].Any(works => months[p.Column].Any(m => MonthColumnReads.TakesInOtherMonth(m, works))));
    }

    /// <summary>
    /// ✎ PERF-01: чи хоч одна методологія-скрипт, прив'язана до таблиць документа (і бібліотеки, які вона імпортує), читає
    /// місячні колонки рядка (<c>row.X[m]</c>, <see cref="Ecr.Scripting.RowFieldInfo.IsMonthly"/>) — індекс будь-який, тож скрипт
    /// місяця m може читати ВВЕДЕНЕ в іншому місяці, і каскаду формул (гілка «похідні») такого читання не видно. Тоді вхід
    /// будь-якого місяця року — вхід кожного (консервативно, як D-562 на рівні документа).
    /// </summary>
    /// <remarks>
    /// Усі версії методології (не лише чинна на дату) і текст, що не компілюється, — «читає» (помилитися можна лише в бік
    /// «рахувати»). Формульні методології місячних колонок рахують лише свій місяць (<c>MonthColumnArgumentsModule</c>, D-545).
    /// </remarks>
    private async Task<bool> ScriptsReadMonthColumnsAsync(long documentId, CancellationToken ct)
    {
        var tableDefIds = await DocumentInstancesQuery(db, documentId)
            .Select(i => i.TableDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var methodologyIds = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && tableDefIds.Contains(b.TableDefId))
            .Select(b => b.MethodologyId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var plain = new List<(int MethodologyId, string Column)>();
        var seen = new HashSet<int>();
        var pending = methodologyIds.ToList();
        for (var depth = 0; pending.Count > 0; depth++)
        {
            // ✎ Огляд L1: імпорти глибше за 8 рівнів не розібрано — невідомо, отже «читає» (рахувати).
            if (depth >= 8)
            {
                return true;
            }

            var batch = pending.Where(seen.Add).ToList();
            pending.Clear();
            if (batch.Count == 0)
            {
                break;
            }

            var versions = await db.MethodologyVersions
                .AsNoTracking()
                .Where(v => batch.Contains(v.MethodologyId) && v.Engine == Domain.Enums.MethodologyEngine.Script)
                .Select(v => new { v.Id, v.MethodologyId, v.ScriptText, v.NumericMode, Library = db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == Domain.Enums.MethodologyKind.Library) })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var version in versions)
            {
                var text = version.ScriptText ?? string.Empty;
                if (MonthReadCache.Count >= MaxMonthReadCache)
                {
                    MonthReadCache.Clear();
                }

                var reads = MonthReadCache.GetOrAdd((version.Id, string.GetHashCode(text, StringComparison.Ordinal)), _ =>
                {
                    var compiled = Ecr.Scripting.ScriptCompiler.Compile(
                        text, new Ecr.Scripting.ScriptCompileOptions(version.NumericMode, version.Library)).Script;
                    return compiled is null ? new MonthReads(true, []) : new MonthReads(ReadsOtherMonths(compiled), PlainColumns(compiled));
                });
                if (reads.Others)
                {
                    return true;
                }

                plain.AddRange(reads.Plain.Select(c => (version.Library ? 0 : version.MethodologyId, c)));
            }

            var versionIds = versions.Select(v => v.Id).ToList();
            pending.AddRange(await db.MethodologyImports
                .AsNoTracking()
                .Where(i => versionIds.Contains(i.MethodologyVersionId))
                .Select(i => i.ImportedMethodologyId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return await ReadsMonthColumnByCodeAsync(plain, documentId, tableDefIds, keptOnceOnly: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): доказ «зміна місяця m річного/квартального документа-джерела лишається в місяці m» — тоді
    /// каскад споживачів отримує місяці правки, а не весь рік. Кожна умова — інакше <c>false</c> (увесь рік):
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>кожна версія кожної методології, прив'язаної до таблиць документа, — рівня <c>Module</c> (модуль місячних колонок:
    /// аргументи — комірки СВОГО місяця, D-545); інший рівень читає що завгодно;</item>
    /// <item>скрипт (і кожна бібліотека, яку він імпортує, до 8 рівнів) компілюється, не читає місячної колонки ІНШОГО місяця
    /// (<see cref="ReadsOtherMonths"/> — та сама перевірка, що D-564a п. 7 і D-568) і не читає інших таблиць
    /// (<c>ReadTables</c>), nor takes a month column by its code (<see cref="ReadsMonthColumnByCodeAsync"/>);</item>
    /// <item>жодна формула версій документа не переносить місяць: зсув періоду, залежність на таблицю/діапазон без колонки,
    /// формула без колонки-цілі (рядкова), місячна колонка іншого місяця у формулі місячної, не-місячна ОБЧИСЛЮВАНА колонка у
    /// формулі місячної (річний підсумок у не-місячній колонці споживачі не читають — вони беруть лише місячні колонки й F_).
    /// Залежність формули від введеного іншого місяця, яку бачить прохід формул, однаково дала б не-місячну/іншу колонку в
    /// змінених — тут перевіряється те, що порахує лише сам прогін (результати методологій, відкладені крос-аркушні).</item>
    /// </list>
    /// Звернень: 4–6 (лише для <c>-auto</c> річного/квартального джерела з місяцями).
    /// </remarks>
    private async Task<bool> SourceKeepsMonthsAsync(long documentId, CancellationToken ct)
    {
        var instances = await DocumentTablesAsync(db, documentId, ct).ConfigureAwait(false);
        var tableDefIds = instances.Select(i => i.TableDefId).Distinct().ToList();
        var versionIds = instances.Select(i => i.TemplateVersionId).Distinct().ToList();

        var methodologyIds = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && tableDefIds.Contains(b.TableDefId))
            .Select(b => b.MethodologyId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var plain = new List<(int MethodologyId, string Column)>();
        var seen = new HashSet<int>();
        var pending = methodologyIds.ToList();
        for (var depth = 0; pending.Count > 0; depth++)
        {
            if (depth >= 8)
            {
                return false;
            }

            var batch = pending.Where(seen.Add).ToList();
            pending.Clear();
            if (batch.Count == 0)
            {
                break;
            }

            var versions = await db.MethodologyVersions
                .AsNoTracking()
                .Where(v => batch.Contains(v.MethodologyId))
                .Select(v => new { v.Id, v.MethodologyId, v.Engine, v.Level, v.ScriptText, v.NumericMode,
                                   Library = db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == Domain.Enums.MethodologyKind.Library) })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var version in versions)
            {
                // Рівень — лише прив'язаних (бібліотека сама не рахує, її читає скрипт, що імпортує).
                if (depth == 0 && !version.Library && version.Level != Domain.Enums.CalculationLevel.Module)
                {
                    return false;
                }

                if (version.Engine != Domain.Enums.MethodologyEngine.Script)
                {
                    continue;
                }

                var compiled = Ecr.Scripting.ScriptCompiler.Compile(
                    version.ScriptText ?? string.Empty,
                    new Ecr.Scripting.ScriptCompileOptions(version.NumericMode, version.Library)).Script;
                if (compiled is null || compiled.ReadTables.Count > 0 || ReadsOtherMonths(compiled))
                {
                    return false;
                }

                plain.AddRange(PlainColumns(compiled).Select(c => (version.Library ? 0 : version.MethodologyId, c)));
            }

            var scriptVersionIds = versions.Where(v => v.Engine == Domain.Enums.MethodologyEngine.Script).Select(v => v.Id).ToList();
            pending.AddRange(await db.MethodologyImports
                .AsNoTracking()
                .Where(i => scriptVersionIds.Contains(i.MethodologyVersionId))
                .Select(i => i.ImportedMethodologyId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        if (await ReadsMonthColumnByCodeAsync(plain, documentId, tableDefIds, keptOnceOnly: false, ct).ConfigureAwait(false))
        {
            return false;
        }

        const Domain.Enums.CellDataType formula = Domain.Enums.CellDataType.Formula;
        const Domain.Enums.CellDataType calculated = Domain.Enums.CellDataType.Calculated;
        return !await (
                from d in db.FormulaDependencies.AsNoTracking()
                join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals f.Id
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
                where versionIds.Contains(sh.TemplateVersionId) && !f.IsDeleted
                join c in db.ColumnDefs.AsNoTracking() on d.ColumnDefId equals (int?)c.Id into cs
                from c in cs.DefaultIfEmpty()
                join tc in db.ColumnDefs.AsNoTracking() on f.ColumnDefId equals (int?)tc.Id into tcs
                from tc in tcs.DefaultIfEmpty()
                where (d.PeriodOffset != null && d.PeriodOffset != 0)
                      || (d.ColumnDefId == null && d.TableDefId != null)
                      || (tc == null && (d.ColumnDefId != null || d.TableDefId != null))
                      || (c != null && tc != null && c.IsMonthColumn && tc.IsMonthColumn && c.MonthNumber != tc.MonthNumber)
                      || (c != null && tc != null && !c.IsMonthColumn && tc.IsMonthColumn
                          && (c.DataType == formula || c.DataType == calculated))
                select d.FormulaDefId)
            .AnyAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Чи скрипт читає місячну колонку з індексом, ІНШИМ за свій місяць: кожен виклик <c>$month</c>/<c>$cellMonth</c> у
    /// скомпільованому дереві, чий індекс не дослівно <c>[Period].Sequence</c> (<c>row.X[period.Month]</c>). Змінна з тим самим
    /// значенням, <c>row.X[3]</c>, <c>row.X[m-1]</c>, цикл — «читає інші» (консервативно).
    /// </summary>
    /// <param name="script">Скомпільований скрипт.</param>
    internal static bool ReadsOtherMonths(Ecr.Scripting.CompiledScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (!script.RowFields.Any(f => f.IsMonthly) && script.ReadTables.Count == 0)
        {
            return false;
        }

        var printed = new System.Text.StringBuilder();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var unknown = false;
        void Walk(object? value, int depth)
        {
            if (value is null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum
                || value is decimal or DateTime or DateOnly or TimeSpan or Guid
                || !visited.Add(value))
            {
                return;
            }

            // ✎ Огляд L1: дерево глибше за стелю — не розібране до кінця, отже «читає».
            if (depth > 64)
            {
                unknown = true;
                return;
            }

            if (value is Ecr.Expressions.Ast.AstNode node)
            {
                printed.Append(Ecr.Expressions.Ast.AstPrinter.Print(node)).AppendLine();
                return;
            }

            if (value is System.Collections.IDictionary dictionary)
            {
                foreach (var item in dictionary.Values)
                {
                    Walk(item, depth + 1);
                }

                return;
            }

            if (value is System.Collections.IEnumerable sequence)
            {
                foreach (var item in sequence)
                {
                    Walk(item, depth + 1);
                }

                return;
            }

            var type = value.GetType();
            if (type.Namespace?.StartsWith("Ecr.", StringComparison.Ordinal) != true)
            {
                // ✎ Огляд L1: невідомий тип значення може ховати вираз — «читає» (рахувати), а не пропуск.
                unknown = true;
                return;
            }

            foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length == 0)
                {
                    Walk(property.GetValue(value), depth + 1);
                }
            }
        }

        Walk(script, 0);
        if (unknown)
        {
            return true;
        }

        var text = printed.ToString();
        var all = MonthCall().Count(text) + CellMonthCall().Count(text);
        var own = OwnMonthCall().Count(text) + OwnCellMonthCall().Count(text);
        return all > own;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\$month\(")]
    private static partial System.Text.RegularExpressions.Regex MonthCall();

    [System.Text.RegularExpressions.GeneratedRegex(@"\$cellMonth\(")]
    private static partial System.Text.RegularExpressions.Regex CellMonthCall();

    [System.Text.RegularExpressions.GeneratedRegex(@"\$month\('[^']*', \[Period\]\.Sequence, ")]
    private static partial System.Text.RegularExpressions.Regex OwnMonthCall();

    [System.Text.RegularExpressions.GeneratedRegex(@"\$cellMonth\('[^']*', '[^']*', \[Period\]\.Sequence\)")]
    private static partial System.Text.RegularExpressions.Regex OwnCellMonthCall();

    /// <summary>
    /// Перевірка документних входів D-562 (усі гілки, крім правок комірок) від межі <c>since</c>: версії шаблону документа й
    /// зв'язки документів-джерел читаються один раз.
    /// </summary>
    /// <remarks>
    /// ✎ PERF-06b (<c>D-572</c>): гілку документів-джерел (8) перевіряє не перша функція (рівень документа), а друга —
    /// помісячно (<see cref="SourceMonthsProbe"/>); <c>null</c> — документ не споживач. Зміна самої зв'язки (<c>UpdatedAt</c>) —
    /// рівень документа, як доти.
    /// </remarks>
    private async Task<(Func<DateTime, Task<bool>> DocumentLevel,
            Func<IReadOnlyList<(int Month, DateTime Since)>, Task<HashSet<int>>>? SourceMonths)>
        DocumentLevelProbeAsync(
            int projectId, long documentId, int year, CancellationToken ct, MonthProbe? probe = null,
            Dictionary<int, QuarterRecord>? oldQuarters = null)
    {
        var versions = (await DocumentTablesAsync(db, documentId, ct).ConfigureAwait(false))
            .Select(t => new { t.TemplateVersionId, t.TemplateId })
            .Distinct()
            .OrderBy(x => x.TemplateVersionId)
            .ToList();
        if (versions.Count > MaxNightlyTemplateVersions)
        {
            return (_ => Task.FromResult(true), null);
        }

        var context = new NightlyContext(projectId, year, SkipUnchanged: true);
        var sources = new List<(int ConsumerTemplateId, NightlySource Source)>();
        foreach (var templateId in versions.Select(v => v.TemplateId).Distinct())
        {
            sources.AddRange((await NightlySourcesOfAsync(templateId, context, ct).ConfigureAwait(false)).Select(s => (templateId, s)));
        }

        var sourceDocuments = sources.SelectMany(s => s.Source.DocumentIds).Where(id => id != documentId).Distinct().ToArray();
        if (sources.Exists(s => s.Source.Overflow) || sourceDocuments.Length > MaxNightlySourceDocuments)
        {
            return (_ => Task.FromResult(true), null);
        }

        int[] templateVersionIds = [.. versions.Select(v => v.TemplateVersionId).Distinct()];
        Func<DateTime, Task<bool>> documentLevel = async since =>
            sources.Exists(s => s.Source.UpdatedAt is { } updated && updated >= since)
            || await NightlyInputChangeQuery
                .FirstChangeAsync(
                    db, new NightlyInputProbe(projectId, documentId, since, templateVersionIds, []), ct)
                .ConfigureAwait(false) is not null;

        return (documentLevel, sourceDocuments.Length == 0
            ? null
            : months => SourceMonthsProbe(projectId, documentId, year, sources, months, ct, probe, oldQuarters));
    }

    /// <summary>
    /// ✎ integ-recalc-source-skew: the source state seen by the current run of each of <paramref name="months"/>
    /// (<c>CalculationRun.SourceStateJson</c>, P-1123-20), and the state now - DATA watermarks instead of the D-562 clock.
    /// <c>null</c> - nothing to compare against (no graph, snapshot failed): the whole source branch falls back to time, as before.
    /// </summary>
    /// <remarks>
    /// Two queries per press regardless of the number of months and sources: the recorded month states and the "now" snapshot
    /// (<see cref="Persistence.DocumentSourceIssues.SourceStatesJsonAsync"/> - the same one the run records at start; the fingerprint
    /// is cached by the source token). The snapshot is taken BEFORE the run: a source change between it and the read causes one more recalculation
    /// next time (safe) rather than a skip.
    /// </remarks>
    private async Task<SeenSourceStates?> SourceWatermarksAsync(
        int projectId, long documentId, int year, IReadOnlyList<(int Month, DateTime Since)> months, MonthProbe? probe, CancellationToken ct,
        Dictionary<int, QuarterRecord>? oldQuarters = null)
    {
        if (dependencyGraph is null)
        {
            return null;
        }

        int[] periods = [.. months.Select(m => m.Month).Distinct()];
        var newest = (await db.CalculationRuns.AsNoTracking()
                .Where(CurrentAsOf(probe))
                .Where(r => r.ProjectId == projectId && r.DocumentId == documentId
                            && r.PeriodKey != null && periods.Contains(r.PeriodKey.Value))
                .Select(r => new { r.Id, Period = r.PeriodKey!.Value, r.SourceStateJson })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(r => r.Period)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.Id)!);
        var recorded = newest.ToDictionary(r => r.Key, r => SeenSourceStates.Parse(r.Value.SourceStateJson));
        if (recorded.Values.All(r => r is null))
        {
            return null;
        }

        string current;
        string? legacy = null;
        try
        {
            var issues = new Persistence.DocumentSourceIssues(db, dependencyGraph);
            current = await issues.SourceStatesJsonAsync(documentId, [year], ct).ConfigureAwait(false);

            // ✎ Review L #1353: v1 records (partial runs carry the state over) are compared with "now" in v1 - otherwise every sheet
            // press would go to the journals with the 60-minute margin until a full run rewrites the state.
            if (SeenSourceStates.HasLegacy(recorded.Values))
            {
                legacy = await issues.SourceStatesJsonAsync(documentId, [year], ct, legacy: true).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Snapshot failure - the source branch falls back to time, as before (safe: wakes rather than skips).
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return null;
        }

        foreach (var (month, run) in newest)
        {
            if (oldQuarters is not null && Persistence.DocumentSourceIssues.WithQuarters(run.SourceStateJson, current) is not null)
            {
                oldQuarters[month] = new QuarterRecord(run.Id, month, run.SourceStateJson!, current);
            }
        }

        return SeenSourceStates.Parse(current) is { } now ? new SeenSourceStates(recorded, now, SeenSourceStates.Parse(legacy)) : null;
    }

    /// <summary>F231: a run that recorded the quarters of its sources under the old numbers.</summary>
    /// <param name="Id">The run.</param>
    /// <param name="Period">Its period.</param>
    /// <param name="Recorded">Its state.</param>
    /// <param name="Current">The state now.</param>
    private sealed record QuarterRecord(long Id, int Period, string Recorded, string Current);

    /// <summary>What <see cref="KeepQuartersAsync"/> writes into a run.</summary>
    /// <param name="Id">The run.</param>
    /// <param name="S">Its state with the quarters under their own numbers (<see cref="Persistence.DocumentSourceIssues.WithQuarters"/>).</param>
    private sealed record KeptState(long Id, string S);

    /// <summary>
    /// F231: a quarter nothing has changed for is not calculated, so no new run records its sources, and the note "calculated from older source
    /// data" would stay after every press. Its present run gets the quarters under their own numbers: the month if the run calculated all of it,
    /// otherwise only the sheets it calculated. A sheet that is approved has kept its numbers, and its note comes back when it is returned.
    /// </summary>
    /// <remarks>At most three commands, whatever the number of runs; none when no run has quarters under the old numbers.</remarks>
    /// <returns>The periods whose run does not say what it calculated: nothing was written, only a new run removes the note.</returns>
    private async Task<List<int>> KeepQuartersAsync(long documentId, List<QuarterRecord> runs, CancellationToken ct)
    {
        if (runs.Count == 0)
        {
            return [];
        }

        var ids = runs.ConvertAll(r => r.Id);
        var judged = await db.CalculationRuns.AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => new { r.Id, r.StartedAt, r.FullAsOfUtc, r.ModulesProfileJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var full = judged
            .Where(r => Persistence.FullCalculation.ByItself(r.StartedAt, r.FullAsOfUtc, r.ModulesProfileJson)).Select(r => r.Id).ToHashSet();
        var openOnly = judged
            .Where(r => !full.Contains(r.Id) && Persistence.FullCalculation.HoldsOpenSheets(r.StartedAt, r.FullAsOfUtc, r.ModulesProfileJson))
            .Select(r => r.Id).ToHashSet();
        var periods = runs.Where(r => openOnly.Contains(r.Id)).Select(r => r.Period).ToList();
        var sheets = periods.Count == 0
            ? []
            : (await (
                    from i in db.TableInstances.AsNoTracking()
                    where i.DocumentId == documentId && periods.Contains(i.PeriodKeyValue)
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    where !db.ApprovalStates.Any(x => x.DocumentId == documentId && x.PeriodKey == i.PeriodKeyValue
                                                      && x.SheetDefId == t.SheetDefId && x.SheetCopyId == i.SheetCopyId
                                                      && x.Status == Domain.Enums.DocumentStatus.Approved)
                    select new { Period = i.PeriodKeyValue, t.SheetDefId, i.SheetCopyId })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ConvertAll(s => (s.Period, Sheet: (s.SheetDefId, s.SheetCopyId)));

        var unsaid = runs.Where(r => !full.Contains(r.Id) && !openOnly.Contains(r.Id)).Select(r => r.Period).ToList();
        var kept = new List<KeptState>();
        foreach (var run in runs)
        {
            var state = full.Contains(run.Id)
                ? Persistence.DocumentSourceIssues.WithQuarters(run.Recorded, run.Current)
                : openOnly.Contains(run.Id)
                    ? Persistence.DocumentSourceIssues.WithQuarters(
                        run.Recorded, run.Current, [.. sheets.Where(s => s.Period == run.Period).Select(s => s.Sheet)])
                    : null;
            if (state is not null)
            {
                kept.Add(new KeptState(run.Id, state));
            }
        }

        if (kept.Count == 0)
        {
            return unsaid;
        }

        var asked = System.Text.Json.JsonSerializer.Serialize(kept);
        await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE r
               SET SourceStateJson = j.S
              FROM OPENJSON({asked}) WITH (Id bigint, S nvarchar(max)) AS j
             INNER LOOP JOIN calc.CalculationRun AS r WITH (FORCESEEK (PK_CalculationRun (Id))) ON r.Id = j.Id
             WHERE r.Status = N'Current'
            """,
            ct).ConfigureAwait(false);
        return unsaid;
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): помісячна гілка документів-джерел B179 детектора кнопки (<c>D-564a</c> п. 5) — які з
    /// <paramref name="months"/> (місяць споживача, його межа входів) треба рахувати через зміну джерела.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Місяць споживача P читає за обсягом ребра графа зв'язки × шаблон-споживач (<see cref="Ecr.Expressions.Binding.PeriodScope"/>): «місяць» — місяці
    /// періоду P; «рік» з літеральними місяцями — ці місяці; «рік» — усі місяці року P. Покривні періоди джерела — його періоди
    /// року P, що володіють хоч одним із цих місяців (<see cref="Persistence.DocumentSourceGate.OwnedMonths"/>: місячний — свій, квартальний —
    /// три, річний — усі). P будиться, якщо після межі P у покривному періоді: правка комірки (крім записів перерахунку), новий
    /// актуальний прогін джерела (результати його методологій), подія погодження; а також правка НЕ-місячної колонки якоря року
    /// джерела в таблиці з місячними колонками (загальні дані року річної розкладки, D-540) чи додавання/видалення рядка джерела
    /// (рядок року — у всіх місяцях). Не-місячна колонка таблиці БЕЗ місячних колонок — дані свого періоду (покривний період).
    /// </para>
    /// <para>
    /// «Усе» (рік не впізнано), граф недоступний чи ребра немає — рівень документа, як доти: будь-яка зміна джерела після межі.
    /// Один запит на виклик (≤ 12 місяців × документи джерела × покривні періоди), плюс знімок графа (кеш процесу) і періоди
    /// документів джерела.
    /// </para>
    /// </remarks>
    private async Task<HashSet<int>> SourceMonthsProbe(
        int projectId, long documentId, int year, IReadOnlyList<(int ConsumerTemplateId, NightlySource Source)> sources,
        IReadOnlyList<(int Month, DateTime Since)> months, CancellationToken ct, MonthProbe? probe = null,
        Dictionary<int, QuarterRecord>? oldQuarters = null)
    {
        var woken = new HashSet<int>();
        if (months.Count == 0)
        {
            return woken;
        }

        var snapshot = dependencyGraph is null ? null : await dependencyGraph.GetAsync(ct).ConfigureAwait(false);
        var consumerKind = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.PeriodKind)
            .FirstAsync(ct).ConfigureAwait(false);

        var documentIds = sources.SelectMany(s => s.Source.DocumentIds).Where(id => id != documentId).Distinct().ToList();
        var (fromKey, toKey) = ((year * 100) + 1, (year * 100) + 99);
        var periods = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where documentIds.Contains(i.DocumentId) && i.PeriodKeyValue >= fromKey && i.PeriodKeyValue <= toKey
                          && i.SheetCopyId == null
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    select new { i.DocumentId, i.PeriodKeyValue, p.PeriodKind })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(x => x.DocumentId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new HashSet<(int P, DateTime Since, long Document, int? Covering, int? Anchor)>();
        var seen = await SourceWatermarksAsync(projectId, documentId, year, months, probe, ct, oldQuarters).ConfigureAwait(false);
        foreach (var (consumerTemplateId, source) in sources)
        {
            var edges = snapshot?.TemplateDependencies
                .Where(d => d.EdgeKey == source.EdgeKey && d.ConsumerTemplateId == consumerTemplateId)
                .Select(d => d.Scope)
                .ToList();
            Ecr.Expressions.Binding.PeriodScope? scope = edges is { Count: > 0 } ? edges.Aggregate((a, b) => a.Join(b)) : null;

            foreach (var sourceDocument in source.DocumentIds.Where(id => id != documentId))
            {
                foreach (var (month, since) in months)
                {
                    if (scope is not { Kind: not Ecr.Expressions.Binding.PeriodScopeKind.All } known)
                    {
                        rows.Add((month, since, sourceDocument, null, null));
                        continue;
                    }

                    var read = known.Kind == Ecr.Expressions.Binding.PeriodScopeKind.Month
                        ? Persistence.DocumentSourceGate.OwnedMonths(consumerKind, month % 100).ToHashSet()
                        : known.MonthMask != 0
                            ? Enumerable.Range(1, 12).Where(m => (known.MonthMask & (1 << m)) != 0).ToHashSet()
                            : Enumerable.Range(1, 12).ToHashSet();
                    var own = periods.GetValueOrDefault(sourceDocument) ?? [];
                    var anchor = own.Where(p => p.PeriodKeyValue / 100 == month / 100).Select(p => (int?)p.PeriodKeyValue).Min();
                    var prefix = string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{Persistence.SourceLink.StatePrefixOfEdge(source.EdgeKey)}:{sourceDocument}:");
                    foreach (var covering in own.Where(p => p.PeriodKeyValue / 100 == month / 100
                                                           && Persistence.DocumentSourceGate.OwnedMonths(p.PeriodKind, p.PeriodKeyValue % 100).Any(read.Contains)))
                    {
                        switch (seen?.Changed(month, prefix, covering.PeriodKeyValue))
                        {
                            case true:
                                woken.Add(month);
                                break;
                            case null:
                                rows.Add((month, since, sourceDocument, covering.PeriodKeyValue, anchor));
                                break;
                        }
                    }

                    // H04: a month the source has no instance of can still be read from another one; only the recorded state tells of a change.
                    // A source is a document of the same project, so its periods are as long as the reader's.
                    foreach (var absent in read.Select(m => Persistence.DocumentSourceIssues.OwnerPeriod(consumerKind, month / 100, m)).Distinct()
                                 .Where(p => own.TrueForAll(o => o.PeriodKeyValue != p)))
                    {
                        if (seen?.Changed(month, prefix, absent) == true)
                        {
                            woken.Add(month);
                        }
                    }

                    // Рядки джерела (будь-який період) і не-місячні колонки якоря — дані року для кожного місяця.
                    if (anchor is { } a)
                    {
                        switch (seen?.Changed(month, prefix, null))
                        {
                            case true:
                                woken.Add(month);
                                break;
                            case null:
                                // A known state that is different now: the journal then says what changed, a formula number included.
                                // Without a known state the entries of a recalculation stay out, as before.
                                rows.Add((month, since, sourceDocument, seen?.Knows(month, prefix) == true ? -2 : 0, a));
                                break;
                        }
                    }
                }
            }
        }

        rows.RemoveWhere(r => woken.Contains(r.P));
        if (rows.Count == 0)
        {
            return woken;
        }

        woken.UnionWith(await db.Database
            .SqlQuery<int>(SourceMonthChangeSql.For(rows))
            .OrderBy(p => p)
            .Take(months.Count)
            .ToListAsync(ct)
            .ConfigureAwait(false));
        return woken;
    }

    /// <summary>
    /// Пізніші за <paramref name="step"/> відкриті місяці, що читають обчислені числа кроку (<see cref="CrossReadsAsync"/>), —
    /// у решту плану (те саме правило, що вирішує план, тож наступне натискання їх не «знайде» вдруге).
    /// </summary>
    /// <remarks>
    /// Лише ПІЗНІШІ: план іде за зростанням, тож дописане рахується після кроку з уже новими числами; читачі РАНІШЕ за крок
    /// (<c>[Period:#k]</c>, k пізніше) — задача формул, як і в повному ланцюжку (<c>EnqueueReadersAsync</c>).
    /// </remarks>
    private async Task<IReadOnlyList<int>> ExtendWithLaterReadersAsync(
        long documentId, int step, IReadOnlyList<int> open, IReadOnlyList<int> remaining, CancellationToken ct)
    {
        var reads = await CrossReadsAsync(documentId, ct).ConfigureAwait(false);
        var later = open.Where(q => q > step && !remaining.Contains(q) && reads(step, q)).ToList();
        return later.Count == 0 ? remaining : [.. remaining.Concat(later).Distinct().Order()];
    }

    /// <summary>Залежності формул документа, що читають ОБЧИСЛЕНІ числа іншого місяця (кеш на виконання задачі).</summary>
    /// <remarks>Ключ — документ: прогноз каскаду (<see cref="ISourceCascadePlanner.PlanSourceCascadeAsync"/>) питає кілька документів одним екземпляром.</remarks>
    private Func<int, int, bool>? _crossReads;

    /// <summary>Документ, для якого обчислено <see cref="_crossReads"/> (ставиться разом із ним, лише після успіху).</summary>
    private long _crossReadsDocumentId;

    /// <summary>
    /// ✎ D-581 (огляд M1): залежності формул за набором версій шаблону — прогноз каскаду питає ~200 документів-споживачів
    /// одного шаблону, тож правило читається раз на набір версій, а не раз на документ.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyList<CrossReadDependency>?> _crossReadRules = new(StringComparer.Ordinal);

    /// <summary>✎ D-581: якорі років проєкту (найраніший місяць календаря року) — раз на проєкт.</summary>
    private readonly Dictionary<int, Dictionary<int, int>> _yearAnchors = [];

    /// <summary>Міжмісячна залежність формули (див. <see cref="CrossReadsAsync"/>).</summary>
    internal sealed record CrossReadDependency(
        byte Kind, short? Offset, int? Column, bool MonthColumn, byte? Month, bool TableHasComputedMonths, bool AnnualOfRoutedTable);

    /// <summary>
    /// ✎ Огляд H1: чи місяць <c>reader</c> читає обчислені числа ранішого місяця <c>owner</c> (обидва — ключі одного року) — за
    /// залежностями формул версій шаблону документа (<c>cfg.FormulaDependency</c>), без годинника й без пам'яті ланцюжка.
    /// </summary>
    /// <remarks>
    /// <para>Читання (лише читач ПІЗНІШИЙ за власника — план іде за зростанням):</para>
    /// <list type="bullet">
    ///   <item>зсув <c>[Period:-k]</c> (будь-який вид, крім абсолютного): читач = власник + k;</item>
    ///   <item>абсолютний <c>[Period:#m]</c>: власник — місяць m, читач — будь-який пізніший;</item>
    ///   <item>місячна колонка <c>Formula</c>/<c>Calculated</c> (<c>IsMonthColumn</c>) без зсуву: власник — місяць колонки (Q-17),
    ///   читач — будь-який пізніший;</item>
    ///   <item>залежність без колонки (таблиця, діапазон) на таблицю, що має обчислювані місячні колонки, — будь-який місяць;</item>
    ///   <item>✎ повторний огляд M-a: не-місячна колонка <c>Formula</c>/<c>Calculated</c> таблиці з місячними колонками (річне
    ///   значення, власник — якір року) без зсуву: власник — якір, читач — будь-який пізніший місяць.</item>
    /// </list>
    /// <para>
    /// Лише колонки <c>Formula</c>/<c>Calculated</c> (зміну ВВЕДЕНОГО ловлять гілки входів і «похідних»). Залежність без колонки
    /// — консервативно «обчислена». Помилитися можна лише в бік «рахувати».
    /// </para>
    /// </remarks>
    private async Task<Func<int, int, bool>> CrossReadsAsync(long documentId, CancellationToken ct)
    {
        if (_crossReads is not null && _crossReadsDocumentId == documentId)
        {
            return _crossReads;
        }

        var reads = await CrossReadsCoreAsync(documentId, ct).ConfigureAwait(false);
        (_crossReads, _crossReadsDocumentId) = (reads, documentId);
        return reads;
    }

    private async Task<Func<int, int, bool>> CrossReadsCoreAsync(long documentId, CancellationToken ct)
    {
        var versionIds = (await DocumentTablesAsync(db, documentId, ct).ConfigureAwait(false))
            .Select(t => t.TemplateVersionId)
            .Distinct()
            .Order()
            .ToList();

        // ✎ Повторний огляд M-b: версій понад стелю — перелік залежностей неповний: кожен пізніший місяць читає кожен раніший.
        if (versionIds.Count > CrossReadVersionLimit)
        {
            return static (owner, reader) => reader > owner;
        }

        // ✎ Повторний огляд M-a: якір року (найраніший місяць календаря року проєкту) — власник не-місячних колонок
        // маршрутизованих таблиць (річні значення, Q-17/D-474).
        var projectId = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId)
            .FirstAsync(ct).ConfigureAwait(false);
        if (!_yearAnchors.TryGetValue(projectId, out var anchors))
        {
            anchors = (await db.Periods.AsNoTracking().Where(p => p.ProjectId == projectId).Select(p => p.PeriodKeyValue)
                    .ToListAsync(ct).ConfigureAwait(false))
                .GroupBy(k => k / 100)
                .ToDictionary(g => g.Key, g => g.Min());
            _yearAnchors[projectId] = anchors;
        }

        var deps = await CrossReadRulesAsync(versionIds, ct).ConfigureAwait(false);
        return BuildReads(deps, anchors);
    }

    /// <summary>Правило «читач читає обчислене власника» з залежностей і якорів року (<c>null</c> — кожен пізніший читає кожен раніший).</summary>
    private static Func<int, int, bool> BuildReads(IReadOnlyList<CrossReadDependency>? deps, Dictionary<int, int> anchors)
    {
        if (deps is null)
        {
            return static (owner, reader) => reader > owner;
        }

        return (owner, reader) =>
        {
            if (reader <= owner || reader / 100 != owner / 100)
            {
                return reader > owner;
            }

            var (o, r) = (owner % 100, reader % 100);
            var isAnchor = !anchors.TryGetValue(owner / 100, out var anchor) || anchor == owner;
            return deps.Any(x =>
                (x.Kind == AbsoluteDependencyKind && x.Offset == o)
                || ((x.Offset ?? 0) == 0 && x.AnnualOfRoutedTable && isAnchor)
                || (x.Kind != AbsoluteDependencyKind && x.Offset is < 0 and var back && r + back == o)
                || ((x.Offset ?? 0) == 0 && x.MonthColumn && x.Month == o)
                || ((x.Offset ?? 0) == 0 && x.Column == null && x.TableHasComputedMonths));
        };
    }

    /// <summary>Залежності формул набору версій (кеш на екземпляр, <see cref="_crossReadRules"/>); <c>null</c> — понад стелю.</summary>
    internal async Task<IReadOnlyList<CrossReadDependency>?> CrossReadRulesAsync(IReadOnlyCollection<int> versionIds, CancellationToken ct)
    {
        var ids = versionIds.Order().ToList();
        var key = string.Join(',', ids);
        if (!_crossReadRules.TryGetValue(key, out var deps))
        {
            deps = metadataCache is null
                ? await ReadCrossReadRulesAsync(ids, ct).ConfigureAwait(false)
                : await KeptCrossReadRulesAsync(metadataCache, ids, ct).ConfigureAwait(false);
            _crossReadRules[key] = deps;
        }

        return deps;
    }

    /// <summary>Cache kind of <see cref="KeptCrossReadRulesAsync"/> in <see cref="Application.Ports.IMetadataCache"/>.</summary>
    internal const string CrossReadRulesCacheKind = "recalc-cross-read-rules";

    /// <summary>The rules of one version; <paramref name="Frozen"/> - it was already published when they were read.</summary>
    private sealed record VersionCrossReads(bool Frozen, IReadOnlyList<CrossReadDependency>? Rules);

    /// <summary>
    /// The rules of the versions, version by version: those of a published version are kept (its formulas, columns and dependencies do
    /// not change), those of a draft are read each time.
    /// </summary>
    private async Task<IReadOnlyList<CrossReadDependency>?> KeptCrossReadRulesAsync(
        Application.Ports.IMetadataCache cache, List<int> versionIds, CancellationToken ct)
    {
        var all = new HashSet<CrossReadDependency>();
        foreach (var id in versionIds)
        {
            var kept = await cache.GetDerivedAsync(id, CrossReadRulesCacheKind, LoadAsync, ct).ConfigureAwait(false);
            var rules = kept.Frozen ? kept.Rules : await ReadCrossReadRulesAsync([id], ct).ConfigureAwait(false);
            if (rules is null)
            {
                return null;
            }

            all.UnionWith(rules);

            // The status is read BEFORE the rules: a version published in between is taken for a draft and read again, never the
            // rules of a draft for those of a published version.
            async Task<VersionCrossReads> LoadAsync(CancellationToken token)
                => await db.TemplateVersions.AsNoTracking()
                    .AnyAsync(
                        v => v.Id == id && (v.Status == Domain.Enums.TemplateVersionStatus.Published
                                            || v.Status == Domain.Enums.TemplateVersionStatus.Deprecated),
                        token)
                    .ConfigureAwait(false)
                    ? new VersionCrossReads(true, await ReadCrossReadRulesAsync([id], token).ConfigureAwait(false))
                    : new VersionCrossReads(false, null);
        }

        return all.Count > MaxCrossReads ? null : [.. all];
    }

    /// <summary>The rules of the versions from the database; <c>null</c> - more than <see cref="MaxCrossReads"/>.</summary>
    private async Task<IReadOnlyList<CrossReadDependency>?> ReadCrossReadRulesAsync(List<int> ids, CancellationToken ct)
    {
        const Domain.Enums.CellDataType formula = Domain.Enums.CellDataType.Formula;
        const Domain.Enums.CellDataType calculated = Domain.Enums.CellDataType.Calculated;
        // ✎ integ-recalc-chain (AC-2): таблиці з місячними колонками — ОДИН згрупований підзапит, з'єднаний двічі, а не
        // корельований EXISTS на кожен рядок залежності: на копії live b88 (doc 96, 28,6 тис. залежностей версії) EXISTS
        // давав спули — 771 тис. читань і ~0,85–1 с на кожне натискання; так — ~30 тис. читань, ~0,1 с, ті самі рядки.
        var routedTables =
            from x in db.ColumnDefs.AsNoTracking()
            where !x.IsDeleted && x.IsMonthColumn
            group x by x.TableDefId into g
            select new
            {
                TableDefId = (int?)g.Key,
                HasComputed = g.Max(x => x.DataType == formula || x.DataType == calculated ? 1 : 0),
            };
        var found = await (
                from d in db.FormulaDependencies.AsNoTracking()
                join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals f.Id
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
                where ids.Contains(sh.TemplateVersionId) && !f.IsDeleted
                join c in db.ColumnDefs.AsNoTracking() on d.ColumnDefId equals (int?)c.Id into cs
                from c in cs.DefaultIfEmpty()
                join rf in routedTables on d.TableDefId equals rf.TableDefId into rfs
                from rf in rfs.DefaultIfEmpty()
                join rc in routedTables on (int?)c.TableDefId equals rc.TableDefId into rcs
                from rc in rcs.DefaultIfEmpty()
                select new
                {
                    Kind = d.DependsOnKind,
                    Offset = d.PeriodOffset,
                    Column = (int?)c.Id,
                    Computed = c == null || c.DataType == formula || c.DataType == calculated,
                    MonthColumn = c != null && c.IsMonthColumn,
                    Month = c == null ? null : c.MonthNumber,
                    TableHasComputedMonths = d.TableDefId != null && rf.TableDefId != null && rf.HasComputed == 1,
                    AnnualOfRoutedTable = c != null && !c.IsMonthColumn && rc.TableDefId != null,
                })
            .Where(x => x.Computed && ((x.Offset != null && x.Offset != 0) || x.MonthColumn || x.AnnualOfRoutedTable
                                       || (x.Column == null && x.TableHasComputedMonths)))
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Понад стелю — перелік неповний: кожен пізніший місяць читає кожен раніший (консервативно; null у кеші).
        return found.Count > MaxCrossReads
            ? null
            : [.. found.Select(x => new CrossReadDependency(
                x.Kind, x.Offset, x.Column, x.MonthColumn, x.Month, x.TableHasComputedMonths, x.AnnualOfRoutedTable))];
    }

    /// <summary>Вид залежності «абсолютний період» (<c>[Period:#k]</c>), як у <c>CrossPeriodReaders</c>.</summary>
    private const byte AbsoluteDependencyKind = 5;

    /// <summary>
    /// Стеля версій шаблону документа для переліку залежностей (типово — як у нічному рішенні); понад неї — «кожен пізніший
    /// читає кожен раніший». Тести знижують її.
    /// </summary>
    internal int CrossReadVersionLimit { get; init; } = MaxNightlyTemplateVersions;

    /// <summary>Стеля переліку міжперіодних залежностей; понад неї — «кожен пізніший читає кожен раніший».</summary>
    private const int MaxCrossReads = 5000;

    /// <summary>Підсумок «пропущено незмінні місяці» (з підсумком журналу аркушів, якщо він є).</summary>
    internal static JobProgressMessageEnvelope SkippedUnchangedEnvelope(
        IReadOnlyList<int> skipped, JobProgressMessageEnvelope? sheetLog)
        => new(
            sheetLog is null ? SkippedUnchangedKey : SkippedUnchangedWithLogKey,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["count"] = skipped.Count.ToString(CultureInfo.InvariantCulture),
                ["months"] = string.Join(
                    ", ",
                    skipped.Order().Select(p => string.Create(CultureInfo.InvariantCulture, $"{p / 100:D4}-{p % 100:D2}"))),
            },
            Inner: sheetLog);
}
