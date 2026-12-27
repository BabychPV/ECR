// src/Ecr.Application/Ports/IUnlockedMonthRecalculation.cs
namespace Ecr.Application.Ports;

/// <summary>
/// fx-reopen-after-version-migration: months that may be recalculated AGAIN after a template version migration they sat out
/// closed, approved or archived. The migration does not mark such a month; once the month opens, its last run is older than the
/// migration, so the month is marked out of date and queued. The rule: a result is calculated from today's rows and formulas, or
/// it is marked as out of date - also when the queued job is lost or fails for good.
/// </summary>
/// <remarks>
/// <para>
/// The last run is one that calculated the whole document (<c>ModuleProfile.InputsScope</c>). A run of one sheet leaves the other
/// sheets at the old version, and a run that recorded no scope (before it was recorded, a reader pass, a project run) is not
/// trusted: at worst such a month is calculated once more.
/// </para>
/// <para>
/// Called where a month changes from «may not be recalculated» to «may» (<see cref="ICalculationTrigger.FilterRecalculableAsync"/>):
/// a sheet returned to work, a project window that was over and is open again, a project returned from the archive, an activated
/// draft project. A sheet returned from approved is queued in any case: the runs since its approval skipped it, so its numbers may be older than
/// any input, and no rule sees that. For the other ways a methodology published since the last calculation counts like a template version:
/// the publish recalculated only what was open then. A period that is reopened (by a person, by the year job, for one document) is another case: that is
/// possible only while the project window is open, and inside the window a closed month is recalculated anyway - the migration has already marked and
/// queued it. Only a number that nothing gives any more was kept, because the month was closed: where one is held, the month is calculated once more
/// (<see cref="UnlockedMonths.InsideOpenWindow"/>), and nothing else is asked or queued. A submitted sheet that is rejected, recalled or returned to work
/// before its approval is the same case: it was calculated all the time and kept only such a number.
/// </para>
/// <para>
/// The time of the last migration of a document month is <c>doc.TableInstance.ModifiedAt</c>: only the migration changes it, in
/// the transaction of the version switch (at creation it equals <c>CreatedAt</c>). It lives with the data and is never purged.
/// </para>
/// </remarks>
public interface IUnlockedMonthRecalculation
{
    /// <summary>
    /// Inside the transaction that opens the months, after its changes are saved: finds the months whose last calculation is older
    /// than their last migration and marks every migrated sheet of these months, whatever the migration changed, and every table that got
    /// rows since (<see cref="RowChangeRecord"/> without a row), so that the one staleness predicate sees them. The added rows get
    /// entries of their own only where the rules of an approved year ask for them, with the time of the row, not of the opening.
    /// </summary>
    /// <remarks>
    /// Until the recalculation ends the month is also held by <see cref="ISourceCascadePendingGate"/> (submit and approve are refused
    /// while a job of the document is alive). Therefore a queue that takes part in the transaction (<see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>) gets the work here:
    /// the job of one document, or for the documents of a project one <see cref="IProjectMonthsRecalculationJob"/>. With another queue
    /// the months are stored here as an intent (<see cref="IRecalcOutbox"/>): a failure to queue them after the commit is retried.
    /// </remarks>
    /// <param name="scope">Which months were opened.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The stored intent to dispatch after the commit; <c>null</c> - nothing to calculate again, or the jobs are already queued.
    /// </returns>
    public Task<RecalcIntentRef?> MarkAsync(UnlockedMonths scope, CancellationToken ct);

    /// <summary>
    /// Inside the transaction that switches the version: the same mark, by the same statement, for the months the migration is about
    /// to queue. Months that may not be recalculated (closed, approved, archived, a draft project) are not marked. Queues nothing.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="changed">Months whose rows changed; <c>null</c> - every migrated month (the project job recalculates them all).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task MarkMigratedAsync(int projectId, IReadOnlyCollection<CalculationTarget>? changed, CancellationToken ct);

    /// <summary>
    /// After the commit: queues the months of the stored intent now. Does not throw when the queue fails: the outbox tries again.
    /// </summary>
    /// <param name="stored">Result of <see cref="MarkAsync"/>; <c>null</c> - nothing to do.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task EnqueueAsync(RecalcIntentRef? stored, CancellationToken ct);
}

/// <summary>Months that were opened for recalculation.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="DocumentId">One document; <c>null</c> - every document of the project.</param>
/// <param name="PeriodKeys">Months; <c>null</c> - every month of the project.</param>
/// <param name="Returned">The approved sheet that was returned to work; <c>null</c> - the months opened in another way.</param>
/// <param name="InsideOpenWindow">
/// Closed <paramref name="PeriodKeys"/> opened while the project window is open, or months of a submitted sheet that goes back to work: they are marked and
/// queued only where a document holds a number that nothing gives any more, with the month of the year that keeps it.
/// </param>
public sealed record UnlockedMonths(
    int ProjectId, long? DocumentId = null, IReadOnlyCollection<int>? PeriodKeys = null, ReturnedSheet? Returned = null, bool InsideOpenWindow = false);

/// <summary>An approved sheet returned to work: a run of the document after the approval skipped it.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="ApprovedAt">When it was approved (UTC): its numbers are not newer than this.</param>
public sealed record ReturnedSheet(int SheetDefId, DateTime ApprovedAt);
