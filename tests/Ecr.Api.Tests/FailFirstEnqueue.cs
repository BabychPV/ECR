using System.Collections.Concurrent;
using System.Reflection;
using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-self-heal: scheduler whose FIRST enqueue of one job type fails; every other call goes to the real (or
/// substitute) one. A proxy, so the capabilities of the inner scheduler (default interface members) stay its own.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class FailFirstEnqueue : DispatchProxy
#pragma warning restore CA1852
{
    private IBackgroundJobScheduler _inner = null!;
    private Plan _plan = null!;

    /// <summary>What fails, shared by all scopes of a test.</summary>
    /// <param name="jobType">Job whose first enqueue fails.</param>
    /// <param name="afterInsert"><c>true</c> — the job is written first, then the enqueue throws.</param>
    /// <param name="documentId">
    /// The document of the test. The dispatcher takes every waiting intent of the database, also those that other tests left; their jobs
    /// neither fail nor count. <c>null</c> - every job counts.
    /// </param>
    internal sealed class Plan(Type jobType, bool afterInsert = false, long? documentId = null)
    {
        private int _failures;

        public Type JobType => jobType;

        public bool AfterInsert => afterInsert;

        public int Failures => Volatile.Read(ref _failures);

        /// <summary>Targets enqueued without a failure.</summary>
        public ConcurrentQueue<string> Enqueued { get; } = new();

        internal bool IsForeign(object? targets)
            => documentId is { } id && !(targets switch
            {
                string one => [one],
                IReadOnlyList<(string TargetKey, object? Payload)> many => many.Select(m => m.TargetKey),
                _ => Enumerable.Empty<string>(),
            }).Any(key => key.StartsWith($"doc{id}-", StringComparison.Ordinal));

        internal bool TakeFailure() => Interlocked.CompareExchange(ref _failures, 1, 0) == 0;
    }

    /// <summary>
    /// Waits for the enqueue after the injected failure: with the outbox — exactly one within the bound of AC-1 (2 minutes);
    /// without it (the old after-commit path) — none, however long one waits (30 s here: three dispatcher graces).
    /// </summary>
    /// <param name="plan">The plan of the test.</param>
    /// <param name="outbox">Whether the application has the outbox.</param>
    public static async Task AssertHealedAsync(Plan plan, bool outbox)
    {
        var deadline = DateTime.UtcNow + (outbox ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < deadline && plan.Enqueued.IsEmpty)
        {
            await Task.Delay(250).ConfigureAwait(false);
        }

        // After the wait: a publish leaves its enqueues to the dispatcher, so the first one fails there and not in the request.
        Xunit.Assert.Equal(1, plan.Failures);
        var enqueued = plan.Enqueued.ToArray();
        Xunit.Assert.True(
            enqueued.Length == (outbox ? 1 : 0),
            $"Expected {(outbox ? 1 : 0)} enqueue, got {enqueued.Length}: {string.Join(", ", enqueued)}");
    }

    /// <summary>
    /// The application with a recording scheduler that fails first; <paramref name="outbox"/> = <c>false</c> takes the outbox
    /// away, so the change sites run their old after-commit call.
    /// </summary>
    /// <param name="services">Services of the test host.</param>
    /// <param name="plan">The plan of the test.</param>
    /// <param name="outbox">Whether the application has the outbox.</param>
    public static void Register(IServiceCollection services, Plan plan, bool outbox)
    {
        var inner = Substitute.For<IBackgroundJobScheduler>();
        inner.IsValidCron(Arg.Any<string>(), out _).ReturnsForAnyArgs(true);
        services.AddScoped(_ => Wrap(inner, plan));
        if (!outbox)
        {
            services.RemoveAll<IRecalcOutbox>();

            // These two write to the outbox themselves, so without the outbox they cannot be built.
            services.RemoveAll<IRecalcIntentHandler>();
            services.RemoveAll<Ecr.Application.Calculations.MethodologyPublishedIntentHandler>();
            services.RemoveAll<Ecr.Application.Calculations.ChangedSettingsIntentHandler>();

            // Stores the months of a reopened or migrated document in the outbox; the sites of these tests do not ask for it.
            services.RemoveAll<IUnlockedMonthRecalculation>();

            // Stores what a lost process left behind in the outbox, at the start and at the stop. Whoever asks for it goes on without it.
            services.RemoveAll<Ecr.Infrastructure.Jobs.LostRecalculations>();
        }
    }

    /// <summary>
    /// An application with the queue in the database, but without its worker and without the dispatcher of the outbox: nothing runs by
    /// itself. With a plan the real scheduler fails first.
    /// </summary>
    /// <param name="sql">Database.</param>
    /// <param name="plan">What fails; <c>null</c> - nothing.</param>
    public static EcrApiFactory StoppedQueueHost(Ecr.TestKit.SqlServerFixture sql, Plan? plan) => new(sql)
    {
        Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
        ExtraServices = services =>
        {
            foreach (var loop in services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                         && (d.ImplementationType == typeof(Ecr.Infrastructure.Jobs.JobWorker)
                             || d.ImplementationType == typeof(Ecr.Infrastructure.Jobs.RecalcOutboxService))).ToList())
            {
                services.Remove(loop);
            }

            if (plan is not null)
            {
                var product = services.Last(d => d.ServiceType == typeof(IBackgroundJobScheduler));
                services.AddScoped(sp => Wrap(
                    (IBackgroundJobScheduler)(product.ImplementationFactory?.Invoke(sp)
                                              ?? ActivatorUtilities.CreateInstance(sp, product.ImplementationType!)),
                    plan));
            }
        },
    };

    public static IBackgroundJobScheduler Wrap(IBackgroundJobScheduler inner, Plan plan)
    {
        var proxy = Create<IBackgroundJobScheduler, FailFirstEnqueue>();
        (((FailFirstEnqueue)(object)proxy)._inner, ((FailFirstEnqueue)(object)proxy)._plan) = (inner, plan);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (!targetMethod.Name.StartsWith("Enqueue", StringComparison.Ordinal) || !targetMethod.IsGenericMethod
            || targetMethod.GetGenericArguments()[0] != _plan.JobType || _plan.IsForeign(args![0]))
        {
            return Call(targetMethod, args);
        }

        if (_plan.TakeFailure())
        {
            return targetMethod.ReturnType == typeof(Task<string>)
                ? FailAsync<string>(targetMethod, args)
                : FailAsync<IReadOnlyList<string>>(targetMethod, args);
        }

        if (args![0] is IReadOnlyList<(string TargetKey, object? Payload)> many)
        {
            many.ToList().ForEach(m => _plan.Enqueued.Enqueue(m.TargetKey));
        }
        else
        {
            _plan.Enqueued.Enqueue(args[0] as string ?? string.Empty);
        }

        return Call(targetMethod, args);
    }

    private async Task<T> FailAsync<T>(MethodInfo method, object?[]? args)
    {
        if (_plan.AfterInsert)
        {
            await ((Task<T>)Call(method, args)!).ConfigureAwait(false);
        }

        throw new InvalidOperationException("injected: the queue is unavailable right after the commit");
    }

    private object? Call(MethodInfo method, object?[]? args)
        => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
}
