// tests/Ecr.Api.Tests/ApprovedMarkForecastTests.YearTotal.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;
using SharedCell = Ecr.Api.Tests.DocumentVersionMigrationTests.SharedCell;

namespace Ecr.Api.Tests;

/// <content>A total of the year follows the open months, so it puts the month that keeps it not out of date: the list must not name that one.</content>
public sealed partial class ApprovedMarkForecastTests
{
    private const int January = 209901;
    private static readonly int[] YearMonths = [January, 209902, March, April];

    /// <summary>
    /// One table for the year. January keeps C2, the total of March and April, and is approved; so is April of the sheet that reads it. The new version adds
    /// the months in another way. The total itself puts no month out of date; the approved number of April that is made of it would be another one today.
    /// </summary>
    /// <param name="readerHasNumber">April holds a number. Without one nothing is marked, and the check does not know it: one month too many.</param>
    /// <remarks>Mutation: let a total count as a number that all months share (<c>ChangedMonths.Calculate</c>) - the list names January.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_check_names_the_month_that_reads_another_total_of_the_year_and_not_the_one_that_keeps_it(bool readerHasNumber)
    {
        FromMonthWorld? built = null;
        try
        {
            using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
            {
                Migrate = false,
                FromPeriodKey = January,
                OpenPeriods = YearMonths,
                BeforeMigrateAsync = async world =>
                {
                    built = world;
                    await AddYearTotalAsync(world, approveMain: true, readerHasNumber).ConfigureAwait(false);
                    if (readerHasNumber)
                    {
                        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                        await ReadC2Async(db, world, monthBefore: false).ConfigureAwait(false);
                        await db.Database.ExecuteSqlAsync(
                            $"""
                             UPDATE v SET ValueNumeric = 30
                               FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
                               JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId JOIN cfg.TableDef AS t ON t.Id = v.TableDefId
                              WHERE i.DocumentId = {world.DocumentId} AND t.Code = N'TSR'
                             """).ConfigureAwait(false);
                    }
                },
            }).ConfigureAwait(true);
            Assert.Empty(await MarkedAsync(w).ConfigureAwait(true));
            Assert.True(w.App.Services.GetRequiredService<ITemplateLayoutRegistry>().IsYearVersion(w.TargetVersionId));

            var named = await NamedAsync(w).ConfigureAwait(true);
            await MigrateFromMonthAsync(w).ConfigureAwait(true);
            await CalculateAsync(w, YearMonths).ConfigureAwait(true);

            // 10 + 20 before, twice as much now: the total has changed, or the case says nothing.
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var total = await db.CellValues.AsNoTracking()
                .Where(v => v.ColumnDefId == w.S.TargetColumns["C2"] && v.PeriodKeyValue == January && v.TableRowId == w.S.Doc.RowIds[0])
                .Select(v => v.ValueNumeric).SingleAsync().ConfigureAwait(true);
            Assert.True(total == 60m, $"{total}\n{await WhyAsync(w).ConfigureAwait(true)}");
            int[] marked = readerHasNumber ? [April] : [];
            Assert.True(marked.SequenceEqual(await MarkedAsync(w).ConfigureAwait(true)), await WhyAsync(w).ConfigureAwait(true));
            Assert.True(named is [("SHR", April)], $"{string.Join("; ", named)}\n{await WhyAsync(w).ConfigureAwait(true)}");
        }
        finally
        {
            if (built is not null)
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                await YearLayoutCleanup.ResetAsync(db, [built.SourceVersionId, built.TargetVersionId]).ConfigureAwait(true);
            }
        }
    }

    private async Task AddYearTotalAsync(FromMonthWorld w, bool approveMain, bool readerOfApril = false)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var shared = w.S.Doc.ColumnDefIds[1];
        var months = await AddMonthsToVersionAsync(db, w.SourceVersionId, w.S.Doc.TableDefId).ConfigureAwait(false);
        await AddMonthsToVersionAsync(db, w.TargetVersionId, w.S.TargetTableDefId).ConfigureAwait(false);
        var source = await AddToVersionAsync(db, w.SourceVersionId, w.S.Doc.SheetDefId, w.S.Doc.TableDefId, shared, "[MARCH] + [APRIL]").ConfigureAwait(false);
        await AddToVersionAsync(
            db, w.TargetVersionId, w.S.TargetSheetDefId, w.S.TargetTableDefId, w.S.TargetColumns["C2"], "([MARCH] + [APRIL]) * 2").ConfigureAwait(false);
        await AddReadsOfTotalAsync(db, w.SourceVersionId, w.S.Doc.TableDefId).ConfigureAwait(false);
        await AddReadsOfTotalAsync(db, w.TargetVersionId, w.S.TargetTableDefId).ConfigureAwait(false);

        // The year keeps one number of C2, in January; a month keeps its own number.
        await db.Database.ExecuteSqlAsync(
            $"""
             DELETE v FROM doc.CellValue AS v WHERE v.ColumnDefId = {shared} AND v.PeriodKey BETWEEN 209902 AND {April};
             UPDATE doc.CellValue SET IsCalculated = 1, ValueNumeric = 30 WHERE ColumnDefId = {shared} AND PeriodKey = {January};
             INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
             VALUES ({March}, {w.Instances[March].RowIds[0]}, {months.March}, {w.S.Doc.TableDefId}, 10, 0, 0),
                    ({April}, {w.Instances[April].RowIds[0]}, {months.April}, {w.S.Doc.TableDefId}, 20, 0, 0);
             """).ConfigureAwait(false);

        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == w.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(source.Sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await PutSharedAsync(db, w.DocumentId, source, January, [new SharedCell(January, ReaderRow, null, Calculated: readerOfApril ? null : 3m)]).ConfigureAwait(false);

        // A month that was opened has its own table and rows. Without them April is no page of the sheet, and nothing marks its approval.
        await PutSharedAsync(db, w.DocumentId, source, April, [new SharedCell(April, ReaderRow, null, Calculated: readerOfApril ? 3m : null)]).ConfigureAwait(false);
        if (approveMain)
        {
            Approve(db, w, w.S.Doc.SheetDefId, January);
        }

        Approve(db, w, source.Sheet, April);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // The layout was changed behind the back of the running application: without this it treats the year sheet as one of a month, and the total stays.
        await w.App.Services.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The version keeps one table for the year, with a column for March and one for April.</summary>
    private static async Task<(int March, int April)> AddMonthsToVersionAsync(EcrDbContext db, int versionId, int tableDefId)
    {
        const string header = """{"en":"Month"}""";
        var ids = await InDraftAsync(db, versionId, async () => await db.Database.SqlQuery<int>(
            $"""
             SET NOCOUNT ON;
             DECLARE @new TABLE (Id int NOT NULL);
             UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {versionId};
             INSERT cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
             OUTPUT inserted.Id INTO @new
             VALUES ({tableDefId}, N'MARCH', {header}, 13, {(byte)CellDataType.Decimal}, 1, 3),
                    ({tableDefId}, N'APRIL', {header}, 14, {(byte)CellDataType.Decimal}, 1, 4);
             SELECT n.Id AS Value FROM @new AS n JOIN cfg.ColumnDef AS c ON c.Id = n.Id ORDER BY c.MonthNumber;
             """).ToListAsync().ConfigureAwait(false)).ConfigureAwait(false);
        return (ids[0], ids[1]);
    }

    private static async Task AddReadsOfTotalAsync(EcrDbContext db, int versionId, int tableDefId)
        => await InDraftAsync(db, versionId, async () =>
        {
            var formula = await db.FormulaDefs.Where(f => f.TableDefId == tableDefId).Select(f => f.Id).SingleAsync().ConfigureAwait(false);
            var order = 0;
            foreach (var month in await db.ColumnDefs.Where(c => c.TableDefId == tableDefId && c.IsMonthColumn).Select(c => c.Id).ToListAsync().ConfigureAwait(false))
            {
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    formula, dependsOnKind: 0, tableDefId, rowKey: null, month, filterJson: null, periodOffset: null, sortOrder: ++order));
            }

            return await db.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>What a published version reads and shows is closed: it is a draft for as long as the work takes.</summary>
    private static async Task<T> InDraftAsync<T>(EcrDbContext db, int versionId, Func<Task<T>> work)
    {
        var status = (byte)await db.TemplateVersions.Where(v => v.Id == versionId).Select(v => v.Status).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {versionId}").ConfigureAwait(false);
        var result = await work().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {status} WHERE Id = {versionId}").ConfigureAwait(false);
        return result;
    }
}
