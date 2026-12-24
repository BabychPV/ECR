// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListSourceIssuesCostTests.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The price of the source issues in the document list for a whole year: commands, pages and processor time, beside the same list without
/// them. Every document has a current run and a saved check in each of the 12 months, so «N+» is decided for every one of them.
/// </summary>
/// <remarks>
/// The third project holds ten times as many documents as a page: whoever reads all runs of the project's month for each document is
/// cheap in the first two and red there. The sizes are ten times apart, not large: what has to be seen is growth. The projects are only read,
/// so both tests measure the same ones.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "doc-list-source-issue-kinds")]
public sealed class DocumentListSourceIssuesCostTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Year = SourceIssueWorld.March / 100;

    /// <summary>Projects of this run by the number of documents.</summary>
    private static readonly Dictionary<int, TestDocument> Projects = [];

    [Fact]
    public async Task Year_list_costs_the_same_per_document_whatever_the_page_and_the_project_hold()
    {
        var small = await MeasureAsync(documents: 20, page: 20);
        var page = await MeasureAsync(documents: 100, page: 100);
        var project = await MeasureAsync(documents: 1000, page: 100);
        var numbers = $"20 of 20: {small}\n100 of 100: {page}\n100 of 1000: {project}";
        output.WriteLine(numbers);

        Assert.True(small.With.Commands == page.With.Commands && page.With.Commands == project.With.Commands, numbers);
        Assert.True(page.Added / 100.0 <= small.Added / 20.0 * 1.1, numbers);
        Assert.True(project.Added <= page.Added * 1.1, numbers);
    }

    /// <summary>The counter «With issues» of the year reads every document of the project: it grows with them, but not faster.</summary>
    [Fact]
    public async Task Year_counter_costs_the_same_per_document_whatever_the_project_holds()
    {
        var small = await MeasureAsync(documents: 100, page: 0);
        var large = await MeasureAsync(documents: 1000, page: 0);
        var numbers = $"counter of 100: {small}\ncounter of 1000: {large}";
        output.WriteLine(numbers);

        Assert.True(small.With.Commands == large.With.Commands, numbers);
        Assert.True(large.Added / 1000.0 <= small.Added / 100.0 * 1.1, numbers);
    }

    /// <param name="documents">Documents of the project.</param>
    /// <param name="page">Documents of the page; 0 — the counter instead of the page.</param>
    private async Task<Pair> MeasureAsync(int documents, int page)
    {
        if (!Projects.TryGetValue(documents, out var land))
        {
            Projects[documents] = land = await ArrangeAsync(documents);
        }

        var without = await MeasureAsync(land.ProjectId, page, source: false);
        var with = await MeasureAsync(land.ProjectId, page, source: true);
        return new Pair(without, with);
    }

    /// <summary>The cheapest of several reads: the first ones also compile the plans and fill the caches.</summary>
    private async Task<Cost> MeasureAsync(int projectId, int page, bool source)
    {
        await using var statements = new StatementPages(sql.ConnectionString);
        await using var db = sql.CreateContext(statements);
        await db.Database.OpenConnectionAsync();
        await statements.WatchAsync(db);

        // The graph as in the product: its revision is not read again for every question.
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var window = TimeSpan.FromMinutes(30);
        var graph = new DependencyGraphProvider(
            db, memory, new RealFormulaEngine(), new MethodologyRegistryEdges(db), new CacheLifetimes(window, window, window));
        var mentions = new FormulaMentionCache();
        var store = source ? new DocumentStore(db, graph: graph, mentions: mentions) : new DocumentStore(db);
        Cost best = new(0, long.MaxValue, long.MaxValue, string.Empty);
        for (var run = 0; run < 4; run++)
        {
            var before = await SessionAsync(db);
            statements.Start();
            if (_fault && source)
            {
                await ReadAllRunsAsync(db, projectId, page == 0 ? await db.Documents.CountAsync(d => d.ProjectId == projectId) : page);
            }

            if (page == 0)
            {
                _ = await (source ? new DocumentListSummaryStore(db, graph: graph, mentions: mentions) : new DocumentListSummaryStore(db)).SummarizeYearAsync(
                    projectId, Year, [projectId], restrictions: null, currentUserId: null, CancellationToken.None);
                best = await BetterAsync(best);
                continue;
            }

            var items = (await store.ListAsync(
                projectId, new PeriodKeyFilter(null), new DocumentListFilter(null, null, Year: Year), new CursorRequest(page), [projectId],
                CancellationToken.None)).Items;
            best = await BetterAsync(best);

            Assert.Equal(page, items.Count);
            Assert.True(items.Count(i => i.IssuesAtLeast == true) >= (source ? page - 1 : 0), "the runs were not compared");

            async Task<Cost> BetterAsync(Cost known)
            {
                var (commands, dearest) = statements.Stop();
                var after = await SessionAsync(db);
                var cost = new Cost(commands, after.Reads - before.Reads, after.Cpu - before.Cpu, dearest);
                return cost.Reads < known.Reads ? cost : known;
            }
        }

        return best;
    }

    [Fact]
    public async Task FAULT_Year_list_costs_the_same_per_document_whatever_the_page_and_the_project_hold()
    {
        _fault = true;
        var small = await MeasureAsync(documents: 20, page: 20);
        var page = await MeasureAsync(documents: 100, page: 100);
        var project = await MeasureAsync(documents: 1000, page: 100);
        var numbers = $"20 of 20: {small}\n100 of 100: {page}\n100 of 1000: {project}";
        output.WriteLine(numbers);

        Assert.True(small.With.Commands == page.With.Commands && page.With.Commands == project.With.Commands, numbers);
        Assert.True(page.Added / 100.0 <= small.Added / 20.0 * 1.1, numbers);
        Assert.True(project.Added <= page.Added * 1.1, numbers);
    }

    [Fact]
    public async Task FAULT_Year_counter_costs_the_same_per_document_whatever_the_project_holds()
    {
        _fault = true;
        var small = await MeasureAsync(documents: 100, page: 0);
        var large = await MeasureAsync(documents: 1000, page: 0);
        var numbers = $"counter of 100: {small}\ncounter of 1000: {large}";
        output.WriteLine(numbers);

        Assert.True(small.With.Commands == large.With.Commands, numbers);
        Assert.True(large.Added / 1000.0 <= small.Added / 100.0 * 1.1, numbers);
    }

    private bool _fault;

    /// <summary>For each document all runs of the project in each month.</summary>
    private static Task<int> ReadAllRunsAsync(EcrDbContext db, int projectId, int documents)
        => db.Database.ExecuteSqlAsync($"""
            DECLARE @document int = 0, @month int, @last datetime2;
            WHILE @document < {documents}
            BEGIN
                SET @month = 1;
                WHILE @month <= 12
                BEGIN
                    SELECT @last = MAX(FinishedAt) FROM calc.CalculationRun
                     WHERE ProjectId = {projectId} AND PeriodKey = {Year * 100} + @month AND Status = {CalculationRun.CurrentStatus};
                    SET @month += 1;
                END;
                SET @document += 1;
            END;
            """);

    private static async Task<(long Reads, long Cpu)> SessionAsync(EcrDbContext db)
    {
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT logical_reads, cpu_time FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    /// <summary>A project with the given number of documents: the source document and its readers.</summary>
    private async Task<TestDocument> ArrangeAsync(int documents)
    {
        var land = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any)).Land;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in Enumerable.Range(1, 12))
        {
            await builder.AddPeriodAsync(land, PeriodKey.Create(Year, month));
        }

        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'MANY', FORMAT(n.i, N'0000'), N'_', d.Id), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
            FROM doc.Document d
            CROSS JOIN (SELECT TOP ({documents - 2}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b) n
            WHERE d.Id = {land.DocumentId};

            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, {CalculationRun.CurrentStatus}, d.CreatedAt, d.CreatedAt
            FROM doc.Document d JOIN doc.Period p ON p.ProjectId = d.ProjectId
            WHERE d.ProjectId = {land.ProjectId};

            INSERT wf.ValidationResult (DocumentId, PeriodKey, RunAt, ErrorCount, WarningCount, InfoCount, MessagesJson)
            SELECT d.Id, p.PeriodKey, d.CreatedAt, 0, 0, 0, N'[]'
            FROM doc.Document d JOIN doc.Period p ON p.ProjectId = d.ProjectId
            WHERE d.ProjectId = {land.ProjectId};

            UPDATE STATISTICS doc.Document; UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS wf.ValidationResult;
            """);
        return land;
    }

    private sealed record Pair(Cost Without, Cost With)
    {
        public long Added => With.Reads - Without.Reads;

        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"without sources {Without}; with {With}; added pages {Added}");
    }

    private sealed record Cost(int Commands, long Reads, long Cpu, string Dearest)
    {
        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"commands {Commands}, pages {Reads}, cpu {Cpu} ms [{Dearest}]");
    }

    /// <summary>Pages of each command of a session, read from another connection just before the next command starts.</summary>
    private sealed class StatementPages(string connectionString) : DbCommandInterceptor, IAsyncDisposable
    {
        private readonly SqlConnection _observer = new(connectionString);
        private readonly List<(string Text, long Pages)> _commands = [];
        private string? _current;
        private long _pages;
        private int _session;

        public async Task WatchAsync(EcrDbContext db)
        {
            await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT CAST(@@SPID AS int)";
            _session = (int)(await command.ExecuteScalarAsync())!;
            await _observer.OpenAsync();
        }

        public void Start()
        {
            _commands.Clear();
            _current = null;
            _pages = Pages();
        }

        public (int Commands, string Dearest) Stop()
        {
            Close();
            return (
                _commands.Count,
                string.Join("; ", _commands.OrderByDescending(c => c.Pages).Take(6)
                    .Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Pages}: {c.Text}"))));
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            Close();
            var text = string.Join(' ', command.CommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            _current = text.Length > 130 ? text[..130] : text;
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        public ValueTask DisposeAsync() => _observer.DisposeAsync();

        private void Close()
        {
            if (_current is null)
            {
                return;
            }

            var now = Pages();
            _commands.Add((_current, now - _pages));
            _pages = now;
            _current = null;
        }

        private long Pages()
        {
            using var command = _observer.CreateCommand();
            command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @session";
            command.Parameters.AddWithValue("@session", _session);
            return (long)command.ExecuteScalar()!;
        }
    }
}
