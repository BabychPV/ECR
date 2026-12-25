using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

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
        if (end == JobEnd.IsCancelled)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }

        throw new BusinessRuleException(ErrorCodes.RequestInvalid, "injected: the calculation of the document fails");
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
}
