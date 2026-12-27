using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-atomic-visibility, review MED-1(b) (coordinator handoff 21.12: Quartz year press x2 against main): what the
/// steps of ONE in-process chain (<see cref="ExecuteInProcessChainAsync"/>) share. Main computed a Quartz year as one job -
/// one document lock, one registry wait, one start, one read of period states, approvals and bindings, one owner-year
/// prefetch. Step 4 made the year twelve full steps, each paying all of it again (2x time and SQL CPU on a live copy).
/// </summary>
/// <remarks>
/// The steps still compute and switch month by month (AC-U, atomic visibility per month); only the year-level reads and the
/// lock are taken once, as main's year job took them. Between the steps of the chain no other recalculation runs on the
/// document (the lock is held), so the reads stay what main's job saw; the switch of every month re-reads the sheet and
/// period state in its transaction (<c>GuardSheetsAsync</c>, <c>HoldMonthAsync</c>), as before. A re-run of the job (deferral, retry;
/// MED-1(a)) builds a new scope.
/// <para>
/// As in main's year job, the chain plans its months up front: no S1 comparison unless the step may extend the plan, and
/// owner-period readers inside the chain get no structural pass (<see cref="InProcessChainMonths"/>) - before, a re-press
/// paid the comparison every month, and a press that changed numbers evaluated a reader pass for every earlier month at
/// every step (66 on a 12-month year).
/// </para>
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>The in-process chain this instance is running (<see cref="ExecuteInProcessChainAsync"/>); <c>null</c> outside.</summary>
    private InProcessChainScope? _inProcess;

    /// <summary>Year-level state of one in-process chain, taken by its first step and reused by the rest.</summary>
    /// <param name="startedAt">Start of the chain (after its registry wait): every month's run starts here, as in main's job.</param>
    /// <param name="supersededRuns">Runs the steps' switches superseded: purged once, after the chain's lock is released.</param>
    private sealed class InProcessChainScope(DateTime startedAt, List<SupersededRun> supersededRuns)
    {
        public DateTime StartedAt { get; } = startedAt;

        public List<SupersededRun> SupersededRuns { get; } = supersededRuns;

        public Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>> YearVersions { get; } = [];

        public bool InputsWatermarkTaken { get; set; }

        public long? InputsWatermark { get; set; }

        public RefusedMemo? Refused { get; set; }

        public IReadOnlyList<int>? ScopePeriods { get; set; }

        public Dictionary<int, HashSet<int>>? ApprovedSheets { get; set; }

        public HashSet<int>? ApprovedStatePeriods { get; set; }

        public BindingPlan? Bindings { get; set; }

        public HashSet<int> BindingPeriods { get; } = [];

        public IReadOnlySet<int>? TemplateVersions { get; set; }

        /// <summary>Owner-period readers outside the chain that already got their pass (or its skip was logged).</summary>
        public HashSet<int> OutsideReaders { get; } = [];
    }

    /// <summary><see cref="RefusedPeriodsAsync"/> of the chain: refused periods, not yet open ones, input-closed marks.</summary>
    private sealed record RefusedMemo(IReadOnlySet<int> Refused, IReadOnlyCollection<int> AwaitingOpen, SubmittedSheetChanges Marks);

    /// <summary><see cref="RefusedPeriodsAsync"/> once per in-process chain; the step's sets get the same additions.</summary>
    private async Task<IReadOnlySet<int>> RefusedPeriodsOnceAsync(
        InProcessChainScope? scope, RecalculationRequest request, HashSet<int> awaitingOpen, SubmittedSheetChanges marks,
        CancellationToken ct)
    {
        if (scope is null)
        {
            return await RefusedPeriodsAsync(request, ct, awaitingOpen, marks).ConfigureAwait(false);
        }

        if (scope.Refused is null)
        {
            var open = new HashSet<int>();
            var captured = new SubmittedSheetChanges();
            var refused = await RefusedPeriodsAsync(request, ct, open, captured).ConfigureAwait(false);
            scope.Refused = new RefusedMemo(refused, open, captured);
        }

        awaitingOpen.UnionWith(scope.Refused.AwaitingOpen);
        marks.UnionWith(scope.Refused.Marks);
        return scope.Refused.Refused;
    }

    /// <summary>
    /// Months of an in-process chain (done, this step, the rest of the plan): owner-period readers among them get no
    /// structural reader pass from a step - main's year job queued passes only for readers outside its year scope. A month
    /// of the chain that really read an owner computed later gets its pass from the step's foreign-owner reads (L2b), a
    /// formula reader from the formula fan-out (WW-03), as before.
    /// </summary>
    private static int[] InProcessChainMonths(RecalculationRequest request, int? stepPeriod, IReadOnlyList<int> remaining)
        => [.. (request.ChainDone ?? []).Concat(remaining).Concat(stepPeriod is { } step ? [step] : []).Distinct()];

    /// <summary>
    /// What a step of an in-process chain hands the completion hook: its document and periods with the template versions of the
    /// document's original instances in the chain's scope (a sheet copy is not a source, as in the hook's
    /// own query; read once), so the source hook (<see cref="SourceDocumentChangeHook"/>)
    /// drops a document that is not a source without its per-step instance query - main's year job called the hook once, the
    /// chain calls it after every month (PSS-04). Outside a chain, or a period outside the scope read: the step's own map.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, int[]>> ForCompletionHookAsync(
        InProcessChainScope? scope, long documentId, IReadOnlyDictionary<long, int[]> completed, CancellationToken ct)
    {
        if (scope?.ScopePeriods is not { } periods
            || completed is ChangedPeriodsDictionary
            || completed.Count != 1
            || !completed.TryGetValue(documentId, out var done)
            || !done.All(periods.Contains))
        {
            return completed;
        }

        if (scope.TemplateVersions is null)
        {
            int[] keys = [.. periods];
            scope.TemplateVersions = (await (
                        from i in db.TableInstances.AsNoTracking()
                        where i.DocumentId == documentId && keys.Contains(i.PeriodKeyValue) && i.SheetCopyId == null
                        join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                        join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                        select s.TemplateVersionId)
                    .Distinct()
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToHashSet();
        }

        return new ChangedPeriodsDictionary { [documentId] = done, TemplateVersionIds = scope.TemplateVersions };
    }

    /// <summary>
    /// <see cref="BindingsAsync"/> of an in-process chain: once for the step and the rest of the plan (main's year job read
    /// them once for the year); a step outside it (a month the plan gained later) reads its own. G09: a later step asks whether the bindings are still
    /// those of the plan, one short command a month: a month without a run is not marked by the change, so it has to be calculated with the new ones.
    /// </summary>
    /// <returns>The plan and whether it was read now (logged once).</returns>
    private async Task<(BindingPlan Plan, bool Read)> BindingsOnceAsync(
        InProcessChainScope? scope, RecalculationRequest request, IReadOnlyList<int> periods, IReadOnlyList<int> remaining,
        Dictionary<int, HashSet<int>> skippedSheets, CancellationToken ct)
    {
        if (scope is null)
        {
            return (await BindingsAsync(request, periods, skippedSheets, ct).ConfigureAwait(false), true);
        }

        if (scope.Bindings is { } known && periods.All(scope.BindingPeriods.Contains)
            && await BindingStampAsync(known.Tables, ct).ConfigureAwait(false) == known.BindingStamp)
        {
            return (known, false);
        }

        IReadOnlyList<int> all = [.. periods.Union(remaining).Order()];
        var plan = await BindingsAsync(request, all, skippedSheets, ct).ConfigureAwait(false);
        scope.Bindings = plan;
        scope.BindingPeriods.Clear();
        scope.BindingPeriods.UnionWith(all);
        return (plan, true);
    }

    /// <summary>The stamp of the active bindings of the tables as it is now (<see cref="BindingPlan.BindingStamp"/>).</summary>
    private Task<long> BindingStampAsync(IReadOnlyList<int> tableDefIds, CancellationToken ct)
        => tableDefIds.Count == 0
            ? Task.FromResult(0L)
            : db.CalculationBindings.AsNoTracking()
                .Where(b => b.IsActive && tableDefIds.Contains(b.TableDefId))
                .SumAsync(b => (long)b.Id * b.Id, ct);
}
