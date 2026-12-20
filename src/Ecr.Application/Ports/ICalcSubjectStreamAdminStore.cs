// src/Ecr.Application/Ports/ICalcSubjectStreamAdminStore.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-6): administration of the stream configuration — reading, writing as a whole (subject + slots + rules +
/// view columns + project links) in one transaction, lookups for validation, state chain counters.
/// </summary>
public interface ICalcSubjectStreamAdminStore
{
    /// <summary>Stream configuration; <c>null</c> — no subject or it is not a stream.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectStreamDto?> LoadAsync(int subjectId, CancellationToken ct);

    /// <summary>Writes the configuration as a whole (existing parts are replaced); <c>null</c> — creates.</summary>
    /// <param name="subjectId">Stream or <c>null</c>.</param>
    /// <param name="config">Configuration (already validated).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Stream Id.</returns>
    public Task<int> SaveAsync(int? subjectId, CalcSubjectStreamDto config, CancellationToken ct);

    /// <summary>Whether a subject with the code already exists (other than <paramref name="exceptId"/>).</summary>
    /// <param name="code">Code.</param>
    /// <param name="exceptId">Own Id.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> CodeTakenAsync(string code, int? exceptId, CancellationToken ct);

    /// <summary>Source entity: source transport and code (view name); <c>null</c> — no such entity in this source.</summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="sourceEntityId">Entity.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<(ExternalTransport Transport, string ViewName)?> FindViewAsync(int dataSourceId, int sourceEntityId, CancellationToken ct);

    /// <summary>Source transport; <c>null</c> — no such source.</summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<ExternalTransport?> FindTransportAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Which methodologies from the list do not exist.</summary>
    /// <param name="ids">Id.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<int>> MissingMethodologiesAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>Which projects from the list do not exist.</summary>
    /// <param name="ids">Id.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<int>> MissingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, §7.3): dates, time zone and stream rules level of the projects in the list — for the "one
    /// stream — one object" check before writing the bindings. Projects that do not exist are absent from the response.
    /// </summary>
    /// <param name="ids">Project Ids.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<StreamBindingProject>> BindingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, decision 13.12): stream bindings of a project together with ALL other projects of the same streams —
    /// for viewing violations of "one stream — one object" before enabling the rules on the project. Reference streams (without a
    /// stream methodology and without row methodology rules) and non-streams are not included — as in the pre-check report.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A row for every pair "stream of the project × project of this stream" (the project itself too), by stream code and project Id.</returns>
    public Task<IReadOnlyList<StreamEnforcementBinding>> EnforcementBindingsAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, decision 13.12): months with saved stream rows of the project that have no single
    /// owner project (<c>StreamOwner.OwnerOf</c>) — set 4 of the pre-check report, narrowed to streams bound to
    /// this project. A lookup for viewing before enabling the rules: it does not block enabling.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<StreamOwnerlessMonths> OwnerlessMonthsAsync(int projectId, CancellationToken ct);

    /// <summary>Links of a stream to projects (live project periods).</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>All saved rows of the stream (for the state chain: projects and "outside projects").</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<StoredCalcSubjectRow>> ReadAllRowsAsync(int subjectId, CancellationToken ct);

    /// <summary>Counters of periods and results of the stream.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectPeriodCounts> PeriodCountsAsync(int subjectId, CancellationToken ct);
}

/// <summary>Counters of the stream's periods.</summary>
/// <param name="OpenPeriods">Open periods with rows.</param>
/// <param name="CalculatedPeriods">Calculated (there is a current run).</param>
/// <param name="ApprovedPeriods">Approved.</param>
/// <param name="ResultRows">Results of current runs.</param>
/// <param name="Rejected">Rejected rows (issues of current runs).</param>
public sealed record CalcSubjectPeriodCounts(int OpenPeriods, int CalculatedPeriods, int ApprovedPeriods, int ResultRows, int Rejected);

/// <summary>✎ project-window (stage 4): binding of a non-reference stream to a project — for viewing stream rule violations.</summary>
/// <param name="CalcSubjectId">Stream.</param>
/// <param name="StreamCode">Stream code.</param>
/// <param name="Project">Project of the binding.</param>
public sealed record StreamEnforcementBinding(int CalcSubjectId, string StreamCode, StreamBindingProject Project);

/// <summary>✎ project-window (stage 4, §7.3): project of a stream binding for the "one stream — one object" rule.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Project code.</param>
/// <param name="PeriodStart">First day of the project.</param>
/// <param name="PeriodEnd">Last day of the project.</param>
/// <param name="TimeZoneId">Project time zone.</param>
/// <param name="Enforced">The new stream rules are enabled on the project (<c>StreamEnforcement = 1</c>).</param>
public sealed record StreamBindingProject(
    int ProjectId, string ProjectCode, DateOnly PeriodStart, DateOnly PeriodEnd, string TimeZoneId, bool Enforced);

/// <summary>Months of the project's streams without a single owner project.</summary>
/// <param name="Months">How many "stream × month" pairs with saved rows have no single owner.</param>
/// <param name="Rows">How many saved rows are in these months.</param>
public sealed record StreamOwnerlessMonths(int Months, int Rows);
