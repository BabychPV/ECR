using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.TestKit;

/// <summary>
/// Which queries Entity Framework compiles, and from where they are asked. A query is compiled when its shape, or the text of a raw query, is not
/// in the cache; a changing value written into it makes every call a new one. Such a query costs processor time each time, and its compiled
/// form stays in the cache.
/// </summary>
/// <remarks>The whole process is recorded: use it in a collection that runs alone.</remarks>
public sealed class EfCompilationRecorder : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly ConcurrentQueue<Compilation> _compilations = new();
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private readonly DynamicMethods _methods = new();

    /// <summary>Starts to record.</summary>
    public EfCompilationRecorder() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

    /// <summary>A compiled query.</summary>
    /// <param name="Round">The value of <see cref="Round"/> at that time.</param>
    /// <param name="From">The first lines of the application on the stack.</param>
    /// <param name="Query">The query as Entity Framework prints it.</param>
    public sealed record Compilation(int Round, string From, string Query);

    /// <summary>The round that is running; the test sets it.</summary>
    public int Round { get; set; }

    /// <summary>What was compiled so far.</summary>
    public IReadOnlyList<Compilation> Compilations => [.. _compilations];

    /// <summary>Methods built at run time that the runtime has compiled so far, whoever built them: not only Entity Framework.</summary>
    public int DynamicMethodsSoFar => _methods.Count;

    /// <summary>Entries of the cache that Entity Framework keeps for this kind of context: compiled queries and commands.</summary>
    /// <param name="db">Any context of the application.</param>
    /// <returns>The number of entries.</returns>
    public static int CacheEntries(DbContext db)
        => ((MemoryCache)((IInfrastructure<IServiceProvider>)db).Instance.GetRequiredService<IMemoryCache>()).Count;

    /// <summary>The queries compiled in the round and later, the most frequent place first, with two texts of each place.</summary>
    /// <param name="round">The first round that counts.</param>
    /// <returns>One line for each place, or an empty text.</returns>
    public string From(int round)
        => string.Join('\n', _compilations.Where(c => c.Round >= round)
            .GroupBy(c => c.From)
            .OrderByDescending(g => g.Count())
            .Select(g => string.Create(
                CultureInfo.InvariantCulture,
                $"{g.Count()} times in rounds {string.Join(',', g.Select(c => c.Round).Distinct())}, {g.Select(c => c.Query).Distinct().Count()} texts: {g.Key}\n    {string.Join("\n    ", g.Select(c => Short(c.Query)).Distinct().Take(2))}")));

    /// <inheritdoc/>
    public void OnNext(DiagnosticListener value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Name == DbLoggerCategory.Name)
        {
            _subscriptions.Add(value.Subscribe(this, (name, _, _) => name == CoreEventId.QueryCompilationStarting.Name));
        }
    }

    /// <inheritdoc/>
    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == CoreEventId.QueryCompilationStarting.Name)
        {
            _compilations.Enqueue(new Compilation(Round, Caller(), value.Value?.ToString() ?? string.Empty));
        }
    }

    /// <inheritdoc/>
    public void OnCompleted()
    {
    }

    /// <inheritdoc/>
    public void OnError(Exception error)
    {
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _methods.Dispose();
    }

    private static string Caller()
        => string.Join(" < ", new StackTrace(fNeedFileInfo: true).GetFrames()
            .Select(f => (Frame: f, Type: f.GetMethod()?.DeclaringType?.FullName ?? string.Empty))
            .Where(f => f.Type.StartsWith("Ecr.", StringComparison.Ordinal) && !f.Type.StartsWith("Ecr.TestKit.", StringComparison.Ordinal))
            .Take(3)
            .Select(f => f.Frame.GetFileName() is { } file
                ? $"{Path.GetFileName(file)}:{f.Frame.GetFileLineNumber().ToString(CultureInfo.InvariantCulture)}"
                : f.Type));

    private static string Short(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 700 ? line : line[..700] + "...";
    }

    /// <summary>The runtime tells every method it compiles; those built at run time have no class of their own.</summary>
    private sealed class DynamicMethods : EventListener
    {
        private const EventKeywords Jit = (EventKeywords)0x10;
        private int _count;

        public int Count => Volatile.Read(ref _count);

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
            {
                EnableEvents(eventSource, EventLevel.Verbose, Jit);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName?.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) == true
                && eventData.PayloadNames?.IndexOf("MethodNamespace") is >= 0 and var at
                && eventData.Payload?[at] as string == "dynamicClass")
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
