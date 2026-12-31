using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>How the recalculation of a document ends in a test.</summary>
public enum JobEnd
{
    /// <summary>The job calculates.</summary>
    Succeeds,

    /// <summary>The calculation throws a verdict about the data: the queue does not try it again.</summary>
    FailsForGood,

    /// <summary>The calculation is stopped by a person while it runs.</summary>
    IsCancelled,

    /// <summary>The process dies while the job runs, and nothing of the job is left to be done again.</summary>
    IsLost,
}

/// <summary>
/// The point where the recalculation of one document ends without a result. Nothing is written into the job table by a test: the real job
/// fails or is cancelled at the step of the methodologies.
/// </summary>
/// <param name="documentId">The document.</param>
internal sealed class JobEnding(long documentId)
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _end;

    /// <summary>Completes when a calculation of the document came to the point.</summary>
    public Task Reached => _reached.Task;

    /// <summary>From now on every calculation of the document ends so.</summary>
    public void Arm(JobEnd end) => _end = (int)end;

    /// <summary>What a calculation does before it starts.</summary>
    public async Task PassAsync(long document, CancellationToken ct)
    {
        var end = (JobEnd)_end;
        if (document != documentId || end == JobEnd.Succeeds)
        {
            return;
        }

        _reached.TrySetResult();
        if (end is JobEnd.IsCancelled or JobEnd.IsLost)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }

        throw new BusinessRuleException(ErrorCodes.RequestInvalid, "injected: the calculation of the document fails");
    }

    /// <summary>
    /// The process ends with the running job. What the orderly end of the test host stored for the next process is removed: a killed one
    /// stores nothing, and the job itself is gone too.
    /// </summary>
    /// <param name="app">The process.</param>
    /// <param name="createContext">The database.</param>
    /// <param name="intent">Key of the stored intent that does not name the document (a published version); <c>null</c> - there is none.</param>
    public async Task LoseAsync(EcrApiFactory app, Func<EcrDbContext> createContext, string? intent = null)
    {
        await Reached.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
        Arm(JobEnd.Succeeds);
        await using var db = createContext();
        var id = documentId.ToString(CultureInfo.InvariantCulture);

        // ⛔ Deleted, not closed: a process that starts opens every intent again that was closed after the oldest lost job of ANY document.
        var (named, dedup) = ($"\"documentId\":{id},", $"doc{id}:");
        await db.Database.ExecuteSqlAsync(
            $"""
            DELETE FROM itg.RecalcOutbox
             WHERE (CHARINDEX({named}, PayloadJson) > 0 OR LEFT(DedupKey, LEN({dedup})) = {dedup} OR DedupKey = {intent})
            """).ConfigureAwait(false);
        var job = $"~doc{id}-";
        var lost = await db.JobProgresses
            .Where(j => j.DocumentId == documentId || j.JobId.Contains(job) || j.TargetKey!.Contains(job))
            .ExecuteDeleteAsync().ConfigureAwait(false);
        Assert.True(lost > 0, "Set-up: the process had no job of the document.");
    }
}

/// <summary>The real calculation with a step of the test before it.</summary>
/// <param name="inner">The real one.</param>
/// <param name="before">Document, month, token of the job.</param>
internal sealed class JobEndingRunner(ICalculationRunner inner, Func<long, PeriodKey, CancellationToken, Task> before) : ICalculationRunner
{
    public Task<ModuleProfile> RunAsync(
        long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress, CancellationToken ct)
        => RunAsync(calculationRunId, documentId, periodKey, bindings, progress, null, ct);

    public async Task<ModuleProfile> RunAsync(
        long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress, DateTime? registryAsOfUtc, CancellationToken ct)
    {
        await before(documentId, periodKey, ct).ConfigureAwait(false);
        return await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, registryAsOfUtc, ct).ConfigureAwait(false);
    }

    public Task EnsureSchedulableAsync(
        long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, CancellationToken ct)
        => inner.EnsureSchedulableAsync(documentId, periodKey, bindings, ct);

    public void HoldResults(long calculationRunId, IReadOnlyList<HeldYearResults> held) => inner.HoldResults(calculationRunId, held);

    public void KeepHiddenGivesReason(long calculationRunId, bool givesReason) => inner.KeepHiddenGivesReason(calculationRunId, givesReason);
}
