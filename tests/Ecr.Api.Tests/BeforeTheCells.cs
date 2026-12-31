using System.Reflection;
using System.Runtime.ExceptionServices;
using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Api.Tests;

/// <summary>Lets another one save when a save has read everything and is about to hand its cells to the store: no row is held yet.</summary>
internal sealed class BeforeTheCells
{
    private Func<Task>? _other;

    /// <summary>The other one has saved.</summary>
    public bool Done { get; private set; }

    /// <summary>The other one saves in front of the next cells.</summary>
    public void Arm(Func<Task> other) => _other = other;

    /// <summary>Puts a watcher in front of the store of cells.</summary>
    public void Watch(IServiceCollection services)
    {
        var real = services.Last(d => d.ServiceType == typeof(ICellStore)).ImplementationFactory!;
        services.AddScoped(sp =>
        {
            var watched = DispatchProxy.Create<ICellStore, Watcher>();
            ((Watcher)(object)watched).Set((ICellStore)real(sp), this);
            return watched;
        });
    }

    private async Task<T> ThenAsync<T>(Func<Task<T>> write)
    {
        if (Interlocked.Exchange(ref _other, null) is { } other)
        {
            await other().ConfigureAwait(false);
            Done = true;
        }

        return await write().ConfigureAwait(false);
    }

    /// <summary>Passes every call on.</summary>
#pragma warning disable CA1852 // DispatchProxy makes a subclass of it at run time
    public class Watcher : DispatchProxy
#pragma warning restore CA1852
    {
        private ICellStore? _real;
        private BeforeTheCells? _watch;

        internal void Set(ICellStore real, object watch) => (_real, _watch) = (real, (BeforeTheCells)watch);

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name switch
            {
                nameof(ICellStore.ApplyAsync) =>
                    _watch!.ThenAsync(() => (Task<IReadOnlyDictionary<long, string>>)Call(targetMethod, args)!),
                nameof(ICellStore.ApplyBatchAsync) =>
                    _watch!.ThenAsync(() => (Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>>)Call(targetMethod, args)!),
                _ => Call(targetMethod, args),
            };

        private object? Call(MethodInfo method, object?[]? args)
        {
            try
            {
                return method.Invoke(_real, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
        }
    }
}
