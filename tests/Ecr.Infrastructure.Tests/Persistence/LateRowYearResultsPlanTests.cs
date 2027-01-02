// tests/Ecr.Infrastructure.Tests/Persistence/LateRowYearResultsPlanTests.cs
using System.Data.Common;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F420: what the question about the results of the year costs, whoever asks it first. The server plans a statement for the values of the first
/// call and keeps the plan. The program asks at its start about a document and a month nobody has; planned for that, the statement took twelve
/// processors, 99 MB and 4,496 pages for a document without an approved sheet, instead of 14 pages.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F420")]
public sealed class LateRowYearResultsPlanTests(ITestOutputHelper output)
{
    private const int First = 203001;
    private const int FewRows = 2;
    private const int ManyRows = 300;

    /// <summary>Without an approved first month: measured 4 pages.</summary>
    private const int PagesOfNothing = 20;

    private static readonly string[] Codes = ["FEW", "MANY", "OPEN"];

    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns)]
    [InlineData(TemplateLayout.PerMonthCopies)]
    public async Task Price_and_answer_are_the_same_whoever_asks_first(TemplateLayout layout)
    {
        var own = SqlServerFixture.WithOwnDatabase("_lateplan" + (int)layout);
        await own.InitializeAsync();
        try
        {
            var (few, many, open) = await ArrangeAsync(own, layout);
            var ofYear = layout == TemplateLayout.YearWithMonthColumns;
            var recorder = new Recorder();
            await using var db = own.CreateContext(recorder);

            var report = new List<string>();
            var prices = new List<(long Few, long Many)>();
            foreach (var maker in new[] { long.MaxValue, open, few, many })
            {
                await using (var other = own.CreateContext())
                {
                    await other.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
                }

                _ = await AskAsync(db, maker, maker == long.MaxValue ? [209912] : Year);
                var ofOpen = await MeasureAsync(open, Year);
                var ofFew = await MeasureAsync(few, Year);
                var ofMany = await MeasureAsync(many, Year);
                report.Add($"{layout}, first asked for {maker}: no approved sheet {ofOpen}, {FewRows} late rows {ofFew}, {ManyRows} late rows {ofMany}");
                output.WriteLine(report[^1]);
                prices.Add((ofFew.Pages, ofMany.Pages));

                Assert.True(ofOpen is { Commands: 1, Rows: 0, Pages: <= PagesOfNothing }, report[^1]);
                Assert.True((ofFew.Rows, ofMany.Rows) == (ofYear ? (FewRows, ManyRows) : (0, 0)), report[^1]);
                Assert.True(ofYear || ofMany is { Commands: 1, Pages: <= PagesOfNothing }, report[^1]);
            }

            // Another plan costs many times as much; a few pages of 7,400 are the server's own (11 once on SQL Server 2019).
            Assert.True(IsOnePrice(prices.Select(p => p.Few)) && IsOnePrice(prices.Select(p => p.Many)), string.Join('\n', report));

            static bool IsOnePrice(IEnumerable<long> pages) => pages.Max() <= pages.Min() + 2 + (pages.Min() / 100);

            // One month and a year: the same commands.
            Assert.Equal((await MeasureAsync(many, [First])).Commands, (await MeasureAsync(many, Year)).Commands);

            // The plan can only follow what is a parameter: the large statement gets no month and no document.
            var large = recorder.All.Where(c => c.Text.Contains("late.firstRow", StringComparison.Ordinal)).ToList();
            Assert.Equal(ofYear, large.Count > 0);
            Assert.All(large, c => Assert.Equal("@calculated, @lateApprovals", c.Parameters));

            async Task<(int Commands, int Rows, long Pages)> MeasureAsync(long document, int[] months)
            {
                var (pages, (commands, rows)) = await PagesOf.SmallestAsync(db, async () =>
                {
                    var before = recorder.All.Count;
                    var found = await AskAsync(db, document, months);
                    return (recorder.All.Count - before, found);
                });
                return (commands, rows, pages);
            }
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>The approved sheets are read first and asked about after that. A sheet returned in between is not approved any more and gives no entry.</summary>
    /// <remarks>
    /// The return clears the mark of the rows (<c>CK_ApprState_Content</c>), so a late row drops out by itself. A late column has a record of its own;
    /// the program removes it in the return, here it stays, so that only the state of the sheet decides.
    /// </remarks>
    [Fact]
    public async Task Sheet_returned_between_the_two_reads_drops_out()
    {
        var own = SqlServerFixture.WithOwnDatabase("_latereturned");
        await own.InitializeAsync();
        try
        {
            var (few, _, _) = await ArrangeAsync(own, TemplateLayout.YearWithMonthColumns);
            await using (var untouched = own.CreateContext())
            {
                Assert.Equal(1, await untouched.Database.ExecuteSqlAsync($"""
                    INSERT wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                    SELECT a.Id, c.Id
                    FROM wf.ApprovalState a
                    JOIN cfg.TableDef t ON t.SheetDefId = a.SheetDefId
                    JOIN cfg.ColumnDef c ON c.TableDefId = t.Id AND c.Code = N'Z1'
                    WHERE a.DocumentId = {few}
                    """));
                Assert.Equal(FewRows, await AskAsync(untouched, few, Year));
            }

            var between = new BeforeTheSecondRead(async () =>
            {
                await using var other = own.CreateContext();
                Assert.Equal(1, await other.ApprovalStates.Where(a => a.DocumentId == few)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(a => a.Status, DocumentStatus.Draft).SetProperty(a => a.ApprovedRowMark, (long?)null)));
            });
            await using var db = own.CreateContext(between);

            Assert.Equal(0, await AskAsync(db, few, Year));
            Assert.Equal(1, between.Times);
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static int[] Year => [.. Enumerable.Range(0, 12).Select(m => First + m)];

    /// <summary>The late rows of the document's columns, the most of one column.</summary>
    private static async Task<int> AskAsync(EcrDbContext db, long document, int[] months)
        => (await LateRowYearResults.ListAsync(db, exclusion: null, document, months, CancellationToken.None))
            .SelectMany(m => m).Select(r => r.AffectedCount ?? 0).DefaultIfEmpty().Max();

    /// <summary>Three documents of one template: approved before a few rows, approved before many, not approved at all.</summary>
    private static async Task<(long Few, long Many, long Open)> ArrangeAsync(SqlServerFixture own, TemplateLayout layout)
    {
        var f = await PurgeKit.ArrangeAsync(own, First);
        await using var db = own.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)layout} WHERE Id = {f.Document.TemplateVersionId}");
        var columns = Enumerable.Range(1, 3)
            .Select(i => new ColumnDef(
                f.Document.TableDefId, EcrCode.Create($"Z{i}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Z" }), 90 + i, CellDataType.Calculated))
            .ToArray();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(columns.Select(c => new CalculationBinding(f.Document.TableDefId, c.Id, f.MethodologyId, c.Code, "{}")));
        (await db.MethodologyVersions.SingleAsync(v => v.MethodologyId == f.MethodologyId))
            .Publish(publishedByUserId: 1, "synthetic", new DateOnly(2029, 1, 1), testsPassed: true, T0);
        var documents = Codes.Select(code => new Document(f.Document.ProjectId, code, 1, T0)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();

        var month = new PeriodKey(First);
        foreach (var (document, rows) in documents.Zip([FewRows, ManyRows, FewRows]))
        {
            var instance = document.Id * 1000;
            db.TableInstances.Add(new TableInstance(month, instance, document.Id, f.Document.TableDefId, T0));
            db.TableRows.AddRange(Enumerable.Range(1, rows).Select(r => new TableRow(month, instance + r, instance, RowKey.Create($"R{r}"), r, T0)));
            if (document != documents[2])
            {
                var state = new ApprovalState(document.Id, f.Document.SheetDefId, First);
                state.Submit(1, T0);
                db.ApprovalStates.Add(state);
            }
        }

        await db.SaveChangesAsync();
        await db.ApprovalStates.ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Status, DocumentStatus.Approved).SetProperty(a => a.ApprovedRowMark, 0L));
        await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats");
        return (documents[0].Id, documents[1].Id, documents[2].Id);
    }

    /// <summary>Does something once the approved sheets are known and before anything is asked about them.</summary>
    private sealed class BeforeTheSecondRead(Func<Task> act) : DbCommandInterceptor
    {
        public int Times { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Times == 0 && command.Parameters.Contains("@lateApprovals"))
            {
                Times++;
                await act();
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Text, string Parameters)> All { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            All.Add((command.CommandText, string.Join(", ", command.Parameters.Cast<DbParameter>().Select(p => p.ParameterName).Order(StringComparer.Ordinal))));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}