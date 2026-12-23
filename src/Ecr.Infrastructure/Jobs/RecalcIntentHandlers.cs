using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>A1 handler (integ-recalc-self-heal): the coalesced project recalculation after a version migration.</summary>
public sealed class MigrationRecalcIntentHandler(
    EcrDbContext db, IBackgroundJobScheduler jobs, ILogger<MigrationRecalcIntentHandler> log) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MigrationRecalc;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.MigrationPayload>(payloadJson);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, db.Projects.Where(x => x.Id == p.ProjectId), $"Project {p.ProjectId}", [], ct).ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        var jobId = await MigrationRecalculation
            .EnqueueOrThrowAsync(jobs, log, p.RequestedAt, p.ProjectId, p.FormulaTables, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true, jobId);
    }
}

/// <summary>A2 handler (integ-recalc-self-heal): <see cref="OpenedPeriodRecalculation.RequestOrThrowAsync"/>.</summary>
public sealed class OpenedPeriodIntentHandler(EcrDbContext db, OpenedPeriodRecalculation recalculation) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.OpenedPeriod;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.OpenedPeriodPayload>(payloadJson);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, db.Projects.Where(x => x.Id == p.ProjectId), $"Project {p.ProjectId}", p.PeriodKeys, ct)
            .ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        await recalculation.RequestOrThrowAsync(p.ProjectId, target.LivePeriods, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}

/// <summary>
/// Handler of <see cref="RecalcIntents.DocumentPeriods"/> (integ-recalc-self-heal): the batch trigger for the given pairs. It skips
/// what may not be recalculated now (closed outside the window, fully approved, deleted document), as at the change itself.
/// </summary>
public sealed class DocumentPeriodsIntentHandler(EcrDbContext db, ICalculationTrigger trigger) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.DocumentPeriods;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(payloadJson);
        var target = await RecalcIntentTarget
            .OfProjectAsync(
                db, db.Projects.Where(x => x.Id == p.ProjectId), $"Project {p.ProjectId}",
                [.. p.Documents.SelectMany(d => d.PeriodKeys).Distinct().Order()], ct)
            .ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        var live = target.LivePeriods.ToHashSet();
        var queued = await trigger
            .RequestManyAsync(
                [.. from d in p.Documents from key in d.PeriodKeys where live.Contains(key) select new CalculationTarget(d.DocumentId, new PeriodKey(key))],
                CascadeOrigins.SettingsChanged, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true, queued.Count);
    }
}

/// <summary>A4 handler (integ-recalc-self-heal): <see cref="SourceApprovalChangeTrigger.ApplyApprovalChangeAsync"/>.</summary>
/// <remarks>
/// ⛔ The consumers of a source document are documents of ITS project (<see cref="SourceLink.Target"/>), so an archived source
/// project has nothing left to recalculate. A deleted source document wakes its consumers itself
/// (<see cref="SourceApprovalChangeTrigger.OnSourceDocumentDeletedAsync"/>); without its project the target would be the
/// consumers of EVERY project.
/// </remarks>
public sealed class SourceApprovalIntentHandler(EcrDbContext db, SourceApprovalChangeTrigger trigger) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.SourceApproval;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.SourceApprovalPayload>(payloadJson);
        var project = db.Documents.Where(d => d.Id == p.DocumentId).Join(db.Projects, d => d.ProjectId, x => x.Id, (_, x) => x);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, project, $"Source document {p.DocumentId}", [p.PeriodKey], ct).ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        await trigger
            .ApplyApprovalChangeAsync(p.DocumentId, p.SheetDefId, p.PeriodKey, p.Change, p.UserId, p.ApprovedOverride, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}

/// <summary>
/// Whether the target of an intent can still be recalculated: archived data is never touched, a deleted target never comes
/// back, so such an intent is closed instead of being retried for ever.
/// </summary>
/// <param name="ClosedReason">Why the intent is closed; <c>null</c> — the target is live.</param>
/// <param name="LivePeriods">Periods of the intent that are not moved to the archive.</param>
internal sealed record RecalcIntentTarget(string? ClosedReason, IReadOnlyList<int> LivePeriods)
{
    /// <summary>Reads the project of the intent (one query).</summary>
    /// <param name="db">Context.</param>
    /// <param name="project">The project; no row — the target is deleted.</param>
    /// <param name="subject">What the intent points at, for the reason.</param>
    /// <param name="periodKeys">Periods of the intent; empty — the whole project.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// The project is being archived right now: the intent waits for the result (archived — closed, failed — recalculated).
    /// </exception>
    public static async Task<RecalcIntentTarget> OfProjectAsync(
        EcrDbContext db, IQueryable<Project> project, FormattableString subject, IReadOnlyList<int> periodKeys, CancellationToken ct)
    {
        var (from, to) = periodKeys.Count == 0 ? (0, -1) : (periodKeys.Min(), periodKeys.Max());
        var found = await project.AsNoTracking()
            .Select(p => new
            {
                p.Id,
                p.Status,
                p.IsArchiving,
                Runs = db.ArchiveRuns
                    .Where(r => r.ProjectId == p.Id && r.Status == "Completed" && r.FromPeriodKey <= to && r.ToPeriodKey >= from)
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => new { r.FromPeriodKey, r.ToPeriodKey, r.Direction })
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is null)
        {
            return new($"{subject.ToString(CultureInfo.InvariantCulture)} no longer exists", []);
        }

        if (found.Status == ProjectStatus.Archived)
        {
            return new(string.Create(CultureInfo.InvariantCulture, $"Project {found.Id} is archived"), []);
        }

        if (found.IsArchiving)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Project {found.Id} is being archived; the intent waits for the result."));
        }

        // The last completed run over a period decides where it is — the same rule as RecalculationJob.EnsureNotArchivedAsync.
        var live = periodKeys
            .Where(key => found.Runs.Find(r => r.FromPeriodKey <= key && r.ToPeriodKey >= key)?.Direction != ArchiveRun.ToArchive)
            .ToList();
        return periodKeys.Count > 0 && live.Count == 0
            ? new(string.Create(CultureInfo.InvariantCulture, $"Periods {string.Join(',', periodKeys)} of project {found.Id} are archived"), [])
            : new(null, live);
    }
}
