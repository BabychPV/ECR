#pragma warning disable
// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Year.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The issues panel of a year asks about twelve APPROVED months of a document that reads another document (state <c>Any</c>): the
/// journal of the source and the runs of the consumer are read for all of them together.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    private const int January = (March / 100 * 100) + 1;

    /// <summary>Other documents of the consumer's project in the test of pages, each with a current run in every month.</summary>
    private const int Neighbours = 1000;

    private static readonly int[] Year = [.. Enumerable.Range(January, 12)];

    [Fact]
    [Trait("Requirement", "year-issues-cost")]
    public async Task Twelve_approved_months_cost_the_commands_of_one()
    {
        var w = await ArrangeApprovedYearAsync();

        await CommandsAsync([March]); // compiles the queries
        var one = await CommandsAsync([March]);
        var twelve = await CommandsAsync(Year);

        // No run recorded what it saw of the source, so every month is named.
        Assert.Equal((1, 12), (one.Found, twelve.Found));
        Assert.True(
            twelve.Commands.Total <= one.Commands.Total,
            $"12 approved months: {twelve.Commands.Total} commands, one: {one.Commands.Total}\n"
            + $"12: {twelve.Commands.Format()}\n1: {one.Commands.Format()}");

        async Task<(int Found, CommandTallySnapshot Commands)> CommandsAsync(int[] periods)
        {
            var counter = new DbCommandCounter();
            await using var db = sql.CreateContext(counter);
            var issues = new DocumentSourceIssues(db, await FrozenGraphAsync(db));
            counter.Tally.Reset();
            var found = await issues.ListAsync(w.World.Land.DocumentId, periods, CancellationToken.None);
            return (found.Count, counter.Tally.Snapshot());
        }
    }

    /// <summary>
    /// Pages of the same question before and after the project gets many other documents with runs of their own. A statement that goes
    /// through the runs of everybody once per month pays for them twelve times.
    /// </summary>
    /// <param name="changed">Whether the source was changed after the approval of every month.</param>
    /// <param name="recorded">Whether every month has a run that saw the source as it is: then its present state is read and compared.</param>
    /// <param name="expected">Months named.</param>
    /// <remarks>
    /// The neighbours are of the consumer's template, not of the source's, and newer than both. MUTATIONS, each red: the template of the
    /// candidates in the choice of the source as a condition on <c>doc.Document</c> (6,000 pages more); the current runs asked with OR
    /// both in the recorded states and, with recorded runs, in the token of the source.
    /// </remarks>
    [Theory]
    [InlineData(true, false, 12)]
    [InlineData(false, false, 12)]
    [InlineData(false, true, 0)]
    [Trait("Requirement", "year-issues-cost")]
    public async Task Other_documents_of_the_project_cost_an_approved_year_almost_no_pages(bool changed, bool recorded, int expected)
    {
        // A step, not a growth with each document. Measured with recorded runs: the first 1,000 others add 76 to 104 pages in all, the next
        // 1,000 add 6, the 2,000 after them 13. They are the seeks of four statements in indexes that got larger: the choice of the source,
        // the recorded runs, the journal and the present state of the source. A walk through the 12,000 runs is 80 or more on top of them.
        const long Allowed = 150;
        var marks = new List<(string Text, long Pages, string Plan)>();
        var w = await ArrangeApprovedYearAsync();
        if (changed)
        {
            foreach (var month in Year)
            {
                await ChangeInMonthAsync(w, month, Approved.AddHours(1));
            }
        }

        if (recorded)
        {
            foreach (var month in Year)
            {
                await AddRunAsync(w, month, watermark: 0);
            }
        }

        var alone = await PagesAsync();
        await AddNeighboursAsync(w.World.Land);
        var among = await PagesAsync();
        var temp = new System.Text.StringBuilder($"YEARJUMP changed {changed} recorded {recorded}: alone {alone}, 1000: {among}\n");
        for (var total = 2000; total <= 8000; total += Neighbours)
        {
            await using (var more = sql.CreateContext())
            {
                await more.Database.ExecuteSqlRawAsync("UPDATE doc.Document SET BusinessKey = CONCAT(N'OLD', Id) WHERE BusinessKey LIKE N'BESIDE%'");
            }

            await AddNeighboursAsync(w.World.Land);
            var before = marks.ToList();
            var pages = await PagesAsync();
            temp.Append($"== {total}: {pages}\n");
            for (var i = 0; i < marks.Count; i++)
            {
                var was = i < before.Count ? before[i].Pages : 0;
                if (total == 2000 || Math.Abs(marks[i].Pages - was) > 20)
                {
                    temp.Append($"{was} -> {marks[i].Pages} | {marks[i].Text[..Math.Min(150, marks[i].Text.Length)]}\n    {marks[i].Plan}\n");
                }
            }
        }

        Assert.Fail(temp.ToString());

        Assert.True(
            among - alone <= Allowed,
            string.Create(CultureInfo.InvariantCulture, $"pages of 12 approved months: alone {alone}, with {Neighbours} other documents {among}"));

        async Task<long> PagesAsync()
        {
            var log = new List<(string Text, long At)>();
            await using var db = sql.CreateContext(new YearMarks(log));
            db.Database.SetCommandTimeout(300);
            await db.Database.OpenConnectionAsync();
            var graph = await FrozenGraphAsync(db);

            // The first call compiles the plans and fills the caches, the second one is the price.
            Assert.Equal(expected, (await new DocumentSourceIssues(db, graph).ListAsync(w.World.Land.DocumentId, Year, CancellationToken.None)).Count);
            var before = await SoFarAsync(db);
            log.Clear();
            await new DocumentSourceIssues(db, graph).ListAsync(w.World.Land.DocumentId, Year, CancellationToken.None);
            var seen = log.ToList();
            var after = await SoFarAsync(db);
            marks.Clear();
            for (var i = 0; i < seen.Count; i++)
            {
                await using var plan = db.Database.GetDbConnection().CreateCommand();
                plan.CommandText = "SELECT TOP (1) CAST(p.query_plan AS nvarchar(max)) FROM sys.dm_exec_query_stats AS q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS x CROSS APPLY sys.dm_exec_query_plan(q.plan_handle) AS p WHERE CHARINDEX(@text, x.text) > 0 AND x.text NOT LIKE N'%dm_exec_query_stats%' ORDER BY q.last_execution_time DESC";
                plan.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@text", seen[i].Text));
                var xml = await plan.ExecuteScalarAsync() as string ?? "";
                var steps = xml.Length == 0 ? "no plan" : string.Join("; ", System.Xml.Linq.XDocument.Parse(xml).Descendants()
                    .Where(e => e.Name.LocalName == "RelOp")
                    .Select(e => (Op: (string?)e.Attribute("PhysicalOp"), On: e.Elements().Elements().FirstOrDefault(o => o.Name.LocalName == "Object"),
                        Seek: string.Join(",", e.Elements().Elements().Where(o => o.Name.LocalName == "SeekPredicates").Descendants().Where(o => o.Name.LocalName == "RangeColumns").Elements().Select(o => (string?)o.Attribute("Column")))))
                    .Where(e => e.On is not null)
                    .Select(e => $"{e.Op} {(string?)e.On!.Attribute("Table")}{(string?)e.On.Attribute("Index")} ({e.Seek})"));
                marks.Add((System.Text.RegularExpressions.Regex.Replace(seen[i].Text, @"\s+", " "), (i + 1 < seen.Count ? seen[i + 1].At : after) - seen[i].At, steps));
            }

            return after - before;
        }

        static async Task<long> SoFarAsync(EcrDbContext db)
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();
    }

    /// <summary>
    /// The answer for twelve months at once is the answer of twelve questions about one month each: every month keeps its own approval
    /// moment, its own margin before it and the boundary of its own run.
    /// </summary>
    /// <remarks>Not red on the code before the repair: it holds the old answer.</remarks>
    [Fact]
    [Trait("Requirement", "year-issues-cost")]
    public async Task Twelve_approved_months_at_once_answer_as_one_by_one()
    {
        var w = await ArrangeApprovedYearAsync();
        await ChangeInMonthAsync(w, January + 1, ApprovedIn(January + 1).AddHours(2));     // after the approval
        await ChangeInMonthAsync(w, January + 3, ApprovedIn(January + 3).AddMinutes(-1));  // within the margin before it
        await ChangeInMonthAsync(w, January + 4, ApprovedIn(January + 4).AddHours(-3));    // long before it
        var covered = await ChangeInMonthAsync(w, January + 5, ApprovedIn(January + 5).AddHours(1));
        var later = await ChangeInMonthAsync(w, January + 6, ApprovedIn(January + 6).AddHours(1));
        await AddRunAsync(w, January + 5, covered);     // its numbers hold the change
        await AddRunAsync(w, January + 6, later - 1);   // its numbers do not
        await AddRunAsync(w, January + 7, later);       // nothing has changed since

        var atOnce = await FindingsAsync(w.World.Land.DocumentId, Year);
        var oneByOne = new List<SourceIssueFinding>();
        foreach (var month in Year)
        {
            oneByOne.AddRange(await FindingsAsync(w.World.Land.DocumentId, [month]));
        }

        Assert.Equal(oneByOne, atOnce);
        Assert.Equal([1, 2, 3, 4, 5, 7, 9, 10, 11, 12], atOnce.Select(f => f.Row.MonthNumber));
        Assert.Equal([2, 4, 7], atOnce.Where(f => f.Row.SourceChangedAt is not null).Select(f => f.Row.MonthNumber));
        Assert.All(atOnce, f => Assert.Equal(ApprovedIn(f.Row.PeriodKey), f.Row.ApprovedAt));
    }

    /// <summary>Every month is approved at a moment of its own.</summary>
    private static DateTime ApprovedIn(int period) => Approved.AddMinutes(period - January);

    private async Task<AnyWorld> ArrangeApprovedYearAsync()
    {
        var w = await ArrangeAsync();
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in Year)
        {
            await builder.AddPeriodAsync(w.World.Land, new PeriodKey(month));
            await SourceIssueWorld.AddStateAsync(
                sql, w.World.Land.DocumentId, w.World.Land.SheetDefId, month, ApprovedIn(month).AddHours(-1), ApprovedIn(month));
        }

        return w;
    }

    /// <summary>One entry in the journal of the source for the month; its id.</summary>
    private async Task<long> ChangeInMonthAsync(AnyWorld w, int period, DateTime at)
    {
        await using var db = sql.CreateContext();
        await new AuditWriter(db).WriteCellChangesAsync(
            [
                new CellChangeRecord(
                    at, new CellAddress(new PeriodKey(period), 1, w.BoundColumnId), w.World.Source.DocumentId, "R1", "1", "2", 5, "UserEdit",
                    false, null),
            ],
            CancellationToken.None);
        return (await db.Database
            .SqlQuery<long>($"SELECT MAX(Id) AS Value FROM aud.CellChange WHERE DocumentId = {w.World.Source.DocumentId} AND PeriodKey = {period}")
            .ToListAsync()).Single();
    }

    /// <summary>A current run of the consumer for the month that saw the present state of the source.</summary>
    private async Task AddRunAsync(AnyWorld w, int period, long watermark)
    {
        await using var db = sql.CreateContext();
        var states = await StatesAsync(db, w);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, InputsCellChangeWatermark, SourceStateJson)
            VALUES ({w.World.Land.ProjectId}, {period}, {w.World.Land.DocumentId}, {CalculationRun.CurrentStatus}, {Approved}, {Approved}, {watermark}, {states})
            """);
    }

    private async Task AddNeighboursAsync(TestDocument land)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'BESIDE', FORMAT(n.i, N'0000'), N'_', d.Id), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({Neighbours}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             WHERE d.Id = {land.DocumentId};

            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, {CalculationRun.CurrentStatus}, d.CreatedAt, d.CreatedAt
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {land.ProjectId} AND d.BusinessKey LIKE N'BESIDE%';

            UPDATE STATISTICS doc.Document; UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS aud.CellChange;
            """);
    }

    private async Task<List<SourceIssueFinding>> FindingsAsync(long documentId, int[] periods)
    {
        await using var db = sql.CreateContext();
        return await new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db)).ListAsync(documentId, periods, CancellationToken.None);
    }

    private sealed class YearMarks(List<(string Text, long At)> log) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await using var q = command.Connection!.CreateCommand();
            q.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            log.Add((command.CommandText, Convert.ToInt64(await q.ExecuteScalarAsync())));
            return result;
        }
    }
}
