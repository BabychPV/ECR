using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Api.Tests;

/// <summary>A pass-through <typeparamref name="T"/> that records each call as <c>Method(ids of an int collection argument)</c>.</summary>
/// <typeparam name="T">Port interface registered by a factory.</typeparam>
public class RecordingCalls<T> : DispatchProxy
    where T : class
{
    /// <summary>The real service.</summary>
    internal T Inner { get; set; } = null!;

    /// <summary>Where the calls go.</summary>
    internal ConcurrentQueue<string> Calls { get; set; } = null!;

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Calls.Enqueue($"{targetMethod!.Name}({string.Join(',', args!.OfType<IEnumerable<int>>().SelectMany(ids => ids))})");
        return targetMethod.Invoke(Inner, args);
    }
}

/// <summary>Puts <see cref="RecordingCalls{T}"/> around a registered port.</summary>
internal static class CallRecorder
{
    /// <summary>Wraps the registered service: a call goes through and is written to <paramref name="calls"/>.</summary>
    /// <typeparam name="T">Port interface registered by a factory.</typeparam>
    /// <param name="services">Services of the test application.</param>
    /// <param name="calls">Where the calls go.</param>
    public static void Record<T>(IServiceCollection services, ConcurrentQueue<string> calls)
        where T : class
    {
        var registered = services.Last(d => d.ServiceType == typeof(T)).ImplementationFactory!;
        services.AddScoped(sp =>
        {
            var proxy = DispatchProxy.Create<T, RecordingCalls<T>>();
            var recorder = (RecordingCalls<T>)(object)proxy;
            recorder.Inner = (T)registered(sp);
            recorder.Calls = calls;
            return proxy;
        });
    }
}
