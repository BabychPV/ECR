using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>One connection and one transaction for everything a test seeds and reads, rolled back at the end.</summary>
/// <remarks>
/// ⛔ For tests with many rows. Deleting them afterwards checks every foreign key that points at them, against tables that all
/// other tests have filled: the test itself took half a second, and the deletion of its 50,001 registry entries timed out.
/// <para>
/// Rows other connections must see (<see cref="TestDocumentBuilder"/>) are made before the first statement here, or they may
/// wait for its locks.
/// </para>
/// </remarks>
internal sealed class RolledBackDatabase : IAsyncDisposable
{
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;

    private RolledBackDatabase(SqlConnection connection, SqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public static async Task<RolledBackDatabase> OpenAsync(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        return new RolledBackDatabase(connection, (SqlTransaction)await connection.BeginTransactionAsync());
    }

    /// <summary>A context in the transaction; its own disposal leaves both alone.</summary>
    public EcrDbContext CreateContext(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(_connection);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        var db = new EcrDbContext(EfWarningGuard.Apply(builder).Options);
        db.Database.UseTransaction(_transaction);
        return db;
    }

    /// <summary>Text made by the test itself, with a tag of its own.</summary>
    public async Task ExecuteAsync(string text)
    {
        await using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
#pragma warning disable CA2100 // Text of the test, no input from outside.
        command.CommandText = text;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
