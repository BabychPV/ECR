// tests/Ecr.Infrastructure.Tests/Persistence/RecalcQueryHintTests.cs
using System.Data.Common;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>PR4 (W1): which commands get the recalculation MAXDOP hint.</summary>
/// <remarks>
/// MUTATIONS: drop the <c>';'</c> check in <c>IsCandidate</c> — the batch row is red; drop <c>RecalcQueryScope.Active</c>
/// in <c>ReaderExecutingAsync</c> — <c>Поза_перерахунком_підказки_немає</c> is red.
/// </remarks>
public sealed class RecalcQueryHintInterceptorTests
{
    [Theory]
    [InlineData("SELECT [t].[Id] FROM [cfg].[TableDef] AS [t]", true)]
    [InlineData("-- tag one\n-- tag two\n\nSELECT [t].[Id] FROM [cfg].[TableDef] AS [t]", true)]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM x", true)]
    [InlineData("SET NOCOUNT ON; SELECT 1", false)]                       // a batch: OPTION would bind only to its tail
    [InlineData("SELECT [a] FROM [t]; UPDATE [t] SET [a] = 1", false)]  // a batch starting with SELECT
    [InlineData("INSERT INTO [t] ([a]) OUTPUT INSERTED.[Id] VALUES (@p0)", false)]
    [InlineData("SELECT 1 OPTION (RECOMPILE)", false)]
    [InlineData("SELECT [a] FROM [t]\nIF @@ROWCOUNT = 0 SELECT 2", false)]    // #1358 review: control flow without ';'
    [InlineData("SELECT [a] FROM [t]\nEXEC [dbo].[p]", false)]
    [InlineData("SELECT 1\nBEGIN SELECT 2 END", false)]
    [InlineData("SELECT CASE WHEN [a] = 1 THEN 1 ELSE 0 END AS [x] FROM [t]", true)]   // #1359 review: CASE ... END keeps the hint
    [InlineData("SELECT CASE\n    WHEN [a] = 1 THEN 1\nEND AS [x]\nFROM [t]", true)]
    [InlineData("SELECT [m].[End], [m].[If] FROM [t] AS [m]", true)]        // bracketed column names are not keywords
    [InlineData("SELECT 1 OPTION(MAXDOP 1)", false)]
    public void Підказка_лише_для_одного_запиту_вибірки(string text, bool candidate)
    {
        Assert.Equal(candidate, RecalcQueryHintInterceptor.IsCandidate(text));
        Assert.Equal(
            candidate ? text + "\nOPTION (MAXDOP 2)" : text,
            RecalcQueryHintInterceptor.Apply(text, 2));
    }

    [Fact]
    public void Без_ефективного_значення_текст_незмінний()
    {
        Assert.Equal("SELECT 1", RecalcQueryHintInterceptor.Apply("SELECT 1", null));
        Assert.Equal("SELECT 1", RecalcQueryHintInterceptor.Apply("SELECT 1", 0));
    }

    [Fact]
    public void Типове_значення_в_коді_дорівнює_appsettings()
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppSettingsPath()));
        var shipped = json.RootElement.GetProperty("Jobs").GetProperty("Recalculation").GetProperty("QueryMaxDop").GetInt32();

        Assert.Equal(RecalcQueryHintInterceptor.DefaultMaxDop, shipped);
    }

    private static string AppSettingsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Ecr.Api", "appsettings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("src/Ecr.Api/appsettings.json not found above the test output folder.");
    }
}

/// <summary>PR4 (W1) on a real SQL Server: the hint is valid T-SQL for EF queries and applies only inside the scope.</summary>
[Collection("SqlServer")]
public sealed class RecalcQueryHintSqlTests(SqlServerFixture sql)
{
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private EcrDbContext Context(Recorder recorder) => new(
        new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(new RecalcQueryHintInterceptor(1), recorder)
            .Options);

    private static Task<List<Domain.Entities.Configuration.TableDef>> ReadAsync(EcrDbContext db)
        => db.TableDefs.AsNoTracking().AsSplitQuery().Include(t => t.Columns)
            .OrderBy(t => t.Id).Take(5).ToListAsync(CancellationToken.None);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task У_перерахунку_кожен_запит_вибірки_несе_MAXDOP_і_виконується()
    {
        await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var server = await StaleMapQueryHintInterceptor.ReadServerDopAsync(connection, null, CancellationToken.None);
        var expected = $"OPTION (MAXDOP {StaleMapQueryHintInterceptor.EffectiveMaxDop(1, server)})";

        var recorder = new Recorder();
        await using var db = Context(recorder);
        using (RecalcQueryScope.Enter())
        {
            Assert.NotEmpty(await ReadAsync(db));
        }

        Assert.True(recorder.Texts.Count >= 2, "split query: tables and columns");
        Assert.All(recorder.Texts, t => Assert.EndsWith(expected, t, StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Поза_перерахунком_підказки_немає()
    {
        await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var recorder = new Recorder();
        await using var db = Context(recorder);

        Assert.NotEmpty(await ReadAsync(db));
        Assert.NotEmpty(recorder.Texts);
        Assert.All(recorder.Texts, t => Assert.DoesNotContain("MAXDOP", t, StringComparison.Ordinal));
        Assert.False(RecalcQueryScope.Active);
    }
}
