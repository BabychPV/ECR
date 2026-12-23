using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Ecr.TestKit;

/// <summary>
/// Counts the deadlock victims (error 1205) among ALL commands of <c>Microsoft.Data.SqlClient</c> in the process, those that the
/// execution strategy repeats included: a repeated command leaves no trace in the answer or in the log of errors.
/// </summary>
/// <remarks>
/// It also counts the commands that contain a given text. A test asserts that number too: zero deadlocks from a watch that sees no
/// command prove nothing.
/// </remarks>
public sealed class SqlDeadlockWatch : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly string _watched;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<string> _victims = [];
    private readonly IDisposable _all;
    private int _seen;

    /// <summary>Subscribes at once.</summary>
    /// <param name="watchedText">Part of the command text to count.</param>
    public SqlDeadlockWatch(string watchedText)
    {
        _watched = watchedText;
        _all = DiagnosticListener.AllListeners.Subscribe(this);
    }

    /// <summary>How many commands with the watched text were started.</summary>
    public int Seen => Volatile.Read(ref _seen);

    /// <summary>Texts of the commands that lost a deadlock (or failed with an error that could not be read).</summary>
    public IReadOnlyList<string> Victims
    {
        get
        {
            lock (_victims)
            {
                return [.. _victims];
            }
        }
    }

    /// <inheritdoc/>
    public void OnNext(DiagnosticListener value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Name == "SqlClientDiagnosticListener")
        {
            lock (_subscriptions)
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }
    }

    /// <inheritdoc/>
    public void OnNext(KeyValuePair<string, object?> value)
    {
        switch (value.Key)
        {
            case "Microsoft.Data.SqlClient.WriteCommandBefore":
                if (Text(value.Value).Contains(_watched, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _seen);
                }

                break;
            case "Microsoft.Data.SqlClient.WriteCommandError":
                var error = Property(value.Value, "Exception");
                if (error is null or SqlException { Number: 1205 })
                {
                    lock (_victims)
                    {
                        _victims.Add((error is null ? "unreadable error: " : string.Empty) + Text(value.Value));
                    }
                }

                break;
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
        _all.Dispose();
        lock (_subscriptions)
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }

            _subscriptions.Clear();
        }
    }

    private static string Text(object? payload) => (Property(payload, "Command") as DbCommand)?.CommandText ?? string.Empty;

    // The payload type of the provider is not public.
    private static object? Property(object? payload, string name) => payload?.GetType().GetProperty(name)?.GetValue(payload);
}
