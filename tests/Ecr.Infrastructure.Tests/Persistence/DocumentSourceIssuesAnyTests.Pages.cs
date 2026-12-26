// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Pages.cs
using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Pages the document list pays for its mark "source changed". The number of commands stays the same whatever they read, so it is not
/// enough: a list of fifty documents over a year has hundreds of current runs, each with thousands of results.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <summary>Which sheets read a source is asked only for the month that is approved in part, not for every document of the page.</summary>
    /// <remarks>Red before the repair: the results of all thirty runs are read as soon as one month is approved in part.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task One_partly_approved_month_does_not_read_the_results_of_the_other_documents()
    {
        const int documents = 30;

        // Three more statements ask about the month approved in part: its sheets, which of them have results, which read a source by a
        // formula. Measured 72 to 111 pages together. The journal already tells that the source has changed, so its present state is not read: that
        // would be three statements and 152 pages more. The results of the others are made many enough to cost far more than this bound.
        const long Allowed = 150;
        var w = await ArrangeAsync();
        var asked = await ApprovedConsumersAsync(w, documents);
        await AddResultsAsync(asked, from: 0, count: 5_000);
        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, Approved.AddHours(2));

        var whole = await ListPagesAsync(asked, documents);
        await OpenSheetBesideAsync(w);
        var inPart = await ListPagesAsync(asked, documents);

        Assert.True(
            inPart - whole <= Allowed,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pages of a list of {documents} documents: all months approved {whole}, one of them approved in part {inPart}"));
    }

    /// <summary>Whether a table has results is a question with yes or no: the number of the results is no part of its price.</summary>
    /// <remarks>Red before the repair: every result of the run is read.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task The_price_of_a_partly_approved_month_does_not_grow_with_its_results()
    {
        const long Allowed = 12; // a level more of an index with twenty thousand entries
        var w = await ArrangeAsync();
        var asked = await ApprovedConsumersAsync(w, 1);
        await OpenSheetBesideAsync(w);
        await AddResultsAsync(asked, from: 0, count: 10);
        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, Approved.AddHours(2));

        var few = await ListPagesAsync(asked, 1);
        await AddResultsAsync(asked, from: 10, count: 20_000);
        var many = await ListPagesAsync(asked, 1);

        Assert.True(
            many - few <= Allowed,
            string.Create(CultureInfo.InvariantCulture, $"pages of one partly approved month: with 10 results {few}, with 20,010 {many}"));
    }

    /// <summary>The current run of a month is found by its document, not among the runs of all documents of the project.</summary>
    /// <remarks>Red before the repair: each of the twenty documents walks the 5,000 runs of the month.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task The_runs_of_other_documents_of_the_project_cost_the_list_almost_no_pages()
    {
        const int documents = 20;
        const long Allowed = 120; // a level more of the index for each seek of a document, and one walk for the state of the source
        var w = await ArrangeAsync();
        var asked = await ApprovedConsumersAsync(w, documents);

        var alone = await ListPagesAsync(asked, named: 0);
        await using (var db = sql.CreateContext())
        {
            // Runs only: more documents in the project would also change the price of choosing the source.
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                SELECT {w.World.Land.ProjectId}, {March}, 9000000000 + n.i, {CalculationRun.CurrentStatus}, {Approved}, {Approved}
                  FROM (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                UPDATE STATISTICS calc.CalculationRun;
                """);
        }

        var among = await ListPagesAsync(asked, named: 0);

        Assert.True(
            among - alone <= Allowed,
            string.Create(
                CultureInfo.InvariantCulture, $"pages of a list of {documents} documents: alone {alone}, beside the runs of 5,000 others {among}"));
    }

    /// <summary>Consumers of the source with the month approved: the first is <c>Land</c>.</summary>
    private async Task<List<long>> ApprovedConsumersAsync(AnyWorld w, int count)
    {
        await ApproveLandAsync(w);
        var documents = new List<long> { w.World.Land.DocumentId };
        await using var db = sql.CreateContext();
        while (documents.Count < count)
        {
            var document = await AddConsumerAsync(db, w);
            await SourceIssueWorld.AddStateAsync(sql, document, w.World.Land.SheetDefId, March, Approved.AddHours(-1), Approved);
            documents.Add(document);
        }

        return documents;
    }

    /// <summary>Results of the current run of each document, in the given table or the first one it has in the month.</summary>
    private async Task AddResultsAsync(IReadOnlyList<long> documents, int from, int count, int? tableDefId = null)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        var version = (await ReaderMonthMarksTests.AddMethodologyAsync(db)).Id;
        foreach (var document in documents)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.Id, {version}, {March}, {document}, N'row', CONCAT(N'OUT', {from} + n.i), 1, u.Id, i.Id
                  FROM (SELECT Id FROM calc.CalculationRun WHERE DocumentId = {document} AND PeriodKey = {March} AND Status = N'Current') AS r
                 CROSS JOIN (SELECT MIN(Id) AS Id FROM doc.TableInstance
                              WHERE DocumentId = {document} AND PeriodKey = {March} AND TableDefId = ISNULL({tableDefId}, TableDefId)) AS i
                 CROSS JOIN (SELECT MIN(Id) AS Id FROM uom.Unit) AS u
                 CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                """);
        }

        await db.Database.ExecuteSqlAsync($"UPDATE STATISTICS calc.CalculationResult");
    }

    /// <summary>Pages of the question the document list asks; the first call compiles the plans and fills the caches.</summary>
    private async Task<long> ListPagesAsync(IReadOnlyList<long> documents, int named)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.OpenConnectionAsync();
        var graph = await FrozenGraphAsync(db);
        Assert.Equal(named, (await new DocumentSourceMonthGate(db, graph).ListSourceChangedPeriodsAsync(Asked(documents), CancellationToken.None)).Count);

        // The session also counts what the server reads for itself when it makes a plan again: the lowest of three is the list alone.
        var pages = long.MaxValue;
        for (var time = 0; time < 3; time++)
        {
            var before = await SoFarAsync();
            await new DocumentSourceMonthGate(db, graph).ListSourceChangedPeriodsAsync(Asked(documents), CancellationToken.None);
            pages = Math.Min(pages, await SoFarAsync() - before);
        }

        return pages;

        async Task<long> SoFarAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();
    }
}
