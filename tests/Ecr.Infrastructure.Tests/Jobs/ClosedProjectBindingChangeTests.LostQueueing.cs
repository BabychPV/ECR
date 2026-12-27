using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What happens to the months of a saved change when nobody queues them, or when a calculation begins in its last moment.</summary>
public sealed partial class ClosedProjectBindingChangeTests
{
    /// <summary>
    /// The change is saved, and its months are not queued: the process ends right then, or the queue refuses. The dispatcher queues them, and nobody has
    /// to press anything.
    /// </summary>
    /// <remarks>Mutation: save the change without the parts of its recalculation - red, as before the repair.</remarks>
    [Theory]
    [InlineData("binding", true)]
    [InlineData("binding", false)]
    [InlineData("row filter", true)]
    [InlineData("row filter", false)]
    [Trait("Finding", "G06")]
    public async Task A_change_whose_months_nobody_has_queued_has_them_queued_by_the_dispatcher(string change, bool processEnds)
    {
        var f = await ArrangeAsync();
        await SetStatusAsync(f, ProjectStatus.Active);
        await DyingCalculation.ClearOutboxAsync(sql);
        var clock = new TestClock(Now.AddHours(1));
        Exception failure = processEnds
            ? new OperationCanceledException("The process has ended.")
            : new InvalidOperationException("injected: the queue refuses");
        await using (var first = Process(clock, TriggerOf(_ => throw failure)))
        {
            var changed = ChangeAsync(first, f, change);
            if (processEnds)
            {
                _ = await Assert.ThrowsAsync<OperationCanceledException>(() => changed);
            }
            else
            {
                await changed;
            }
        }

        var asked = new List<string>();
        clock.Advance(TimeSpan.FromMinutes(2));
        await using var next = Process(clock, TriggerOf(asked.Add));
        await DyingCalculation.DispatchAsync(next);

        Assert.Equal([$"{f.Document.DocumentId}: {f.Document.PeriodKey.Value}"], asked);
        Assert.Equal(0, await DyingCalculation.OutboxAsync(sql, "DispatchedAt IS NULL"));
    }

    /// <summary>Control: the months are queued right after the change, once, and nothing is left to the dispatcher.</summary>
    [Theory]
    [InlineData("binding")]
    [InlineData("row filter")]
    [Trait("Finding", "G06")]
    public async Task A_change_that_queues_its_months_leaves_nothing_to_the_dispatcher(string change)
    {
        var f = await ArrangeAsync();
        await SetStatusAsync(f, ProjectStatus.Active);
        await DyingCalculation.ClearOutboxAsync(sql);
        var clock = new TestClock(Now.AddHours(1));
        var asked = new List<string>();
        await using var process = Process(clock, TriggerOf(asked.Add));

        await ChangeAsync(process, f, change);

        Assert.Equal(0, await DyingCalculation.OutboxAsync(sql, "DispatchedAt IS NULL"));
        clock.Advance(TimeSpan.FromMinutes(2));
        await DyingCalculation.DispatchAsync(process);
        Assert.Equal([$"{f.Document.DocumentId}: {f.Document.PeriodKey.Value}"], asked);
    }

    /// <summary>
    /// A calculation begins after a new row filter has marked its months and before the change is seen by it, so it calculates with the filter from before. The
    /// first look for such a calculation fails. The month is marked all the same, later than the calculation began.
    /// </summary>
    /// <remarks>Mutation: save the filter without its intent - red, as before the repair.</remarks>
    [Fact]
    [Trait("Finding", "G06")]
    public async Task A_calculation_begun_in_the_last_moment_of_a_change_of_the_row_filter_is_marked_although_the_look_for_it_fails_once()
    {
        var f = await ArrangeAsync();
        await SetStatusAsync(f, ProjectStatus.Active);
        await DyingCalculation.ClearOutboxAsync(sql);
        var clock = new TestClock(Now.AddHours(1));
        var begun = clock.UtcNow.AddMilliseconds(2);
        var plan = new LastMoment(async () =>
        {
            await using var db = f.Builder.CreateContext();
            db.CalculationRuns.Add(new CalculationRun(
                f.Document.ProjectId, f.Document.PeriodKey.Value, triggeredByUserId: null, begun, f.Document.DocumentId));
            await db.SaveChangesAsync();
        });
        await using var process = Process(clock, TriggerOf(_ => { }), plan);

        await ChangeAsync(process, f, "row filter");
        Assert.True(plan.Failed, "The look after the commit has not failed.");
        Assert.Equal(0, await MarksAfterAsync(f, begun));

        clock.Advance(TimeSpan.FromMinutes(2));
        await DyingCalculation.DispatchAsync(process);

        Assert.True(await MarksAfterAsync(f, begun) > 0, "The month is calculated with the filter from before, and nothing says so.");
    }

    private static async Task<int> MarksAfterAsync(Fixture f, DateTime moment)
    {
        await using var db = f.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.RowChange
                 WHERE DocumentId = {f.Document.DocumentId} AND PeriodKey = {f.Document.PeriodKey.Value} AND TableRowId = 0
                   AND Origin = {CellChangeOrigins.CalculationSettings} AND ChangedAt > {moment}
                """)
            .SingleAsync();
    }

    /// <summary>A trigger that says which months it was asked for.</summary>
    private static ICalculationTrigger TriggerOf(Action<string> asked)
    {
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestSourceCascadeAsync(default, default, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            var periods = call.ArgAt<IReadOnlyCollection<int>>(2);
            asked($"{call.ArgAt<long>(0)}: {string.Join(',', periods)}");
            return new SourceCascadeEnqueued("job", [.. periods]);
        });
        return trigger;
    }

    private static async Task ChangeAsync(ServiceProvider process, Fixture f, string change)
    {
        await using var scope = process.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var column = f.Document.ColumnDefIds[0];
        var methodology = await db.CalculationBindings.Where(b => b.ColumnDefId == column).Select(b => b.MethodologyId).SingleAsync();
        if (change == "row filter")
        {
            _ = await ActivatorUtilities.CreateInstance<SetMethodologyRowActivityFilterHandler>(scope.ServiceProvider)
                .HandleAsync(methodology, "ANY_REGISTRY:Running", CancellationToken.None);
            return;
        }

        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated} WHERE Id = {column};");
        _ = await ActivatorUtilities.CreateInstance<SaveCalculationBindingHandler>(scope.ServiceProvider)
            .HandleAsync(methodology, column, "E_CO2", "{}", isActive: false, CancellationToken.None);
    }

    /// <summary>What the two handlers and the dispatcher need, with the real stores.</summary>
    private ServiceProvider Process(TestClock clock, ICalculationTrigger trigger, LastMoment? plan = null)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 9 }.Permission(SaveCalculationBindingHandler.Permission)
                .Permission(SetMethodologyRowActivityFilterHandler.Permission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(true);

        var services = new ServiceCollection()
            .AddScoped(_ => sql.CreateContext())
            .AddSingleton<IClock>(clock)
            .AddSingleton(access)
            .AddSingleton(user)
            .AddSingleton(jobs)
            .AddSingleton(trigger)
            .AddScoped<IUnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<EcrDbContext>(), clock))
            .AddScoped<IAuditWriter>(sp => new AuditWriter(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<ICalculationBindingStore>(sp => new CalculationBindingStore(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IMethodologyDraftStore>(sp => new MethodologyDraftStore(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IMethodologyStore>(sp => new MethodologyStore(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<ITemplateVersionStore>(sp => new TemplateVersionStore(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IRepository<TableDef, int>>(sp => new Repository<TableDef, int>(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IRepository<SheetDef, int>>(sp => new Repository<SheetDef, int>(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IRegistryUseStore>(sp => new RegistryUseStore(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IBindingMonthStore>(sp =>
            {
                var store = new BindingMonthStore(sp.GetRequiredService<EcrDbContext>(), clock);
                return plan is null ? store : new LastMomentStore(store, plan);
            })
            .AddScoped(sp => new RecalcOutbox(
                sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IServiceScopeFactory>(), clock))
            .AddScoped<IRecalcOutbox>(sp => sp.GetRequiredService<RecalcOutbox>())
            .AddScoped<IRecalcIntentHandler, MethodologyDocumentIntentHandler>();
        if (typeof(RecalcIntents).Assembly.GetType("Ecr.Application.Calculations.ChangedSettingsIntentHandler") is { } handler)
        {
            services.AddScoped(typeof(IRecalcIntentHandler), handler);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>A calculation that begins when it is asked whether one overlaps the change; the next mark is refused, once.</summary>
    private sealed class LastMoment(Func<Task> beginAsync)
    {
        private bool _begun;

        public bool Failed { get; private set; }

        public async Task BeginAsync()
        {
            if (!_begun)
            {
                _begun = true;
                await beginAsync();
            }
        }

        public void FailOnce()
        {
            if (_begun && !Failed)
            {
                Failed = true;
                throw new InvalidOperationException("injected: the mark after the commit is not written");
            }
        }
    }

    private sealed class LastMomentStore(BindingMonthStore inner, LastMoment plan) : IBindingMonthStore
    {
        public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
            => inner.ListCalculatedAsync(tableDefIds, ct);

        public Task<IReadOnlyList<ApprovedSheetNumbers>> ListApprovedWithNumbersAsync(BindingNumbersQuestion change, CancellationToken ct)
            => inner.ListApprovedWithNumbersAsync(change, ct);

        public Task<int> MarkAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
        {
            plan.FailOnce();
            return inner.MarkAsync(tableDefIds, months, ct);
        }

        public Task<int> MarkPublishedAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
            => inner.MarkPublishedAsync(tableDefIds, months, ct);

        public Task<IReadOnlyList<SubmittedSheetNumbers>> NoteSubmittedAsync(BindingNumbersQuestion change, DateTime now, CancellationToken ct)
            => inner.NoteSubmittedAsync(change, now, ct);

        public async Task<bool> RunOverlapsAsync(IReadOnlyCollection<int> tableDefIds, DateTime since, bool alsoRunning, CancellationToken ct)
        {
            await plan.BeginAsync();
            return await inner.RunOverlapsAsync(tableDefIds, since, alsoRunning, ct);
        }

        public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedDuringAsync(
            IReadOnlyCollection<int> tableDefIds, DateTime since, DateTime until, CancellationToken ct)
            => inner.ListCalculatedDuringAsync(tableDefIds, since, until, ct);
    }
}
