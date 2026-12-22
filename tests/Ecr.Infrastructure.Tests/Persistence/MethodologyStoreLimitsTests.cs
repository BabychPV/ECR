using System.Data.Common;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// What a calculation reads about its methodologies is read whole. The reads were cut at 10,000 rows (20,000 read fields)
/// without a word: a formula, a version or a reader that was cut changed the stored number or left it old.
/// </summary>
/// <remarks>One item more than the old limit, in one command. The rows carry a tag of their own and are deleted after.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-silent-read-limits")]
public sealed class MethodologyStoreLimitsTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const int OverTheLimit = 10_001;

    private readonly string _tag = "ML" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => ExecuteAsync($"""
        DELETE b FROM cfg.CalculationBinding AS b JOIN calc.Methodology AS m ON m.Id = b.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE f FROM calc.MethodologyReadField AS f JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
               JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE r FROM calc.MethodologyReadTable AS r JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
               JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE f FROM calc.MethodologyFormula AS f JOIN calc.MethodologyVersion AS v ON v.Id = f.MethodologyVersionId
               JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE t FROM calc.TestCase AS t JOIN calc.MethodologyVersion AS v ON v.Id = t.MethodologyVersionId
               JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE v FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId WHERE m.Code LIKE N'{_tag}%';
        DELETE FROM calc.Methodology WHERE Code LIKE N'{_tag}%';
        DELETE FROM cfg.ColumnDef WHERE Code LIKE N'{_tag}%';
        """);

    [Fact]
    public async Task Every_formula_of_a_version_is_read()
    {
        var (_, version) = await AddMethodologiesAsync(1);
        await ExecuteAsync($"""
            INSERT INTO calc.MethodologyFormula (MethodologyVersionId, Code, Expression, EvaluationOrder)
            SELECT {version}, CONCAT(N'F', n.N), N'1', n.N FROM {Numbers(OverTheLimit)}
            """);

        var (found, commands) = await ReadAsync(store => store.GetFormulasAsync(version, CancellationToken.None));

        Assert.Equal((OverTheLimit, "F10001", 1), (found.Count, found[^1].Code, commands));
    }

    [Fact]
    public async Task Every_read_field_of_the_versions_is_read()
    {
        const int Fields = 20_001;
        var (_, version) = await AddMethodologiesAsync(1);
        await ExecuteAsync($"""
            INSERT INTO calc.MethodologyReadField (MethodologyVersionId, FieldCode, OtherMonths)
            SELECT {version}, CONCAT(N'F', n.N), 0 FROM {Numbers(Fields)}
            """);

        var (found, commands) = await ReadAsync(store => store.GetReadFieldsOfVersionsAsync([version], CancellationToken.None));

        Assert.Equal((Fields, 1), (found.Select(f => f.FieldCode).Distinct().Count(), commands));
    }

    /// <summary>The publication counts a version as tested by these cases; the draft is edited and copied from the same rows.</summary>
    [Fact]
    public async Task Every_test_case_of_a_version_is_read()
    {
        var (_, version) = await AddMethodologiesAsync(1);
        await ExecuteAsync($"""
            INSERT INTO calc.TestCase (MethodologyVersionId, Code, InputJson, ExpectedJson)
            SELECT {version}, CONCAT(N'T', n.N), CONCAT(NCHAR(123), NCHAR(125)), CONCAT(NCHAR(123), NCHAR(125)) FROM {Numbers(OverTheLimit)}
            """);

        var (found, commands) = await ReadAsync(store => store.GetTestCasesAsync(version, CancellationToken.None));
        await using var db = sql.CreateContext();
        var edited = await new MethodologyDraftStore(db).GetTestCaseEntitiesAsync(version, CancellationToken.None);

        Assert.Equal((OverTheLimit, 1, OverTheLimit), (found.Count, commands, edited.Count));
    }

    [Fact]
    public async Task Every_methodology_bound_to_a_table_or_reading_it_is_found()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await AddMethodologiesAsync(OverTheLimit);
        await ExecuteAsync($"""
            INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
            SELECT {doc.TableDefId}, {doc.ColumnDefIds[0]}, m.Id, N'O', CONCAT(NCHAR(123), NCHAR(125)), 1
              FROM calc.Methodology AS m WHERE m.Code LIKE N'{_tag}%';
            INSERT INTO calc.MethodologyReadTable (MethodologyVersionId, TableCode)
            SELECT v.Id, N'{_tag}_T' FROM calc.MethodologyVersion AS v JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
             WHERE m.Code LIKE N'{_tag}%'
            """);

        var (one, oneCommands) = await ReadAsync(store => store.GetMethodologyIdsBoundToTableAsync(doc.TableDefId, CancellationToken.None));
        var (many, manyCommands) = await ReadAsync(store => store.GetMethodologyIdsBoundToTablesAsync([doc.TableDefId], CancellationToken.None));
        var (columns, columnCommands) = await ReadAsync(store => store.GetColumnBindingsOfTableAsync(doc.TableDefId, CancellationToken.None));
        var (readers, readerCommands) = await ReadAsync(store => store.GetMethodologyIdsReadingTablesAsync([$"{_tag}_T"], CancellationToken.None));

        Assert.Equal(
            (OverTheLimit, OverTheLimit, OverTheLimit, OverTheLimit),
            (one.Count, many.Count, columns.Count, readers.Count));
        Assert.Equal((1, 1, 1, 1), (oneCommands, manyCommands, columnCommands, readerCommands));
    }

    /// <summary>A version that is cut takes the results it calculated off the screen: the newest ones went first.</summary>
    [Fact]
    public async Task Every_version_of_a_bound_methodology_is_read()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var (methodology, _) = await AddMethodologiesAsync(1);
        await ExecuteAsync($"""
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, Engine)
            SELECT {methodology}, CONCAT(N'2.', n.N), 1, {(int)TemplateVersionStatus.Deprecated}, SYSUTCDATETIME(), 1, {(int)MethodologyEngine.Script}
              FROM {Numbers(OverTheLimit - 1)};
            INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
            VALUES ({doc.TableDefId}, {doc.ColumnDefIds[0]}, {methodology}, N'O', CONCAT(NCHAR(123), NCHAR(125)), 1)
            """);

        var (found, commands) = await ReadAsync(store => store.GetColumnResultBindingsAsync([doc.TableDefId], CancellationToken.None));

        Assert.Equal((OverTheLimit, 2), (Assert.Single(found).VersionIds.Count, commands));
    }

    /// <summary>The names offered in the expression editor: a year template has the same columns in many tables, each name once.</summary>
    [Fact]
    public async Task Every_argument_name_is_offered_once()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        var (methodology, version) = await AddMethodologiesAsync(1);
        var other = await builder.BuildAsync();
        await ExecuteAsync($"""
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
            SELECT c.TableDefId, CONCAT(N'{_tag}_', n.N), c.HeaderL10n, 1000 + n.N, c.DataType
              FROM cfg.ColumnDef AS c CROSS JOIN {Numbers(OverTheLimit)}
             WHERE c.Id IN ({doc.ColumnDefIds[0]}, {other.ColumnDefIds[0]});
            INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
            VALUES ({doc.TableDefId}, {doc.ColumnDefIds[0]}, {methodology}, N'O', CONCAT(NCHAR(123), NCHAR(125)), 1),
                   ({other.TableDefId}, {other.ColumnDefIds[0]}, {methodology}, N'O', CONCAT(NCHAR(123), NCHAR(125)), 1)
            """);

        var (found, _) = await ReadAsync(store => store.GetSymbolsAsync(version, CancellationToken.None));

        var names = found.Arguments.Select(a => a.Name).Where(n => n.StartsWith(_tag, StringComparison.Ordinal)).ToList();
        Assert.Equal((OverTheLimit, OverTheLimit), (names.Count, names.Distinct().Count()));
    }

    /// <summary>Methodologies with one retired version each; the smallest id and its version.</summary>
    private async Task<(int Methodology, int Version)> AddMethodologiesAsync(int count)
    {
        await ExecuteAsync($"""
            INSERT INTO calc.Methodology (Code, NameL10n)
            SELECT CONCAT(N'{_tag}_', n.N), CONCAT(NCHAR(123), N'"en":"m"', NCHAR(125)) FROM {Numbers(count)};
            INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, Engine)
            SELECT m.Id, N'1.0', 1, {(int)TemplateVersionStatus.Deprecated}, SYSUTCDATETIME(), 1, {(int)MethodologyEngine.Script}
              FROM calc.Methodology AS m WHERE m.Code LIKE N'{_tag}%'
            """);
        await using var db = sql.CreateContext();
        var id = await db.Methodologies.Where(m => m.Code.StartsWith(_tag)).MinAsync(m => m.Id);
        return (id, await db.MethodologyVersions.Where(v => v.MethodologyId == id).Select(v => v.Id).SingleAsync());
    }

    private static string Numbers(int count) =>
        $"(SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n";

    private async Task ExecuteAsync(string text)
    {
        await using var db = sql.CreateContext();
        await using var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
#pragma warning disable CA2100 // Text of this file, with a tag made here.
        command.CommandText = text;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private async Task<(T Result, int Commands)> ReadAsync<T>(Func<MethodologyStore, Task<T>> read)
    {
        var counter = new Counter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var result = await read(new MethodologyStore(db));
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
