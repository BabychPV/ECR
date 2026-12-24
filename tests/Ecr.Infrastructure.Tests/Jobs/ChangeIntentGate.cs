using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: what a person meets after a change whose recalculation could not be enqueued - the real gate of submit and
/// approval on the real outbox, and the repair by the real dispatcher.
/// </summary>
internal static class ChangeIntentGate
{
    /// <summary>The outbox is shared by the collection: every test starts with an empty one and leaves an empty one.</summary>
    public static async Task ClearAsync(string connectionString)
    {
        await using var db = Context(connectionString);
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox");
    }

    /// <summary>The refusal that submit and approval would give; <c>null</c> - they go on.</summary>
    public static async Task<string?> RefusalAsync(string connectionString, long documentId, int periodKey)
    {
        await using var db = Context(connectionString);
        var refusal = await SourceCascadePendingCheck.FindAsync(
            new SourceCascadePendingGate(db), documentId, periodKey, "Approve", CancellationToken.None);
        return refusal?.Details?["messageKey"] as string;
    }

    /// <summary>Intents that nobody has dispatched yet.</summary>
    public static async Task<int> WaitingAsync(string connectionString)
    {
        await using var db = Context(connectionString);
        return await db.RecalcOutbox.CountAsync(i => i.DispatchedAt == null);
    }

    /// <summary>The queue is unavailable: every enqueue of a recalculation throws.</summary>
    public static ICalculationTrigger FailingTrigger()
    {
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(_ => throw new InvalidOperationException("injected: the queue is unavailable"));
        trigger.RequestManyAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<CascadeOrigins>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<CalculationTarget, string>>>(_ => throw new InvalidOperationException("injected: the queue is unavailable"));
        return trigger;
    }

    /// <summary>One cycle of the dispatcher, later than every grace; the queue is available again.</summary>
    /// <returns>The document-years whose recalculation it enqueued.</returns>
    public static async Task<IReadOnlyList<(long DocumentId, int Year)>> RepairAsync(string connectionString)
    {
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestSourceCascadeAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(),
                Arg.Any<CancellationToken>())
            .Returns(new SourceCascadeEnqueued("1", []));
        var services = new ServiceCollection();
        services.AddScoped(_ => Context(connectionString));
        services.AddScoped<IUnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddScoped<IRecalcIntentHandler>(sp => new MethodologyDocumentIntentHandler(sp.GetRequiredService<EcrDbContext>(), trigger));
        await using var provider = services.BuildServiceProvider();
        await using var db = Context(connectionString);
        await new RecalcOutbox(
                db, provider.GetRequiredService<IServiceScopeFactory>(), new TestClock(new DateTime(2150, 1, 1, 0, 0, 0, DateTimeKind.Utc)))
            .DispatchOnceAsync(CancellationToken.None);
        return
        [
            .. trigger.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(ICalculationTrigger.RequestSourceCascadeAsync))
                .Select(c => ((long)c.GetArguments()[0]!, (int)c.GetArguments()[1]!)),
        ];
    }

    private static EcrDbContext Context(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);
}
