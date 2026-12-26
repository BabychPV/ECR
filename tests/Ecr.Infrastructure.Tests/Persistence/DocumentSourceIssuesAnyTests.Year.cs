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
    private const int Neighbours = 4000;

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
        // the recorded runs, the journal and the present state of the source. A walk through the runs of the others comes instead of some of these
        // seeks and grows with every document: with 1,000 others it could stay under the bound, with 4,000 it is well over it.
        const long Allowed = 150;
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

        Assert.True(
            among.Pages - alone.Pages <= Allowed,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pages of 12 approved months: alone {alone.Pages}, with {Neighbours} other documents {among.Pages}\n{SessionPages.Compare(alone.Of, among.Of)}"));

        // The cheapest of three. The same plan reads some seeks twice when it asks for the next keys ahead (14, 17 or 20 pages for one statement), and a plan
        // made again counts too: a run was red with 154 pages, 25 of them in two statements that read no document and no run. A walk through the
        // others is in each of the three.
        async Task<(long Pages, SessionPages Of)> PagesAsync()
        {
            var least = await OnceAsync();
            for (var more = 0; more < 2; more++)
            {
                var next = await OnceAsync();
                least = next.Pages < least.Pages ? next : least;
            }

            return least;
        }

        async Task<(long Pages, SessionPages Of)> OnceAsync()
        {
            var ofStatements = new SessionPages();
            await using var db = sql.CreateContext(ofStatements);
            db.Database.SetCommandTimeout(300);
            await db.Database.OpenConnectionAsync();
            var graph = await FrozenGraphAsync(db);

            // The first call compiles the plans and fills the caches, the second one is the price.
            Assert.Equal(expected, (await new DocumentSourceIssues(db, graph).ListAsync(w.World.Land.DocumentId, Year, CancellationToken.None)).Count);
            ofStatements.Start(db.Database.GetDbConnection());
            await new DocumentSourceIssues(db, graph).ListAsync(w.World.Land.DocumentId, Year, CancellationToken.None);
            return (ofStatements.Stop(), ofStatements);
        }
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
}
