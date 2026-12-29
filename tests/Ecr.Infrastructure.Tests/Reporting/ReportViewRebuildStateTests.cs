// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewRebuildStateTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F336: while the report views of a template are built again (publication, move, the run at the start), the data sets that read them say so, and after
/// a rebuild that did not finish they do not say "Current" either. The answer comes from the queue: <c>rpt.fn_ReportViewRebuilds</c>. Own database.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F336")]
public sealed class ReportViewRebuildStateTests(ITestOutputHelper output) : IAsyncLifetime
{
    /// <summary>The number of a <see cref="SqlException"/> when the client has waited long enough.</summary>
    private const int TimedOut = -2;

    private const string Older = "{\"k\":\"jobs.reportViews.older\"}";

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rvb");
    private int _templateId;
    private int _tableDefId;
    private string _template = string.Empty;

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1);
        await using var db = _sql.CreateContext();
        _tableDefId = doc.TableDefId;
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {doc.TemplateVersionId}");
        _templateId = await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId).Select(v => v.TemplateId).SingleAsync();
        _template = await db.Templates.Where(t => t.Id == _templateId).Select(t => t.Code).SingleAsync();

        var store = new ReportDatasetStore(db);
        var source = new DatasetSourceSpec(
            "s", _template, "S", "T", ReportDatasetSourceShape.Wide, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec> { ["Note"] = new(ReportDatasetMapKind.Constant, Value: "n") });
        var id = await store.CreateAsync(
            new ReportDatasetSpec(
                ReportDatasetSpec.CurrentSchema, "Behind", new Dictionary<string, string> { ["en"] = "Behind" }, null, null,
                [new DatasetColumnSpec("Note", ReportDatasetColumnKind.Text)], [source]),
            DateTime.UtcNow,
            default);
        var draft = await store.GetDraftAsync(id!.Value, default);
        Assert.NotNull(await store.PublishDraftAsync(id.Value, draft!.RowVersion, 1, "test", DateTime.UtcNow, default));
        await db.Database.ExecuteSqlRawAsync("CREATE VIEW rpt.ds_Behind AS\n-- ECR report dataset Behind, revision 1.\nSELECT 1 AS Note");
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    /// <summary>
    /// One run: whose views (mine, all, other), its state, how many minutes ago it ended or gave its last sign, and what it said last. "lost" - running,
    /// but its lease ran out: the process was killed. "memory" - the queue in memory, which has no lease.
    /// </summary>
    [Theory]
    [InlineData("", "Current")]
    [InlineData("mine Queued 1", "Rebuilding")]
    [InlineData("mine Running 1", "Rebuilding")]
    [InlineData("all Queued 1", "Rebuilding")]
    [InlineData("all Running 1", "Rebuilding")]
    [InlineData("other Running 1", "Current")]
    [InlineData("other Failed 1", "Current")]
    [InlineData("mine Running 1 older", "Current")]
    [InlineData("all Running 1 older", "Current")]
    [InlineData("mine Queued 1 older", "Rebuilding")]
    [InlineData("mine lost 1", "RebuildFailed")]
    [InlineData("mine Failed 1", "RebuildFailed")]
    [InlineData("all Cancelled 1", "RebuildFailed")]
    [InlineData("mine Failed 1 older", "Current")]
    [InlineData("mine Failed 9;mine Succeeded 1", "Current")]
    [InlineData("mine Failed 9;all Succeeded 1", "Current")]
    [InlineData("mine Failed 9;all Running 1 older", "Current")]
    [InlineData("mine Succeeded 9;mine Failed 1", "RebuildFailed")]
    [InlineData("mine Failed 9;mine Running 1", "Rebuilding")]
    [InlineData("mine memory 1", "Rebuilding")]
    [InlineData("mine memory 9", "RebuildFailed")]
    public async Task The_state_follows_the_runs_of_the_queue(string runs, string expected)
    {
        foreach (var run in runs.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            await AddAsync(run);
        }

        await AssertStateAsync(expected);
    }

    /// <summary>
    /// The page shows "since hh:mm" in the time of the reader: the moment of the queue leaves the server unchanged and marked as UTC. Without the mark
    /// the browser would take it for local time.
    /// </summary>
    [Theory]
    [InlineData("Queued")]
    [InlineData("Failed")]
    public async Task The_moment_leaves_the_server_as_utc(string state)
    {
        await AddAsync($"mine {state} 1");
        await using var db = _sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE itg.JobProgress SET StartedAt = '2026-12-28T09:30:00', UpdatedAt = '2026-12-28T09:30:00'");

        var item = Assert.Single(await new ReportDatasetStore(db).ListAsync(null, false, default));

        Assert.Equal("\"2026-12-28T09:30:00Z\"", JsonSerializer.Serialize(state == "Queued" ? item.ViewsRebuildingSince : item.ViewsRebuildFailedAt));
        var read = Assert.Single(await new ReportDatasetStore(db).ViewRebuildsAsync(default));
        Assert.Equal("\"2026-12-28T09:30:00Z\"", JsonSerializer.Serialize(state == "Queued" ? read.RebuildingSince : read.FailedAt));
    }

    /// <summary>The run over all templates went on past one that cannot be made: only that one is behind, and its marks say so.</summary>
    [Fact]
    public async Task A_template_the_run_over_all_could_not_make_is_behind()
    {
        await AddAsync("all Failed 1 older");
        await AssertStateAsync("Current");

        await using (var db = _sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO rpt.ViewFingerprint (Kind, Id, Fingerprint, ViewsSig) VALUES ('T', {_tableDefId}, 'x', 'x')");
        }

        await AssertStateAsync("RebuildFailed");
        await AddAsync("mine Running 0");
        await AssertStateAsync("Rebuilding");
    }

    /// <summary>The page is opened by many: ten thousand finished jobs of other kinds do not make its question longer.</summary>
    [Fact]
    public async Task Finished_jobs_of_other_kinds_are_not_read()
    {
        await AddAsync("mine Failed 9");
        await AddAsync("mine Running 1");
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var (few, _) = await PagesOf.SmallestAsync(db, () => store.ViewRebuildsAsync(default));

        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO itg.JobProgress (JobId, JobCode, [Percent], [State], StartedAt, UpdatedAt, HeartbeatAt, Lane, AvailableAt, TargetKey, Payload)
            SELECT TOP (12000) CONCAT(CASE n.No % 3 WHEN 0 THEN N'IRecalculationJob-' WHEN 1 THEN N'IFormulaRecalculationJob-' ELSE N'ISourceRefreshJob-' END,
                                      REPLACE(CAST(NEWID() AS nvarchar(36)), N'-', N'')),
                   N'Other', 100, N'Succeeded', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), 'recalc', SYSUTCDATETIME(), CONCAT(N'Other~', n.No), REPLICATE(N'x', 200)
              FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS No FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
            UPDATE STATISTICS itg.JobProgress;
            """);
        var (many, answer) = await PagesOf.SmallestAsync(db, () => store.ViewRebuildsAsync(default));

        output.WriteLine(FormattableString.Invariant($"REBUILD-STATE pages: {few} with 2 jobs, {many} with 12,002"));
        Assert.NotNull(Assert.Single(answer).RebuildingSince);
        Assert.True(many <= few + 12, FormattableString.Invariant($"{few} pages with 2 jobs, {many} with 12,002"));
        Assert.True(many <= 60, FormattableString.Invariant($"{many} pages"));
    }

    /// <summary>What reports read comes first: at the call between the two the stable views are done and no view of a version is.</summary>
    [Fact]
    public async Task The_run_over_all_makes_the_stable_views_before_those_of_the_versions()
    {
        await using var db = _sql.CreateContext();
        var between = new List<string>();

        await new ReportViewGenerator(db).GenerateAllAsync(onlyIfChanged: true, async everyTemplateTried =>
        {
            await using var other = _sql.CreateContext();
            between.Add($"{everyTemplateTried} {await KindsAsync(other)}");
        }, default);

        Assert.Equal(["True S"], between);
        Assert.Equal("S,V", await KindsAsync(db));
    }

    private static async Task<string> KindsAsync(EcrDbContext db)
        => string.Join(',', await db.Database.SqlQuery<string>($"SELECT DISTINCT CAST(Kind AS nvarchar(1)) AS Value FROM rpt.ViewFingerprint WHERE Kind IN ('S', 'V')")
            .OrderBy(k => k).ToListAsync());

    private async Task AssertStateAsync(string expected)
    {
        Assert.Equal(expected, Assert.Single(await ViewStatesAsync()).State);
        await using var db = _sql.CreateContext();

        // The list asks the same question.
        var item = Assert.Single(await new ReportDatasetStore(db).ListAsync(null, false, default));
        Assert.Equal(expected == "Rebuilding", item.ViewsRebuildingSince is not null);
        Assert.Equal(expected == "RebuildFailed", item.ViewsRebuildFailedAt is not null);
        Assert.Equal(DateTimeKind.Utc, (item.ViewsRebuildingSince ?? item.ViewsRebuildFailedAt ?? DateTime.UtcNow).Kind);
    }

    /// <summary>
    /// The state of the views. The product gives the question two seconds (<see cref="ReportDatasetViewGenerator.ViewStateTimeoutSeconds"/>) and is asked again
    /// later; on a busy server the test asks again too. ⛔ Five times at most: a question that is always too slow stays red.
    /// </summary>
    private async Task<IReadOnlyList<DatasetViewState>> ViewStatesAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = _sql.CreateContext();
            try
            {
                return await new ReportDatasetViewGenerator(db).ViewStatesAsync(default);
            }
            catch (SqlException e) when (e.Number == TimedOut && attempt < 5)
            {
                output.WriteLine(FormattableString.Invariant($"VIEW-STATE attempt {attempt} timed out"));
            }
        }
    }

    private async Task AddAsync(string run)
    {
        var words = run.Split(' ');
        var target = DbBackgroundJobScheduler.TargetKeyOf<IReportViewsJob>(words[0] switch
        {
            "all" => ReportViewsTarget.All,
            "mine" => ReportViewsTarget.Of(_templateId),
            _ => ReportViewsTarget.Of(_templateId + 1000),
        });
        var inMemory = words[1] == "memory";
        var state = words[1] is "lost" or "memory" ? "Running" : words[1];
        var at = DateTime.UtcNow.AddMinutes(-int.Parse(words[2], CultureInfo.InvariantCulture));
        var lease = state != "Running" || inMemory ? (DateTime?)null : words[1] == "lost" ? DateTime.UtcNow.AddMinutes(-1) : DateTime.UtcNow.AddMinutes(5);
        var message = words.Length > 3 ? Older : "{\"k\":\"jobs.reportViews.stable\"}";
        var id = inMemory ? $"{target}~{Guid.NewGuid():N}" : $"IReportViewsJob-{Guid.NewGuid():N}";
        var key = inMemory ? null : target;
        var lane = inMemory ? null : "default";
        var available = inMemory ? (DateTime?)null : at;

        await using var db = _sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [Percent], [Message], [State], StartedAt, UpdatedAt, HeartbeatAt, Lane, AvailableAt, LeaseUntil, TargetKey)
            VALUES ({id}, 'Ecr.Application.Ports.IReportViewsJob', 10, {message}, {state}, {at}, {at}, {at}, {lane}, {available}, {lease}, {key})
            """);
    }
}
