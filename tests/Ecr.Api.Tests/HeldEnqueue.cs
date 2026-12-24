using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ecr.Api.Tests;

/// <summary>
/// The real scheduler, whose next enqueue of a formula recalculation stands until it is released: the moment between a save and its job.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class HeldEnqueue : DispatchProxy
#pragma warning restore CA1852
{
    private IBackgroundJobScheduler _inner = null!;
    private Gate _gate = null!;

    /// <summary>Shared by all scopes of a test.</summary>
    internal sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Reached => _reached.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _released.TrySetResult();

        internal bool Take() => Interlocked.Exchange(ref _armed, 0) == 1;

        internal Task StandAsync()
        {
            _reached.TrySetResult();
            return _released.Task.WaitAsync(TimeSpan.FromMinutes(2));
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

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (!targetMethod.IsGenericMethod || !targetMethod.Name.StartsWith("Enqueue", StringComparison.Ordinal)
            || targetMethod.GetGenericArguments()[0] != typeof(IFormulaRecalculationJob) || !_gate.Take())
        {
            return Call(targetMethod, args);
        }

        return targetMethod.ReturnType == typeof(Task<string>)
            ? HoldAsync<string>(targetMethod, args)
            : HoldAsync<IReadOnlyList<string>>(targetMethod, args);
    }

    private async Task<T> HoldAsync<T>(MethodInfo method, object?[]? args)
    {
        await _gate.StandAsync().ConfigureAwait(false);
        return await ((Task<T>)Call(method, args)!).ConfigureAwait(false);
    }

    private object? Call(MethodInfo method, object?[]? args)
        => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
}
