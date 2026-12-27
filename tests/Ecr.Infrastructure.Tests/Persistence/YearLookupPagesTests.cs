// tests/Ecr.Infrastructure.Tests/Persistence/YearLookupPagesTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// G01-C9, G01-C10: five questions about one document - the source documents of a year, their last change, their approved parts, the
/// statuses of the rows of a month and of a year. The documents and the runs of other projects must not come into their price.
/// </summary>
/// <remarks>
/// Pages, not time: a loaded runner must not decide. Each question is asked twice and the second answer is measured, so the compilation of
/// the plan is not counted; the plans are made again for each size.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "G01")]
public sealed class YearLookupPagesTests(YearLookupWorld world, ITestOutputHelper output) : IClassFixture<YearLookupWorld>
{
    /// <summary>Seeks into larger indexes: a level more on some of them.</summary>
    private const long Slack = 40;

    /// <summary>
    /// The document itself, twelve months and the two gaps of the year, each a seek of three or four levels: about 51 pages, counted by hand on
    /// SQL Server 2019. The rows of such a document are not of the template and add nothing (75 pages when they were asked for).
    /// </summary>
    private const double PagesOfOneDocument = 70;

    [Theory]
    [InlineData(YearLookupWorld.SourceDocuments)]
    [InlineData(YearLookupWorld.LastChange)]
    [InlineData(YearLookupWorld.ApprovedParts)]
    [InlineData(YearLookupWorld.StatusesOfMonth)]
    [InlineData(YearLookupWorld.StatusesOfYear)]
    public void The_question_about_one_document_does_not_cost_more_with_documents_of_other_projects(string question)
    {
        var (few, many) = (world.Few[question], world.Many[question]);

        Assert.True(few > 0, "Nothing was measured.");
        Assert.True(
            many <= (few * 2) + Slack,
            $"{question}: {few} pages with {YearLookupWorld.FewDocuments} documents of another project, {many} with {YearLookupWorld.ManyDocuments}.");
    }

    /// <summary>The template is used in other projects too: their documents are not looked up one after the other.</summary>
    [Theory]
    [InlineData(YearLookupWorld.SourceDocuments)]
    [InlineData(YearLookupWorld.LastChange)]
    [InlineData(YearLookupWorld.ApprovedParts)]
    public void The_question_does_not_cost_more_with_documents_of_the_same_template_in_other_projects(string question)
    {
        var (without, with) = (world.Many[question], world.SameTemplate[question]);
        output.WriteLine($"{question}: {without} pages, {with} beside {YearLookupWorld.ManyDocuments} documents of the same template elsewhere.");

        Assert.True(without > 0, "Nothing was measured.");
        Assert.True(with <= (without * 2) + Slack, $"{question}: {without} pages, {with} beside documents of the same template in another project.");
    }

    /// <summary>
    /// The price that stays: each document of the project without a template of its own is looked up and asked for in every month of the year.
    /// The numbers are printed; the ceiling is for a document, so the price grows with the documents of the project and with nothing else.
    /// </summary>
    [Theory]
    [InlineData(YearLookupWorld.SourceDocuments)]
    [InlineData(YearLookupWorld.LastChange)]
    [InlineData(YearLookupWorld.ApprovedParts)]
    public void The_price_of_own_documents_without_a_template_has_a_ceiling(string question)
    {
        var (without, with) = (world.SameTemplate[question], world.OwnDocuments[question]);
        var each = (double)(with - without) / YearLookupWorld.OwnWithoutTemplate;
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{question}: {without} pages, {with} beside {YearLookupWorld.OwnWithoutTemplate} own documents without a template, {each:F1} for each."));

        Assert.True(with > without, "The documents of the project were not looked at: nothing was measured.");
        Assert.True(each <= PagesOfOneDocument, $"{question}: {each:F1} pages for each own document without a template.");
    }
}

/// <summary>One database of its own for the class: the pages of the questions at both sizes.</summary>
public sealed class YearLookupWorld : IAsyncLifetime
{
    /// <summary><see cref="SourceDocumentReader.SourceDocumentIdsAsync"/>.</summary>
    public const string SourceDocuments = "source documents of a year";

    /// <summary><see cref="SourceDocumentReader.LastChangedAtAsync"/>.</summary>
    public const string LastChange = "last change of the source documents";

    /// <summary><see cref="SourceDocumentReader.ApprovedPartsAsync"/>.</summary>
    public const string ApprovedParts = "approved parts of the source document";

    /// <summary><see cref="CalculationRowStatusStore.ReadCurrentAsync"/>.</summary>
    public const string StatusesOfMonth = "row statuses of a month";

    /// <summary><see cref="CalculationRowStatusStore.ReadYearAsync"/>.</summary>
    public const string StatusesOfYear = "row statuses of a year";

    /// <summary>Other documents at the first measurement.</summary>
    public const int FewDocuments = 10;

    /// <summary>Other documents at the second measurement.</summary>
    public const int ManyDocuments = 2_000;

    /// <summary>Documents of the project of the question that name no template.</summary>
    public const int OwnWithoutTemplate = 1_000;

    private const int Year = 2099;

    private const int Month = 3;

    private SqlServerFixture? _database;

    /// <summary>Pages with few other documents.</summary>
    internal IReadOnlyDictionary<string, long> Few { get; private set; } = new Dictionary<string, long>();

    /// <summary>Pages with many other documents.</summary>
    internal IReadOnlyDictionary<string, long> Many { get; private set; } = new Dictionary<string, long>();

    /// <summary>Pages with the same many others and as many documents of the same template in the other project.</summary>
    internal IReadOnlyDictionary<string, long> SameTemplate { get; private set; } = new Dictionary<string, long>();

    /// <summary>Pages with all of them and <see cref="OwnWithoutTemplate"/> documents of the project itself.</summary>
    internal IReadOnlyDictionary<string, long> OwnDocuments { get; private set; } = new Dictionary<string, long>();

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_yearlook");
        await _database.InitializeAsync();

        var builder = new TestDocumentBuilder(_database.ConnectionString);
        var period = (Year * 100) + Month;
        var asked = await builder.BuildAsync(period, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var now = DateTime.UtcNow;
        await ExecAsync($"UPDATE doc.Document SET TemplateId = {asked.TemplateId} WHERE Id = {asked.DocumentId}");
        await SourceIssueWorld.AddStateAsync(_database, asked.DocumentId, asked.SheetDefId, period, now, now);
        string code;
        await using (var db = _database.CreateContext())
        {
            var run = new CalculationRun(asked.ProjectId, period, triggeredByUserId: null, now, asked.DocumentId);
            run.Complete("Succeeded", now, "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            code = await db.Templates.Where(t => t.Id == asked.TemplateId).Select(t => t.Code).SingleAsync();
        }

        var others = await builder.BuildAsync(period);
        var tables = new List<int> { others.TableDefId };
        for (var i = 1; i < 5; i++)
        {
            tables.Add((await builder.AddTableAsync(others, TableLayoutKind.PerPeriodInstance, 0)).TableDefId);
        }

        async Task<Dictionary<string, long>> MeasureAsync() => new(StringComparer.Ordinal)
        {
            [SourceDocuments] = await PagesAsync(async db =>
                Assert.Equal([asked.DocumentId], (await Sources(db).SourceDocumentIdsAsync(asked.ProjectId, code, Year, CancellationToken.None))!)),
            [LastChange] = await PagesAsync(async db =>
                Assert.NotNull(await Sources(db).LastChangedAtAsync(asked.ProjectId, code, Year, CancellationToken.None))),
            [ApprovedParts] = await PagesAsync(async db =>
                Assert.Contains(await Sources(db).ApprovedPartsAsync(asked.ProjectId, code, Year, CancellationToken.None), p => p.Month == Month)),
            [StatusesOfMonth] = await PagesAsync(async db =>
                Assert.Empty(await new CalculationRowStatusStore(db).ReadCurrentAsync(
                    asked.DocumentId, period, asked.TableInstanceId, null, CancellationToken.None))),
            [StatusesOfYear] = await PagesAsync(async db =>
                Assert.Empty(await new CalculationRowStatusStore(db).ReadYearAsync(asked.DocumentId, Year, CancellationToken.None))),
        };

        await AddOthersAsync(others, tables, 0, FewDocuments);
        Few = await MeasureAsync();
        await AddOthersAsync(others, tables, FewDocuments, 990);
        await AddOthersAsync(others, tables, 1_000, ManyDocuments - 1_000);
        Many = await MeasureAsync();

        // Documents alone: only the question which documents are its own is asked here, their months are asked for later.
        await AddDocumentsAsync(others, "SAME", 0, ManyDocuments, others.ProjectId, asked.TemplateId);
        await ExecAsync("UPDATE STATISTICS doc.Document;");
        SameTemplate = await MeasureAsync();

        // Their tables are of another template, so the answers stay the same and only the price changes.
        await AddDocumentsAsync(others, "OWN", 0, OwnWithoutTemplate, asked.ProjectId, templateId: null);
        for (var month = 1; month <= 12; month++)
        {
            await ExecAsync(
                $"""
                 INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                 SELECT {(Year * 100) + month}, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, {others.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM doc.Document AS d
                  WHERE d.ProjectId = {asked.ProjectId} AND d.BusinessKey LIKE N'OWN%';
                 CHECKPOINT;
                 """);
        }

        await ExecAsync("UPDATE STATISTICS doc.Document; UPDATE STATISTICS doc.TableInstance;");
        Assert.Equal(
            OwnWithoutTemplate,
            await ScalarAsync($"SELECT COUNT_BIG(*) FROM doc.Document WHERE ProjectId = {asked.ProjectId} AND TemplateId IS NULL"));
        OwnDocuments = await MeasureAsync();
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    private static SourceDocumentReader Sources(EcrDbContext db) => new(db, Substitute.For<ICalculationResultStore>());

    /// <summary>Pages of the second of two equal questions, with plans made for the present size.</summary>
    private async Task<long> PagesAsync(Func<EcrDbContext, Task> ask)
    {
        await ExecAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        var cost = new StatementCost();
        await using var db = cost.Context(_database!.ConnectionString);
        await ask(db);
        var before = cost.Reads;
        await ask(db);
        return cost.Reads - before;
    }

    /// <summary>
    /// Documents of another project and another template, five tables in twelve months and a current run of each month. A portion is one
    /// month of at most 1,000 documents with a checkpoint, so the log of the test database does not grow over its ceiling.
    /// </summary>
    private async Task AddOthersAsync(TestDocument others, List<int> tables, int from, int count)
    {
        var portion = $"d.ProjectId = {others.ProjectId} AND d.BusinessKey > N'OTHER{from:D5}' AND d.BusinessKey <= N'OTHER{from + count:D5}'";
        await AddDocumentsAsync(others, "OTHER", from, count, others.ProjectId, others.TemplateId);
        for (var month = 1; month <= 12; month++)
        {
            var period = (Year * 100) + month;
            await ExecAsync(
                $"""
                 INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                 SELECT {period}, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM doc.Document AS d CROSS JOIN cfg.TableDef AS t
                  WHERE {portion} AND t.Id IN ({string.Join(',', tables)});
                 INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                 SELECT d.ProjectId, {period}, d.Id, N'{CalculationRun.CurrentStatus}', SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM doc.Document AS d
                  WHERE {portion};
                 CHECKPOINT;
                 """);
        }

        await ExecAsync("UPDATE STATISTICS doc.Document; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS calc.CalculationRun;");
        var filled = await ScalarAsync(
            $"SELECT COUNT_BIG(*) FROM calc.CalculationRun WHERE ProjectId = {others.ProjectId} AND Status = N'{CalculationRun.CurrentStatus}'");
        Assert.Equal((from + count) * 12L, filled);
    }

    /// <summary>Documents with the keys <paramref name="prefix"/> and a number, made from the first one of the other project.</summary>
    private Task AddDocumentsAsync(TestDocument like, string prefix, int from, int count, int projectId, int? templateId)
        => ExecAsync(
            $"""
             INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT {projectId}, CONCAT(N'{prefix}', FORMAT(n.i + {from}, N'00000')), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId,
                    {templateId?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}
               FROM doc.Document AS d
              CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                            FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              WHERE d.Id = {like.DocumentId};
             """);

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
}
