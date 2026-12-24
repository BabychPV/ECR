using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>How the held enqueue goes on.</summary>
public enum HeldEnqueueEnd
{
    /// <summary>The job is queued.</summary>
    Queued,

    /// <summary>The queue is not available.</summary>
    Failed,

    /// <summary>The person has closed the page: the request is cancelled.</summary>
    Cancelled,
}

/// <summary>
/// The real scheduler, whose next enqueue of a recalculation of the named target stands until it is released: the moment between a change
/// and its job.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class HeldEnqueue : DispatchProxy
#pragma warning restore CA1852
{
    private static readonly Type[] Recalculations =
        [typeof(IFormulaRecalculationJob), typeof(IRecalculationJob), typeof(IRegistryImpactRecalculationJob)];

    private IBackgroundJobScheduler _inner = null!;
    private Gate _gate = null!;

    /// <summary>Shared by all scopes of a test.</summary>
    internal sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _target;
        private bool _fails;

        public Task Reached => _reached.Task;

        /// <summary>Holds the next recalculation whose target contains the text; others, also of other tests, pass.</summary>
        /// <param name="target">Part of the target, for example <c>doc5-</c>.</param>
        public void HoldNext(string target) => Volatile.Write(ref _target, target);

        /// <summary>Lets the enqueue go on; with <paramref name="fail"/> it throws instead.</summary>
        /// <param name="fail">The queue is not available.</param>
        public void Release(bool fail = false)
        {
            _fails |= fail;
            _released.TrySetResult();
        }

        internal bool Take(object? targets)
        {
            var wanted = Volatile.Read(ref _target);
            IEnumerable<string> keys = targets switch
            {
                string one => [one],
                IReadOnlyList<(string TargetKey, object? Payload)> many => many.Select(m => m.TargetKey),
                _ => [],
            };
            return wanted is not null && keys.Any(k => k.Contains(wanted, StringComparison.Ordinal))
                && Interlocked.CompareExchange(ref _target, null, wanted) == wanted;
        }

        internal async Task StandAsync()
        {
            _reached.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            if (_fails)
            {
                throw new InvalidOperationException("injected: the queue is unavailable right after the commit");
            }
        }
    }

    /// <summary>Puts the gate before the scheduler of the application. With the queue in the database nobody works on it.</summary>
    /// <param name="services">Services of the test host.</param>
    /// <param name="gate">The gate.</param>
    public static void Register(IServiceCollection services, Gate gate)
    {
        foreach (var worker in services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobWorker)).ToList())
        {
            services.Remove(worker);
        }

        var product = services.Last(d => d.ServiceType == typeof(IBackgroundJobScheduler));
        services.Add(new ServiceDescriptor(
            typeof(IBackgroundJobScheduler),
            sp =>
            {
                var proxy = Create<IBackgroundJobScheduler, HeldEnqueue>();
                var held = (HeldEnqueue)(object)proxy;
                held._gate = gate;
                held._inner = (IBackgroundJobScheduler)(product.ImplementationFactory?.Invoke(sp)
                                                        ?? ActivatorUtilities.CreateInstance(sp, product.ImplementationType!));
                return proxy;
            },
            product.Lifetime));
    }

    /// <summary>
    /// The rule for every change (fx-memory-queue-pending): from its commit on the month waits, whatever becomes of the enqueue, and it
    /// waits until its recalculation is over.
    /// </summary>
    /// <param name="app">The application with the gate.</param>
    /// <param name="gate">The gate.</param>
    /// <param name="end">What becomes of the enqueue.</param>
    /// <param name="target">Part of the target of the expected job.</param>
    /// <param name="month">The document and period that may not be approved meanwhile.</param>
    /// <param name="change">The change.</param>
    public static async Task AssertHoldsAsync(
        EcrApiFactory app, Gate gate, HeldEnqueueEnd end, string target, (long DocumentId, int PeriodKey) month,
        Func<CancellationToken, Task<HttpResponseMessage>> change)
    {
        await DocumentRecalculationWait.UntilSettledAsync(app, month.DocumentId, month.PeriodKey).ConfigureAwait(false);
        var last = await LastJobAsync(app, target).ConfigureAwait(false);
        using var request = new CancellationTokenSource();
        gate.HoldNext(target);
        var changing = change(request.Token);
        CascadePendingReason between;
        try
        {
            var first = await Task.WhenAny(gate.Reached, changing, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(false);
            if (first != gate.Reached)
            {
                Assert.Fail($"The change queued no recalculation: {await AnswerAsync(changing).ConfigureAwait(false)}\n{app.ErrorsText}");
            }

            between = await ReasonAsync(app, month).ConfigureAwait(false);
            if (end == HeldEnqueueEnd.Cancelled)
            {
                await request.CancelAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release(fail: end == HeldEnqueueEnd.Failed);
        }

        var answer = await AnswerAsync(changing).ConfigureAwait(false);
        Assert.True(between != CascadePendingReason.None, $"The change is saved, its job is not queued, and nothing holds the month. {answer}");
        if (end == HeldEnqueueEnd.Queued)
        {
            Assert.True(answer.StartsWith('2'), $"{answer}\n{app.ErrorsText}");
            Assert.Equal(0, await WaitingAsync(app, month.DocumentId, target).ConfigureAwait(false));
        }
        else if (end == HeldEnqueueEnd.Failed)
        {
            Assert.True(await ReasonAsync(app, month).ConfigureAwait(false) != CascadePendingReason.None, $"The failed enqueue released the month. {answer}");
            Assert.Equal(1, await WaitingAsync(app, month.DocumentId, target).ConfigureAwait(false));
        }

        // The minute the dispatcher leaves to the change is over.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Ecr.Infrastructure.Persistence.EcrDbContext>();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.RecalcOutbox SET AvailableAt = CreatedAt WHERE DispatchedAt IS NULL AND ClaimedUntil IS NULL").ConfigureAwait(false);
        }

        await DocumentRecalculationWait.UntilSettledAsync(app, month.DocumentId, month.PeriodKey).ConfigureAwait(false);
        Assert.True(
            await LastJobAsync(app, target).ConfigureAwait(false) > last, $"Nobody has calculated the change. {answer}\n{app.ErrorsText}");
        Assert.Equal(0, await WaitingAsync(app, month.DocumentId, target).ConfigureAwait(false));
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (!targetMethod.IsGenericMethod || !targetMethod.Name.StartsWith("Enqueue", StringComparison.Ordinal)
            || !Recalculations.Contains(targetMethod.GetGenericArguments()[0]) || !_gate.Take(args![0]))
        {
            return Call(targetMethod, args);
        }

        return targetMethod.ReturnType == typeof(Task<string>)
            ? HoldAsync<string>(targetMethod, args)
            : HoldAsync<IReadOnlyList<string>>(targetMethod, args);
    }

    private static async Task<string> AnswerAsync(Task<HttpResponseMessage> changing)
    {
        try
        {
            using var response = await changing.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}";
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return ex.GetType().Name;
        }
    }

    private static async Task<CascadePendingReason> ReasonAsync(EcrApiFactory app, (long DocumentId, int PeriodKey) month)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>()
            .GetPendingReasonAsync(month.DocumentId, month.PeriodKey, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Stored recalculations of the document or the target that nobody has queued yet.</summary>
    private static async Task<int> WaitingAsync(EcrApiFactory app, long documentId, string target)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Ecr.Infrastructure.Persistence.EcrDbContext>();
        var (named, keyed) = ($"\"documentId\":{documentId},", target);
        return await db.RecalcOutbox.AsNoTracking()
            .CountAsync(o => o.DispatchedAt == null && (o.PayloadJson.Contains(named) || o.DedupKey.Contains(keyed))).ConfigureAwait(false);
    }

    /// <summary>When the last job of the target was written.</summary>
    private static async Task<DateTime> LastJobAsync(EcrApiFactory app, string target)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Ecr.Infrastructure.Persistence.EcrDbContext>();
        var like = $"%~{target}%";
        return await db.Database.SqlQuery<DateTime>(
                $"SELECT COALESCE(MAX(CreatedAt), '2000-01-01') AS Value FROM itg.JobProgress WHERE JobId LIKE {like} OR TargetKey LIKE {like}")
            .SingleAsync().ConfigureAwait(false);
    }

    private async Task<T> HoldAsync<T>(MethodInfo method, object?[]? args)
    {
        await _gate.StandAsync().ConfigureAwait(false);
        return await ((Task<T>)Call(method, args)!).ConfigureAwait(false);
    }

    private object? Call(MethodInfo method, object?[]? args)
        => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
}
