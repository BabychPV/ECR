using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

public sealed partial class ExcelImportMonthRoutingTests
{
    /// <summary>
    /// A workbook with the number a cell of another month already holds: no row of either month is claimed, nothing is calculated again, and the answer names
    /// the version that was sent. Beside a changed cell only the row of the unchanged one is left alone.
    /// </summary>
    /// <param name="another">A cell of the whole year (kept in January) changes with it.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task A_workbook_leaves_the_rows_of_an_unchanged_cell_of_another_month(bool another)
    {
        var world = await ArrangeAsync(closedMonths: []);
        await ApplyAsync(world, another: false);
        var (october, november, january) = await VersionsAsync(world);

        var (answer, seeds, owners) = await ApplyAsync(world, another);

        var after = await VersionsAsync(world);
        Assert.Equal(november, after.November);
        Assert.Equal(another, january != after.January);
        Assert.Equal(another, october != after.October);
        Assert.Equal(after.October, answer.RowVersions[world.RowKey]);
        Assert.Empty(seeds);
        Assert.Equal(another ? [202601] : [], owners.Select(o => o.PeriodKey));
        Assert.Contains((202611, 5m, world.Doc.MonthColumnDefIds[10]), await StoredAsync(world));
    }

    private async Task<(PatchCellsResponse Answer, List<RecalculationSeed> Seeds, List<PatchCellsHandler.WorkbookOwnerRecalc> Owners)> ApplyAsync(
        World world, bool another)
    {
        await using var db = CreateContext();
        var (patch, uow) = Patch(db, world.Doc.ProjectId, []);
        var stored = (await StoredAsync(world)).Where(c => c.Period == 202611).Select(c => (object?)c.Value).SingleOrDefault();
        List<PatchCell> cells = [new(world.Codes[CodeIndex("M11")], 5m, Expected: new ExpectedCellValue(stored))];
        if (another)
        {
            cells.Add(new PatchCell(world.Codes[CodeIndex("PLAIN")], 9m, Expected: new ExpectedCellValue(null)));
        }

        var version = (await VersionsAsync(world)).October;
        var (seeds, owners) = (new List<RecalculationSeed>(), new List<PatchCellsHandler.WorkbookOwnerRecalc>());
        IReadOnlyList<PatchCellsResponse> answers = [];
        await uow.ExecuteInTransactionAsync(
            async ct => answers = await patch.HandleWorkbookAsync(
                [new PatchCellsRequest(world.Doc.TableInstanceId, Oct, CellChangeOrigins.Import, [new PatchRow(world.RowKey, version, cells)])],
                seeds, new List<RowWindowChange>(), ct, ownerRecalcs: owners),
            CancellationToken.None);
        return (Assert.Single(answers), seeds, owners);
    }

    private async Task<(string October, string November, string January)> VersionsAsync(World world)
    {
        await using var db = CreateContext();
        async Task<string> OfAsync(int period, long id)
            => Convert.ToBase64String(await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == period && r.Id == id).Select(r => r.RowVersion).SingleAsync());
        return (await OfAsync(Oct, world.Doc.RowIds[0]), await OfAsync(202611, world.November.RowIds[0]), await OfAsync(202601, world.January.RowIds[0]));
    }
}
