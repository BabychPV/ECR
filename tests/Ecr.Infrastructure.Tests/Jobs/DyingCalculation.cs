// tests/Ecr.Infrastructure.Tests/Jobs/DyingCalculation.cs
using System.Data.Common;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// G10: the process ends right after the new run of a month is in use. Nothing of the job runs any more, not its <c>catch</c> blocks either; what is
/// left to do is found by another process, through <c>itg.RecalcOutbox</c>.
/// </summary>
internal static class DyingCalculation
{
    /// <summary>What a process has: the queue in the database, the outbox with the handler of a switched month, the hook and the audit.</summary>
    /// <param name="sql">Database.</param>
    /// <param name="clock">Clock of the process.</param>
    /// <param name="interceptor">Watches the commands of the process.</param>
    public static ServiceProvider Process(SqlServerFixture sql, TestClock clock, IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection()
            .AddScoped(_ => interceptor is null ? sql.CreateContext() : sql.CreateContext(interceptor))
            .AddSingleton<IClock>(clock)
            .AddSingleton<SourceBindingGateCache>()
            .AddScoped<IUnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IAuditWriter>(sp => new AuditWriter(sp.GetRequiredService<EcrDbContext>()))
            .AddScoped<IBackgroundJobScheduler>(sp =>
            {
                var db = sp.GetRequiredService<EcrDbContext>();
                return new DbBackgroundJobScheduler(
                    new DbJobQueue(db, new SystemClock()), new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()), new JobQueueSignal());
            })
            .AddScoped<IRecalculationCompletionHook>(sp => new SourceDocumentChangeHook(
                sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IBackgroundJobScheduler>(),
                gateCache: sp.GetRequiredService<SourceBindingGateCache>()))
            .AddScoped(sp => new RecalcOutbox(
                sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IServiceScopeFactory>(), clock))
            .AddScoped<IRecalcOutbox>(sp => sp.GetRequiredService<RecalcOutbox>());
        if (typeof(RecalculationJob).Assembly.GetType("Ecr.Infrastructure.Jobs.MonthSwitchedIntentHandler") is { } handler)
        {
            services.AddScoped(typeof(IRecalcIntentHandler), handler);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>One calculation in this process.</summary>
    public static Task RunAsync(
        ServiceProvider process, RecalculationRequest request, ICalculationRunner runner, Func<EcrDbContext, RunCalculationHandler> runs,
        RecalculationService formulas)
        => RunAsync(process, request, runner, runs, _ => formulas);

    /// <summary>One calculation in this process whose formulas are written with the connection of the job.</summary>
    public static async Task RunAsync(
        ServiceProvider process, RecalculationRequest request, ICalculationRunner runner, Func<EcrDbContext, RunCalculationHandler> runs,
        Func<EcrDbContext, RecalculationService> formulas)
    {
        await using var scope = process.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var job = ActivatorUtilities.CreateInstance<RecalculationJob>(scope.ServiceProvider, runner, runs(db), formulas(db));
        await job.ExecuteAsync(request, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>One cycle of the dispatcher of this process.</summary>
    public static async Task DispatchAsync(ServiceProvider process)
    {
        await using var scope = process.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<RecalcOutbox>().DispatchOnceAsync(CancellationToken.None);
    }

    /// <summary>The database is shared: the outbox is emptied before a test that counts its rows.</summary>
    public static async Task ClearOutboxAsync(SqlServerFixture sql)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM itg.RecalcOutbox;");
    }

    /// <summary>Rows of the outbox that match a fixed condition of the test.</summary>
    public static async Task<int> OutboxAsync(SqlServerFixture sql, string where)
    {
        await using var db = sql.CreateContext();
        var text = "SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE " + where;
        return await db.Database.SqlQueryRaw<int>(text).SingleAsync();
    }

    /// <summary>From the first command after the switch on no command of the process reaches the database.</summary>
    internal sealed class DiesAfterSwitch : DbCommandInterceptor
    {
        public bool Dead { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Refuse(command, result));

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Refuse(command, result));

        private T Refuse<T>(DbCommand command, T result)
        {
            Dead |= command.CommandText.Contains("SET CellChangeWatermark", StringComparison.Ordinal);
            return Dead ? throw new InvalidOperationException("The process has ended.") : result;
        }
    }

    /// <summary>The process goes on after the switch, but something else happens before its next command: it was slow.</summary>
    internal sealed class SlowAfterSwitch(Func<Task> meanwhile) : DbCommandInterceptor
    {
        public bool Waited { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Waited && command.CommandText.Contains("SET CellChangeWatermark", StringComparison.Ordinal))
            {
                Waited = true;
                await meanwhile();
            }

            return result;
        }
    }

    /// <summary>Counts the commands of a process.</summary>
    internal sealed class Counter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
