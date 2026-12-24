using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The return of a sheet beside other sheets of its template and beside another template.</summary>
public sealed partial class SheetReturnMaterializationTests
{
    /// <summary>
    /// perf-reopen-year-sheets, other data: a year sheet, a sheet kept once a year by the old flag of the installation, and a copy per
    /// month. The returned sheet gets its months again; a sheet of the same version that its formulas do not read, and a document of
    /// another template with the same layout, are not asked for.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: all year sheets instead of <c>sheets.Contains(t.SheetDefId)</c> in <c>YearSheetsHeldBackByAsync</c> - the neighbour is asked for,
    /// red; <c>allMonthTables</c> passed as <c>false</c> - the flag case is red.
    /// </remarks>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, false, true)]
    [InlineData(TemplateLayout.PerMonthCopies, true, true)]
    [InlineData(TemplateLayout.PerMonthCopies, false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "perf-reopen-year-sheets")]
    public async Task A_return_asks_only_for_its_own_sheet(TemplateLayout layout, bool allVersions, bool wholeYear)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var returned = await builder.BuildAsync(202605, columnCount: 2, rowCount: 2, layoutKind: TableLayoutKind.MonthsInColumns);
        var neighbour = await builder.AddTableAsync(returned, TableLayoutKind.MonthsInColumns, monthColumns: 0, rowCount: 1);
        var other = await builder.BuildAsync(202605, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        await using var db = builder.CreateContext();

        var sheet = new SheetDef(
            returned.TemplateVersionId, EcrCode.Create($"NEXT_{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Neighbour" }), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        await db.TableDefs.Where(t => t.Id == neighbour.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(t => t.SheetDefId, sheet.Id));

        var june = await builder.AddPeriodInstanceAsync(returned, new PeriodKey(202606));
        await builder.AddPeriodInstanceAsync(neighbour, new PeriodKey(202606));
        await builder.AddPeriodInstanceAsync(other, new PeriodKey(202606));
        int[] projects = [returned.ProjectId, other.ProjectId];
        foreach (var period in await db.Periods.Where(p => projects.Contains(p.ProjectId)).ToListAsync())
        {
            period.TransitionTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        int[] versions = [returned.TemplateVersionId, other.TemplateVersionId];
        await db.TemplateVersions.Where(v => versions.Contains(v.Id)).ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, layout));
        foreach (var document in new[] { returned, neighbour, other })
        {
            var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == document.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
            await MapAsync(db, document.ColumnDefIds[1], rowKey);
        }

        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(allVersions);
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        await new MaterializationScheduler(db, jobs, monthRouter: router).EnqueueAfterSheetReturnAsync(
            returned.DocumentId, returned.SheetDefId, 202606, CancellationToken.None);

        var asked = jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<MaterializeTask>().Select(t => t.TableInstanceId).Order();
        long[] expected = wholeYear ? [returned.TableInstanceId, june.TableInstanceId] : [june.TableInstanceId];
        Assert.Equal(expected.Order(), asked);
    }
}
