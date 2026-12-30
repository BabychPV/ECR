using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Api.Tests;

/// <summary>
/// Lets another person save right before the n-th question about registry entries that a request asks outside a transaction, or right after a request
/// has committed: every gap between two statements of a request can be tried one after another.
/// </summary>
internal sealed class BetweenRegistryReads : DbCommandInterceptor, IDbTransactionInterceptor
{
    private Func<Task>? _other;
    private int _left;
    private bool _afterCommit;

    /// <summary>The other person saves right before this question, counted from 1.</summary>
    public void Before(int question, Func<Task> other) => (_afterCommit, _left, _other) = (false, question, other);

    /// <summary>The other person saves right after the next commit.</summary>
    public void AfterCommit(Func<Task> other) => (_afterCommit, _other) = (true, other);

    /// <summary>Whether the other person has saved; nobody saves any more after that.</summary>
    public bool Saved() => Interlocked.Exchange(ref _other, null) is null;

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_other is not null && !_afterCommit && command.Transaction is null
            && (command.CommandText.Contains("[RegistryEntry]", StringComparison.Ordinal) || command.CommandText.Contains("[RegistryValue]", StringComparison.Ordinal))
            && --_left == 0)
        {
            await Interlocked.Exchange(ref _other, null)!();
        }

        return result;
    }

    /// <inheritdoc />
    public async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (_afterCommit && Interlocked.Exchange(ref _other, null) is { } other)
        {
            await other();
        }
    }
}
