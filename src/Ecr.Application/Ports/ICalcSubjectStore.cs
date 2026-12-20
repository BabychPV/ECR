// src/Ecr.Application/Ports/ICalcSubjectStore.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Store of calculation subjects — calculations without a document (DESIGN-pi-composition-methodology §4, human 09.12 Q4).
/// </summary>
/// <remarks>
/// ⛔ An approved period is immutable (B69, AC-3): <see cref="CompleteRunAsync"/> checks the state under a lock on the period row in the
/// write transaction and writes nothing if the period is approved — even if the pre-run check still saw it open.
/// </remarks>
public interface ICalcSubjectStore
{
    /// <summary>All subjects (active and disabled) with the methodology code and the source transport.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct);

    /// <summary>Subject; <c>null</c> — none.</summary>
    /// <param name="id">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, §7.7; decision 15-A): the subject's document source project for the period's YEAR — the record
    /// <c>calc.CalcSubjectSourceProject</c>. The old column <c>calc.CalcSubject.SourceProjectId</c> is not read for a run.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="year">Period year.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Choice: the year's project and whether it can be read from.</returns>
    public Task<CalcSubjectSourceChoice> SourceProjectAsync(int subjectId, int year, CancellationToken ct);

    /// <summary>Periods of the subject that were already calculated or approved, from newest to oldest.</summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct);

    /// <summary>Period state; <c>null</c> — not calculated yet.</summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>Creates a subject run in the <c>Running</c> state.</summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="userId">Who started it; <c>null</c> — automatically.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Run Id.</returns>
    public Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// In one transaction: locks the period row, checks that it is not approved, writes the run results (without a document),
    /// clears the current flag of the previous run of the subject × period and makes this one current, records the period state.
    /// </summary>
    /// <param name="runId">Run (<see cref="StartRunAsync"/>).</param>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="outputs">Row results.</param>
    /// <param name="sourceRows">Source rows.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// <see cref="CalcSubjectCompleteOutcome.Written"/> — written; otherwise nothing was written, the run is marked <c>Failed</c>.
    /// ✎ fx-calc-subject-followups AC-1: an EF strategy retry after an already committed transaction does not write a second time — it returns
    /// what was committed.
    /// </returns>
    /// <param name="rejections">✎ AC-7: rejected rows — rows of <c>calc.CalculationIssue</c> of the run (the first <see cref="MaxIssues"/>).</param>
    /// <param name="summaryJson">✎ integ-flert-methodologies: run summary (rejected rows) — into the run profile.</param>
    /// <param name="compositionStamp">
    /// ✎ integ-flert-ui (AC-4): the period inputs stamp (<see cref="CompositionStampsAsync"/>) taken BEFORE reading the source — into the period state.
    /// </param>
    public Task<CalcSubjectCompleteOutcome> CompleteRunAsync(
        long runId, int subjectId, int periodKey, IReadOnlyList<CalculationOutput> outputs, int sourceRows,
        IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, string? compositionStamp, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ fx-calc-subject-recalc-triggers: current stamps of the subject's INPUTS by period (<see cref="Calculations.Subjects.CalcSubjectInputStamp"/>)
    /// — registry records in effect in the month (edges <c>cfg.RegistryUse</c> of the subject's methodology versions and stream rules, and
    /// <c>REG*</c> of their scripts), and the values of the <c>DOCVALUE</c> source documents of the subject's project for the month. The stamp of another month does not change
    /// on an edit outside it (AC-2, AC-3).
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Period → stamp (64 characters, prefix <c>s2</c>); no subject — empty.</returns>
    public Task<IReadOnlyDictionary<int, string>> CompositionStampsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ PERF-5 (calc-perf audit): a stamp pass over ALL subjects — registry tokens (aggregates over the whole <c>dic.RegistryEntry</c>
    /// and <c>dic.RegistryValue</c>) are read once per pass, not once per subject. Only for the pass (<c>CalcSubjectCompositionSweep</c>):
    /// a run and approval compute the stamp with fresh tokens. Returns a scope — until it is closed the tokens are shared.
    /// </summary>
    /// <remarks>
    /// The stamp does not change: the token is only the key of the records cache (the records and the stamp are computed the same way). A registry edit in the middle
    /// of a pass that the subjects after the first did not see is visible to the next pass (10 min), like an edit right after a pass.
    /// </remarks>
    public IDisposable ShareRegistryTokens() => NoScope.Instance;

    /// <summary>
    /// ✎ fx-low-followups-1312: whether the subject reads at least one of the registries (methodologies and stream rules, edges <c>cfg.RegistryUse</c> and <c>REG*</c> of scripts).
    /// Default — yes (unknown → do not skip); the database implementation measures for real.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="registryIds">Registries.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>true</c> — reads at least one.</returns>
    public Task<bool> ReadsAnyRegistryAsync(int subjectId, IReadOnlyCollection<int> registryIds, CancellationToken ct)
        => Task.FromResult(true);

    /// <summary>
    /// ✎ project-window (stage 4d, §7.5): which of the subject's months are "without a project" under the new stream rules
    /// (<see cref="Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject"/>): a month without an owner project when all
    /// stream projects have <c>StreamEnforcement = 1</c>, or a month whose owner under the new rules is still a draft.
    /// Such months are neither calculated nor approved. Default — none (old rules).
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Months YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Months without a project among <paramref name="periodKeys"/>.</returns>
    public Task<IReadOnlySet<int>> PeriodsWithoutProjectAsync(int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());

    /// <summary>
    /// ✎ review #1111 No. 1: the last change of the inputs that the run of each period reads (registry records in effect in the month — the moment of
    /// the system history; source documents of the year — the moment of the last edit), UTC. For periods with a stamp in the old format: a change
    /// later than the run — the period is stale, not a "starting point".
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Period → moment; a period without a known moment is absent from the dictionary.</returns>
    public Task<IReadOnlyDictionary<int, DateTime>> LastInputChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ fx-flert-fg-new-version (AC-2): periods whose current results were computed by a SUPERSEDED methodology version — one
    /// withdrawn from use (<c>Deprecated</c>) when a new one has already been published from the same date (a new version instead of an old text one). Such a
    /// period is stale although the inputs (stamp) did not change.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// Periods on superseded versions and the mark of the current version set; the subject's methodologies have no such versions — empty without
    /// reading results.
    /// </returns>
    public Task<CalcSubjectSupersededPeriods> PeriodsOnSupersededVersionsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui (review #1100 No. 1): a period calculated before stamps (<c>CompositionStamp = NULL</c>) or with a stamp of the old
    /// format has an "unknown" composition: writes the current stamp as the starting point (only while <paramref name="expected"/> is there). Does not
    /// touch the results; an approved period also gets the mark — this is not a change of its numbers.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="expected">The stamp that should be there now (<c>null</c> — empty).</param>
    /// <param name="stamp">Current stamp.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>true</c> — the mark was set.</returns>
    public Task<bool> BackfillCompositionStampAsync(int subjectId, int periodKey, string? expected, string stamp, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui (review #1100 No. 2): remembers in the run the composition stamp it was started on
    /// (<c>CalculationRun.SourceStateJson</c>; for subject runs this field is otherwise empty).
    /// </summary>
    /// <param name="runId">Run.</param>
    /// <param name="stamp">Stamp.</param>
    /// <param name="ct">Cancellation.</param>
    public Task RecordAttemptStampAsync(long runId, string stamp, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui (review #1100 No. 2): the composition stamp of the subject × period's NEWEST run if that run failed;
    /// otherwise <c>null</c>. The pass does not enqueue a period again whose last run has already failed on the same composition.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string?> FailedAttemptStampAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ fx-flert-fg-new-version (MED-1): the version mark (<see cref="CalcSubjectSupersededPeriods.VersionMark"/>) of the NEWEST
    /// run of the subject × period if that run failed; otherwise (or a run before marks) <c>null</c>.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int?> FailedAttemptVersionMarkAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui: export rows of the calculation subjects' results for a period from <c>rpt.v_FlaringResults</c> (the same
    /// view that reports read), ordered by subject, row and output.
    /// </summary>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="subjectId">Subject; <c>null</c> — all.</param>
    /// <param name="maxRows">Row ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectExportRow>> ReadExportAsync(int periodKey, int? subjectId, int maxRows, CancellationToken ct);

    /// <summary>Marks a run as failed (it has no results); an unfinished one — only once (a repeat changes nothing).</summary>
    /// <param name="runId">Run.</param>
    /// <param name="message">Reason.</param>
    /// <param name="rejections">✎ AC-7: rejected rows — rows of <c>calc.CalculationIssue</c> of the run.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="summaryJson">✎ integ-flert-methodologies: run summary (rejected rows) — into the run profile.</param>
    public Task FailRunAsync(
        long runId, string message, IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow,
        CancellationToken ct);

    /// <summary>Ceiling of <c>calc.CalculationIssue</c> rows of one subject run (the rest — only a counter in the summary).</summary>
    public const int MaxIssues = 1000;

    /// <summary>
    /// Approves a subject period. ✎ AZ-9: in the same transaction, under a lock on the period row, — the check "the composition changed after
    /// the run" (<see cref="CalcSubjectApproveOutcome.CompositionStale"/>).
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="userId">Who.</param>
    /// <param name="utcNow">When.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Result of the action.</returns>
    public Task<CalcSubjectApproveOutcome> ApproveAsync(int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, §7.6): projects of the subject's bindings with dates, window and state — from them the owner of the
    /// month (<c>StreamOwner.OwnerOf</c>) is computed and "owner within the window and not archived" is checked.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectOwnerProject>> OwnerProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, §7.6): returns an approved period to work (Approved → Open) under a lock on the period row.
    /// </summary>
    /// <remarks>⛔ Only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>: it saves the change itself, the caller commits.</remarks>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="userId">Who.</param>
    /// <param name="reason">Reason (trimmed, non-empty).</param>
    /// <param name="utcNow">When.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What it was before the return; <c>null</c> — the period is not approved (or does not exist), nothing changed.</returns>
    public Task<CalcSubjectReopenedPeriod?> ReopenPeriodAsync(
        int subjectId, int periodKey, int userId, string reason, DateTime utcNow, CancellationToken ct);

    /// <summary>Results of the subject's current run for a period (for the screen and checks).</summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="maxRows">Row ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(int subjectId, int periodKey, int maxRows, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (screen "year → source project"): <c>calc.CalcSubjectSourceProject</c> records of the subject with the project and
    /// the number of approved months of the year, from old years to new.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectSourceYear>> ListSourceYearsAsync(int subjectId, CancellationToken ct);

    /// <summary>✎ project-window: project — a candidate source of documents (dates, year, state); <c>null</c> — no such project.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectSourceCandidate?> FindSourceCandidateAsync(int projectId, CancellationToken ct);

    /// <summary>✎ project-window: projects not in the archive — candidates for the document source, by code.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectSourceCandidate>> ListSourceCandidatesAsync(CancellationToken ct);

    /// <summary>
    /// ✎ project-window: approved months of the subject for a year (YYYYMM, ascending) — under the lock of the year's period range, so
    /// approving a month of this year waits for the end of the transaction.
    /// </summary>
    /// <remarks>⛔ Only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.</remarks>
    /// <param name="subjectId">Subject.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<int>> LockApprovedPeriodsOfYearAsync(int subjectId, int year, CancellationToken ct);

    /// <summary>✎ project-window: sets the subject's source project for a year (adds a record or replaces the project).</summary>
    /// <remarks>⛔ Only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>: it saves the change itself, the caller commits.</remarks>
    /// <param name="subjectId">Subject.</param>
    /// <param name="year">Year.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The project that was there before the change; <c>null</c> — there was no record for the year.</returns>
    /// <exception cref="Errors.BusinessRuleException">
    /// 409 <c>calcSubjectSourceYearConcurrent</c> — the record for the year was just created by another request (lost the race on the primary key).
    /// </exception>
    public Task<int?> SetSourceYearAsync(int subjectId, short year, int projectId, CancellationToken ct);

    /// <summary>✎ project-window: removes the subject's source project record for a year.</summary>
    /// <remarks>⛔ Only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.</remarks>
    /// <param name="subjectId">Subject.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Project of the removed record; <c>null</c> — there was no record.</returns>
    public Task<int?> RemoveSourceYearAsync(int subjectId, short year, CancellationToken ct);
}

/// <summary>✎ project-window: the subject's "year → source project" record for the screen.</summary>
/// <param name="Year">Period year.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Project code.</param>
/// <param name="Archived">Project is archived or being archived.</param>
/// <param name="ApprovedMonths">How many months of the subject in this year are approved.</param>
public sealed record CalcSubjectSourceYear(int Year, int ProjectId, string ProjectCode, bool Archived, int ApprovedMonths);

/// <summary>✎ project-window: project — a candidate source of the subject's documents.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Code.</param>
/// <param name="Year">Project year; <c>null</c> — not set (the year comes from the dates).</param>
/// <param name="PeriodStart">First day of the project.</param>
/// <param name="PeriodEnd">Last day of the project.</param>
/// <param name="Archived">Archived or being archived.</param>
public sealed record CalcSubjectSourceCandidate(
    int ProjectId, string ProjectCode, short? Year, DateOnly PeriodStart, DateOnly PeriodEnd, bool Archived)
{
    /// <summary>
    /// Whether the project matches the record's year: the year falls within the project dates (<c>PeriodStart…PeriodEnd</c>) or equals the project's
    /// year (<c>doc.Project.[Year]</c> — a label, not an identity, so it only widens the date rule).
    /// </summary>
    /// <remarks>
    /// The <c>PW02StreamWindow</c> migration and the provisioning write a record for <c>COALESCE([Year], YEAR(PeriodStart))</c> — this
    /// rule always accepts such a record.
    /// </remarks>
    /// <param name="year">Year of the record.</param>
    public bool Covers(int year) => Year == year || (year >= PeriodStart.Year && year <= PeriodEnd.Year);
}

/// <summary>✎ project-window (§7.7): state of the subject's document source project for a year.</summary>
public enum CalcSubjectSourceState
{
    /// <summary>The subject's methodologies do not read source documents and there is no record for the year — no project is needed.</summary>
    NotNeeded = 0,

    /// <summary>A record for the year exists, the project is valid.</summary>
    Found = 1,

    /// <summary>The methodologies read source documents (<c>DOCVALUE</c>), but there is no record for the year.</summary>
    Missing = 2,

    /// <summary>A record for the year exists, but the project is in the archive (or being archived) — its documents are not read for a run.</summary>
    Archived = 3,
}

/// <summary>✎ project-window (§7.7): the subject's document source project for the period's year.</summary>
/// <param name="ProjectId">Project of the year; <c>null</c> — no record.</param>
/// <param name="ProjectCode">Project code (for the refusal text); <c>null</c> — no record.</param>
/// <param name="State">State.</param>
public readonly record struct CalcSubjectSourceChoice(int? ProjectId, string? ProjectCode, CalcSubjectSourceState State);

/// <summary>Calculation subject for a run and the screen.</summary>
/// <param name="Id">Subject.</param>
/// <param name="Code">Code.</param>
/// <param name="Name">Name.</param>
/// <param name="DataSourceId">Source.</param>
/// <param name="DataSourceCode">Source code.</param>
/// <param name="Transport">Source transport.</param>
/// <param name="SourceQuery">Query for the period's rows.</param>
/// <param name="KeyColumns">Row key columns.</param>
/// <param name="DateColumn">Row date column; <c>null</c> — the end of the period.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="MethodologyCode">Methodology code.</param>
/// <param name="Grain">Grain.</param>
/// <param name="SourceProjectId">Project of the <c>DOCVALUE</c> source documents.</param>
/// <param name="IsActive">Active.</param>
public sealed record CalcSubjectInfo(
    int Id,
    string Code,
    string Name,
    int DataSourceId,
    string DataSourceCode,
    ExternalTransport Transport,
    string SourceQuery,
    IReadOnlyList<string> KeyColumns,
    string? DateColumn,
    int? MethodologyId,
    string MethodologyCode,
    CalcSubjectGrain Grain,
    int? SourceProjectId,
    bool IsActive)
{
    /// <summary>✎ integ-calc-pi-1: stream — a source entity; <c>null</c> — a subject with a query on every run (as before).</summary>
    public int? SourceEntityId { get; init; }

    /// <summary>
    /// ✎ integ-calc-streams-live (review #1118 MED): shadow stream <c>X_PI</c> next to the subject <c>X</c>
    /// (<see cref="Domain.Entities.Calculations.CalcSubject.ShadowSuffix"/>) — is not approved and does not go into reports.
    /// </summary>
    public bool IsShadow { get; init; }
}

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §3): stream sync store — stream configuration, state, row heads and
/// atomic write (rows + state + watermark in one transaction).
/// </summary>
public interface ICalcSubjectSyncStore
{
    /// <summary>Stream configuration for a sync; <c>null</c> — no subject or it is not a stream.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectStreamConfig?> FindStreamAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// Bindings of the subject to projects: project dates and time zone, the new-rules flag, archive and end of the window. From them
    /// the month owner (<c>StreamOwner.OwnerOf</c>) and "window closed" (<c>StreamFreeze</c>) are computed — both for the sync and for
    /// forbidding a calculation run and a change of the "year → source project" record. A subject without bindings — empty.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>Active streams with a schedule (for <c>RecurringScheduleService</c>).</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledAsync(CancellationToken ct);

    /// <summary>
    /// Streams with a schedule that read the source entity <paramref name="sourceEntityId"/> (in any of its states): they are removed from
    /// the scheduler when the entity is disabled and restored when it is enabled (fx-source-entity-active-toggle).
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Stream and its cron.</returns>
    public Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledBySourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Sync state; <c>null</c> — never synced.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectSyncStateInfo?> FindSyncStateAsync(int subjectId, CancellationToken ct);

    /// <summary>Heads of all rows of the stream (key, event ID, time, period, hash).</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectRowHead>> ListRowHeadsAsync(int subjectId, CancellationToken ct);

    /// <summary>Approved periods of the stream.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlySet<int>> ApprovedPeriodsAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// Upsert and deletion of rows, B69 issues (changes in approved periods), sync state with the NEW watermark, "dirty" and
    /// deferred periods. ✎ PERF-4: in short transactions — intent (changed periods are dirty BEFORE the rows), row batches, a final one with
    /// the state and watermark; an interrupted write is brought to the same state by the next sync. ⛔ The watermark is written only
    /// by the final one — after a failed write it does not move. ⛔ review LOW-2: approved periods are read in EVERY transaction —
    /// a row of a period approved after planning is neither changed nor deleted (only the issue and the deferred period).
    /// </summary>
    /// <param name="write">What to write.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Dirty periods (run not enqueued yet) and deferred ones.</returns>
    public Task<CalcSubjectSyncCommit> CommitSyncAsync(CalcSubjectSyncWrite write, CancellationToken ct);

    /// <summary>review MED-1: removes from the dirty ones the periods whose run has been enqueued.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="enqueued">Enqueued periods.</param>
    /// <param name="ct">Cancellation.</param>
    public Task ClearDirtyPeriodsAsync(int subjectId, IReadOnlyList<int> enqueued, CancellationToken ct);

    /// <summary>Failed sync: state <c>Failed</c> with a reason; the watermark and range do not change.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="message">Reason.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation.</param>
    public Task RecordSyncFailureAsync(int subjectId, string message, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4d, §7.5): months of the stream that already have at least one run (of any state). The sync enqueues for
    /// recalculation the months "has an owner, window open, has rows, no run" — otherwise rows saved before an owner appeared
    /// would never be calculated. Default <c>null</c> — unknown, the rule is not applied.
    /// </summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Months with runs, or <c>null</c>.</returns>
    public Task<IReadOnlySet<int>?> PeriodsWithRunsAsync(int subjectId, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>?>(null);

    /// <summary>
    /// ✎ project-window (stage 4d): how many open discrepancies of the stream's frozen months (<c>calc.CalcSubjectIssue</c>,
    /// <c>ResolvedAt IS NULL</c>) — the "deferred changes" of the stream state. Default 0.
    /// </summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Count.</returns>
    public Task<int> OpenStreamIssueCountAsync(int subjectId, CancellationToken ct) => Task.FromResult(0);
}

/// <summary>Stream configuration for a sync.</summary>
/// <param name="Subject">Subject.</param>
/// <param name="ViewName">View name (source entity code).</param>
/// <param name="Stream">Stream settings.</param>
/// <param name="Slots">Unpacking slots.</param>
/// <param name="Projects">Bound projects with periods and filters.</param>
public sealed record CalcSubjectStreamConfig(
    CalcSubjectInfo Subject,
    string ViewName,
    CalcSubjectStreamSettings Stream,
    IReadOnlyList<CalcSubjectSlotInfo> Slots,
    IReadOnlyList<CalcSubjectProjectLink> Projects)
{
    /// <summary>
    /// The stream's source entity is enabled (fx-source-entity-active-toggle); <c>false</c> — disabled from the interface: the sync reads nothing
    /// from the source.
    /// </summary>
    public bool SourceEntityActive { get; init; } = true;
}

/// <summary>Unpacking slot.</summary>
/// <param name="Ordinal">Number, from 0.</param>
/// <param name="Name">Name.</param>
/// <param name="DataType">Type.</param>
public sealed record CalcSubjectSlotInfo(short Ordinal, string Name, string DataType);

/// <summary>Link of a stream to a project (human 10.12).</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Project code.</param>
/// <param name="PeriodStart">First day of the project.</param>
/// <param name="PeriodEnd">Last day of the project.</param>
/// <param name="TimeZoneId">Project time zone.</param>
/// <param name="YearGraceOffsetDays">
/// Effective window offset of the project, days (after the end): ✎ project-window — own or the system default (COALESCE in the query).
/// </param>
/// <param name="OffsetBeforeDays">Link offset before the start.</param>
/// <param name="OffsetAfterDays">Link offset after the end.</param>
/// <param name="Filter">Object filter; empty — all rows.</param>
public sealed record CalcSubjectProjectLink(
    int ProjectId,
    string ProjectCode,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string TimeZoneId,
    int YearGraceOffsetDays,
    short OffsetBeforeDays,
    short OffsetAfterDays,
    IReadOnlyList<CalcSubjectRuleInfo> Filter)
{
    /// <summary>
    /// ✎ project-window (stage 4b): a project under the new stream rules (<c>doc.Project.StreamEnforcement = 1</c>). Default
    /// <c>false</c> — old rules, no change of behavior.
    /// </summary>
    public bool Enforced { get; init; }

    /// <summary>✎ project-window (stage 4c): the project is archived or being archived (<c>Status = Archived</c> or <c>IsArchiving</c>).</summary>
    public bool Archived { get; init; }

    /// <summary>
    /// ✎ project-window (stage 4d, decision 23-A): the project is a draft (<c>Status = Draft</c>). Under the new rules its months are
    /// "without a project" until the project is activated: rows are read and saved, but not calculated.
    /// </summary>
    public bool Draft { get; init; }

    /// <summary>
    /// ✎ project-window (stage 4c): end of the project window, UTC, exclusive (<c>IProjectWindowResolver</c>); <c>null</c> — not
    /// computed (the window is considered open).
    /// </summary>
    public DateTime? WindowEndsAtUtc { get; init; }
}

/// <summary>Sync state.</summary>
/// <param name="RangeSignature">Range signature.</param>
/// <param name="WatermarkModified">Watermark.</param>
/// <param name="LastReconcileAt">Last reconciliation.</param>
/// <param name="LastSyncAt">Last sync.</param>
/// <param name="LastStatus">State.</param>
/// <param name="SourceRows">Rows in the range.</param>
/// <param name="DeletedRows">Deleted.</param>
/// <param name="SkippedDeletes">Skipped deletions (cumulative).</param>
/// <param name="DroppedSlots">Dropped slots.</param>
/// <param name="ApprovedConflicts">Changes in approved periods.</param>
/// <param name="Message">Message.</param>
public sealed record CalcSubjectSyncStateInfo(
    string? RangeSignature,
    DateTime? WatermarkModified,
    DateTime? LastReconcileAt,
    DateTime? LastSyncAt,
    string LastStatus,
    int SourceRows,
    int DeletedRows,
    int SkippedDeletes,
    int DroppedSlots,
    int ApprovedConflicts,
    string? Message)
{
    /// <summary>review MED-1: changed open periods whose run has not been enqueued yet.</summary>
    public IReadOnlyList<int> DirtyPeriods { get; init; } = [];

    /// <summary>review MED-4: approved periods with source changes waiting to be reopened.</summary>
    public IReadOnlyList<int> DeferredPeriods { get; init; } = [];
}

/// <summary>Empty scope (a store without shared tokens).</summary>
internal sealed class NoScope : IDisposable
{
    /// <summary>The only instance.</summary>
    public static readonly NoScope Instance = new();

    /// <inheritdoc />
    public void Dispose()
    {
    }
}

/// <summary>Head of a stored row.</summary>
/// <param name="RowKey">Key.</param>
/// <param name="EventId">Event ID.</param>
/// <param name="SourceTime">Event time (UTC).</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="ValuesHash">Values hash.</param>
public sealed record CalcSubjectRowHead(string RowKey, string EventId, DateTime SourceTime, int PeriodKey, string ValuesHash);

/// <summary>Row to write.</summary>
/// <param name="RowKey">Key.</param>
/// <param name="EventId">Event ID.</param>
/// <param name="SourceTime">Event time (UTC).</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="RowDate">Row date.</param>
/// <param name="ModifiedAt">Modification time.</param>
/// <param name="ValuesJson">Values.</param>
/// <param name="ValuesHash">Hash.</param>
public sealed record CalcSubjectRowWrite(
    string RowKey, string EventId, DateTime SourceTime, int PeriodKey, DateTime? RowDate, DateTime? ModifiedAt, string ValuesJson,
    string ValuesHash)
{
    /// <summary>✎ calc-pi-2b (review #1112 No. 4): local day of the row (the row date or the event day in the project time zone).</summary>
    public DateTime? LocalDate { get; init; }

    /// <summary>
    /// ✎ fx-shadow-stream-binding (review #1123 MED2): hash of the values in the former form (PI time in UTC). A match with the stored hash —
    /// there is no change in the source, only the form of the record: in an approved period this is not "changed after approval".
    /// </summary>
    public string? PreviousFormHash { get; init; }

    /// <summary>
    /// ✎ pi-sql-local-time (review #1126 HIGH): hashes of the forms written before the PI SQL driver time was converted to UTC (the client's raw time
    /// and its "local" form #1123). A match — there is no change in the source: in an approved period it is not "changed after approval".
    /// </summary>
    public IReadOnlyList<string> LegacyFormHashes { get; init; } = [];
}

/// <summary>Change in an approved period (B69): only an issue, the row does not change.</summary>
/// <param name="RowKey">Key.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Reason">What happened.</param>
public sealed record CalcSubjectSyncConflict(string RowKey, int PeriodKey, string Reason)
{
    /// <summary>
    /// ✎ project-window (stage 4c, §7.4): kind of the stream discrepancy record (<c>calc.CalcSubjectIssue.Kind</c>) — the month
    /// is frozen under the project's new rules; <c>null</c> — old rules, only a run issue (B69), as before.
    /// </summary>
    public string? StreamIssueKind { get; init; }
}

/// <summary>Sync write.</summary>
/// <param name="SubjectId">Stream.</param>
/// <param name="Upserts">New and changed rows.</param>
/// <param name="DeleteKeys">Keys of rows that are no longer in the source.</param>
/// <param name="Conflicts">Changes in approved periods.</param>
/// <param name="RangeSignature">Range signature.</param>
/// <param name="Watermark">New watermark.</param>
/// <param name="Reconciled">ID reconciliation was done.</param>
/// <param name="SourceRows">Rows in the range after the write.</param>
/// <param name="SkippedDeletes">Deletions skipped by the safeguard.</param>
/// <param name="DroppedSlots">Dropped slots.</param>
/// <param name="Message">Message.</param>
/// <param name="UtcNow">Moment.</param>
/// <param name="ChangedPeriods">Periods the write changes (new and old periods of changed rows, periods of deleted ones).</param>
/// <param name="ResolvedDeferred">Deferred periods that this sync re-read fully while they are open.</param>
public sealed record CalcSubjectSyncWrite(
    int SubjectId,
    IReadOnlyList<CalcSubjectRowWrite> Upserts,
    IReadOnlyList<string> DeleteKeys,
    IReadOnlyList<CalcSubjectSyncConflict> Conflicts,
    string RangeSignature,
    DateTime? Watermark,
    bool Reconciled,
    int SourceRows,
    int SkippedDeletes,
    int DroppedSlots,
    string? Message,
    DateTime UtcNow,
    IReadOnlyList<int>? ChangedPeriods = null,
    IReadOnlyList<int>? ResolvedDeferred = null)
{
    /// <summary>
    /// ✎ project-window (stage 4c, §7.4): months frozen by the stream's projects (window closed, archive) — the store adds them
    /// to the approved ones in each of its write checks. <c>null</c> — approved only, as before.
    /// </summary>
    public Calculations.Subjects.CalcSubjectSync.StreamFreeze? Freeze { get; init; }
}

/// <summary>Sync write summary.</summary>
/// <param name="DirtyPeriods">Dirty periods — enqueue a run and clear them (<see cref="ICalcSubjectSyncStore.ClearDirtyPeriodsAsync"/>).</param>
/// <param name="Conflicts">Changes in approved periods (after the check in the transaction).</param>
/// <param name="DeferredPeriods">Deferred periods.</param>
public sealed record CalcSubjectSyncCommit(IReadOnlyList<int> DirtyPeriods, int Conflicts, IReadOnlyList<int> DeferredPeriods);

/// <summary>Subject state for a period.</summary>
/// <param name="PeriodKey">Period.</param>
/// <param name="Status">State.</param>
/// <param name="LastRunId">Last run.</param>
/// <param name="SourceRows">Source rows.</param>
/// <param name="ResultRows">Results.</param>
/// <param name="CalculatedAt">When calculated.</param>
/// <param name="ApprovedAt">When approved.</param>
/// <param name="ApprovedByUserId">Who approved.</param>
/// <param name="CompositionStamp">Composition stamp.</param>
public sealed record CalcSubjectPeriodInfo(
    int PeriodKey,
    CalcSubjectPeriodStatus Status,
    long? LastRunId,
    int SourceRows,
    int ResultRows,
    DateTime? CalculatedAt,
    DateTime? ApprovedAt,
    int? ApprovedByUserId,
    string? CompositionStamp);

/// <summary>One subject result.</summary>
/// <param name="SourceRowKey">Source row key.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="Value">Value.</param>
/// <param name="UnitId">Unit.</param>
/// <param name="MethodologyVersionId">Version.</param>
/// <param name="UnitCode">✎ integ-flert-ui: unit code.</param>
public sealed record CalcSubjectResultRow(
    string? SourceRowKey, string OutputCode, decimal Value, int UnitId, int MethodologyVersionId, string UnitCode = "");

/// <summary>✎ integ-flert-ui: export row of the subject results (<c>rpt.v_FlaringResults</c>).</summary>
/// <param name="SubjectCode">Subject code.</param>
/// <param name="SubjectName">Subject name.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="PeriodStatus">Open or Approved.</param>
/// <param name="SourceRowKey">Source row key.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="Value">Value.</param>
/// <param name="UnitCode">Unit.</param>
/// <param name="MethodologyCode">Methodology.</param>
/// <param name="MethodologyVersion">Methodology version.</param>
public sealed record CalcSubjectExportRow(
    string SubjectCode,
    string SubjectName,
    int PeriodKey,
    string PeriodStatus,
    string? SourceRowKey,
    string OutputCode,
    decimal Value,
    string UnitCode,
    string MethodologyCode,
    string MethodologyVersion);

/// <summary>✎ fx-calc-subject-followups: how the write of a subject run ended.</summary>
public enum CalcSubjectCompleteOutcome
{
    /// <summary>The results are written, the run is current.</summary>
    Written,

    /// <summary>The period is approved: nothing was written, the run is <c>Failed</c>.</summary>
    PeriodApproved,

    /// <summary>
    /// AC-3: the current one is already a run that started later (larger Id): an older one does not overwrite the newer numbers, the run
    /// <c>Failed</c>.
    /// </summary>
    NewerRunCurrent,
}

/// <summary>✎ project-window (stage 4, §7.6): project of the subject's binding for the month owner.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Project code.</param>
/// <param name="PeriodStart">First day of the project.</param>
/// <param name="PeriodEnd">Last day of the project.</param>
/// <param name="TimeZoneId">Project time zone.</param>
/// <param name="WindowOffsetDays">Own window offset; <c>null</c> — "as in the system".</param>
/// <param name="Status">Project state.</param>
/// <param name="IsArchiving">The project is being archived.</param>
public sealed record CalcSubjectOwnerProject(
    int ProjectId,
    string ProjectCode,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string TimeZoneId,
    int? WindowOffsetDays,
    ProjectStatus Status,
    bool IsArchiving);

/// <summary>✎ project-window (stage 4, §7.6): approval removed by returning the period to work — for the journal.</summary>
/// <param name="ApprovedAt">When it was approved.</param>
/// <param name="ApprovedByUserId">Who approved.</param>
public sealed record CalcSubjectReopenedPeriod(DateTime? ApprovedAt, int? ApprovedByUserId);

/// <summary>Result of approving a period.</summary>
public enum CalcSubjectApproveOutcome
{
    /// <summary>Approved.</summary>
    Approved,

    /// <summary>The period has not been calculated yet.</summary>
    NotCalculated,

    /// <summary>Already approved.</summary>
    AlreadyApproved,

    /// <summary>
    /// ✎ AZ-9: the composition (stamp inputs) changed after the run — checked in the approval transaction, under the lock on the
    /// period row; nothing was approved.
    /// </summary>
    CompositionStale,
}

/// <summary>
/// Calculation of a calculation subject's rows by a methodology without a document (implementation — <c>Ecr.Calculations</c>).
/// </summary>
public interface ICalcSubjectEvaluator
{
    /// <summary>Calculates rows: the version is the one in effect on the row date; the module is a script.</summary>
    /// <param name="request">What to calculate.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectEvaluation> EvaluateAsync(CalcSubjectEvaluationRequest request, CancellationToken ct);
}

/// <summary>Request to calculate a subject's rows.</summary>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Bounds">Period bounds (inclusive).</param>
/// <param name="SourceProjectId">Project of the <c>DOCVALUE</c> source documents.</param>
/// <param name="Rows">Source rows.</param>
public sealed record CalcSubjectEvaluationRequest(
    int MethodologyId,
    int PeriodKey,
    PeriodBounds Bounds,
    int? SourceProjectId,
    IReadOnlyList<CalcSubjectRow> Rows);

/// <summary>Source row of a subject.</summary>
/// <param name="Key">Row key.</param>
/// <param name="Date">Row date; <c>null</c> — the end of the period.</param>
/// <param name="Arguments">Arguments (source columns).</param>
public sealed record CalcSubjectRow(string Key, DateOnly? Date, IReadOnlyList<CalculationArgument> Arguments);

/// <summary>Calculation summary.</summary>
/// <param name="Outputs">Row results (DocumentId = 0: the owner is the subject).</param>
/// <param name="RowsWithoutVersion">Rows whose date has no published version.</param>
/// <param name="RowsWithErrors">Rows where at least one output was not calculated.</param>
public sealed record CalcSubjectEvaluation(
    IReadOnlyList<CalculationOutput> Outputs, int RowsWithoutVersion, int RowsWithErrors)
{
    /// <summary>
    /// ✎ integ-flert-methodologies: rows rejected by the script (<c>reject when</c>, the <c>registry as of</c> date is empty or outside
    /// the period) — without a result, like a document row with the issue <c>CategoryRuleRejected</c>; the run does not stop.
    /// </summary>
    public IReadOnlyList<CalcSubjectRejection> Rejections { get; init; } = [];

    /// <summary>Rows rejected by the script.</summary>
    public int RowsRejected => Rejections.Count;
}

/// <summary>✎ integ-flert-methodologies: rejected row of a subject (an issue of kind <c>CategoryRuleRejected</c>).</summary>
/// <param name="RowKey">Source row key.</param>
/// <param name="Reason">Reason: the <c>reject when</c> condition or the <c>registry as of</c> reason.</param>
/// <param name="RowNumber">✎ AC-7: row number in the source query result, from 1; 0 — unknown.</param>
public sealed record CalcSubjectRejection(string RowKey, string Reason, int RowNumber = 0);

/// <summary>✎ fx-flert-fg-new-version (AC-2, MED-1): periods on superseded versions and the mark of the subject's version set.</summary>
/// <param name="Periods">Open and approved periods whose current results are on a superseded version.</param>
/// <param name="VersionMark">Largest Id of a published methodology version of the subject: a new version — a new mark.</param>
public sealed record CalcSubjectSupersededPeriods(IReadOnlySet<int> Periods, int VersionMark)
{
    /// <summary>There are no superseded versions.</summary>
    public static CalcSubjectSupersededPeriods None { get; } = new(new HashSet<int>(), 0);
}
