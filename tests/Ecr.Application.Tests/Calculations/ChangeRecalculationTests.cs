using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>fx-memory-queue-pending: when a change queues its recalculation, and what it stores until then.</summary>
public sealed class ChangeRecalculationTests
{
    private static readonly CalculationTarget[] Targets = [new(5, new PeriodKey(202601))];

    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IRecalcOutbox _outbox = Substitute.For<IRecalcOutbox>();
    private readonly RecalcIntentTicket _ticket = new(1, "{}");
    private int _queued;

    public ChangeRecalculationTests()
        => _outbox.HoldForCallerAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<CancellationToken>()).Returns([_ticket]);

    [Fact]
    public async Task Queue_in_the_database_queues_in_the_transaction_and_stores_nothing()
    {
        _jobs.EnlistsInCallerTransaction.Returns(true);
        var recalculation = new ChangeRecalculation(_jobs, _outbox);

        await recalculation.BeforeCommitAsync(Targets, QueueAsync, default);
        Assert.Equal(1, _queued);

        await recalculation.AfterCommitAsync(default);
        Assert.Equal(1, _queued);
        Assert.Empty(_outbox.ReceivedCalls());
    }

    [Fact]
    public async Task Queue_in_memory_stores_queues_after_the_commit_and_closes()
    {
        var recalculation = new ChangeRecalculation(_jobs, _outbox);

        await recalculation.BeforeCommitAsync(Targets, QueueAsync, default);
        Assert.Equal(0, _queued);
        await _outbox.Received(1).HoldForCallerAsync(Targets, Arg.Any<CancellationToken>());
        await _outbox.DidNotReceiveWithAnyArgs().DoneByCallerAsync(default!, default);

        await recalculation.AfterCommitAsync(default);
        Assert.Equal(1, _queued);
        await _outbox.Received(1).DoneByCallerAsync(
            Arg.Is<IReadOnlyCollection<RecalcIntentTicket>>(t => t.Single() == _ticket), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_or_cancelled_enqueue_leaves_the_stored_work_to_the_dispatcher()
    {
        foreach (var failure in new Exception[] { new InvalidOperationException("queue"), new OperationCanceledException() })
        {
            var recalculation = new ChangeRecalculation(_jobs, _outbox);
            await recalculation.BeforeCommitAsync(Targets, _ => Task.FromException(failure), default);

            Assert.Same(failure, await Record.ExceptionAsync(() => recalculation.AfterCommitAsync(default)));
        }

        await _outbox.DidNotReceiveWithAnyArgs().DoneByCallerAsync(default!, default);
    }

    /// <summary>The execution strategy repeats the body: the second pass finds nothing to recalculate.</summary>
    [Fact]
    public async Task Repeated_pass_forgets_the_first_one()
    {
        var recalculation = new ChangeRecalculation(_jobs, _outbox);
        await recalculation.BeforeCommitAsync(Targets, QueueAsync, default);
        await recalculation.BeforeCommitAsync([], QueueAsync, default);

        await recalculation.AfterCommitAsync(default);

        Assert.Equal(0, _queued);
        await _outbox.DidNotReceiveWithAnyArgs().DoneByCallerAsync(default!, default);
    }

    private Task QueueAsync(CancellationToken ct)
    {
        _queued++;
        return Task.CompletedTask;
    }
}
