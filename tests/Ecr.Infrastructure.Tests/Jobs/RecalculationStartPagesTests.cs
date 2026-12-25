// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationStartPagesTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The two look-ups every recalculation starts with: which document is the source of the year, and which run of the document is the
/// current one of the month. Both are about one document, so their price must not depend on the documents of other projects.
/// </summary>
/// <remarks>
/// Pages, not time: a loaded runner must not decide. The statements are taken from the product as it sends them (text and parameters)
/// and run again with <c>STATISTICS IO</c>, with 10 and with 1,000 other documents (12,000 current runs) in another project of
/// another template. The same run look-up of the year press (<c>SourceWatermarksAsync</c>) has a statement of its own; its text is checked
/// in <c>YearPressSkipsUnchangedMonthsTests.RunLookup.cs</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RecalculationStartPagesTests(RecalculationStartWorld world) : IClassFixture<RecalculationStartWorld>
{
    /// <summary>A month look-up that goes by key: an index may get one level more on each of its few seeks, nothing else.</summary>
    private const long RunSlack = 16;

    /// <summary>The year look-up: 12 months, each with its own seeks.</summary>
    private const long SourceSlack = 30;

    /// <summary>Red before the fix: every instance of the year in the whole database is read to find the source document.</summary>
    [Fact]
    public void The_source_document_of_the_year_does_not_cost_more_with_documents_of_other_projects()
    {
        var (small, large) = (world.Few.Sources, world.Many.Sources);

        Assert.True(small.Count > 0, $"The statement read no page of TableInstance: {small}.");
        Assert.True(
            large.Count <= (small.Count * 2) + SourceSlack,
            $"Pages of TableInstance to find the source documents of one year: {small.Count} with {RecalculationStartWorld.FewDocuments} "
            + $"other documents, {large.Count} with {RecalculationStartWorld.ManyDocuments}. They belong to another project and another "
            + $"template ({small} -> {large}).");
    }

    /// <summary>Red before the fix: the question has the document and the month, but not the project the index of current runs begins with.</summary>
    [Fact]
    public void The_previous_run_of_a_month_does_not_cost_more_with_runs_of_other_projects()
    {
        var (small, large) = (world.Few.PreviousRun, world.Many.PreviousRun);

        Assert.True(small.Count > 0, $"The statement read no page of CalculationRun: {small}.");
        Assert.True(
            large.Count <= small.Count + RunSlack,
            $"Pages of CalculationRun to find the previous run of one document and one month: {small.Count} with "
            + $"{RecalculationStartWorld.FewDocuments * 12} other current runs, {large.Count} with {RecalculationStartWorld.ManyDocuments * 12} "
            + $"({small} -> {large}).");
    }

    /// <summary>
    /// Control, green today: the same two questions asked by key in the same database do not grow, so the growth above is of the
    /// statements and not of the measurement.
    /// </summary>
    [Fact]
    public void The_same_questions_asked_by_key_do_not_grow()
    {
        Assert.True(world.Few.ChosenByKey.Count > 0, $"The control read no page of TableInstance: {world.Few.ChosenByKey}.");
        Assert.True(
            world.Many.ChosenByKey.Count <= (world.Few.ChosenByKey.Count * 2) + SourceSlack,
            $"The choice of the source document by key: {world.Few.ChosenByKey} -> {world.Many.ChosenByKey}.");
        Assert.True(world.Few.RunWithProject.Count > 0, $"The control read no page of CalculationRun: {world.Few.RunWithProject}.");
        Assert.True(
            world.Many.RunWithProject.Count <= world.Few.RunWithProject.Count + RunSlack,
            $"The previous run asked with its project: {world.Few.RunWithProject} -> {world.Many.RunWithProject}.");
    }
}

/// <summary>One database of its own for the class: the statements of the product, and their pages at both sizes.</summary>
public sealed class RecalculationStartWorld : IAsyncLifetime
{
    /// <summary>Other documents at the first measurement.</summary>
    public const int FewDocuments = 10;

    /// <summary>Other documents at the second measurement.</summary>
    public const int ManyDocuments = 1_000;

    private const int Year = 2099;

    private SqlServerFixture? _database;

    /// <summary>Pages with few other documents.</summary>
    internal Measured Few { get; private set; } = null!;

    /// <summary>Pages with many other documents.</summary>
    internal Measured Many { get; private set; } = null!;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_recstart");
        await _database.InitializeAsync();

        var issue = await SourceIssueWorld.ArrangeAsync(_database, DocumentSourceState.Any);
        var builder = new TestDocumentBuilder(_database.ConnectionString);
        var calculated = await builder.BuildAsync();
        var others = await builder.BuildAsync(periodKey: SourceIssueWorld.March);
        var tables = new List<int> { others.TableDefId };
        for (var i = 1; i < 5; i++)
        {
            tables.Add((await builder.AddTableAsync(others, TableLayoutKind.PerPeriodInstance, 0)).TableDefId);
        }

        var sources = await SourceStatementAsync(issue);
        var chosen = await ChosenStatementAsync(issue);
        var previousRun = await PreviousRunStatementAsync(calculated);
        var runWithProject = new Statement(
            """
            SELECT TOP (1) r.Id, r.InputsCellChangeWatermark, r.SourceStateJson, r.StartedAt, r.ModulesProfileJson
              FROM calc.CalculationRun AS r
             WHERE r.ProjectId = @project AND r.DocumentId = @document AND r.PeriodKey = @period AND r.Status = N'Current'
            """,
            [
                new SqlParameter("@project", calculated.ProjectId),
                new SqlParameter("@document", calculated.DocumentId),
                new SqlParameter("@period", calculated.PeriodKey.Value),
            ]);

        // The month is calculated for the first time: a current run would end the TOP (1) wherever the scan happens to meet it.
        await ExecAsync($"UPDATE calc.CalculationRun SET Status = N'Failed' WHERE DocumentId = {calculated.DocumentId}");

        async Task<Measured> MeasureAsync() => new(
            await PagesAsync(sources, "TableInstance"),
            await PagesAsync(previousRun, "CalculationRun"),
            await PagesAsync(chosen, "TableInstance"),
            await PagesAsync(runWithProject, "CalculationRun"));

        await AddOthersAsync(others, tables, 0, FewDocuments);
        Few = await MeasureAsync();
        await AddOthersAsync(others, tables, FewDocuments, ManyDocuments - FewDocuments);
        Many = await MeasureAsync();
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    /// <summary>The state of the sources a run records at its start (<c>ResolveSourcesAsync</c>).</summary>
    private async Task<Statement> SourceStatementAsync(SourceIssueWorld.World issue)
    {
        var recorder = new Recorder();
        await using var db = _database!.CreateContext(recorder);
        DocumentSourceIssues.ClearStateCache();
        _ = await new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db))
            .SourceStatesJsonAsync(issue.Land.DocumentId, [Year], CancellationToken.None);
        return recorder.Single(_ => true, "[TableInstance]", "[ExcludeFromSources]");
    }

    /// <summary>The choice of the source document that already goes by key.</summary>
    private async Task<Statement> ChosenStatementAsync(SourceIssueWorld.World issue)
    {
        var recorder = new Recorder();
        await using var db = _database!.CreateContext(recorder);
        var tables = (await SourceLinks.TableIdsByTemplateAsync(db, [issue.SourceTemplateId], CancellationToken.None))[issue.SourceTemplateId];
        var found = await new DocumentSourceStore(db, DependencyGraphTestKit.Provider(db))
            .ChosenSourceDocumentAsync(tables, Year, CancellationToken.None, issue.Source.ProjectId);
        Assert.Equal(issue.Source.DocumentId, found?.DocumentId);
        return recorder.Single(_ => true, "latest.WorkflowMode", "UQ_TableInstance");
    }

    /// <summary>The recalculation job itself, over one document and one month.</summary>
    private async Task<Statement> PreviousRunStatementAsync(TestDocument document)
    {
        var recorder = new Recorder();
        await using var db = _database!.CreateContext(recorder);
        var job = new RecalculationJob(db, new SilentRunner(), RunHandler(), Formulas(), new TestClock(DateTime.UtcNow));
        await job.ExecuteAsync(
            new RecalculationRequest(document.ProjectId, document.DocumentId, document.PeriodKey.Value, TriggeredByUserId: null),
            new SilentProgress(),
            CancellationToken.None);
        // A read of the whole run row has the text of the failure too; the question about the previous run does not.
        return recorder.Single(
            s => !s.Contains("[ErrorMessage]", StringComparison.Ordinal),
            "SELECT TOP(1)", "[CalculationRun]", "[InputsCellChangeWatermark]", "[SourceStateJson]", "[ModulesProfileJson]");
    }

    /// <summary>
    /// Documents of another project and another template, five tables in twelve months and a current run of each month. A portion is one
    /// month (at most 5,000 instances and 1,000 runs) with a checkpoint, so the log of the test database does not grow over its ceiling.
    /// </summary>
    private async Task AddOthersAsync(TestDocument others, List<int> tables, int from, int count)
    {
        await ExecAsync(
            $"""
             INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT d.ProjectId, CONCAT(N'OTHER', FORMAT(n.i + {from}, N'00000')), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId,
                    {others.TemplateId}
               FROM doc.Document AS d
              CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                            FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              WHERE d.Id = {others.DocumentId};
             """);
        for (var month = 1; month <= 12; month++)
        {
            var period = (Year * 100) + month;
            await ExecAsync(
                $"""
                 INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                 SELECT {period}, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM doc.Document AS d CROSS JOIN cfg.TableDef AS t
                  WHERE d.ProjectId = {others.ProjectId} AND d.BusinessKey > N'OTHER{from:D5}' AND d.BusinessKey <= N'OTHER{from + count:D5}'
                    AND t.Id IN ({string.Join(',', tables)});
                 INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                 SELECT d.ProjectId, {period}, d.Id, N'{CalculationRun.CurrentStatus}', SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM doc.Document AS d
                  WHERE d.ProjectId = {others.ProjectId} AND d.BusinessKey > N'OTHER{from:D5}' AND d.BusinessKey <= N'OTHER{from + count:D5}';
                 CHECKPOINT;
                 """);
        }

        await ExecAsync("UPDATE STATISTICS doc.Document; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS calc.CalculationRun;");
        var filled = await ScalarAsync($"SELECT COUNT_BIG(*) FROM calc.CalculationRun WHERE ProjectId = {others.ProjectId} AND Status = N'{CalculationRun.CurrentStatus}'");
        Assert.Equal((from + count) * 12L, filled);
    }

    /// <summary>Pages of one table as STATISTICS IO counts them, with a plan compiled for the present size.</summary>
    private async Task<Pages> PagesAsync(Statement statement, string table)
    {
        await ExecAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET LANGUAGE us_english; SET STATISTICS IO ON;";
            await on.ExecuteNonQueryAsync();
        }

        messages.Clear();
        await using var command = connection.CreateCommand();
        command.CommandText = statement.Text;
        command.CommandTimeout = 300;
        foreach (var parameter in statement.Parameters)
        {
            command.Parameters.Add(((ICloneable)parameter).Clone());
        }

        await command.ExecuteNonQueryAsync(); // the messages come only without a reader

        var tables = Regex.Matches(string.Join('\n', messages), @"Table '(?<t>[^']+)'\. Scan count \d+, logical reads (?<n>\d+)");
        Assert.NotEmpty(tables);
        return new Pages(
            tables.Where(t => t.Groups["t"].Value == table).Sum(t => long.Parse(t.Groups["n"].Value, CultureInfo.InvariantCulture)),
            string.Join(", ", tables.Select(t => $"{t.Groups["t"].Value} {t.Groups["n"].Value}")));
    }

    private async Task ExecAsync(string text)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static RunCalculationHandler RunHandler()
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            Substitute.For<ICalculationResultStore>(),
            Substitute.For<IBackgroundJobScheduler>(),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            new TestClock(DateTime.UtcNow));

    /// <summary>The template formulas over a document without instances: only the statements around them matter here.</summary>
    private static RecalculationService Formulas()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));
        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            headers,
            Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<ISheetEditGate>());
    }

    /// <summary>Pages at one size of the database.</summary>
    /// <param name="Sources">The source documents of a year, as a run asks for them.</param>
    /// <param name="PreviousRun">The previous run of a month, as the job asks for it.</param>
    /// <param name="ChosenByKey">Control: the source document chosen by key.</param>
    /// <param name="RunWithProject">Control: the previous run asked with its project.</param>
    internal sealed record Measured(Pages Sources, Pages PreviousRun, Pages ChosenByKey, Pages RunWithProject);

    /// <summary>Pages of the asked table, and all tables of the statement for the message.</summary>
    /// <param name="Count">Pages.</param>
    /// <param name="Text">Table by table.</param>
    internal sealed record Pages(long Count, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record Statement(string Text, IReadOnlyList<DbParameter> Parameters);

    /// <summary>Every statement of the context with its parameters.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        private readonly List<Statement> _statements = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (_statements)
            {
                _statements.Add(new Statement(
                    command.CommandText,
                    [.. command.Parameters.Cast<DbParameter>().Select(p => (DbParameter)((ICloneable)p).Clone())]));
            }

            return ValueTask.FromResult(result);
        }

        /// <summary>The one statement with all these parts; a change of the product that renames them must be seen, not skipped.</summary>
        public Statement Single(Func<string, bool> also, params string[] parts)
        {
            var found = _statements
                .Where(s => also(s.Text) && parts.All(p => s.Text.Contains(p, StringComparison.Ordinal)))
                .DistinctBy(s => s.Text)
                .ToList();
            Assert.True(found.Count == 1, $"{found.Count} statements with {string.Join(", ", parts)} among {_statements.Count}.");
            return found[0];
        }
    }

    private sealed class SilentRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private sealed class SilentProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
