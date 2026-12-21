// src/Ecr.Adapters.PiAf/ConnectionSlot.cs
namespace Ecr.Adapters.PiAf;

/// <summary>
/// One idle adapter connection for reuse (D-462/D-464) - lease and return separate from ODBC, so that
/// the return rules can be verified without a driver.
/// </summary>
/// <remarks>
/// ⛔ source-test-hang (2026-12-09): a connection returns to the pool only after a SUCCESSFUL read whose token was NOT
/// cancelled. A cancelled token means the read caller gave up (check deadline, run limit via
/// <c>WaitAsync</c>): the driver may have hung on a half-open socket for minutes, and such an "orphaned" connection
/// would be handed to the next read dead. A connection test (<see cref="UseAsync{T}"/> with <c>fresh</c>) always opens a new one:
/// it must check the network now, not an old socket.
/// </remarks>
/// <typeparam name="TConnection">Connection (in production - <c>OdbcConnection</c>).</typeparam>
/// <param name="isOpen">Whether the connection is still open.</param>
internal sealed class ConnectionSlot<TConnection>(Func<TConnection, bool> isOpen) : IAsyncDisposable, IDisposable
    where TConnection : class, IAsyncDisposable, IDisposable
{
    private Idle? idle;

    /// <summary>Whether there is an idle connection (for tests).</summary>
    internal bool HasIdle => Volatile.Read(ref idle) is not null;

    /// <summary>Read through a leased connection; afterwards the connection is returned or closed.</summary>
    /// <param name="key">What is open: source, addresses, string version. A different key - a new connection.</param>
    /// <param name="fresh"><c>true</c> - do not take an idle one, open a new one (connection test).</param>
    /// <param name="open">Opens a new connection.</param>
    /// <param name="read">The read itself.</param>
    /// <param name="ct">Read token; if cancelled after the read - the connection is not returned.</param>
    public async Task<T> UseAsync<T>(
        string key, bool fresh, Func<Task<TConnection>> open, Func<TConnection, Task<T>> read, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(read);

        var connection = await LeaseAsync(key, fresh, open).ConfigureAwait(false);
        var reusable = false;

        try
        {
            var result = await read(connection).ConfigureAwait(false);

            // ⛔ The read completed, but the caller has already given up - the connection is "orphaned" and is not returned to the pool.
            reusable = !ct.IsCancellationRequested;
            return result;
        }
        finally
        {
            await ReturnAsync(connection, key, reusable).ConfigureAwait(false);
        }
    }

    /// <summary>Takes an idle connection with the same key or opens a new one.</summary>
    private async Task<TConnection> LeaseAsync(string key, bool fresh, Func<Task<TConnection>> open)
    {
        if (Interlocked.Exchange(ref idle, null) is { } free)
        {
            if (!fresh && string.Equals(free.Key, key, StringComparison.Ordinal) && isOpen(free.Connection))
            {
                return free.Connection;
            }

            await free.Connection.DisposeAsync().ConfigureAwait(false);
        }

        return await open().ConfigureAwait(false);
    }

    /// <summary>Returns the connection for reuse or closes it.</summary>
    private async Task ReturnAsync(TConnection connection, string key, bool reusable)
    {
        if (reusable
            && isOpen(connection)
            && Interlocked.CompareExchange(ref idle, new Idle(connection, key), null) is null)
        {
            return;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref idle, null) is { } free)
        {
            await free.Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose() => Interlocked.Exchange(ref idle, null)?.Connection.Dispose();

    /// <summary>Idle connection and the key it was opened with.</summary>
    private sealed record Idle(TConnection Connection, string Key);
}
