// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListYearPriceTests.cs
using System.Data.Common;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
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
/// The strip above the document list for a year, the readiness of a year for the archive and the campaign by months read about the same for every cell
/// (sheet × month), however many sheets a document has and however many documents there are, in its project or in others.
/// </summary>
/// <remarks>
/// Pages decide, the smallest of several calls (<see cref="PagesOf"/>): it counts the worktables of a statement too, which its plan does not name. Mutation: work the rule out per row again
/// (<c>SqlStateSheetDefIdForVersion</c> in <c>PeriodSheetScope.SqlStateSheetDefIdYearTable</c>): a cell costs 30 to 38 pages at every size,
/// so its limit turns red, not the comparison of sizes. Read the documents of the strip from
/// <c>doc.Document</c> without <c>@pssProjects</c>: the small project pays for the 1,000 documents, on SQL Server 2025 (88 pages for a cell).
/// The same for one month: two or three pages for each of the 1,000, on SQL Server 2019 too.
/// Take <c>FORCESEEK</c> off <c>doc.DocumentSheet</c> in the strip, or its index: the same project beside them costs 78 pages for a cell instead of 19, there too.
/// Take <c>FORCESEEK</c> off <c>doc.Document</c> in <c>PeriodSheetScope.YearSheetTables</c>: beside ONE project of 3,000 documents the sheets of all of them are
/// read, about four pages for each, on SQL Server 2025. Spread over three projects they are not: the server goes by the average size of a project.
/// Take <c>NameOverrideL10n</c> out of the index: the archive looks each cell's sheet up in the table, 10 pages for a cell instead of 8, on SQL Server 2025.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DocumentListYearPriceTests(ITestOutputHelper output)
{
    private const int Months = 12;

    /// <summary>9 to 22 for every size and reader here, on SQL Server 2019 and 2025; with the rule per row 30 to 38.</summary>
    private const int PagesOfCell = 25;

    [Fact]
    public async Task A_cell_of_the_year_costs_the_same_with_more_sheets_and_more_documents()
    {
        var own = SqlServerFixture.WithOwnDatabase("_yearprice");
        await own.InitializeAsync();
        try
        {
            // The stand has few documents and many versions of its templates: there the rule per row reads all sheets of all versions for each cell.
            var small = await MeasureAsync(own, documents: 3, sheets: 20, otherVersions: 0);
            var versions = await MeasureAsync(own, documents: 3, sheets: 20, otherVersions: 10);
            var sheets = await MeasureAsync(own, documents: 3, sheets: 60, otherVersions: 0);
            var documents = await MeasureAsync(own, documents: 40, sheets: 20, otherVersions: 0);
            var numbers = string.Join('\n', small.Concat(versions).Concat(sheets).Concat(documents));

            for (var i = 0; i < small.Count; i++)
            {
                foreach (var more in new[] { versions[i], sheets[i], documents[i] })
                {
                    Assert.True(more.Commands == small[i].Commands, numbers);
                    Assert.True(more.PerCell <= small[i].PerCell * 1.25, numbers);
                }
            }
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>
    /// What the strip of a year may cost more for a cell beside others, however many they are. With more documents in the statistics the server expects
    /// the months of a sheet to be asked for again and keeps them in a table spool: two pages for each row it writes, and a cell is a row.
    /// It is not the depth of an index: a cell looks nothing up in a table that has grown.
    /// </summary>
    private const double SpoolOfCell = 2;

    [Fact]
    public async Task A_small_project_does_not_pay_for_a_thousand_documents_of_others()
    {
        var own = SqlServerFixture.WithOwnDatabase("_yearothers");
        await own.InitializeAsync();
        try
        {
            var project = await ArrangeAsync(own, documents: 3, sheets: 20, otherVersions: 0);
            var alone = await MeasureProjectAsync(own, project, documents: 3, sheets: 20);
            alone.Add(await MonthAsync(own, project));
            var large = await ArrangeAsync(own, documents: 1000, sheets: 20, otherVersions: 0);
            var beside = await MeasureProjectAsync(own, project, documents: 3, sheets: 20);
            beside.Add(await MonthAsync(own, project));

            // Into the same project: with two projects, one of them large, the average one looks large to the server.
            await GrowAsync(own, large, documents: 2000);
            var besideMore = await MeasureProjectAsync(own, project, documents: 3, sheets: 20);
            besideMore.Add(await MonthAsync(own, project));
            var numbers = string.Join('\n', alone.Concat(beside).Concat(besideMore));
            for (var i = 0; i < alone.Count; i++)
            {
                Assert.True(beside[i].Commands == alone[i].Commands, numbers);
                var spool = alone[i].Name == "strip" ? SpoolOfCell : 0;
                Assert.True(beside[i].PerCell <= (alone[i].PerCell * 1.25) + spool, numbers);

                // The sharp one: three times as many others change nothing.
                Assert.True(besideMore[i].Commands == alone[i].Commands, numbers);
                Assert.True(besideMore[i].PerCell <= beside[i].PerCell * 1.1, numbers);
            }
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private async Task<List<Cost>> MeasureAsync(SqlServerFixture own, int documents, int sheets, int otherVersions)
        => await MeasureProjectAsync(own, await ArrangeAsync(own, documents, sheets, otherVersions), documents, sheets);

    private async Task<List<Cost>> MeasureProjectAsync(SqlServerFixture own, int project, int documents, int sheets)
    {
        var cells = documents * sheets * Months;
        return
        [
            await CostAsync(own, "strip", documents, sheets, async db =>
            {
                var strip = await new DocumentListSummaryStore(db).SummarizeYearAsync(project, 2026, null, null, null, CancellationToken.None);
                Assert.Equal((documents, cells), (strip.Draft, strip.SheetsTotal));
            }),
            await CostAsync(own, "archive", documents, sheets, async db =>
                Assert.Equal(cells, (await new ArchiveReadinessStore(db).ReadAsync(project, DocumentListLoadWorld.Now, CancellationToken.None)).Sheets.Count)),
            await CostAsync(own, "campaign", documents, sheets, async db =>
                Assert.Equal(cells, (await new CampaignSummaryStore(db).NotSubmittedSheetsByPeriodAsync(project, CancellationToken.None)).Values.Sum())),
        ];
    }

    /// <summary>The strip for one month; its cells are counted as if they were a year's, so only the comparison says something about it.</summary>
    private Task<Cost> MonthAsync(SqlServerFixture own, int project)
        => CostAsync(own, "month", documents: 3, sheets: 20, async db =>
            Assert.Equal(60, (await new DocumentListSummaryStore(db).SummarizeAsync(project, 202603, null, null, null, CancellationToken.None)).SheetsTotal));

    private async Task<Cost> CostAsync(SqlServerFixture own, string name, int documents, int sheets, Func<EcrDbContext, Task> read)
    {
        var counter = new CommandCounter();
        await using var db = own.CreateContext(counter);
        db.Database.SetCommandTimeout(180);
        var (pages, commands) = await PagesOf.SmallestAsync(db, async () =>
        {
            db.ChangeTracker.Clear();
            counter.Count = 0;
            await read(db);
            return counter.Count;
        });

        // Asked here, not at the end: the rule per row takes minutes for the larger sizes.
        var cost = new Cost(name, documents, sheets, commands, pages);
        output.WriteLine(cost.ToString());
        Assert.True(cost.PerCell <= PagesOfCell, cost.ToString());
        return cost;
    }

    /// <summary>A project whose documents move to a second version of the template in July: every sheet is matched by its code in both halves.</summary>
    private static async Task<int> ArrangeAsync(SqlServerFixture own, int documents, int sheets, int otherVersions)
    {
        await using var db = own.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (template, v1) = await DocumentListLoadWorld.TemplateAsync(db, "YP" + tag);
        var v2 = new TemplateVersion(template.Id, "2", 1, DocumentListLoadWorld.Now, v1.Id);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync();
        var composition = Enumerable.Range(1, sheets).Select(i =>
        {
            DocumentListLoadWorld.Sheet(db, v1, $"S{i:D2}{tag}", i);
            return DocumentListLoadWorld.Sheet(db, v2, $"S{i:D2}{tag}", i);
        }).ToList();
        for (var v = 0; v < otherVersions; v++)
        {
            var version = new TemplateVersion(template.Id, $"{v + 3}", 1, DocumentListLoadWorld.Now, v2.Id);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            for (var i = 1; i <= sheets; i++)
            {
                DocumentListLoadWorld.Sheet(db, version, $"S{i:D2}{tag}", i);
            }
        }

        var project = DocumentListLoadWorld.Project(db, "YP" + tag, v2.Id, await db.PeriodPolicies.Select(p => p.Id).FirstAsync());
        await db.SaveChangesAsync();

        db.ProjectTemplates.Add(new ProjectTemplate(project.Id, template.Id, v2.Id));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(project.Id, template.Id, 202601, v1.Id),
            new ProjectTemplateVersion(project.Id, template.Id, 202607, v2.Id));
        for (var month = 1; month <= Months; month++)
        {
            db.Periods.Add(new Period(project.Id, new PeriodKey(202600 + month), (byte)month,
                new DateOnly(2026, month, 1), new DateOnly(2026, month, DateTime.DaysInMonth(2026, month))));
        }

        for (var i = 0; i < documents; i++)
        {
            var document = new Document(project.Id, $"Y{i:D2}{tag}", 1, DocumentListLoadWorld.Now, template.Id);
            composition.ForEach(s => document.IncludeSheet(s.Id));
            db.Documents.Add(document);
        }

        await db.SaveChangesAsync();
        await db.Periods.Where(p => p.ProjectId == project.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.State, PeriodState.Open));
        await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats;");
        return project.Id;
    }

    /// <summary>More documents of a project, with the sheets of those it has.</summary>
    private static async Task GrowAsync(SqlServerFixture own, int project, int documents)
    {
        await using var db = own.CreateContext();
        var first = await db.Documents.AsNoTracking().Where(d => d.ProjectId == project).OrderBy(d => d.Id).FirstAsync();
        var sheets = await db.Set<DocumentSheet>().Where(s => s.DocumentId == first.Id).OrderBy(s => s.Id).Select(s => s.SheetDefId).ToListAsync();
        for (var i = 0; i < documents; i++)
        {
            var document = new Document(project, $"G{i:D4}{project}", 1, DocumentListLoadWorld.Now, first.TemplateId);
            sheets.ForEach(s => document.IncludeSheet(s));
            db.Documents.Add(document);
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats;");
    }

    private sealed record Cost(string Name, int Documents, int Sheets, int Commands, long Pages)
    {
        public double PerCell => (double)Pages / (Documents * Sheets * Months);

        public override string ToString() => $"{Name}: {Documents} documents x {Sheets} sheets, {Commands} commands, {Pages} pages, {PerCell:F1} for a cell";
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
