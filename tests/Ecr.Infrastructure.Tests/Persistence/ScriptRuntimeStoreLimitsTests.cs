// tests/Ecr.Infrastructure.Tests/Persistence/ScriptRuntimeStoreLimitsTests.cs
using System.Data.Common;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-silent-limits-recalc: who reads whom is read completely. These reads were cut at 10 000 rows (and at 64 steps) without a
/// word; what was cut was not recalculated and kept the old number.
/// </summary>
/// <remarks>
/// One item more than the old limit, in one command. The rows go in by SQL, with a tag of their own, and are deleted after:
/// <see cref="ScriptRuntimeStore.GetDependencyEdgesAsync"/> reads the whole table, so they would stay in the way of other tests.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-silent-limits-recalc")]
public sealed class ScriptRuntimeStoreLimitsTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const int OverTheLimit = 10_001;

    private readonly string _tag = "SL" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => ExecuteAsync($"""
        DELETE d FROM calc.MethodologyDependency AS d JOIN calc.Methodology AS m ON m.Id = d.FromMethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE b FROM cfg.CalculationBinding AS b JOIN calc.Methodology AS m ON m.Id = b.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE r FROM calc.MethodologyReadTable AS r JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
               JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE v FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE FROM calc.Methodology WHERE Code LIKE N'{_tag}%';
        DELETE FROM cfg.TableDef WHERE Code LIKE N'{_tag}%';
        """);

    [Theory]
    [InlineData(2)]
    [InlineData(OverTheLimit)]
    public async Task Every_reader_of_a_table_is_found(int readers)
    {
        await AddMethodologiesAsync(readers);
        await ExecuteAsync($"""
            INSERT INTO calc.MethodologyReadTable (MethodologyVersionId, TableCode)
            SELECT v.Id, N'{_tag}_T' FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE m.Code LIKE N'{_tag}%'
            """);

        var (found, commands) = await ReadAsync(store => store.GetReadersOfTablesAsync([$"{_tag}_T"], CancellationToken.None));

        Assert.Equal((readers, 1), (found.Select(r => r.MethodologyId).Distinct().Count(), commands));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(OverTheLimit)]
    public async Task Every_table_a_methodology_reads_is_found(int tables)
    {
        var id = await AddMethodologiesAsync(1);
        await ExecuteAsync($"""
            INSERT INTO calc.MethodologyReadTable (MethodologyVersionId, TableCode)
            SELECT v.Id, CONCAT(N'{_tag}_', n.N) FROM calc.MethodologyVersion AS v CROSS JOIN {Numbers(tables)} WHERE v.MethodologyId = {id}
            """);

        var (found, commands) = await ReadAsync(store => store.GetReadTableCodesAsync([id], CancellationToken.None));

        Assert.Equal((tables, 1), (found.Count, commands));
    }

    [Fact]
    public async Task Every_edge_is_read()
    {
        var first = await AddMethodologiesAsync(OverTheLimit + 1);
        await ReadersOfAsync(first);

        var (edges, commands) = await ReadAsync(store => store.GetDependencyEdgesAsync(CancellationToken.None));

        Assert.Equal((OverTheLimit, 1), (edges.Count(e => e.ToMethodologyId == first), commands));
    }

    /// <summary>
    /// A step of 10,001 methodologies, both ways, and what is read for all of them after it. Before, the second step sent the
    /// whole list back to the server and timed out; that is why this case says nothing about the old limit: the edges and the
    /// chain do.
    /// </summary>
    [Fact]
    public async Task A_wide_step_ends_and_the_reads_after_it_go_in_portions()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var first = await AddMethodologiesAsync(OverTheLimit + 1);
        await ReadersOfAsync(first);
        await ExecuteAsync($"""
            INSERT INTO calc.MethodologyReadTable (MethodologyVersionId, TableCode)
            SELECT v.Id, CONCAT(N'{_tag}_', m.Id) FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE m.Code LIKE N'{_tag}%';
            INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
            SELECT {doc.TableDefId}, {doc.ColumnDefIds[0]}, m.Id, N'O', CONCAT(NCHAR(123), NCHAR(125)), 1
              FROM calc.Methodology AS m WHERE m.Code LIKE N'{_tag}%'
            """);

        var (readers, readerCommands) = await ReadAsync(store => store.GetReaderClosureAsync([first], CancellationToken.None));
        var (codes, codeCommands) = await ReadAsync(store => store.GetReadTableCodesAsync(readers, CancellationToken.None));
        var (tables, tableCommands) = await ReadAsync(store => store.GetBoundTableDefIdsAsync(readers, CancellationToken.None));

        await ExecuteAsync($"""
            DELETE d FROM calc.MethodologyDependency AS d WHERE d.ToMethodologyId = {first};
            INSERT INTO calc.MethodologyDependency (FromMethodologyId, ToMethodologyId)
            SELECT {first}, m.Id FROM calc.Methodology AS m WHERE m.Code LIKE N'{_tag}%' AND m.Id <> {first}
            """);
        var (sources, sourceCommands) = await ReadAsync(store => store.GetSourceClosureAsync([first], CancellationToken.None));

        Assert.Equal((OverTheLimit + 1, 1), (readers.Count, readerCommands));
        Assert.Equal((OverTheLimit + 1, 1), (sources.Count, sourceCommands));
        Assert.Equal(OverTheLimit + 1, codes.Count);
        Assert.Equal([doc.TableDefId], tables);

        // 10,002 ids: eleven portions of a thousand at most.
        Assert.Equal((11, 11), (codeCommands, tableCommands));
    }

    /// <summary>A chain longer than the old 64 steps, in one command; a loop in it does not make the walk endless.</summary>
    [Fact]
    public async Task A_long_chain_of_readers_is_walked_to_its_end()
    {
        const int Chain = 70;
        var first = await AddMethodologiesAsync(Chain);
        await ExecuteAsync($"""
            WITH m AS (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS N FROM calc.Methodology WHERE Code LIKE N'{_tag}%')
            INSERT INTO calc.MethodologyDependency (FromMethodologyId, ToMethodologyId)
            SELECT b.Id, a.Id FROM m AS a JOIN m AS b ON b.N = a.N + 1 OR (a.N = {Chain} AND b.N = 1)
            """);

        var (readers, commands) = await ReadAsync(store => store.GetReaderClosureAsync([first], CancellationToken.None));

        Assert.Equal((Chain, 1), (readers.Count, commands));
    }

    [Fact]
    public async Task Every_table_an_output_is_bound_to_is_found()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var id = await AddMethodologiesAsync(1);
        await ExecuteAsync($"""
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            SELECT t.SheetDefId, CONCAT(N'{_tag}_', n.N), t.NameL10n, 1000 + n.N, t.LayoutKind, t.RowMode
              FROM cfg.TableDef AS t CROSS JOIN {Numbers(OverTheLimit)} WHERE t.Id = {doc.TableDefId};
            INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
            SELECT t.Id, {doc.ColumnDefIds[0]}, {id}, CONCAT(N'O', t.Id), CONCAT(NCHAR(123), NCHAR(125)), 1
              FROM cfg.TableDef AS t WHERE t.Code LIKE N'{_tag}%'
            """);

        var (found, commands) = await ReadAsync(store => store.GetBoundTableDefIdsAsync([id], CancellationToken.None));

        Assert.Equal((OverTheLimit, 1), (found.Count, commands));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>Every other methodology of this test reads the results of the given one.</summary>
    private Task ReadersOfAsync(int methodology) => ExecuteAsync($"""
        INSERT INTO calc.MethodologyDependency (FromMethodologyId, ToMethodologyId)
        SELECT m.Id, {methodology} FROM calc.Methodology AS m WHERE m.Code LIKE N'{_tag}%' AND m.Id <> {methodology}
        """);

    /// <summary>Methodologies with one retired version each (the store reads published and retired ones); the smallest id.</summary>
    private async Task<int> AddMethodologiesAsync(int count)
    {
        await ExecuteAsync($"""
            INSERT INTO calc.Methodology (Code, NameL10n)
            SELECT CONCAT(N'{_tag}_', n.N), CONCAT(NCHAR(123), N'"en":"m"', NCHAR(125)) FROM {Numbers(count)};
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, Engine)
            SELECT m.Id, N'1.0', 1, {(int)Domain.Enums.TemplateVersionStatus.Deprecated}, SYSUTCDATETIME(), 1, {(int)Domain.Enums.MethodologyEngine.Script}
              FROM calc.Methodology AS m WHERE m.Code LIKE N'{_tag}%'
            """);
        await using var db = sql.CreateContext();
        return await db.Methodologies.Where(m => m.Code.StartsWith(_tag)).MinAsync(m => m.Id);
    }

    private static string Numbers(int count) =>
        $"(SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n";

    private async Task ExecuteAsync(string text)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(120);
        await using var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
#pragma warning disable CA2100 // Text of this file, with a tag made here.
        command.CommandText = text;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private async Task<(T Result, int Commands)> ReadAsync<T>(Func<ScriptRuntimeStore, Task<T>> read)
    {
        var counter = new Counter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var result = await read(new ScriptRuntimeStore(db));
        return (result, counter.Commands);
    }

    private sealed class Counter : DbCommandInterceptor
    {
        public int Commands { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
