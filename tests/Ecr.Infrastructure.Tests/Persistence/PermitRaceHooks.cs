// tests/Ecr.Infrastructure.Tests/Persistence/PermitRaceHooks.cs
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Does something once, right before the first transaction of the request begins: all it has read by then is old afterwards.</summary>
internal sealed class BeforeTransaction(Func<Task> action) : DbTransactionInterceptor
{
    private int _seen;

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _seen) == 1)
        {
            await action();
        }

        return result;
    }
}

/// <summary>
/// Does something once, right before the first command that contains the text and has the value as a parameter. The action gets the
/// session of the request, to see whether somebody waits for it.
/// </summary>
internal sealed class BeforeCommand(string text, string value, Func<int, Task> action) : DbCommandInterceptor
{
    private int _seen;

    public bool Ran => Volatile.Read(ref _seen) > 0;

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains(text, StringComparison.Ordinal)
            && command.Parameters.Cast<DbParameter>().Any(p => p.Value is string s && s == value)
            && Interlocked.Increment(ref _seen) == 1)
        {
            await action(((SqlConnection)command.Connection!).ServerProcessId);
        }

        return result;
    }
}
