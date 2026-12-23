using System.Data;
using System.Data.Common;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// <c>Kind</c> is <c>varchar</c>. With a SQL collation (the installations have one, the test database has a Windows collation) an
/// <c>nvarchar</c> parameter converts the column: the insert of the parts, which forces a seek, is refused with error 8622, and the
/// insert of one intent reads and locks the whole index.
/// </summary>
public sealed partial class RecalcOutboxTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Intents_are_written_on_a_database_with_a_sql_collation()
    {
        var target = new SqlConnectionStringBuilder(sql.ConnectionString) { Pooling = false };
        var master = new SqlConnectionStringBuilder(target.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var name = $"EcrOutboxCollation_{Guid.NewGuid():N}"[..40];
        target.InitialCatalog = name;
        await ExecAsync(master, $"CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE SQL_Latin1_General_CP1_CI_AS;");
        try
        {
            var kinds = new KindParameters();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(target.ConnectionString).AddInterceptors(kinds).Options);

            // The table and its indexes as the model has them; nothing else of the schema is needed.
            await ExecAsync(target.ConnectionString, "CREATE SCHEMA itg;");
            foreach (var batch in SqlBatches.Split(db.Database.GenerateCreateScript())
                         .Where(b => b.Contains("[itg].[RecalcOutbox]", StringComparison.Ordinal)))
            {
                await ExecAsync(target.ConnectionString, batch);
            }

            var outbox = Outbox(db, new TestClock(Start), enlist: false, new CountingHandler());
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async t =>
                {
                    var single = await outbox.AddAsync(Intent("one"), t);
                    Assert.Equal(single, await outbox.AddAsync(Intent("one"), t));
                    await outbox.AddDueAsync(CountingHandler.TestKind, [Intent("a"), Intent("b")], t);
                    await outbox.AddDueAsync(CountingHandler.TestKind, [Intent("b") with { PayloadJson = "{\"new\":1}" }, Intent("c")], t);
                },
                CancellationToken.None);

            Assert.Equal(["a", "b", "c", "one"], await db.RecalcOutbox.Select(i => i.DedupKey).Order().ToListAsync());
            Assert.StartsWith(
                "{\"new\":1,\"changedAt\":\"", (await db.RecalcOutbox.SingleAsync(i => i.DedupKey == "b")).PayloadJson, StringComparison.Ordinal);
            Assert.Equal(4, kinds.Types.Count);
            Assert.All(kinds.Types, type => Assert.Equal(DbType.AnsiString, type));
        }
        finally
        {
            await ExecAsync(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }
    }

    private static async Task ExecAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The type every statement sends its kind with.</summary>
    private sealed class KindParameters : DbCommandInterceptor
    {
        public List<DbType> Types { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        private void Note(DbCommand command)
            => Types.AddRange(command.Parameters.Cast<DbParameter>().Where(p => p.ParameterName == "@kind").Select(p => p.DbType));
    }
}
