using System.Data.Common;
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Commands and logical reads of what a context executes.</summary>
internal sealed class StatementCost : DbCommandInterceptor
{
    private SqlConnection? _connection;

    private long _readsAtStart;

    public int Commands { get; private set; }

    /// <summary>Pages read by the session of the context since it was opened; this question itself is not a counted command.</summary>
    public long Reads => SessionReads() - _readsAtStart;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"commands {Commands}, logical reads {Reads}");

    /// <summary>A context whose statements are counted.</summary>
    public EcrDbContext Context(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        connection.Open();
        _connection = connection;
        _readsAtStart = SessionReads();
        return new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: true).AddInterceptors(this).Options);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Commands++;
        return new ValueTask<InterceptionResult<int>>(result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Commands++;
        return new ValueTask<InterceptionResult<DbDataReader>>(result);
    }

    private long SessionReads()
    {
        using var command = _connection!.CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
