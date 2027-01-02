using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A database of its own: its statistics are kept old on purpose, and it holds tens of thousands of documents.</summary>
public sealed class OutdatedResultsDatabase : IAsyncLifetime
{
    private readonly SqlServerFixture _database = SqlServerFixture.WithOwnDatabase("_outdated");

    /// <summary>The connection string of that database.</summary>
    public string ConnectionString => _database.ConnectionString;

    /// <inheritdoc />
    public async Task InitializeAsync() => await _database.InitializeAsync();

    /// <inheritdoc />
    public async Task DisposeAsync() => await _database.DisposeAsync();
}

/// <summary>
/// outdated-results-old-statistics: which documents of a month have outdated results is asked by two statements, the map of the month
/// (<c>StaleResultsByIdsQuery.PeriodDocuments</c>) and the list (<c>StaleResultsQuery.Documents</c>). Both look for the stored marks of a
/// changed registry (<c>aud.RowChange</c>, origin <c>RegistryChanged</c>). They read the documents of the month, not every document there is.
/// The list is also measured as its filter uses it: a page of documents that are in the answer. The answer is worked out once, not again
/// for every document the page goes through.
/// </summary>
/// <remarks>
/// Rows and pages are compared, never time. Mutation proof: start the marks from <c>doc.Document</c> again in either statement - the price
/// is red; take the named index from the marks - they are read whole; take the <c>TOP</c> from the list - the page is red; drop the condition
/// on the month, on the origin or on the later run in <c>StaleFormulaRegistries.RunlessOfMonth</c> - the
/// comparison of the answers is red.
/// </remarks>
public sealed class OutdatedResultsPriceTests(OutdatedResultsDatabase database, ITestOutputHelper output)
    : IClassFixture<OutdatedResultsDatabase>
{
    /// <summary>Documents with a run in the month.</summary>
    private const int DocumentsWithRun = 400;

    /// <summary>Documents of the month without a run; a registry changed, so each has a stored mark.</summary>
    private const int DocumentsWithMark = 20;

    /// <summary>Projects of another month; the documents of each are one portion, with a checkpoint after it.</summary>
    private const int OtherProjects = 8;

    /// <summary>Documents of each of them, every one with a mark in that other month.</summary>
    private const int OtherDocuments = 10_000;

    private static readonly DateTime Now = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 80,000 documents of projects that don't have the month cost nothing, with statistics from before they were written and with new
    /// ones: each statement reads a few rows and pages for each document of the month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "outdated-results-old-statistics")]
    public async Task Outdated_results_of_a_month_read_its_own_documents_with_old_and_with_new_statistics()
    {
        const int Period = 202610;
        const int OtherPeriod = 202502;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        var month = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        var others = new List<TestDocument>();
        for (var i = 0; i < OtherProjects; i++)
        {
            others.Add(await builder.BuildAsync(periodKey: OtherPeriod, ct: CancellationToken.None));
        }

        var version = await VersionAsync(db);

        // The statistics know one document of each project and nothing that follows; the server neither renews them nor makes new ones.
        await db.Database.ExecuteSqlRawAsync(
            "ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF; ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;");
        await RefreshStatisticsAsync(db);
        foreach (var other in others)
        {
            await OtherDocumentsAsync(db, other);
        }

        var expected = await MonthAsync(db, month, version, Period);

        var over = new List<string>();
        await MeasureAsync("old statistics", Period, expected, over);
        await RefreshStatisticsAsync(db);
        await MeasureAsync("new statistics", Period, expected, over);

        Assert.True(over.Count == 0, "More than a few rows for each document of the month:\n" + string.Join('\n', over));
    }

    /// <summary>
    /// The answer is that of the statement before the change (<see cref="FormerMarksAsync"/>) for the marks, and that of the statement
    /// for named documents for everything else. This one is green before the change too: it guards the answer, not the price.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "outdated-results-old-statistics")]
    public async Task Outdated_results_of_a_month_are_those_of_the_former_statement()
    {
        const int Period = 202608;
        const int NextPeriod = 202609;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        var first = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        await builder.AddPeriodAsync(first, new PeriodKey(NextPeriod), CancellationToken.None);
        var second = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        var version = await VersionAsync(db);

        // The first project has runs of single documents only.
        var marked = await DocumentAsync(db, first, "MARKED");
        await MarkAsync(db, marked, Period, Now);

        var markedTwice = await DocumentAsync(db, first, "TWICE");
        await MarkAsync(db, markedTwice, Period, Now.AddHours(1));
        await MarkAsync(db, markedTwice, Period, Now.AddHours(3));

        var calculatedBetween = await DocumentAsync(db, first, "BETWEEN");
        await MarkAsync(db, calculatedBetween, Period, Now);
        await MarkAsync(db, calculatedBetween, Period, Now.AddHours(4));
        await RunAsync(db, first, Period, calculatedBetween, "Superseded", Now.AddHours(2));

        var calculatedLater = await DocumentAsync(db, first, "LATER");
        await MarkAsync(db, calculatedLater, Period, Now);
        await RunAsync(db, first, Period, calculatedLater, "Superseded", Now.AddHours(2));

        var failedLater = await DocumentAsync(db, first, "FAILED");
        await MarkAsync(db, failedLater, Period, Now);
        await RunAsync(db, first, Period, failedLater, "Failed", Now.AddHours(2));

        var nextMonth = await DocumentAsync(db, first, "NEXT");
        await MarkAsync(db, nextMonth, NextPeriod, Now);

        var onlyEdited = await DocumentAsync(db, first, "EDITED");
        await MarkAsync(db, onlyEdited, Period, Now, CellChangeOrigins.UserEdit);

        // With numbers: out of date by an edit after the run, by a mark after it, and not at all.
        var editedAfterRun = await DocumentAsync(db, first, "RUN-EDIT");
        await ResultAsync(db, await RunAsync(db, first, Period, editedAfterRun, "Current", Now), version, Period, editedAfterRun);
        await MarkAsync(db, editedAfterRun, Period, Now.AddHours(1), CellChangeOrigins.UserEdit);

        var markedAfterRun = await DocumentAsync(db, first, "RUN-MARK");
        await ResultAsync(db, await RunAsync(db, first, Period, markedAfterRun, "Current", Now), version, Period, markedAfterRun);
        await MarkAsync(db, markedAfterRun, Period, Now.AddHours(1));

        var upToDate = await DocumentAsync(db, first, "RUN-SAME");
        await ResultAsync(db, await RunAsync(db, first, Period, upToDate, "Current", Now), version, Period, upToDate);
        await MarkAsync(db, upToDate, Period, Now.AddHours(-1));

        // The second project has a run of the whole project: it takes away the marks before it, not those after it.
        var beforeProjectRun = await DocumentAsync(db, second, "BEFORE");
        await MarkAsync(db, beforeProjectRun, Period, Now);
        var afterProjectRun = await DocumentAsync(db, second, "AFTER");
        await MarkAsync(db, afterProjectRun, Period, Now.AddHours(3));
        _ = await RunAsync(db, second, Period, null, "Current", Now.AddHours(2));

        var map = Sorted(await StaleResultsByIdsQuery.PeriodDocuments(db, Period).ToListAsync());
        var list = Sorted(await StaleResultsQuery.Documents(db, Period).ToListAsync());
        var expected = new Dictionary<long, DateTime>
        {
            [marked] = Now,
            [markedTwice] = Now.AddHours(1),
            [calculatedBetween] = Now.AddHours(4),
            [failedLater] = Now,
            [editedAfterRun] = Now.AddHours(1),
            [markedAfterRun] = Now.AddHours(1),
            [afterProjectRun] = Now.AddHours(3),
        };
        Assert.Equal(expected.OrderBy(e => e.Key).Select(e => new StaleDocumentRow(e.Key, e.Value)), map);
        Assert.Equal(map, list);

        // The statement for named documents keeps the former text of the marks.
        long[] all = [.. await db.Documents.Where(d => d.ProjectId == first.ProjectId || d.ProjectId == second.ProjectId)
            .OrderBy(d => d.Id).Select(d => d.Id).ToListAsync()];
        Assert.Equal(Sorted(await StaleResultsByIdsQuery.Documents(db, Period, all).ToListAsync()), map);

        // Asked by project, each names its own documents and no other.
        var ofFirst = await StaleResultsByIdsQuery.ProjectDocuments(db, Period, first.ProjectId).ToListAsync();
        var ofSecond = await StaleResultsByIdsQuery.ProjectDocuments(db, Period, second.ProjectId).ToListAsync();
        Assert.Equal(afterProjectRun, Assert.Single(ofSecond).DocumentId);
        Assert.Equal(map, Sorted([.. ofFirst, .. ofSecond]));

        // All that is out of date but the edited one has a mark: the former text of that part names it with the same moment.
        Assert.Equal(await FormerMarksAsync(db, Period), map.Where(r => r.DocumentId != editedAfterRun));

        // The next month has its own mark only, and an author has none: nobody typed anything there.
        var next = new StaleDocumentRow(nextMonth, Now);
        Assert.Equal(next, Assert.Single(await StaleResultsByIdsQuery.PeriodDocuments(db, NextPeriod).ToListAsync()));
        Assert.Equal(next, Assert.Single(await StaleResultsQuery.Documents(db, NextPeriod).ToListAsync()));
        Assert.Empty(await StaleResultsQuery.Documents(db, NextPeriod, byUserId: 0).ToListAsync());

        // Narrowed from outside, as the filter of the list does it.
        long[] page = [marked, calculatedLater, afterProjectRun];
        var narrowed = StaleResultsQuery.Documents(db, Period).Select(r => r.DocumentId);
        Assert.Equal(
            new[] { marked, afterProjectRun }.Order(),
            await db.Documents.Where(d => page.Contains(d.Id) && narrowed.Contains(d.Id)).OrderBy(d => d.Id).Select(d => d.Id).ToListAsync());
    }

    /// <summary>
    /// Every entry that counts without a run is in the map of the month and in its list: a registry, a lost job of formulas, the header, the name of a
    /// sheet. The statement for named documents names the same ones.
    /// </summary>
    /// <remarks>Mutation: ask for one origin in <c>StaleFormulaRegistries.RunlessOfMonth</c>.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "outdated-results-old-statistics")]
    public async Task Every_entry_that_counts_without_a_run_is_in_the_map_and_in_the_list_of_the_month()
    {
        const int Period = 202607;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        var chain = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        string[] origins =
        [
            CellChangeOrigins.RegistryChanged, CellChangeOrigins.FormulasNotWorkedOut, CellChangeOrigins.HeaderChanged,
            CellChangeOrigins.SheetNameChanged,
        ];
        var expected = new List<StaleDocumentRow>();
        var calculated = new List<long>();
        for (var i = 0; i < origins.Length; i++)
        {
            var marked = await DocumentAsync(db, chain, $"ORIGIN-{i}");
            await MarkAsync(db, marked, Period, Now.AddHours(i), origins[i]);
            expected.Add(new StaleDocumentRow(marked, Now.AddHours(i)));

            var later = await DocumentAsync(db, chain, $"ORIGIN-{i}-RUN");
            await MarkAsync(db, later, Period, Now.AddHours(i), origins[i]);
            await RunAsync(db, chain, Period, later, "Superseded", Now.AddHours(i + 1));
            calculated.Add(later);
        }

        long[] all = [.. expected.Select(r => r.DocumentId), .. calculated];
        Assert.Equal(expected, Sorted(await StaleResultsByIdsQuery.Documents(db, Period, all).ToListAsync()));
        Assert.Equal(expected, Sorted(await StaleResultsByIdsQuery.PeriodDocuments(db, Period).ToListAsync()));
        Assert.Equal(expected, Sorted(await StaleResultsQuery.Documents(db, Period).ToListAsync()));
    }

    /// <summary>
    /// F423: whether a run has started since a mark is sought for the document and for its whole project. Ten times more runs, of other months and older ones of
    /// the same month, are not read, and a month without a mark reads none. The answer stays the same.
    /// </summary>
    /// <remarks>Mutation: <c>NOT EXISTS</c> in place of the value in <c>StaleFormulaRegistries.NoRunSince</c>.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "outdated-results-old-statistics")]
    public async Task Runs_that_no_mark_asks_about_cost_nothing()
    {
        const int Period = 202604, WithoutMarks = 202605, Marked = 300; // with a few marks the server seeks for a NOT EXISTS too
        var builder = new TestDocumentBuilder(database.ConnectionString);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        var chain = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        await builder.AddPeriodAsync(chain, new PeriodKey(WithoutMarks), CancellationToken.None);
        var expected = new List<StaleDocumentRow>();
        for (var i = 0; i < Marked; i++)
        {
            var document = await DocumentAsync(db, chain, $"ASKED-{i}");
            await MarkAsync(db, document, Period, Now);
            if (i % 2 == 0)
            {
                await RunAsync(db, chain, Period, document, "Superseded", Now.AddHours(1));
            }
            else
            {
                expected.Add(new StaleDocumentRow(document, Now));
            }
        }

        await OtherRunsAsync(db, chain, Period, runs: 2_000);
        await RefreshStatisticsAsync(db);
        var few = await RunsReadAsync(Period, expected);
        await OtherRunsAsync(db, chain, Period, runs: 18_000);
        await RefreshStatisticsAsync(db);
        var many = await RunsReadAsync(Period, expected);
        output.WriteLine($"2,000 other runs:\n{string.Join('\n', few)}\n20,000 other runs:\n{string.Join('\n', many)}");
        // The rows are those of the marked documents; a seek goes through the levels of the index, how many of them depends on the version and the size.
        Assert.Equal(few.Select(r => (r.Alias, r.Rows)), many.Select(r => (r.Alias, r.Rows)));
        Assert.All(many, r => Assert.True(r.Rows <= Marked && r.Executions is > 0 and <= Marked && r.Pages <= 4 * r.Executions, r.ToString()));

        var none = await RunsReadAsync(WithoutMarks, []);
        Assert.All(none, r => Assert.True(r is { Rows: 0, Pages: 0 }, r.ToString()));
    }

    /// <summary>
    /// F423: only a run that began after the mark and has ended with numbers takes the mark away. One of the same millisecond may have read the old value, one
    /// that still runs has no numbers yet; both for the document and for its whole project, in the map and in the list.
    /// </summary>
    /// <param name="status">State of the run.</param>
    /// <param name="milliseconds">How long after the mark it began.</param>
    /// <param name="wholeProject">The run is of the whole project, not of the document.</param>
    /// <param name="marked">The month is still behind.</param>
    [Theory]
    [InlineData("Superseded", 0, false, true)]
    [InlineData("Superseded", 0, true, true)]
    [InlineData("Superseded", 1, false, false)]
    [InlineData("Superseded", 1, true, false)]
    [InlineData("Running", 1000, false, true)]
    [InlineData("Running", 1000, true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "outdated-results-old-statistics")]
    public async Task A_run_of_the_same_millisecond_or_without_an_end_leaves_the_mark(string status, int milliseconds, bool wholeProject, bool marked)
    {
        const int Period = 202611;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        await using var db = builder.CreateContext();
        var chain = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);   // a project of its own for each case
        await MarkAsync(db, chain.DocumentId, Period, Now);
        await RunAsync(db, chain, Period, wholeProject ? null : chain.DocumentId, status, Now.AddMilliseconds(milliseconds));

        StaleDocumentRow[] expected = marked ? [new(chain.DocumentId, Now)] : [];
        Assert.Equal(expected, (await StaleResultsByIdsQuery.PeriodDocuments(db, Period).ToListAsync()).Where(r => r.DocumentId == chain.DocumentId));
        Assert.Equal(expected, (await StaleResultsQuery.Documents(db, Period).ToListAsync()).Where(r => r.DocumentId == chain.DocumentId));
    }

    /// <summary>What the map and the list of a month read of the runs, to see whether one has started since a mark; the answer of both is <paramref name="expected"/>.</summary>
    private async Task<List<Read>> RunsReadAsync(int period, List<StaleDocumentRow> expected)
    {
        var found = new List<Read>();
        foreach (var ask in new Func<EcrDbContext, IQueryable<StaleDocumentRow>>[]
        {
            c => StaleResultsByIdsQuery.PeriodDocuments(c, period), c => StaleResultsQuery.Documents(c, period),
        })
        {
            var capture = new Capture();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(database.ConnectionString).AddInterceptors(capture).Options);
            db.Database.SetCommandTimeout(300);
            Assert.Equal(expected, Sorted(await ask(db).ToListAsync()));
            var reads = (await ReadsAsync(Assert.Single(capture.Commands))).Where(r => r.Table == "[CalculationRun]").ToList();
            Assert.Equal(2, reads.Count(r => r.Alias is "[later]" or "[laterWhole]"));
            found.AddRange(reads.Where(r => r.Alias is "[later]" or "[laterWhole]").OrderBy(r => r.Alias, StringComparer.Ordinal));
        }

        return found;
    }

    /// <summary>Runs that end no mark: nine of ten are of a month nobody asks about, the others replaced ones of the month from before the marks.</summary>
    private static async Task OtherRunsAsync(EcrDbContext db, TestDocument chain, int period, int runs)
        => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT {chain.ProjectId}, CASE WHEN n.n % 10 = 0 THEN {period} ELSE 202501 END, {chain.DocumentId}, N'Superseded', {Now.AddDays(-1)}, {Now.AddDays(-1)}
              FROM (SELECT TOP ({runs}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                      FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
            """);

    private static List<StaleDocumentRow> Sorted(List<StaleDocumentRow> rows) => [.. rows.OrderBy(r => r.DocumentId)];

    /// <summary>The marks as both statements looked for them before the change, word for word: from every document there is. Kept only here.</summary>
    private static async Task<List<StaleDocumentRow>> FormerMarksAsync(EcrDbContext db, int period)
        => Sorted(await db.Database
            .SqlQuery<StaleDocumentRow>($"""
                SELECT dd.Id AS DocumentId, MIN(m.ChangedAt) AS Since
                  FROM doc.Document AS dd
                  JOIN aud.RowChange AS m
                    ON m.DocumentId = dd.Id AND m.PeriodKey = {period} AND m.Origin = N'RegistryChanged'
                   AND NOT EXISTS (SELECT 1
                                     FROM calc.CalculationRun AS nr
                                    WHERE nr.ProjectId = dd.ProjectId AND nr.PeriodKey = {period}
                                      AND (nr.DocumentId IS NULL OR nr.DocumentId = dd.Id)
                                      AND nr.Status IN (N'Current', N'Superseded', N'Succeeded')
                                      AND nr.StartedAt > m.ChangedAt)
                 GROUP BY dd.Id
                """)
            .ToListAsync());

    /// <summary>Runs both statements and notes what is over the limit.</summary>
    private async Task MeasureAsync(string statistics, int period, long[] expected, List<string> over)
    {
        const long OfMonth = DocumentsWithRun + DocumentsWithMark + 1;   // and the one of the builder
        const int PageSize = 51;
        long[] all = [.. expected.Order()];
        var readers = new (string Name, long[] Expected, Func<EcrDbContext, Task<List<long>>> ReadAsync)[]
        {
            ("map", all, async c => [.. (await StaleResultsByIdsQuery.PeriodDocuments(c, period).ToListAsync()).Select(r => r.DocumentId)]),
            ("list", all, async c => [.. (await StaleResultsQuery.Documents(c, period).ToListAsync()).Select(r => r.DocumentId)]),
            ("page", [.. all.Take(PageSize)], c =>
            {
                var outdated = StaleResultsQuery.Documents(c, period).Select(r => r.DocumentId);
                return c.Documents.Where(d => outdated.Contains(d.Id)).OrderBy(d => d.Id).Take(PageSize).Select(d => d.Id).ToListAsync();
            }),
        };
        foreach (var (name, answer, readAsync) in readers)
        {
            var capture = new Capture();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(database.ConnectionString).AddInterceptors(capture).Options);
            db.Database.SetCommandTimeout(300);
            var rows = await readAsync(db);
            Assert.Equal(answer, rows.Order());

            var command = Assert.Single(capture.Commands);
            var reads = await ReadsAsync(command);
            output.WriteLine($"{statistics}, {name}: {reads.Sum(r => r.Pages)} pages in all\n{string.Join('\n', reads)}");

            // The document of each run (up to three times in a statement) and the documents of the projects that have the month. Not [d]:
            // that is the list itself, which the page goes through in the order of its key.
            var documents = reads.Where(r => r is { Table: "[Document]", Alias: not "[d]" }).ToList();
            Check("documents", documents, rowsLimit: 10 * OfMonth, pagesLimit: 30 * OfMonth);

            // A mark is sought by document and month in each part of the journal (one for each month of time).
            var marks = reads.Where(r => r is { Table: "[RowChange]", Alias: "[m]" }).ToList();
            Assert.NotEmpty(marks);
            Check("marks", marks, rowsLimit: 4 * OfMonth, pagesLimit: 60 * OfMonth);

            void Check(string what, List<Read> of, long rowsLimit, long pagesLimit)
            {
                var (readRows, readPages) = (of.Sum(r => r.Rows), of.Sum(r => r.Pages));
                if (readRows > rowsLimit || readPages > pagesLimit)
                {
                    over.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{statistics}, {name}, {what}: {readRows} rows (limit {rowsLimit}), {readPages} pages (limit {pagesLimit})\n  {string.Join("\n  ", of)}"));
                }
            }
        }
    }

    /// <summary>One portion: the documents of a project of another month, each with a mark there.</summary>
    private static async Task OtherDocumentsAsync(EcrDbContext db, TestDocument other)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
            SELECT {other.ProjectId}, CONCAT(N'OTHER-', n.n), {Now}, 1, {Now}, 1
              FROM (SELECT TOP ({OtherDocuments}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                      FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
            INSERT INTO aud.RowChange
                (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin, CorrelationId)
            SELECT {Now}, d.Id, {other.PeriodKey.Value}, 1, {other.TableDefId}, 0, N'', 3, 0, {CellChangeOrigins.RegistryChanged}, N'REG'
              FROM doc.Document AS d
             WHERE d.ProjectId = {other.ProjectId};
            """);
        await db.Database.ExecuteSqlRawAsync("CHECKPOINT;");
        Assert.Equal(OtherDocuments + 1, await db.Documents.CountAsync(d => d.ProjectId == other.ProjectId));
    }

    /// <summary>
    /// The month: documents with a run and a number, every second of them edited after it, and documents without a run that have a mark.
    /// </summary>
    /// <returns>The documents that are out of date.</returns>
    private static async Task<long[]> MonthAsync(EcrDbContext db, TestDocument month, int version, int period)
    {
        foreach (var (prefix, count) in new[] { ("RUN", DocumentsWithRun), ("MARK", DocumentsWithMark) })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
                SELECT {month.ProjectId}, CONCAT({prefix}, N'-', n.n), {Now}, 1, {Now}, 1
                  FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) AS n;
                """);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, {period}, d.Id, N'Current', {Now}, {Now}
              FROM doc.Document AS d
             WHERE d.ProjectId = {month.ProjectId} AND d.BusinessKey LIKE N'RUN-%';
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.Id, {version}, {period}, r.DocumentId, N'row-1', N'E_CO2',
                   CAST(1 AS decimal(34,16)), unit.Id
              FROM calc.CalculationRun AS r
             CROSS JOIN (SELECT MIN(u.Id) AS Id FROM uom.Unit AS u) AS unit
             WHERE r.ProjectId = {month.ProjectId} AND r.PeriodKey = {period};
            """);

        var ofMonth = await db.Documents.Where(d => d.ProjectId == month.ProjectId)
            .OrderBy(d => d.Id).Select(d => new { d.Id, d.BusinessKey }).ToListAsync();
        long[] edited = [.. ofMonth.Where(d => d.BusinessKey.StartsWith("RUN-", StringComparison.Ordinal)).Select(d => d.Id).Where((_, i) => i % 2 == 0)];
        long[] marked = [.. ofMonth.Where(d => d.BusinessKey.StartsWith("MARK-", StringComparison.Ordinal)).Select(d => d.Id)];
        Assert.Equal(DocumentsWithRun / 2, edited.Length);
        Assert.Equal(DocumentsWithMark, marked.Length);
        foreach (var document in edited)
        {
            await MarkAsync(db, document, period, Now.AddHours(1), CellChangeOrigins.UserEdit);
        }

        foreach (var document in marked)
        {
            await MarkAsync(db, document, period, Now.AddHours(1));
        }

        return [.. edited, .. marked];
    }

    private static async Task<long> DocumentAsync(EcrDbContext db, TestDocument chain, string key)
    {
        var document = new Document(chain.ProjectId, $"{key}-{chain.ProjectId}", 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync(CancellationToken.None);
        return document.Id;
    }

    /// <summary>An entry of the row journal without a row; by default the mark of a changed registry.</summary>
    private static async Task MarkAsync(
        EcrDbContext db, long document, int period, DateTime at, string origin = CellChangeOrigins.RegistryChanged)
        => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange
                (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin, CorrelationId)
            VALUES ({at}, {document}, {period}, 1, 1, 0, N'', 3, 0, {origin}, N'REG');
            """);

    /// <summary>A run of one document or, without a document, of the whole project.</summary>
    private static async Task<long> RunAsync(
        EcrDbContext db, TestDocument chain, int period, long? document, string status, DateTime startedAt)
    {
        if (document is { } own)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                VALUES ({chain.ProjectId}, {period}, {own}, {status}, {startedAt}, {startedAt});
                """);
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                VALUES ({chain.ProjectId}, {period}, NULL, {status}, {startedAt}, {startedAt});
                """);
        }

        return await db.CalculationRuns.Where(r => r.ProjectId == chain.ProjectId).MaxAsync(r => r.Id);
    }

    private static async Task ResultAsync(EcrDbContext db, long run, int version, int period, long document)
        => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, {run}, {version}, {period}, {document}, N'row-1', N'E_CO2',
                   CAST(1 AS decimal(34,16)), unit.Id
              FROM (SELECT MIN(u.Id) AS Id FROM uom.Unit AS u) AS unit;
            """);

    /// <summary>A new methodology with one version.</summary>
    private static async Task<int> VersionAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(
            EcrCode.Create($"OR_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Outdated results" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync(CancellationToken.None);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync(CancellationToken.None);
        return version.Id;
    }

    private static async Task RefreshStatisticsAsync(EcrDbContext db)
        => await db.Database.ExecuteSqlRawAsync("""
            UPDATE STATISTICS doc.Document WITH FULLSCAN;
            UPDATE STATISTICS doc.Period WITH FULLSCAN;
            UPDATE STATISTICS doc.Project WITH FULLSCAN;
            UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;
            UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN;
            UPDATE STATISTICS calc.CalculationResult WITH FULLSCAN;
            UPDATE STATISTICS aud.RowChange WITH FULLSCAN;
            UPDATE STATISTICS aud.CellChange WITH FULLSCAN;
            """);

    /// <summary>The operators of the actual plan that read a table. The statement is compiled anew for its own month.</summary>
    private async Task<List<Read>> ReadsAsync(Captured captured)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "SET STATISTICS XML ON;";
            await setup.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
#pragma warning disable CA2100 // The text is the query of the product.
        command.CommandText = captured.Text + "\nOPTION (RECOMPILE)";
#pragma warning restore CA2100
        foreach (var parameter in captured.Parameters)
        {
            command.Parameters.Add((SqlParameter)((ICloneable)parameter).Clone());
        }

        string? plan = null;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase))
                    {
                        plan = reader.GetString(0);
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        Assert.NotNull(plan);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var reads = new List<Read>();
        foreach (var op in XDocument.Parse(plan).Descendants(ns + "RelOp"))
        {
            if (op.Elements().Elements(ns + "Object").FirstOrDefault() is not { } source)
            {
                continue;
            }

            var threads = op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").ToList();
            long Sum(string name, string instead) => threads
                .Sum(t => long.Parse((string?)t.Attribute(name) ?? (string?)t.Attribute(instead) ?? "0", CultureInfo.InvariantCulture));
            reads.Add(new Read(
                (string?)source.Attribute("Table") ?? string.Empty,
                (string?)source.Attribute("Alias") ?? string.Empty,
                $"{(string?)op.Attribute("PhysicalOp")} {(string?)source.Attribute("Index")}",
                Sum("ActualRowsRead", "ActualRows"),
                Sum("ActualLogicalReads", "ActualLogicalReads"),
                Sum("ActualExecutions", "ActualExecutions")));
        }

        return reads;
    }

    /// <summary>What one operator read of a table.</summary>
    private sealed record Read(string Table, string Alias, string How, long Rows, long Pages, long Executions);

    private sealed record Captured(string Text, IReadOnlyList<SqlParameter> Parameters);

    /// <summary>Remembers the statements that were sent.</summary>
    private sealed class Capture : DbCommandInterceptor
    {
        public List<Captured> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(new Captured(
                command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
