using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-calc-subject: store of calculation subjects without a document (DESIGN-pi-composition-methodology §4).
/// </summary>
/// <remarks>
/// ⛔ A run write is one transaction under the EF retry strategy: lock of the period row (<c>UPDLOCK, HOLDLOCK</c>) →
/// "not approved" check → results (<see cref="ICalculationResultStore.WriteResultsAsync"/> - the same write as in the
/// document run; the owner is taken from the run) → un-currenting of the previous run of the subject × period →
/// the new current one → period state. Approval (<see cref="ApproveAsync"/>) changes the same row and is therefore serialized with the
/// write: approval cannot happen between the check and the write.
/// ✎ integ-recalc-self-heal: the projects of the subject are held too (<see cref="ClosedOwnerUnderLockAsync"/>), so the project window
/// cannot be closed between its check and the write either.
/// </remarks>
public sealed class CalcSubjectStore(
    EcrDbContext db,
    ICalculationResultStore results,
    ISourceDocumentValues? sourceDocuments = null,
    CalcSubjectRegistryFactsCache? factsCache = null,
    CalcSubjectSupersededScanMemo? supersededMemo = null,
    IProjectWindowDefaults? windowDefaults = null) : ICalcSubjectStore
{
    /// <summary>✎ fx-calc-subject-superseded-scan: memory of the reconciled subjects (without DI - own per instance).</summary>
    private readonly CalcSubjectSupersededScanMemo _supersededMemo = supersededMemo ?? new CalcSubjectSupersededScanMemo();

    /// <summary>✎ review #1111 no. 2: registry entries - a shared process cache (without DI - own per instance).</summary>
    private readonly CalcSubjectRegistryFactsCache _facts = factsCache ?? new CalcSubjectRegistryFactsCache();

    // ✎ PERF-5: registry tokens shared within the sweep scope (ShareRegistryTokens); null - read every time.
    private SharedTokens? _shared;

    /// <inheritdoc />
    public IDisposable ShareRegistryTokens()
    {
        var scope = new SharedTokens(this);
        _shared = scope;
        return scope;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct)
        => await Query().ToListAsync(ct).ConfigureAwait(false) is var rows ? [.. rows.Select(Info)] : [];

    /// <inheritdoc />
    public async Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct)
        => await Query(id).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row ? Info(row) : null;

    /// <inheritdoc />
    /// <remarks>
    /// "Reads source documents" - the <c>SourceDocument</c> edge of any published or derived version of the subject's methodologies
    /// (the same list as in the input stamp). Archive - <c>Status = Archived</c> or <c>IsArchiving</c>: HSE400 readers' awareness
    /// of the archive is stage 7; until then the run refuses explicitly.
    /// </remarks>
    public async Task<CalcSubjectSourceChoice> SourceProjectAsync(int subjectId, int year, CancellationToken ct)
    {
        var row = year is < CalcSubjectSourceProject.MinYear or > CalcSubjectSourceProject.MaxYear
            ? null
            : await (
                    from x in db.CalcSubjectSourceProjects.AsNoTracking()
                    where x.CalcSubjectId == subjectId && x.Year == (short)year
                    join p in db.Projects.AsNoTracking() on x.ProjectId equals p.Id
                    select new { x.ProjectId, p.Code, Archived = p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        if (row is { Archived: false })
        {
            return new CalcSubjectSourceChoice(row.ProjectId, row.Code, CalcSubjectSourceState.Found);
        }

        var resolved = await ResolveRegistryInputsAsync(subjectId, false, ct).ConfigureAwait(false);
        var reads = resolved is { } r && r.Edges.Exists(e => e.Kind == CalcSubjectEdgeKind.SourceDocument);
        return row is null
            ? new CalcSubjectSourceChoice(null, null, reads ? CalcSubjectSourceState.Missing : CalcSubjectSourceState.NotNeeded)
            : new CalcSubjectSourceChoice(row.ProjectId, row.Code, reads ? CalcSubjectSourceState.Archived : CalcSubjectSourceState.Found);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct)
    {
        var rows = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId)
            .OrderByDescending(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(Info)];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct)
        => await db.CalcSubjectPeriods.AsNoTracking()
            .FirstOrDefaultAsync(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey, ct)
            .ConfigureAwait(false) is { } period ? Info(period) : null;

    /// <inheritdoc />
    public async Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct)
    {
        var run = CalculationRun.ForSubject(subjectId, periodKey, userId, utcNow);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return run.Id;
    }

    /// <inheritdoc />
    public Task<CalcSubjectCompleteOutcome> CompleteRunAsync(
        long runId, int subjectId, int periodKey, IReadOnlyList<CalculationOutput> outputs, int sourceRows,
        IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, string? compositionStamp, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(rejections);

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // ⛔ AC-3: the period state is under a lock until the end of the transaction; the approval waits for us or we for it.
            var status = await db.Database
                .SqlQuery<byte>($"""
                    SELECT Status AS Value
                      FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                     WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var run = await db.CalculationRuns.FirstAsync(r => r.Id == runId, ct).ConfigureAwait(false);

            // ✎ fx-calc-subject-followups AC-1: the EF retry strategy repeats the WHOLE action if the connection dropped on a COMMIT that had already
            // gone through. The run is then already complete - we return what was recorded rather than write results and issues a second time.
            if (run.FinishedAt is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return run.Status is CalculationRun.CurrentStatus or CalculationRun.SupersededStatus
                    ? CalcSubjectCompleteOutcome.Written
                    : status.Count > 0 && status[0] == (byte)CalcSubjectPeriodStatus.Approved
                        ? CalcSubjectCompleteOutcome.PeriodApproved
                        : CalcSubjectRunFailure.Read(run.ModulesProfileJson).Failure == CalcSubjectRunFailure.WindowClosed
                            ? CalcSubjectCompleteOutcome.WindowClosed
                            : CalcSubjectCompleteOutcome.NewerRunCurrent;
            }

            if (status.Count > 0 && status[0] == (byte)CalcSubjectPeriodStatus.Approved)
            {
                run.Complete("Failed", utcNow, CalcSubjectRunFailure.WithCode(summaryJson, CalcSubjectRunFailure.PeriodApproved), $"Період {periodKey} погоджено: результати незмінні.");
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.PeriodApproved;
            }

            // ✎ AC-3: the order is by run start (Id is the identity of the row inserted at start), not by who took the
            // lock first: an older run that finished writing later does not overwrite the numbers of a newer one.
            var newer = await db.CalculationRuns.AsNoTracking()
                .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey
                            && r.Status == CalculationRun.CurrentStatus && r.Id > runId)
                .Select(r => (long?)r.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (newer is { } newerId)
            {
                run.Complete("Failed", utcNow, CalcSubjectRunFailure.WithCode(summaryJson, CalcSubjectRunFailure.NewerRunCurrent), $"Актуальний уже новіший прогін {newerId}: результати цього не записано.");
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.NewerRunCurrent;
            }

            // ✎ integ-recalc-self-heal: the guard before the run saw the window open; it may have closed while the run was calculating.
            if (await ClosedOwnerUnderLockAsync(subjectId, periodKey, utcNow, ct).ConfigureAwait(false) is { } owner)
            {
                run.Complete(
                    "Failed", utcNow, CalcSubjectRunFailure.WithCode(summaryJson, CalcSubjectRunFailure.WindowClosed),
                    $"The window of project {owner.ProjectCode} (owner of month {periodKey}) closed during the run: its results were not written.");
                await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.WindowClosed;
            }

            await results.WriteResultsAsync(runId, outputs, ct).ConfigureAwait(false);
            await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // First un-current the old one (UX_CalculationRun_Current), then make the new one current.
            await db.CalculationRuns
                .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey
                            && r.Status == CalculationRun.CurrentStatus && r.Id != runId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus), ct)
                .ConfigureAwait(false);

            run.Complete("Succeeded", utcNow, summaryJson, null);
            run.MakeCurrent();

            var period = await db.CalcSubjectPeriods
                .FirstOrDefaultAsync(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey, ct)
                .ConfigureAwait(false);
            if (period is null)
            {
                period = new CalcSubjectPeriod(subjectId, periodKey);
                db.CalcSubjectPeriods.Add(period);
            }

            period.RecordRun(runId, sourceRows, outputs.Sum(o => o.Values.Count), compositionStamp, utcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return CalcSubjectCompleteOutcome.Written;
        });
    }

    /// <summary>
    /// ✎ integ-recalc-self-heal: the owner project of the month if its window is closed (<see cref="StreamFreeze.ClosedOwner"/>, the rule
    /// of the guard before a run). The project rows stay under a shared lock until the end of the transaction.
    /// </summary>
    /// <remarks>
    /// ⛔ Everything that closes a window (its offset, the project dates, the stream rules, the archiving) updates the
    /// <c>doc.Project</c> row, so it waits for the write or the write waits for it. A plain read waits for nothing (row versioning) and
    /// would miss a closing that is not committed yet; hence the table hint, and the values are read by the NEXT statement, which sees
    /// what was committed before the lock was given. FORCESEEK - only the projects of this subject are locked. The period row is locked
    /// before the projects; the project purge holds its project with UPDLOCK, which a shared lock does not wait for.
    /// </remarks>
    private async Task<CalcSubjectProjectLink?> ClosedOwnerUnderLockAsync(int subjectId, int periodKey, DateTime utcNow, CancellationToken ct)
    {
        var held = await db.Database
            .SqlQuery<int>($"""
                SELECT p.Id AS Value
                  FROM calc.CalcSubjectProject AS l
                  JOIN doc.Project AS p WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK) ON p.Id = l.ProjectId
                 WHERE l.CalcSubjectId = {subjectId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return held.Count == 0
            ? null
            : StreamFreeze.ClosedOwner(
                periodKey, await CalcSubjectSyncStore.ProjectsAsync(db, windowDefaults, subjectId, ct).ConfigureAwait(false), utcNow);
    }

    /// <inheritdoc />
    public Task FailRunAsync(
        long runId, string message, IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rejections);

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var run = await db.CalculationRuns.FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
            if (run is null || run.FinishedAt is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            run.Complete("Failed", utcNow, summaryJson, message);
            await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-7: rejected rows are the <c>calc.CalculationIssue</c> rows of the run (kind
    /// <c>CategoryRuleRejected</c>, key, number, reason; the first <see cref="ICalcSubjectStore.MaxIssues"/>).
    /// </summary>
    private async Task AddIssuesAsync(CalculationRun run, IReadOnlyList<CalcSubjectRejection> rejections, DateTime utcNow, CancellationToken ct)
    {
        if (rejections.Count == 0 || run.CalcSubjectId is not { } subjectId || run.PeriodKey is not { } periodKey)
        {
            return;
        }

        var methodologyId = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => s.MethodologyId)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        db.CalculationIssues.AddRange(rejections.Take(ICalcSubjectStore.MaxIssues).Select(r => CalculationIssue.ForSubject(
            subjectId, periodKey, r.RowKey.Length > 0 ? r.RowKey : "-", r.RowNumber, methodologyId, run.Id, utcNow,
            CalculationIssue.CategoryRuleRejectedKind, r.Reason, r.MissingSourceTemplate,
            r.MissingSourceTemplate is not null ? CalcSubjectRejectionCodes.MissingSource
                : r.Reason == RunCalcSubjectHandler.NoMethodologyReason ? CalcSubjectRejectionCodes.NoMethodologyRule
                : null)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ AZ-9 (calc-perf audit): the "composition changed after the run" check is HERE, in the approval transaction, under the same
    /// period row lock (<c>UPDLOCK, HOLDLOCK</c>) as the run write (<see cref="CompleteRunAsync"/>). Before that the service
    /// checked the stamp BEFORE calling the store: a run that finished between the check and the approval (a different period stamp), or an edit of the
    /// composition in that gap, produced approved numbers on the old composition. Now the period stamp and the current input stamp are compared
    /// next to the update; the run waits for the approval or the approval for the run.
    /// ⚠ A registry edit committed within the milliseconds between computing the stamp and the approval commit is not blocked (registries are not
    /// locked for the duration of the approval): the stamp sweep sees it and marks "composition changed after approval" - like any
    /// composition edit AFTER the approval.
    /// </remarks>
    public Task<CalcSubjectApproveOutcome> ApproveAsync(
        int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var period = await db.CalcSubjectPeriods
                .FromSql($"""
                    SELECT * FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                     WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                    """)
                .AsNoTracking()
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (period?.Status == CalcSubjectPeriodStatus.Approved)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectApproveOutcome.AlreadyApproved;
            }

            if (period?.LastRunId is null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectApproveOutcome.NotCalculated;
            }

            // ✎ sync-months-outside-project (AC-D): numbers marked out of date are not frozen — the same facts as on the screen.
            var attempt = (await AttemptRunsAsync(subjectId, periodKey, ct).ConfigureAwait(false)).FirstOrDefault();
            if (attempt?.OutdatedReason is { } outdated)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return outdated switch
                {
                    CalcSubjectOutdated.OutsideProjects => CalcSubjectApproveOutcome.OutsideProjects,
                    CalcSubjectOutdated.ChangeNotCalculated => CalcSubjectApproveOutcome.ChangeNotCalculated,
                    _ => CalcSubjectApproveOutcome.LastRunFailed,
                };
            }

            // The same verdict as in the service and the sweep (CalcSubjectInputStamp.Compare): NULL or an old format is not "changed".
            var stamps = await CompositionStampsAsync(subjectId, [periodKey], ct).ConfigureAwait(false);
            if (stamps.TryGetValue(periodKey, out var current)
                && CalcSubjectInputStamp.Compare(period.CompositionStamp, current) == CalcSubjectStampVerdict.Stale)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);

                // «Recalculate first» would be a false advice for a month in no linked project: it is not recalculated.
                return attempt is { OutsideProjects: true } ? CalcSubjectApproveOutcome.OutsideProjects : CalcSubjectApproveOutcome.CompositionStale;
            }

            var approved = await db.CalcSubjectPeriods
                .Where(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey
                            && p.Status == CalcSubjectPeriodStatus.Open && p.LastRunId != null
                            && !db.CalcSubjects.Any(s => s.Id == subjectId && s.ShadowOfId != null))
                .ExecuteUpdateAsync(
                    s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Approved)
                          .SetProperty(p => p.ApprovedAt, utcNow)
                          .SetProperty(p => p.ApprovedByUserId, userId),
                    ct)
                .ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            // F198: the row is locked, open and calculated (above), so only the mark is left. It was saved after the service had looked: that save
            // holds the months of the stream (CalcSubjectStreamAdminStore.ApprovedMonthsAsync), and this approval waited for it.
            return approved == 1 ? CalcSubjectApproveOutcome.Approved : CalcSubjectApproveOutcome.Shadow;
        });

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectOwnerProject>> OwnerProjectsAsync(int subjectId, CancellationToken ct)
        => await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                orderby p.Id
                select new CalcSubjectOwnerProject(
                    p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.WindowOffsetDays, p.Status, p.IsArchiving))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<CalcSubjectReopenedPeriod?> ReopenPeriodAsync(
        int subjectId, int periodKey, int userId, string reason, DateTime utcNow, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "ReopenPeriodAsync called outside a transaction: the period row lock would be released immediately.");

        // The same lock as in the approval and the run write: the return is serialized with them on the period row.
        var period = await db.CalcSubjectPeriods
            .FromSql($"""
                SELECT * FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                 WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (period is null)
        {
            return null;
        }

        // A previously tracked instance may be stale - we take the state from the database under the lock.
        await db.Entry(period).ReloadAsync(ct).ConfigureAwait(false);
        if (!period.IsApproved)
        {
            return null;
        }

        var before = new CalcSubjectReopenedPeriod(period.ApprovedAt, period.ApprovedByUserId);
        period.Reopen(userId, utcNow, reason);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return before;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectSourceYear>> ListSourceYearsAsync(int subjectId, CancellationToken ct)
    {
        var rows = await (
                from x in db.CalcSubjectSourceProjects.AsNoTracking()
                where x.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on x.ProjectId equals p.Id
                orderby x.Year
                select new { x.Year, x.ProjectId, p.Code, Archived = p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var approved = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId && p.Status == CalcSubjectPeriodStatus.Approved)
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var perYear = approved.GroupBy(k => k / 100).ToDictionary(g => g.Key, g => g.Count());
        return [.. rows.Select(r => new CalcSubjectSourceYear(r.Year, r.ProjectId, r.Code, r.Archived, perYear.GetValueOrDefault(r.Year)))];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectSourceCandidate?> FindSourceCandidateAsync(int projectId, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new CalcSubjectSourceCandidate(
                p.Id, p.Code, p.Year, p.PeriodStart, p.PeriodEnd, p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectSourceCandidate>> ListSourceCandidatesAsync(CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Status != Domain.Enums.ProjectStatus.Archived && !p.IsArchiving)
            .OrderBy(p => p.Code)
            .Select(p => new CalcSubjectSourceCandidate(p.Id, p.Code, p.Year, p.PeriodStart, p.PeriodEnd, false))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> LockApprovedPeriodsOfYearAsync(int subjectId, int year, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "LockApprovedPeriodsOfYearAsync called outside a transaction: the year periods lock would be released immediately.");

        // Lock on the year's range of months until the end of the transaction: the approval of a month (UPDLOCK on the period row) waits for it.
        var (from, to) = (year * 100, (year * 100) + 99);
        var periods = await db.CalcSubjectPeriods
            .FromSql($"""
                SELECT * FROM calc.CalcSubjectPeriod WITH (HOLDLOCK)
                 WHERE CalcSubjectId = {subjectId} AND PeriodKey BETWEEN {from} AND {to}
                """)
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. periods.Where(p => p.IsApproved).Select(p => p.PeriodKey).Order()];
    }

    /// <inheritdoc />
    public async Task<int?> SetSourceYearAsync(int subjectId, short year, int projectId, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("SetSourceYearAsync called outside a transaction.");

        var before = await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
            .Select(x => (int?)x.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (before is null)
        {
            var added = db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subjectId, year, projectId));
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "'PK_CalcSubjectSourceProject'"))
            {
                // ⛔ Race of two first writes for a year: both read "no record", the second was rejected by the primary key.
                // Without this - a raw DbUpdateException (a bare 500). State conflict: 409, a retry will already see the record.
                added.State = EntityState.Detached;
                throw CalcSubjectService.SourceYearConcurrent(year);
            }
        }
        else if (before != projectId)
        {
            await db.CalcSubjectSourceProjects
                .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProjectId, projectId), ct)
                .ConfigureAwait(false);
        }

        return before;
    }

    /// <inheritdoc />
    public async Task<int?> RemoveSourceYearAsync(int subjectId, short year, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("RemoveSourceYearAsync called outside a transaction.");

        var before = await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
            .Select(x => (int?)x.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (before is not null)
        {
            await db.CalcSubjectSourceProjects
                .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        return before;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(
        int subjectId, int periodKey, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        var rows = await (
                from r in db.CalculationResults.AsNoTracking()
                join run in db.CalculationRuns.AsNoTracking() on r.CalculationRunId equals run.Id
                join u in db.Units.AsNoTracking() on r.UnitId equals u.Id
                where r.PeriodKey == periodKey && r.CalcSubjectId == subjectId
                      && run.Status == CalculationRun.CurrentStatus && run.CalcSubjectId == subjectId
                      && r.Kind == Domain.Enums.CalculationResultKind.Output
                orderby r.SourceRowKey, r.OutputCode
                select new CalcSubjectResultRow(r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.MethodologyVersionId, u.Code))
            .Take(maxRows)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectAttemptInfo>> LastAttemptsAsync(int subjectId, CancellationToken ct)
        => [.. (await AttemptRunsAsync(subjectId, null, ct).ConfigureAwait(false)).Select(r => new CalcSubjectAttemptInfo(
            r.PeriodKey, r.RunId, r.Failed, r.FinishedAt, r.RowsRejected)
        {
            Cause = r.Failure,
            OutsideProjects = r.OutsideProjects,
            OutdatedReason = r.OutdatedReason,
            Compositions = CalcSubjectCompositions.Read(r.Compositions),
        })];

    /// <summary>
    /// The run that speaks for each period — the current one, or a failed one newer than it — with the reason its numbers are out of
    /// date. Refused runs (the period was approved, a newer run is current) do not count: <c>rpt.fn_CalcSubjectMonthState</c>, the
    /// one place of these rules for the report views, the export, the integrity check, the screen and the approval.
    /// </summary>
    private async Task<List<AttemptRun>> AttemptRunsAsync(int subjectId, int? periodKey, CancellationToken ct)
        => [.. (await db.Database.SqlQuery<AttemptRun>($"""
            SELECT r.Id AS RunId, ms.PeriodKey, CAST(CASE WHEN r.Status = N'Failed' THEN 1 ELSE 0 END AS bit) AS Failed,
                   r.FinishedAt, j.Failure,
                   COALESCE(j.RowsRejected, (SELECT COUNT(*) FROM calc.CalculationIssue AS i
                                              WHERE i.CalculationRunId = r.Id AND i.CalcSubjectId = {subjectId} AND i.Kind = N'CategoryRuleRejected')) AS RowsRejected,
                   ms.IsOutside AS OutsideProjects, ms.OutdatedReason,
                   CASE WHEN ISJSON(shown.ModulesProfileJson) = 1
                        THEN JSON_QUERY(shown.ModulesProfileJson, N'$.calcSubject.compositions') END AS Compositions
              FROM rpt.fn_CalcSubjectMonthState() AS ms
              JOIN calc.CalculationRun AS r
                ON r.Id = CASE WHEN ms.FailedRunId > ISNULL(ms.CurrentRunId, 0) THEN ms.FailedRunId ELSE ms.CurrentRunId END
              LEFT JOIN calc.CalculationRun AS shown ON shown.Id = ms.CurrentRunId
             CROSS APPLY (SELECT CASE WHEN ISJSON(r.ModulesProfileJson) = 1 THEN JSON_VALUE(r.ModulesProfileJson, N'$.calcSubject.failure') END AS Failure,
                                 CASE WHEN ISJSON(r.ModulesProfileJson) = 1
                                      THEN TRY_CAST(JSON_VALUE(r.ModulesProfileJson, N'$.calcSubject.rowsRejected') AS int) END AS RowsRejected) AS j
             WHERE ms.CalcSubjectId = {subjectId} AND ({periodKey} IS NULL OR ms.PeriodKey = {periodKey}) AND r.FinishedAt IS NOT NULL
             ORDER BY ms.PeriodKey DESC
            """).ToListAsync(ct).ConfigureAwait(false)).Select(r => r with { FinishedAt = DateTime.SpecifyKind(r.FinishedAt, DateTimeKind.Utc) })];

    private sealed record AttemptRun(
        long RunId, int PeriodKey, bool Failed, DateTime FinishedAt, string? Failure, int RowsRejected, bool OutsideProjects, string? OutdatedReason,
        string? Compositions);

    /// <inheritdoc />
    public async Task<CalcSubjectAttemptRejections?> LastAttemptRejectionsAsync(
        int subjectId, int periodKey, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        if (await AttemptRunsAsync(subjectId, periodKey, ct).ConfigureAwait(false) is not [var run])
        {
            return null;
        }

        var issues = db.CalculationIssues.AsNoTracking()
            .Where(i => i.CalculationRunId == run.RunId && i.CalcSubjectId == subjectId && i.Kind == CalculationIssue.CategoryRuleRejectedKind);
        var rows = await issues
            .OrderBy(i => i.RowNumber).ThenBy(i => i.Id)
            .Take(maxRows)
            .Select(i => new { i.RowNumber, i.RowKey, i.Reason, i.ErrorCode, Source = i.ErrorCode == CalcSubjectRejectionCodes.MissingSource ? i.StepCode : null })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The source name is data: the template with that code (one query for the distinct codes).
        var codes = rows.Select(r => r.Source).OfType<string>().Distinct().ToList();
        var templates = codes.Count == 0
            ? []
            : await db.Templates.AsNoTracking()
                .Where(t => codes.Contains(t.Code))
                .OrderBy(t => t.Id)
                .Select(t => new { t.Code, t.NameL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false);
        var names = templates.GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().NameL10n, StringComparer.OrdinalIgnoreCase);
        return new CalcSubjectAttemptRejections(
            run.RunId,
            run.Failed,
            run.RowsRejected,
            [.. rows.Select(r => new CalcSubjectRejectionRow(
                r.RowNumber, r.RowKey, r.Reason, r.Source, r.Source is { } code ? names.GetValueOrDefault(code) : null)
            {
                // Rows stored before the code hold only the constant text of the same rejection.
                NoMethodologyRule = r.ErrorCode == CalcSubjectRejectionCodes.NoMethodologyRule || r.Reason == RunCalcSubjectHandler.NoMethodologyReason,
            })]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ fx-calc-subject-recalc-triggers: edges are the <c>cfg.RegistryUse</c> of versions AND those derived from the script
    /// (<see cref="CalcSubjectInputEdges"/>): a version for which edges were not recorded (provisioning before AC-1) is visible all the same. Registry entries -
    /// one query (effective window and value fingerprint, <see cref="EntryFactsAsync"/>), source documents - once per year.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, string>> CompositionStampsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var inputs = await InputsAsync(subjectId, periodKeys, withChanges: false, ct).ConfigureAwait(false);
        return inputs is null
            ? new Dictionary<int, string>()
            : periodKeys.Distinct().ToDictionary(
                p => p, p => CalcSubjectInputStamp.Compute(
                    p, inputs.Value.RegistryIds, inputs.Value.Entries, inputs.Value.Sources, inputs.Value.References, inputs.Value.ImplicitIds));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, DateTime>> LastInputChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var inputs = await InputsAsync(subjectId, periodKeys, withChanges: true, ct).ConfigureAwait(false);
        var result = new Dictionary<int, DateTime>();
        if (inputs is null)
        {
            return result;
        }

        foreach (var period in periodKeys.Distinct())
        {
            if (CalcSubjectInputStamp.LastChange(period, inputs.Value.Entries, inputs.Value.Sources, inputs.Value.References) is { } last)
            {
                result[period] = last;
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, DateTime>> LastImplicitUseChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var resolved = await ResolveRegistryInputsAsync(subjectId, periodKeys.Count == 0, ct).ConfigureAwait(false);
        var entries = resolved is null ? [] : await EntryFactsAsync(resolved.Value.ImplicitIds, ct).ConfigureAwait(false);
        return periodKeys.Distinct()
            .Select(p => (Period: p, Last: CalcSubjectInputStamp.LastChange(p, entries, [])))
            .Where(x => x.Last is not null)
            .ToDictionary(x => x.Period, x => x.Last!.Value);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The cheap path first: superseded versions of only the subject's methodologies (its own and those of the stream rules); none - results are not read
    /// (sweep every 10 min). A version merely withdrawn from circulation with no successor from the same date is not "superseded": a recalculation would produce
    /// rows without a version instead of numbers.
    /// </remarks>
    public async Task<CalcSubjectSupersededPeriods> PeriodsOnSupersededVersionsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0)
        {
            return CalcSubjectSupersededPeriods.None;
        }

        var methodologyIds = await SubjectMethodologyIdsAsync(subjectId, ct).ConfigureAwait(false);
        var superseded = await db.MethodologyVersions.AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId)
                        && v.Status == Domain.Enums.TemplateVersionStatus.Deprecated
                        && db.MethodologyVersions.Any(n => n.MethodologyId == v.MethodologyId
                                                           && n.Status == Domain.Enums.TemplateVersionStatus.Published
                                                           && n.EffectiveFrom == v.EffectiveFrom))
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (superseded.Count == 0)
        {
            return CalcSubjectSupersededPeriods.None;
        }

        var mark = await VersionMarkAsync(methodologyIds, ct).ConfigureAwait(false);

        // Open periods only: an approved one is not recalculated (B69) - there is no need to read it.
        var openKeys = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId && p.Status != CalcSubjectPeriodStatus.Approved && periodKeys.Contains(p.PeriodKey))
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        // ✎ review #1174 MED-1: a Running run already has an Id but is not yet Current - its completion does not change "max Id". So the fingerprint
        // also includes the number of Running and the max Id of Current, and while a Running exists "clean" is not memoized at all.
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(run => run.CalcSubjectId == subjectId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Latest = g.Max(x => x.Id),
                Running = g.Count(x => x.Status == "Running"),
                CurrentMax = g.Where(x => x.Status == CalculationRun.CurrentStatus).Max(x => (long?)x.Id) ?? 0L,
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var inFlight = runs?.Running ?? 0;
        var fingerprint = string.Join(
            '|',
            string.Join(',', superseded.Order()),
            mark,
            runs?.Latest ?? 0,
            runs?.CurrentMax ?? 0,
            inFlight,
            string.Join(',', openKeys.Order()));
        if (openKeys.Count == 0 || _supersededMemo.IsClean(subjectId, fingerprint))
        {
            return new CalcSubjectSupersededPeriods(new HashSet<int>(), mark);
        }

        _supersededMemo.CountRead();
        var periods = await (
                from r in db.CalculationResults.AsNoTracking()
                join run in db.CalculationRuns.AsNoTracking() on r.CalculationRunId equals run.Id
                where r.CalcSubjectId == subjectId && run.CalcSubjectId == subjectId && run.Status == CalculationRun.CurrentStatus
                      && openKeys.Contains(r.PeriodKey) && superseded.Contains(r.MethodologyVersionId)
                select r.PeriodKey)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (periods.Count == 0 && inFlight == 0)
        {
            _supersededMemo.MarkClean(subjectId, fingerprint);
        }
        else
        {
            _supersededMemo.Forget(subjectId);
        }

        return new CalcSubjectSupersededPeriods(periods.ToHashSet(), mark);
    }

    /// <summary>Methodologies of the subject: its own and those of the stream rules.</summary>
    private Task<List<int>> SubjectMethodologyIdsAsync(int subjectId, CancellationToken ct)
        => db.CalcSubjectMethodologyRules.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => r.MethodologyId)
            .Union(db.CalcSubjects.AsNoTracking().Where(s => s.Id == subjectId && s.MethodologyId != null).Select(s => s.MethodologyId!.Value))
            .ToListAsync(ct);

    /// <summary>✎ fx-flert-fg-new-version (MED-1): marker of the version set - the largest Id of a PUBLISHED version of the subject's methodologies.</summary>
    private async Task<int> VersionMarkAsync(List<int> methodologyIds, CancellationToken ct)
        => await db.MethodologyVersions.AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId) && v.Status == Domain.Enums.TemplateVersionStatus.Published)
            .Select(v => (int?)v.Id)
            .MaxAsync(ct)
            .ConfigureAwait(false) ?? 0;

    /// <summary>
    /// Subject inputs: registries (edges and <c>REG*</c>), their entries (cache), source documents of the period years and (✎ calc-pi-2b)
    /// rows of the reference streams <c>STREAMVALUE</c> with time up to the end of the latest period.
    /// </summary>
    private async Task<(List<int> RegistryIds, IReadOnlyList<CalcSubjectRegistryEntryFact> Entries, List<CalcSubjectSourceDocumentFact> Sources, List<CalcSubjectReferenceRowFact> References, List<int> ImplicitIds)?>
        InputsAsync(int subjectId, IReadOnlyCollection<int> periodKeys, bool withChanges, CancellationToken ct)
    {

        var resolved = await ResolveRegistryInputsAsync(subjectId, periodKeys.Count == 0, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        var (subject, edges, registryIds, implicitIds) = resolved.Value;

        var entries = await EntryFactsAsync(registryIds, ct).ConfigureAwait(false);

        var sources = new List<CalcSubjectSourceDocumentFact>();
        var templates = edges.Where(e => e.Kind == CalcSubjectEdgeKind.SourceDocument).Select(e => e.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (templates.Count > 0 && sourceDocuments is not null)
        {
            // ✎ project-window (§7.7): the documents project is by the period YEAR (calc.CalcSubjectSourceProject); for a year without a record
            // documents are not read at all (a run of such a period refuses - SourceProjectAsync).
            var years = periodKeys.Select(p => p / 100).Distinct().ToList();
            var yearKeys = years.Select(y => (short)Math.Clamp(y, short.MinValue, short.MaxValue)).ToList();
            var projects = await db.CalcSubjectSourceProjects.AsNoTracking()
                .Where(x => x.CalcSubjectId == subjectId && yearKeys.Contains(x.Year))
                .ToDictionaryAsync(x => (int)x.Year, x => x.ProjectId, ct)
                .ConfigureAwait(false);
            foreach (var year in years)
            {
                if (!projects.TryGetValue(year, out var projectId))
                {
                    continue;
                }

                foreach (var template in templates)
                {
                    sources.Add(new CalcSubjectSourceDocumentFact(
                        template, year, await sourceDocuments.GetAsync(projectId, template, year, ct).ConfigureAwait(false))
                    {
                        LastChangedAt = withChanges
                            ? await sourceDocuments.LastChangedAtAsync(projectId, template, year, ct).ConfigureAwait(false)
                            : null,

                        // ✎ fx-calc-subject-approve-trigger (AC-1): approval of a source document month goes into the period stamp.
                        ApprovedParts = withChanges
                            ? null
                            : await sourceDocuments.ApprovedPartsAsync(projectId, template, year, ct).ConfigureAwait(false),
                    });
                }
            }
        }

        // ✎ calc-pi-2b (item 7): ReferenceStream edge - rows of the reference streams (without the subject's own rows), time up to the first
        // day after the latest period; each period takes its own part (CalcSubjectInputStamp.Compute).
        var references = new List<CalcSubjectReferenceRowFact>();
        string[] streams = [.. edges.Where(e => e.Kind == CalcSubjectEdgeKind.ReferenceStream).Select(e => e.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (streams.Length > 0)
        {
            var last = periodKeys.Max();
            var until = new DateTime(last / 100, last % 100, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
            references = await (
                    from row in db.CalcSubjectSourceRows.AsNoTracking()
                    join stream in db.CalcSubjects.AsNoTracking() on row.CalcSubjectId equals stream.Id
                    // ✎ PERF-2: AsOfTime = COALESCE(RowDate, SourceTime) - the same expression (the stamp is unchanged), searchable and covered by
                    // the index IX_CalcSubjectSourceRow_AsOf: ValuesJson is not read.
                    where streams.Contains(stream.Code) && stream.Id != subjectId && row.AsOfTime < until
                    select new CalcSubjectReferenceRowFact(
                        stream.Code, row.RowKey, row.AsOfTime, row.SourceTime, row.ValuesHash, row.SyncedAt))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        return (registryIds, entries, sources, references, implicitIds);
    }

    /// <inheritdoc />
    public async Task<bool> ReadsAnyRegistryAsync(int subjectId, IReadOnlyCollection<int> registryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryIds);
        var resolved = await ResolveRegistryInputsAsync(subjectId, false, ct).ConfigureAwait(false);
        return resolved is { } r && r.RegistryIds.Exists(registryIds.Contains);
    }

    private sealed record SubjectHead(int? MethodologyId);

    /// <summary>
    /// ✎ fx-low-followups-1312: registries of the subject inputs (edges <c>cfg.RegistryUse</c> of versions and <c>REG*</c> of scripts) - shared
    /// by the stamp (<see cref="InputsAsync"/>) and the cheap question "does the subject read a registry" (<see cref="ReadsAnyRegistryAsync"/>).
    /// </summary>
    private async Task<(SubjectHead Subject, List<CalcSubjectInputEdge> Edges, List<int> RegistryIds, List<int> ImplicitIds)?> ResolveRegistryInputsAsync(
        int subjectId, bool noPeriods, CancellationToken ct)
    {
        var subject = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => new SubjectHead(s.MethodologyId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (subject is null || noPeriods)
        {
            return null;
        }

        // The subject's methodology and the stream-rule methodologies (a stream row is calculated by the one whose rule matched).
        var methodologyIds = await db.CalcSubjectMethodologyRules.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => r.MethodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (subject.MethodologyId is { } own)
        {
            methodologyIds.Add(own); // ✎ calc-pi-2b: a reference stream has no methodology
        }

        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId)
                        && (v.Status == Domain.Enums.TemplateVersionStatus.Published
                            || v.Status == Domain.Enums.TemplateVersionStatus.Deprecated))
            .Select(v => new { v.Id, v.Engine, v.ScriptText, v.NumericMode, v.Level, v.MethodologyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var libraries = await db.Methodologies.AsNoTracking()
            .Where(m => methodologyIds.Contains(m.Id) && m.Kind == Domain.Enums.MethodologyKind.Library)
            .Select(m => m.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var edges = versions
            .Where(v => v.Engine == Domain.Enums.MethodologyEngine.Script && v.ScriptText is not null)
            .SelectMany(v => CalcSubjectInputEdges.FromScript(
                v.ScriptText!, v.NumericMode, libraries.Contains(v.MethodologyId), v.Level == Domain.Enums.CalculationLevel.Module))
            .ToList();
        var registryCodes = edges.Where(e => e.Kind == CalcSubjectEdgeKind.Registry).Select(e => e.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var versionIds = versions.Select(v => v.Id).ToList();

        // The row activity filter is about document rows: a subject has none. The reasons of fx-registry-use-complete are left out until the
        // stamp can tell a newly recorded registry from a changed one: with them every open month would be queued at once.
        var uses = db.RegistryUses.Where(u => u.SourceKind == Domain.Entities.Configuration.RegistryUse.MethodologyVersionSource
                                              && (u.FormulaCode == MethodologyImplicitRegistryUses.Substances
                                                  || u.FormulaCode == null
                                                  || !EF.Functions.Like(u.FormulaCode, RegistryReadReasons.Mark + "%"))
                                              && versionIds.Contains(u.SourceId));
        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(rd => registryCodes.Contains(rd.Code) || uses.Any(u => u.RegistryDefId == rd.Id))
            .Select(rd => new
            {
                rd.Id,
                Named = registryCodes.Contains(rd.Code)
                        || uses.Any(u => u.RegistryDefId == rd.Id && u.FormulaCode != MethodologyImplicitRegistryUses.Substances),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return (subject, edges, [.. registries.Select(r => r.Id)], [.. registries.Where(r => !r.Named).Select(r => r.Id)]);
    }

    /// <summary>
    /// ✎ review #1111 no. 2: registry entries through a shared process cache (<see cref="CalcSubjectRegistryFactsCache"/>): the sweep,
    /// the run and the periods page only check tokens; a full read happens only for the registry that changed.
    /// </summary>
    private async Task<IReadOnlyList<CalcSubjectRegistryEntryFact>> EntryFactsAsync(List<int> registryIds, CancellationToken ct)
    {
        if (registryIds.Count == 0)
        {
            return [];
        }

        // ✎ review #1111 no. 2: tokens are two aggregated queries; entries are read only for registries whose token changed.
        // ✎ PERF-5: in the sweep scope - once per sweep (all registries at once), then from the shared scope.
        if (_shared is { } shared)
        {
            shared.Tokens ??= await ReadTokensAsync(null, ct).ConfigureAwait(false);
            return await FactsByTokensAsync(registryIds, shared.Tokens, ct).ConfigureAwait(false);
        }

        return await FactsByTokensAsync(registryIds, await ReadTokensAsync(registryIds, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    /// <summary>Registry tokens: <paramref name="registryIds"/> - only these; <c>null</c> - all (sweep scope).</summary>
    private async Task<RegistryTokens> ReadTokensAsync(List<int>? registryIds, CancellationToken ct)
    {
        var entriesToken = await db.Database
            .SqlQuery<TokenRow>($"""
                SELECT 0 AS RegistryDefId, COUNT_BIG(*) AS Cnt,
                       ISNULL(SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), e.PeriodStart)), 0) AS Ticks
                  FROM dic.RegistryEntry e
                """)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var values = db.Database
            .SqlQuery<TokenRow>($"""
                SELECT e.RegistryDefId AS RegistryDefId, COUNT_BIG(*) AS Cnt,
                       SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), x.PeriodStart)) AS Ticks
                  FROM dic.RegistryValue x
                  JOIN dic.RegistryEntry e ON e.Id = x.RegistryEntryId
                 GROUP BY e.RegistryDefId
                """);
        if (registryIds is not null)
        {
            values = values.Where(t => registryIds.Contains(t.RegistryDefId));
        }

        var valueTokens = (await values.ToListAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.RegistryDefId);
        return new RegistryTokens(entriesToken, valueTokens);
    }

    /// <summary>Registry entries by tokens: from the process cache, only registries with a changed token are re-read.</summary>
    private async Task<IReadOnlyList<CalcSubjectRegistryEntryFact>> FactsByTokensAsync(
        List<int> registryIds, RegistryTokens read, CancellationToken ct)
    {
        var (entriesToken, valueTokens) = (read.Entries, read.Values);
        var tokens = registryIds.Distinct().ToDictionary(
            id => id,
            id => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{entriesToken.Cnt}:{entriesToken.Ticks}|{valueTokens.GetValueOrDefault(id)?.Cnt ?? 0}:{valueTokens.GetValueOrDefault(id)?.Ticks ?? 0}"));

        var result = new List<CalcSubjectRegistryEntryFact>();
        var missing = new List<int>();
        foreach (var (id, token) in tokens)
        {
            if (_facts.TryGet(id, token, out var cached))
            {
                result.AddRange(cached);
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count > 0)
        {
            var loaded = await LoadEntryFactsAsync(missing, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                var own = loaded.Where(f => f.RegistryDefId == id).ToList();
                _facts.Put(id, tokens[id], own);
                result.AddRange(own);
            }
        }

        return result;
    }

    /// <summary>
    /// Registry entries with an EFFECTIVE window (own ∩ parent ∩ the entries referenced by the registry's primary-key fields) and
    /// a value fingerprint (count, sum of system-history moments in ms).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>MAX(ValidFrom)</c> / <c>MIN(ValidTo)</c> ignore <c>NULL</c> - that is the window intersection ("no bound" does not narrow).
    /// The system-history moment of a value row only grows with every edit (SQL Server refuses a change with an earlier moment),
    /// so the sum changes with any edit, insert or delete of a value.
    /// <para>
    /// ✎ integ-recalc-coalesce (D1, item 3): aggregates of values and keys - by grouping once (join by entry), not by
    /// <c>OUTER APPLY</c> per entry: the plan scanned <c>cfg.RegistryKeyDef</c> and the work table for each of ~27.5 thousand entries
    /// (copy: ~890 thousand logical reads, 2.2 s CPU → ~5.4 thousand, 0.56 s; same result - EXCEPT both ways gives 0 rows).
    /// </para>
    /// </remarks>
    private async Task<List<CalcSubjectRegistryEntryFact>> LoadEntryFactsAsync(List<int> registryIds, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<EntryFactRow>(EntryFactsSql(registryIds))
            .Where(r => registryIds.Contains(r.RegistryDefId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new CalcSubjectRegistryEntryFact(
            r.EntryId,
            r.RegistryDefId,
            r.Code,
            r.IsActive,
            r.IsDeleted,
            r.ParentEntryId,
            Latest(r.ValidFrom, r.ParentFrom, r.KeyFrom),
            Earliest(r.ValidTo, r.ParentTo, r.KeyTo),
            r.ValueCount,
            r.ValueTicks)
        {
            LastChangedAt = new[] { r.EntryChanged, r.ParentChanged, r.ValueChanged, r.KeyChanged }.Max() is { } changed
                ? DateTime.SpecifyKind(changed, DateTimeKind.Utc)
                : null,
        })];
    }

    /// <summary>
    /// Text of the registry entry fingerprint query (see <see cref="LoadEntryFactsAsync"/>; the filter of the entries themselves by
    /// <paramref name="registryIds"/> is the outer <c>Where</c> there).
    /// </summary>
    /// <remarks>
    /// ✎ lane/all1218-recalc-fix (review L #1312): the registry filter is inside the KEY aggregate (<c>kd.RegistryDefId</c>,
    /// <c>cfg</c> is small; the list is one JSON parameter (<c>OPENJSON</c>; not a partition key)).
    /// The VALUES aggregate deliberately stays a single scan of <c>dic.RegistryValue</c>: there is no index with <c>PeriodStart</c>, so
    /// a filter by the entries of the requested registries gives no seek, but adds a join with <c>dic.RegistryEntry</c> - measured on a copy
    /// (79 registries, 97 thousand values): all registries 3.5k → 5.5k reads, CPU 0.6 → 0.9 s; one large one 3.2k → 4.6k reads.
    /// The variant with only the key filter is no worse than the previous one on all sets. The semantics against the old per-entry <c>OUTER APPLY</c>
    /// are checked by <c>CalcSubjectEntryFactsQueryTests</c>.
    /// </remarks>
    internal static FormattableString EntryFactsSql(IReadOnlyCollection<int> registryIds)
    {
        var ids = System.Text.Json.JsonSerializer.Serialize(registryIds);
        return $"""
                SELECT CAST(e.Id AS bigint) AS EntryId, CAST(e.RegistryDefId AS int) AS RegistryDefId, e.Code, e.IsActive, e.IsDeleted, CAST(e.ParentEntryId AS bigint) AS ParentEntryId,
                       e.ValidFrom, e.ValidTo, p.ValidFrom AS ParentFrom, p.ValidTo AS ParentTo, k.KeyFrom, k.KeyTo,
                       CAST(ISNULL(v.Cnt, 0) AS bigint) AS ValueCount, CAST(ISNULL(v.Ticks, 0) AS bigint) AS ValueTicks,
                       e.PeriodStart AS EntryChanged, p.PeriodStart AS ParentChanged, v.Changed AS ValueChanged, k.KeyChanged
                  FROM dic.RegistryEntry e
                  LEFT JOIN dic.RegistryEntry p ON p.Id = e.ParentEntryId
                  LEFT JOIN (SELECT x.RegistryEntryId, COUNT_BIG(*) AS Cnt,
                                    SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), x.PeriodStart)) AS Ticks,
                                    MAX(x.PeriodStart) AS Changed
                               FROM dic.RegistryValue x
                              GROUP BY x.RegistryEntryId) v ON v.RegistryEntryId = e.Id
                  LEFT JOIN (SELECT kv.RegistryEntryId, kd.RegistryDefId,
                                    MAX(r.ValidFrom) AS KeyFrom, MIN(r.ValidTo) AS KeyTo, MAX(r.PeriodStart) AS KeyChanged
                               FROM cfg.RegistryKeyDef kd
                               JOIN cfg.RegistryKeyField kf ON kf.RegistryKeyDefId = kd.Id
                               JOIN dic.RegistryValue kv ON kv.RegistryFieldDefId = kf.RegistryFieldDefId
                               JOIN dic.RegistryEntry r ON r.Id = kv.ValueRefEntryId
                              WHERE kd.IsPrimary = 1 AND kd.IsActive = 1
                                AND kd.RegistryDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({ids}) AS j)
                              GROUP BY kv.RegistryEntryId, kd.RegistryDefId) k ON k.RegistryEntryId = e.Id AND k.RegistryDefId = e.RegistryDefId
            """;
    }

    /// <summary>The latest of the known dates (<c>null</c> - "no bound", does not narrow).</summary>
    private static DateOnly? Latest(params DateOnly?[] dates)
    {
        DateOnly? result = null;
        foreach (var date in dates)
        {
            if (date is { } d && (result is null || d > result))
            {
                result = d;
            }
        }

        return result;
    }

    /// <summary>The earliest of the known dates (<c>null</c> - "no bound", does not narrow).</summary>
    private static DateOnly? Earliest(params DateOnly?[] dates)
    {
        DateOnly? result = null;
        foreach (var date in dates)
        {
            if (date is { } d && (result is null || d < result))
            {
                result = d;
            }
        }

        return result;
    }

    /// <summary>Row of the registry entries query (properties - by column names; the entry - value equality for comparison in tests).</summary>
    internal sealed record EntryFactRow
    {
        public long EntryId { get; init; }

        public int RegistryDefId { get; init; }

        public string Code { get; init; } = string.Empty;

        public bool IsActive { get; init; }

        public bool IsDeleted { get; init; }

        public long? ParentEntryId { get; init; }

        public DateOnly? ValidFrom { get; init; }

        public DateOnly? ValidTo { get; init; }

        public DateOnly? ParentFrom { get; init; }

        public DateOnly? ParentTo { get; init; }

        public DateOnly? KeyFrom { get; init; }

        public DateOnly? KeyTo { get; init; }

        public long ValueCount { get; init; }

        public long ValueTicks { get; init; }

        public DateTime? EntryChanged { get; init; }

        public DateTime? ParentChanged { get; init; }

        public DateTime? ValueChanged { get; init; }

        public DateTime? KeyChanged { get; init; }
    }

    /// <summary>✎ PERF-5: read tokens - of entries (all registries) and of values per registry.</summary>
    private sealed record RegistryTokens(TokenRow Entries, Dictionary<int, TokenRow> Values);

    /// <summary>✎ PERF-5: scope of shared sweep tokens; closing restores reading tokens every time.</summary>
    private sealed class SharedTokens(CalcSubjectStore owner) : IDisposable
    {
        public RegistryTokens? Tokens { get; set; }

        public void Dispose()
        {
            if (ReferenceEquals(owner._shared, this))
            {
                owner._shared = null;
            }
        }
    }

    /// <summary>Registry token: row count and sum of system-history moments (ms).</summary>
    private sealed class TokenRow
    {
        public int RegistryDefId { get; init; }

        public long Cnt { get; init; }

        public long Ticks { get; init; }
    }

    /// <inheritdoc />
    public async Task<bool> BackfillCompositionStampAsync(int subjectId, int periodKey, string? expected, string stamp, CancellationToken ct)
        => await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey && p.CompositionStamp == expected)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CompositionStamp, stamp), ct)
            .ConfigureAwait(false) == 1;

    /// <inheritdoc />
    /// <remarks>✎ fx-flert-fg-new-version (MED-1): next to the stamp - the version marker (<see cref="VersionMarkAsync"/>): the sweep
    /// repeats a period on a superseded version once per each new version, not every time.</remarks>
    public async Task RecordAttemptStampAsync(long runId, string stamp, CancellationToken ct)
    {
        var subjectId = await db.CalculationRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.CalcSubjectId).FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var mark = subjectId is { } id ? await VersionMarkAsync(await SubjectMethodologyIdsAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false) : 0;
        var json = AttemptJson(stamp, mark);
        await db.CalculationRuns
            .Where(r => r.Id == runId && r.CalcSubjectId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SourceStateJson, json), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> FailedAttemptStampAsync(int subjectId, int periodKey, CancellationToken ct)
        => (await FailedAttemptAsync(subjectId, periodKey, ct).ConfigureAwait(false)).Stamp;

    /// <inheritdoc />
    public async Task<int?> FailedAttemptVersionMarkAsync(int subjectId, int periodKey, CancellationToken ct)
        => (await FailedAttemptAsync(subjectId, periodKey, ct).ConfigureAwait(false)).VersionMark;

    private async Task<(string? Stamp, int? VersionMark)> FailedAttemptAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        var last = await db.CalculationRuns
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey)
            .OrderByDescending(r => r.Id)
            .Select(r => new { r.Status, r.SourceStateJson, r.ModulesProfileJson })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (last is null || last.Status != "Failed" || last.SourceStateJson is null)
        {
            return (null, null);
        }

        // ✎ integ-recalc-self-heal: the calculation itself did not fail - once the window is extended, the sweep tries again.
        if (CalcSubjectRunFailure.Read(last.ModulesProfileJson).Failure == CalcSubjectRunFailure.WindowClosed)
        {
            return (null, null);
        }

        using var doc = System.Text.Json.JsonDocument.Parse(last.SourceStateJson);
        var stamp = doc.RootElement.TryGetProperty(AttemptStampProperty, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
        int? mark = doc.RootElement.TryGetProperty(AttemptVersionMarkProperty, out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Number
            ? m.GetInt32()
            : null;
        return (stamp, mark);
    }

    private const string AttemptStampProperty = "compositionStamp";

    private const string AttemptVersionMarkProperty = "versionMark";

    private static string AttemptJson(string stamp, int versionMark)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { [AttemptStampProperty] = stamp, [AttemptVersionMarkProperty] = versionMark });

    /// <inheritdoc />
    /// <remarks>
    /// ✎ project-window (stage 4d, §7.5): the same rule as in the sync (<see cref="Application.Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject"/>),
    /// on the subject's bindings; dates, rules and state come from the projects (live). Without bindings under the new rules - nothing.
    /// </remarks>
    public async Task<IReadOnlySet<int>> PeriodsWithoutProjectAsync(int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var result = new HashSet<int>();
        if (periodKeys.Count == 0)
        {
            return result;
        }

        var rows = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                select new { l.ProjectId, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.StreamEnforcement, p.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (!rows.Any(r => r.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced))
        {
            return result;
        }

        List<CalcSubjectProjectLink> links =
        [
            .. rows.Select(r => new CalcSubjectProjectLink(r.ProjectId, r.Code, r.PeriodStart, r.PeriodEnd, r.TimeZoneId, 0, 0, 0, [])
            {
                Enforced = r.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced,
                Draft = r.Status == Domain.Enums.ProjectStatus.Draft,
            }),
        ];
        result.UnionWith(periodKeys.Where(k => Application.Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject(k, links)));
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectExportRow>> ReadExportAsync(
        int periodKey, int? subjectId, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        // A reports view, not a separate query: the screen export and the SSRS report see the same rows (current runs only).
        var rows = await db.Database
            .SqlQuery<ExportRow>($"""
                SELECT CalcSubjectId, SubjectCode, SubjectName, PeriodKey, PeriodStatus, SourceRowKey, OutputCode, [Value],
                       UnitCode, MethodologyCode, MethodologyVersion, OutdatedReason
                  FROM rpt.v_FlaringResults
                """)
            .Where(r => r.PeriodKey == periodKey && (subjectId == null || r.CalcSubjectId == subjectId))
            .OrderBy(r => r.SubjectCode).ThenBy(r => r.SourceRowKey).ThenBy(r => r.OutputCode)
            .Take(maxRows)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => new CalcSubjectExportRow(
            r.SubjectCode, r.SubjectName, r.PeriodKey, r.PeriodStatus, r.SourceRowKey, r.OutputCode, r.Value, r.UnitCode,
            r.MethodologyCode, r.MethodologyVersion) { OutdatedReason = r.OutdatedReason })];
    }

    /// <summary>Row of <c>rpt.v_FlaringResults</c> for <c>SqlQuery</c> (properties - by column names).</summary>
    private sealed class ExportRow
    {
        public int CalcSubjectId { get; init; }

        public string SubjectCode { get; init; } = string.Empty;

        public string SubjectName { get; init; } = string.Empty;

        public int PeriodKey { get; init; }

        public string PeriodStatus { get; init; } = string.Empty;

        public string? SourceRowKey { get; init; }

        public string OutputCode { get; init; } = string.Empty;

        public decimal Value { get; init; }

        public string UnitCode { get; init; } = string.Empty;

        public string MethodologyCode { get; init; } = string.Empty;

        public string MethodologyVersion { get; init; } = string.Empty;

        public string? OutdatedReason { get; init; }
    }

    /// <summary>Subjects with source and methodology codes; the filter by Id is before the projection (EF does not translate the record).</summary>
    private IQueryable<SubjectRow> Query(int? id = null)
        => from s in db.CalcSubjects.AsNoTracking()
           where (id == null && s.DeletedAt == null) || s.Id == id // ✎ integ-source-delete-cascade: the list of deleted ones does not include
           join d in db.DataSources.AsNoTracking() on s.DataSourceId equals d.Id
           join m0 in db.Methodologies.AsNoTracking() on s.MethodologyId equals (int?)m0.Id into ms
           from m in ms.DefaultIfEmpty()
           select new SubjectRow(
               s, d.Code, d.Transport, m != null ? m.Code : string.Empty,
               db.CalcSubjects.Where(b => b.Id == s.ShadowOfId).Select(b => b.Code).FirstOrDefault());

    private static CalcSubjectInfo Info(SubjectRow row)
        => new(
            row.Subject.Id,
            row.Subject.Code,
            row.Subject.Name,
            row.Subject.DataSourceId,
            row.DataSourceCode,
            row.Transport,
            row.Subject.SourceQuery,
            row.Subject.KeyColumns(),
            row.Subject.DateColumn,
            row.Subject.MethodologyId,
            row.MethodologyCode,
            row.Subject.Grain,
            row.Subject.SourceProjectId,
            row.Subject.IsActive)
        {
            SourceEntityId = row.Subject.SourceEntityId,
            ShadowOfId = row.Subject.ShadowOfId,
            ShadowOfCode = row.ShadowOfCode,
        };

    private static CalcSubjectPeriodInfo Info(CalcSubjectPeriod p)
        => new(p.PeriodKey, p.Status, p.LastRunId, p.SourceRows, p.ResultRows, p.CalculatedAt, p.ApprovedAt, p.ApprovedByUserId,
            p.CompositionStamp);

    private sealed record SubjectRow(
        CalcSubject Subject, string DataSourceCode, Domain.Enums.ExternalTransport Transport, string MethodologyCode, string? ShadowOfCode);
}
