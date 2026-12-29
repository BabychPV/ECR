// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.ClearedNumber.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Integration.RawData;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F145: a person empties a cell that the time window of its row fills. The next load brings the number of the source again.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The window has been read to its end, so nobody would ask for it again; the emptied cell is asked for once. A number the person typed
    /// before does not hold the cell either: an empty cell holds nothing.
    /// </summary>
    /// <param name="typedBefore">The person typed a number over the one of the source first.</param>
    /// <param name="monthOfTarget">The column belongs to this month, so the cell lies in another month than the row.</param>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_cell_a_person_emptied_gets_the_number_of_its_window_again(bool typedBefore, int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        Assert.Equal(5m, await NumberAsync(stand));
        if (typedBefore)
        {
            await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, 42m));
            await RunAsync(stand, source, now: Now.AddMinutes(30));
            Assert.Equal(42m, await NumberAsync(stand));
        }

        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: typedBefore ? 42m : 5m));
        Assert.Null(await NumberAsync(stand));
        await RunAsync(stand, source, now: Now.AddHours(1));
        Assert.Equal(5m, await NumberAsync(stand));

        var asked = source.Requests.Count;
        await RunAsync(stand, source, now: Now.AddHours(2));
        Assert.Equal(asked, source.Requests.Count);
    }

    /// <summary>
    /// The template of the document closes the month before the project does. Nobody can write into the cell any more, so the source is not asked for it
    /// every hour. An exception for the document opens it again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F145b")]
    public async Task An_emptied_cell_of_a_month_its_template_has_closed_is_not_asked_for()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: 5m));
        Assert.True(await IsQueuedHourlyAsync(stand));

        await CloseByTemplateAsync(stand);

        Assert.False(await IsQueuedHourlyAsync(stand));
        var asked = source.Requests.Count;
        await RunAsync(stand, source, now: DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(asked, source.Requests.Count);

        await ExecuteAsync(
            "INSERT INTO doc.DocumentPeriodReopen (DocumentId, PeriodKey, OpenedAt, OpenedByUserId, OpenUntil, Reason) "
            + $"VALUES ({stand.DocumentId}, 202601, SYSUTCDATETIME(), 1, DATEADD(day, 1, SYSUTCDATETIME()), N'correction')");
        Assert.True(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>The limit of the hourly look is for months that are open: one its template has closed does not take the place of another.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F145b")]
    public async Task A_month_its_template_has_closed_does_not_take_the_place_of_an_open_one()
    {
        await using var closed = await EmptiedStandAsync();
        await using var open = await EmptiedStandAsync();
        await CloseByTemplateAsync(closed);

        await using var db = sql.CreateContext();
        for (var draw = 0; draw < 20; draw++)
        {
            var table = Assert.Single(await EmptiedWindowCells.TablesAsync(db, false, 1, DateTime.UtcNow, null, CancellationToken.None));
            Assert.NotEqual(closed.InstanceId, table.TableInstanceId);
        }
    }

    private async Task<Stand> EmptiedStandAsync()
    {
        var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: 5m));
        return stand;
    }

    /// <summary>The template of the stand closes January 2026 in February; the project keeps it open.</summary>
    private async Task CloseByTemplateAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var policy = new PeriodPolicy(EcrCode.Create($"TW{Guid.NewGuid():N}"[..12]), 0, 1, 2, 60);
        db.PeriodPolicies.Add(policy);
        await db.SaveChangesAsync();
        var version = await db.Projects.Where(p => p.Id == stand.ProjectId).Select(p => p.TemplateVersionId).SingleAsync();
        var template = await db.TemplateVersions.Where(v => v.Id == version).Select(v => v.TemplateId).SingleAsync();
        await db.ProjectTemplates.Where(t => t.ProjectId == stand.ProjectId && t.TemplateId == template).ExecuteDeleteAsync();
        var ruled = new ProjectTemplate(stand.ProjectId, template, version);
        ruled.SetRule(ProjectTemplateRuleKind.Monthly, policy.Id, null, yearEndAutoReopen: false, Project.MaxWindowOffsetDays);
        db.ProjectTemplates.Add(ruled);
        await db.Projects.Where(p => p.Id == stand.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Active));
        await db.SaveChangesAsync();
    }

    /// <summary>The month that keeps the emptied cell is approved: the source is not asked and the cell stays as it was approved.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task An_emptied_cell_of_an_approved_month_stays_empty()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        await ApproveJanuaryAsync(stand);

        await RunAsync(stand, source, now: Now.AddHours(1));

        Assert.Null(await NumberAsync(stand));
        Assert.Single(source.Requests);
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>Nothing else is waiting in the table: the hourly job has to find it because of the emptied cell, and once it is filled no more.</summary>
    /// <param name="monthOfTarget">The column belongs to this month, so the cell lies in another month than the row.</param>
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_job_finds_the_table_of_an_emptied_cell(int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        Assert.False(await IsQueuedHourlyAsync(stand));

        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: 5m));
        Assert.True(await IsQueuedHourlyAsync(stand));

        await RunAsync(stand, source, now: DateTime.UtcNow.AddSeconds(1));
        Assert.False(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>
    /// The first load after the clearing meets a source that does not answer. The window ended long ago, so nothing but the emptied cell would ask
    /// again: the table stays in the hourly run, and the load after the failure brings the number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task An_emptied_cell_waits_for_its_number_while_the_source_does_not_answer()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var down = false;
        var source = new FakeWindowSource(Result(5m)) { Fail = _ => down };
        await RunAsync(stand, source);
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));

        down = true;
        await RunAsync(stand, source, now: DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(RowWindowValueStatus.SourceError, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        Assert.Equal(2, source.Requests.Count);
        Assert.True(await IsQueuedHourlyAsync(stand));
        Assert.True((await WindowReadAsync(stand))?.Failed);

        down = false;
        await RunAsync(stand, source, now: DateTime.UtcNow.AddHours(2));
        Assert.Equal(5m, await NumberAsync(stand));
        Assert.False(await IsQueuedHourlyAsync(stand));
        Assert.False((await WindowReadAsync(stand))?.Failed);
    }

    /// <summary>The cell emptied as the page does it: with the number seen there, which a cell kept in another month cannot do without.</summary>
    private static PatchCell Emptied(Stand stand, decimal seen) => new(stand.VolumeCode, null, Expected: new ExpectedCellValue(seen));

    /// <summary>What the page of the cell knows about the last reading of its window.</summary>
    private async Task<CellWindowRead?> WindowReadAsync(Stand stand)
    {
        var current = Assert.Single(await ValuesAsync(stand), v => v.IsCurrent);
        await using var db = sql.CreateContext();
        return await new CellSourceStore(db, new UnitCatalog(db))
            .WindowReadAsync(stand.InstanceId, current.PeriodKey, current.ColumnDefId, "R1", CancellationToken.None);
    }

    /// <summary>The mapping of the row windows is switched off after the clearing: no load can fill the cell, so the hourly run leaves it out.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_job_leaves_out_an_emptied_cell_whose_mapping_is_off()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        Assert.True(await IsQueuedHourlyAsync(stand));

        await using var db = sql.CreateContext();
        var maps = db.RowWindowValues.Where(v => v.TableInstanceId == stand.InstanceId).Select(v => v.RowWindowMapId);
        await db.RowWindowMaps.Where(m => maps.Contains(m.Id)).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, false));
        Assert.False(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>
    /// The mapping belongs to another version of the template and starts its window at a column this version has not: the load passes the table by,
    /// the record never becomes younger than the clearing, and the hourly run would come back for ever.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_job_leaves_out_a_table_that_has_not_the_columns_of_the_mapping()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var other = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        Assert.True(await IsQueuedHourlyAsync(stand));

        await using var db = sql.CreateContext();
        var foreign = await db.RowWindowMaps.AsNoTracking().SingleAsync(m => m.StartColumnDefId == other.StartColumn);
        await db.RowWindowValues.Where(v => v.TableInstanceId == stand.InstanceId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.RowWindowMapId, foreign.Id));

        Assert.False(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>
    /// The source refuses every time. A pass asks it once for each emptied cell, however many portions it has, and comes to its end; the next
    /// pass asks once more.
    /// </summary>
    /// <remarks>Mutation: let the emptied cells in without a look at the start of the pass - the pass begins with the first rows for ever.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_source_that_keeps_failing_is_asked_once_in_a_pass_for_an_emptied_cell()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        const int rows = 3;
        for (var n = 0; n < rows; n++)
        {
            await AddRowAsync(stand, $"R{n + 1}", LocalStart.AddHours(-n), LocalEnd.AddHours(-n));
        }

        var down = false;
        var source = new FakeWindowSource(Result(5m)) { Fail = _ => down };
        await RunAsync(stand, source);
        for (var n = 0; n < rows; n++)
        {
            await HumanWriteAsync(stand, $"R{n + 1}", new PatchCell(stand.VolumeCode, null));
        }

        down = true;
        // Whole milliseconds, as the job takes its start: that is all the record of a reading keeps.
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
        foreach (var began in new[] { now.AddSeconds(5), now.AddHours(1) })
        {
            source.Requests.Clear();
            var portions = 0;
            while (portions < 6 && await PortionAsync(stand, source, began, began.AddSeconds(portions)) > 0)
            {
                portions++;
            }

            Assert.Equal(rows, source.Requests.Count);
            Assert.Equal(rows, source.Requests.Select(r => r.FromUtc).Distinct().Count());
        }

        Assert.True(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>
    /// In a table with a copy for each month the cell of a row lies in its own month. The hourly look at all tables stays away from the entries of
    /// the other months: people write thousands of them, and there are eleven such months for each one looked at.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_look_does_not_read_the_entries_of_another_month_of_an_ordinary_table()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));

        await using var db = sql.CreateContext();
        const int february = 202602;
        db.Periods.Add(new Period(stand.ProjectId, new PeriodKey(february), 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)));
        await db.SaveChangesAsync();
        await db.Periods.Where(p => p.ProjectId == stand.ProjectId && p.PeriodKeyValue == february)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        var table = await db.TableInstances.Where(i => i.Id == stand.InstanceId).Select(i => i.TableDefId).SingleAsync();
        var instance = await new BulkCellLoader(sql.ConnectionString, 1).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(february), instance, stand.DocumentId, table, Now));
        await db.SaveChangesAsync();

        var before = await LookAsync(db);
        const int entries = 3_000;
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT TOP (@entries) SYSUTCDATETIME(), @period, @document, 1, N'R1', @column, NULL, N'1', @human, N'UserEdit', 0
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            """,
            new SqlParameter("@entries", entries),
            new SqlParameter("@period", february),
            new SqlParameter("@document", stand.DocumentId),
            new SqlParameter("@column", stand.VolumeColumn),
            new SqlParameter("@human", stand.HumanId));
        var after = await LookAsync(db);

        output.WriteLine($"without entries of February: {before}; with {entries}: {after}");
        Assert.Equal(before.Commands, after.Commands);
        Assert.True(after.Pages - before.Pages < entries / 10, $"{entries} entries of another month cost {after.Pages - before.Pages} pages");
    }

    /// <summary>
    /// People write hundreds of numbers a month into the other tables of the document. The hourly look costs what the empty cells of windows cost,
    /// not what people write.
    /// </summary>
    /// <remarks>Known red: every entry of a person in the month was read to see whether it empties a cell, about three pages each.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_look_does_not_pay_for_what_people_enter_in_other_tables()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await using var db = sql.CreateContext();

        var before = await LookAsync(db);
        const int entries = 3_000;
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT TOP (@entries) SYSUTCDATETIME(), 202601, @document, 1, N'R1', @column, NULL, N'1', @human, N'UserEdit', 0
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            """,
            new SqlParameter("@entries", entries),
            new SqlParameter("@document", stand.DocumentId),
            new SqlParameter("@column", stand.VolumeColumn),
            new SqlParameter("@human", stand.HumanId));
        var after = await LookAsync(db);

        output.WriteLine($"without entries of people: {before}; with {entries}: {after}");
        Assert.Equal(before.Commands, after.Commands);
        Assert.True(after.Pages - before.Pages < entries / 10, $"{entries} entries in other tables cost {after.Pages - before.Pages} pages");
    }

    /// <summary>
    /// A template of the year keeps a static table, or one with the months in rows, apart for each month, a column of May too: only tables with
    /// months in columns and with a copy per period go to the month of the column. The emptied cell lies in the month of its window.
    /// </summary>
    /// <remarks>Known red: the look went to May, where the table has no such cell.</remarks>
    [Theory]
    [InlineData(TableLayoutKind.Static)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_job_finds_an_emptied_cell_of_a_year_template_in_a_table_that_is_kept_each_month(TableLayoutKind layout)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), 5, layout);
        await using (var db = sql.CreateContext())
        {
            var version = await db.TableInstances.Where(i => i.Id == stand.InstanceId)
                .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId)
                .Join(db.SheetDefs, id => id, s => s.Id, (_, s) => s.TemplateVersionId).SingleAsync();
            await db.TemplateVersions.Where(v => v.Id == version)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        }

        await stand.Provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        Assert.Equal(5m, await NumberAsync(stand));
        Assert.False(await IsQueuedHourlyAsync(stand));

        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: 5m));

        Assert.True(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>
    /// The project starts in March: a number of the whole year is kept there, not in January. A person emptied it in March; the window was read in April.
    /// </summary>
    /// <remarks>A guard, green from the start. Mutation: take month 1 of the year as the first one instead of the first in the calendar.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_look_finds_an_emptied_number_of_the_year_in_a_project_that_starts_in_March()
    {
        const int march = 202603;
        const int april = 202604;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(
            periodKey: march, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12, ct: CancellationToken.None);
        var second = await builder.AddPeriodInstanceAsync(chain, new PeriodKey(april));
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));

        await using var db = sql.CreateContext();
        await db.Periods.Where(p => p.ProjectId == chain.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        await db.TemplateVersions.Where(v => v.Id == chain.TemplateVersionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));

        // The table gets a mapping of its own; the source is that of the stand, which switches it off again.
        var target = chain.ColumnDefIds[1];
        var start = new ColumnDef(chain.TableDefId, EcrCode.Create($"MS_{chain.TableDefId}"), Name("Start"), 20, CellDataType.Date);
        var end = new ColumnDef(chain.TableDefId, EcrCode.Create($"ME_{chain.TableDefId}"), Name("End"), 21, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();
        var map = RowWindowMap.Create(
            await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == target), start, end, null, RowWindowSummaryKind.Average, isStep: false, stand.StdCubicId);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();
        map.AddSource(null, stand.SourceEntityId, "tag.year", stand.StdCubicId);
        var read = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc);
        db.RowWindowValues.Add(new RowWindowValue(
            april, second.TableInstanceId, second.RowKeys[0], target, map.Id, stand.SourceEntityId, "tag.year",
            read.AddDays(-2), read.AddDays(-1), RowWindowSummaryKind.Average, stand.StdCubicId, read));
        await db.SaveChangesAsync();
        var sought = new EmptiedWindowCells.Table(second.TableInstanceId, april);
        Assert.DoesNotContain(sought, await EmptiedWindowCells.TablesAsync(db, false, RowWindowRefetchJob.MaxInstances, DateTime.UtcNow, null, CancellationToken.None));

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES (@at, @period, @document, @row, @key, @column, N'5', NULL, @human, N'UserEdit', 0);
            """,
            new SqlParameter("@at", read.AddDays(1)),
            new SqlParameter("@period", march),
            new SqlParameter("@document", chain.DocumentId),
            new SqlParameter("@row", chain.RowIds[0]),
            new SqlParameter("@key", second.RowKeys[0]),
            new SqlParameter("@column", target),
            new SqlParameter("@human", stand.HumanId));
        try
        {
            Assert.Contains(sought, await EmptiedWindowCells.TablesAsync(db, false, RowWindowRefetchJob.MaxInstances, DateTime.UtcNow, null, CancellationToken.None));
        }
        finally
        {
            await db.RowWindowMaps.Where(m => m.Id == map.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, false));
        }
    }

    /// <summary>
    /// A person emptied the cell, and before the source was asked again the document moved to a new version: the entry of the journal keeps the column of
    /// the old one. The cell is still empty and still waits.
    /// </summary>
    /// <param name="moves">New versions one after another.</param>
    /// <param name="typedAfter">The journal has a later number under the column of today: the emptying is no longer the last word.</param>
    /// <param name="recordMoves">
    /// The project is the first one to move: the step of the move itself takes the mapping and with it the record. Otherwise another project has taken the
    /// mapping along before, and the record keeps its column (F227: also when the column was renamed).
    /// </param>
    /// <param name="renamed">The first move gives the column another code: 1 - a new one, 2 - that of a column it drops, which has a later number.</param>
    /// <remarks>Mutations: look for the entry under the column of today only; leave out the kept renames; go by the path alone where there is a rename.</remarks>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(2, true, true)]
    [InlineData(1, false, false, 1)]
    [InlineData(2, false, false, 1)]
    [InlineData(2, true, false, 1)]
    [InlineData(1, false, false, 2)]
    [InlineData(1, false, true, 1)]
    [InlineData(2, false, true, 1)]
    [InlineData(2, true, true, 1)]
    [InlineData(1, false, true, 2)]
    [InlineData(2, false, true, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task The_hourly_look_finds_a_cell_emptied_before_a_move(int moves, bool typedAfter, bool recordMoves = false, int renamed = 0)
    {
        const int march = 202603;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: march, columnCount: 2, rowCount: 1, ct: CancellationToken.None);
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var db = sql.CreateContext();
        await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        var target = doc.ColumnDefIds[1];
        var start = new ColumnDef(doc.TableDefId, EcrCode.Create($"MS_{doc.TableDefId}"), Name("Start"), 20, CellDataType.Date);
        var end = new ColumnDef(doc.TableDefId, EcrCode.Create($"ME_{doc.TableDefId}"), Name("End"), 21, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();
        var map = RowWindowMap.Create(
            await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == target), start, end, null, RowWindowSummaryKind.Average, isStep: false, stand.StdCubicId);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();
        map.AddSource(null, stand.SourceEntityId, "tag.moved", stand.StdCubicId);
        var read = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc);
        var rowKey = await db.TableRows.Where(r => r.PeriodKeyValue == march && r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        db.RowWindowValues.Add(new RowWindowValue(
            march, doc.TableInstanceId, rowKey, target, map.Id, stand.SourceEntityId, "tag.moved",
            read.AddDays(-2), read.AddDays(-1), RowWindowSummaryKind.Average, stand.StdCubicId, read));
        await db.SaveChangesAsync();
        try
        {
            await WroteAsync(target, null, read.AddDays(1));
            var sought = new EmptiedWindowCells.Table(doc.TableInstanceId, march);
            Assert.Contains(sought, await EmptiedWindowCells.TablesAsync(db, false, RowWindowRefetchJob.MaxInstances, DateTime.UtcNow, null, CancellationToken.None));

            // The columns the mapping needs, and the other one.
            int[] now = [target, start.Id, end.Id, doc.ColumnDefIds[0]];
            var codes = new List<string>();
            foreach (var id in now)
            {
                codes.Add(await db.Database.SqlQuery<string>($"SELECT c.Code AS Value FROM cfg.ColumnDef AS c WHERE c.Id = {id}").SingleAsync());
            }

            if (renamed == 2)
            {
                await WroteAsync(now[3], "7", read.AddDays(1).AddHours(2));
                codes[0] = codes[3];
                codes.RemoveAt(3);
                now = now[..3];
            }
            else if (renamed == 1)
            {
                codes[0] = "NAMED_ANEW";
            }

            for (var number = 2; number < 2 + moves; number++)
            {
                var (table, columns) = await Persistence.EntriesUnderCodesOfTodayTests.VersionAsync(
                    db, doc, $"{number}", layout: 0, [.. codes.Select(code => (code, (int?)null))]);
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.TableInstances.Where(i => i.PeriodKeyValue == march && i.Id == doc.TableInstanceId)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.TableDefId, table));
                if (renamed > 0 && number == 2)
                {
                    db.ColumnRenames.Add(new ColumnRename(target, columns[0]));
                    db.ColumnRenameProjects.Add(new ColumnRenameProject(target, columns[0], doc.ProjectId));
                    await db.SaveChangesAsync();
                }

                const int anotherProject = 0;
                await new DocumentVersionMigrationStore(db).RemapEventAndWindowMapsAsync(
                    recordMoves ? doc.ProjectId : anotherProject,
                    new ExtendedMappingRemap([], [new WindowMapRemap(map.Id, table, columns[0], columns[1], columns[2], null)]),
                    now.Zip(columns).ToDictionary(p => p.First, p => p.Second), CancellationToken.None);
                var moved = $$"""{"projectId":{{doc.ProjectId}},"fromVersionId":{{await VersionOfAsync(now[0])}},"toVersionId":{{await VersionOfAsync(columns[0])}}}""";
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId)
                    VALUES ({read.AddDays(1).AddHours(10 + number)}, N'DocumentVersionMigrated', {moved}, {stand.HumanId})
                    """);
                await transaction.CommitAsync();
                now = columns;
            }

            var today = now[0];
            Assert.Equal(
                recordMoves ? today : target,
                await db.RowWindowValues.AsNoTracking().Where(v => v.PeriodKey == march && v.TableInstanceId == doc.TableInstanceId).Select(v => v.ColumnDefId).SingleAsync());

            if (typedAfter)
            {
                await WroteAsync(today, "8", read.AddDays(2));
            }

            Assert.Equal(!typedAfter, (await EmptiedWindowCells.TablesAsync(db, false, RowWindowRefetchJob.MaxInstances, DateTime.UtcNow, null, CancellationToken.None)).Contains(sought));
        }
        finally
        {
            await db.RowWindowMaps.Where(m => m.Id == map.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, false));
        }

        async Task<int> VersionOfAsync(int column)
            => await db.Database.SqlQuery<int>($"""
                SELECT s.TemplateVersionId AS Value FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                 WHERE c.Id = {column}
                """).SingleAsync();

        async Task WroteAsync(int column, string? value, DateTime at)
            => await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                VALUES ({at}, {march}, {doc.DocumentId}, {doc.RowIds[0]}, {rowKey}, {column}, N'5', {value}, {stand.HumanId}, N'UserEdit', 0)
                """);
    }

    /// <summary>
    /// The project moved from April on, and March stays on the version before: the mapping and the record of March name the columns of the new version. A
    /// person empties the cell in March. The source is asked for it again, whatever the move has renamed: the load itself finds the columns too.
    /// </summary>
    /// <param name="renamed">Nothing; the target, to a new code or to that of a column the new version drops; the start of the window.</param>
    /// <remarks>
    /// Known red: by the codes of the new version the cell was not found, or that of another column, which is filled, was looked at. Mutations: the code of
    /// the mapping for the target; the same for the columns the mapping needs.
    /// </remarks>
    [Theory]
    [InlineData("nothing")]
    [InlineData("target")]
    [InlineData("target to a code used before")]
    [InlineData("start")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F340")]
    public async Task The_hourly_look_finds_an_emptied_cell_of_a_month_the_move_left_on_the_old_version(string renamed)
    {
        const int march = 202603;
        const int april = 202604;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: march, columnCount: 2, rowCount: 1, ct: CancellationToken.None);
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var db = sql.CreateContext();
        await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        var (dropped, target) = (doc.ColumnDefIds[0], doc.ColumnDefIds[1]);
        var start = new ColumnDef(doc.TableDefId, EcrCode.Create($"MS_{doc.TableDefId}"), Name("Start"), 20, CellDataType.Date);
        var end = new ColumnDef(doc.TableDefId, EcrCode.Create($"ME_{doc.TableDefId}"), Name("End"), 21, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();
        var map = RowWindowMap.Create(
            await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == target), start, end, null, RowWindowSummaryKind.Average, isStep: false, stand.StdCubicId);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();
        map.AddSource(null, stand.SourceEntityId, "tag.left", stand.StdCubicId);
        var read = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc);
        var rowKey = await db.TableRows.Where(r => r.PeriodKeyValue == march && r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        db.RowWindowValues.Add(new RowWindowValue(
            march, doc.TableInstanceId, rowKey, target, map.Id, stand.SourceEntityId, "tag.left",
            read.AddDays(-2), read.AddDays(-1), RowWindowSummaryKind.Average, stand.StdCubicId, read));
        await db.SaveChangesAsync();
        try
        {
            var codes = new Dictionary<int, string>();
            foreach (var id in new[] { target, start.Id, end.Id, dropped })
            {
                codes[id] = await db.Database.SqlQuery<string>($"SELECT c.Code AS Value FROM cfg.ColumnDef AS c WHERE c.Id = {id}").SingleAsync();
            }

            string[] now =
            [
                renamed switch { "target" => "NAMED_ANEW", "target to a code used before" => codes[dropped], _ => codes[target] },
                renamed == "start" ? "STARTS_ANEW" : codes[start.Id],
                codes[end.Id],
            ];
            var (table, columns) = await Persistence.EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "2", layout: 0, [.. now.Select(code => (code, (int?)null))]);
            var version = await db.SheetDefs.Where(s => db.TableDefs.Any(t => t.Id == table && t.SheetDefId == s.Id)).Select(s => s.TemplateVersionId).SingleAsync();
            db.ProjectTemplateVersions.AddRange(
                new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, 202601, doc.TemplateVersionId),
                new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, april, version));
            foreach (var (from, to) in renamed switch
            {
                "nothing" => [],
                "start" => new[] { (start.Id, columns[1]) },
                _ => new[] { (target, columns[0]) },
            })
            {
                db.ColumnRenames.Add(new ColumnRename(from, to));
                db.ColumnRenameProjects.Add(new ColumnRenameProject(from, to, doc.ProjectId));
            }

            await db.SaveChangesAsync();
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await new DocumentVersionMigrationStore(db).RemapEventAndWindowMapsAsync(
                    doc.ProjectId,
                    new ExtendedMappingRemap([], [new WindowMapRemap(map.Id, table, columns[0], columns[1], columns[2], null)]),
                    new Dictionary<int, int> { [target] = columns[0], [start.Id] = columns[1], [end.Id] = columns[2] }, CancellationToken.None);
                await transaction.CommitAsync();
            }

            Assert.Equal(
                columns[0],
                await db.RowWindowValues.AsNoTracking().Where(v => v.PeriodKey == march && v.TableInstanceId == doc.TableInstanceId).Select(v => v.ColumnDefId).SingleAsync());
            var sought = new EmptiedWindowCells.Table(doc.TableInstanceId, march);
            Assert.DoesNotContain(sought, await FoundAsync());

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                VALUES ({read.AddDays(1)}, {march}, {doc.DocumentId}, {doc.RowIds[0]}, {rowKey}, {target}, N'5', NULL, {stand.HumanId}, N'UserEdit', 0)
                """);

            Assert.Contains(sought, await FoundAsync());
        }
        finally
        {
            await db.RowWindowMaps.Where(m => m.Id == map.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, false));
        }

        Task<List<EmptiedWindowCells.Table>> FoundAsync()
            => EmptiedWindowCells.TablesAsync(db, false, RowWindowRefetchJob.MaxInstances, DateTime.UtcNow, null, CancellationToken.None);
    }

    /// <summary>
    /// The same to the end: the project moved from February on with the target renamed, a person empties the cell in January, and the load brings the
    /// number again.
    /// </summary>
    /// <remarks>Mutation: the load doesn't tell the look what the columns of the mapping are in its table - the cell stays empty.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F340")]
    public async Task An_emptied_cell_of_a_month_the_move_left_on_the_old_version_gets_its_number_again()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        Assert.Equal(5m, await NumberAsync(stand));

        await using (var db = sql.CreateContext())
        {
            var old = await (
                    from c in db.ColumnDefs.AsNoTracking()
                    where c.Id == stand.VolumeColumn
                    join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    select new { v.TemplateId, VersionId = v.Id, c.TableDefId })
                .SingleAsync();
            var version = await new TemplateVersionStore(db).CloneAsync(old.VersionId, "2.0.0", stand.HumanId, Now, CancellationToken.None);
            var table = await db.TableDefs.Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version)).Select(t => t.Id).SingleAsync();
            var anew = new ColumnDef(table, EcrCode.Create("NAMED_ANEW"), Name("Anew"), 90, CellDataType.Decimal);
            db.ColumnDefs.Add(anew);
            await db.SaveChangesAsync();
            db.ColumnRenames.Add(new ColumnRename(stand.VolumeColumn, anew.Id));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(stand.VolumeColumn, anew.Id, stand.ProjectId));
            db.ProjectTemplateVersions.AddRange(
                new ProjectTemplateVersion(stand.ProjectId, old.TemplateId, 202601, old.VersionId),
                new ProjectTemplateVersion(stand.ProjectId, old.TemplateId, 202602, version));
            await db.SaveChangesAsync();

            var pairs = new Dictionary<int, int> { [stand.VolumeColumn] = anew.Id };
            foreach (var id in new[] { stand.StartColumn, stand.EndColumn })
            {
                pairs[id] = await (
                        from c in db.ColumnDefs.AsNoTracking()
                        where c.Id == id
                        join n in db.ColumnDefs.AsNoTracking() on c.Code equals n.Code
                        where n.TableDefId == table
                        select n.Id)
                    .SingleAsync();
            }

            var map = await db.RowWindowMaps.Where(m => m.TargetColumnDefId == stand.VolumeColumn).Select(m => m.Id).SingleAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await new DocumentVersionMigrationStore(db).RemapEventAndWindowMapsAsync(
                stand.ProjectId,
                new ExtendedMappingRemap([], [new WindowMapRemap(map, table, anew.Id, pairs[stand.StartColumn], pairs[stand.EndColumn], null)]),
                pairs, CancellationToken.None);
            await transaction.CommitAsync();
        }

        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: 5m));
        Assert.Null(await NumberAsync(stand));

        // F342: the empty cell says that its number comes with the next load. The record names the column of the new version. Known red: null.
        await using (var db = sql.CreateContext())
        {
            var read = await new CellSourceStore(db, new UnitCatalog(db))
                .WindowReadAsync(stand.InstanceId, 202601, stand.VolumeColumn, "R1", CancellationToken.None);
            Assert.NotNull(read);
            Assert.False(read.Failed);
            Assert.Null(await new CellSourceStore(db, new UnitCatalog(db))
                .WindowReadAsync(stand.InstanceId, 202601, stand.StartColumn, "R1", CancellationToken.None));
        }

        await RunAsync(stand, source, now: Now.AddHours(1));

        Assert.Equal(5m, await NumberAsync(stand));
    }

    /// <summary>
    /// The template has one version, so no project can have moved: an emptied cell must not make every load read the log of events since its window, which
    /// holds each sign-in.
    /// </summary>
    /// <remarks>Known red: all of them were read. Mutation: read the moves whatever versions the template has.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F234")]
    public async Task An_emptied_cell_of_a_template_with_one_version_does_not_read_the_log_of_events()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));

        await using var db = sql.CreateContext();
        await db.Database.OpenConnectionAsync();

        // By the text and not by the client: the counter of pages has commands of its own on this connection.
        await db.Database.ExecuteSqlRawAsync("BEGIN TRANSACTION;");
        var before = await OfTableAsync();
        const int events = 3_000;
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId)
            SELECT TOP (@events) SYSUTCDATETIME(), N'F234', REPLICATE(N'x', 1000), @human
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            """,
            new SqlParameter("@events", events),
            new SqlParameter("@human", stand.HumanId));
        var after = await OfTableAsync();
        await db.Database.ExecuteSqlRawAsync("ROLLBACK TRANSACTION;");

        output.WriteLine($"without the events: {before}; with {events}: {after}");
        Assert.Equal(before.Commands, after.Commands);
        Assert.True(after.Pages - before.Pages < events / 10, $"{events} events cost {after.Pages - before.Pages} pages");

        Task<(long Commands, long Pages)> OfTableAsync()
            => CostOfLookAsync(db, async () => Assert.Single(
                await EmptiedWindowCells.OfTableAsync(db, false, stand.InstanceId, 202601, DateTime.UtcNow, null, CancellationToken.None)));
    }

    /// <summary>The row is deleted in the month of its record and lives on in the month that keeps the cell: no load reads it any more.</summary>
    /// <remarks>Known red: the hourly run asked for such a table for ever.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_job_leaves_out_an_emptied_cell_whose_row_is_deleted_in_the_month_of_its_window()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), 2);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", Emptied(stand, seen: 5m));
        Assert.True(await IsQueuedHourlyAsync(stand));

        await using var db = sql.CreateContext();
        await db.TableRows.Where(r => r.TableInstanceId == stand.InstanceId && r.PeriodKeyValue == 202601)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true));

        Assert.False(await IsQueuedHourlyAsync(stand));
    }

    /// <summary>The look for emptied cells fails, for instance by its time limit: the tables that wait for late data are in the queue already.</summary>
    /// <remarks>Known red: nothing was put into the queue before the look had ended.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_look_for_emptied_cells_that_fails_does_not_keep_the_other_tables_out_of_the_queue()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await LeaveWindowOpenAsync(stand);

        var (failure, queued) = await RunWithFailingLookAsync();

        Assert.Contains(queued, r => r.TableInstanceId == stand.InstanceId);

        // What leaves the job makes the run a failed one, and the page of the jobs says in the language of the reader what was done and what was not.
        Assert.True(JobProgressMessageCodec.TryDecode(JobRetryPolicy.FailureText(failure, "run-7"), out var text));
        Assert.Equal("err.ECR-JOB-0409.emptiedLookTimedOut", text.Key);
        Assert.Equal(queued.Count.ToString(CultureInfo.InvariantCulture), text.Params?["tables"]);
    }

    /// <summary>
    /// The worker repeats a failed run after 30, 60 and 120 seconds. A run whose look for emptied cells failed has queued the late tables already:
    /// repeated, it would start their loads anew and ask the source up to four times in an hour. The next hourly run looks again anyway.
    /// </summary>
    /// <remarks>Known red: the table is queued four times.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_failed_look_for_emptied_cells_does_not_queue_the_late_tables_again()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await LeaveWindowOpenAsync(stand);

        var (_, queued) = await RunWithFailingLookAsync();

        Assert.Single(queued, r => r.TableInstanceId == stand.InstanceId);
    }

    /// <summary>A table that waits for late data and holds an emptied cell as well is queued once, and the run counts it once.</summary>
    /// <remarks>A guard, green from the start. Mutation: queue the tables of the look without leaving out the late ones.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_table_that_is_late_and_has_an_emptied_cell_is_queued_and_counted_once()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        await LeaveWindowOpenAsync(stand);
        await using var db = sql.CreateContext();
        Assert.Contains(
            await EmptiedWindowCells.TablesAsync(db, false, RowWindowRefetchJob.MaxInstances, DateTime.UtcNow, null, CancellationToken.None),
            t => t.TableInstanceId == stand.InstanceId);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(DateTime.UtcNow);
        var progress = Substitute.For<IJobProgress>();
        await new RowWindowRefetchJob(db, jobs, clock).ExecuteAsync(null, progress, CancellationToken.None);

        var queued = jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>().ToList();
        Assert.Single(queued, r => r.TableInstanceId == stand.InstanceId);
        // The key and its numbers reach the port as one text.
        var message = Assert.Single(progress.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<string>());
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var told));
        Assert.Equal("jobs.rowWindowRefetchDone", told.Key);
        Assert.Equal(queued.Count.ToString(CultureInfo.InvariantCulture), told.Params?["instances"]);
    }

    /// <summary>The window went on when it was read: such a table has always been asked again.</summary>
    private async Task LeaveWindowOpenAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        await db.RowWindowValues.Where(v => v.TableInstanceId == stand.InstanceId && v.IsCurrent)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.RetrievedAt, v => v.FromUtc));
    }

    /// <summary>The hourly run whose look for emptied cells fails, repeated as the worker repeats it but without its pauses.</summary>
    /// <returns>What left the job at last, and what all the attempts have queued.</returns>
    private async Task<(Exception Failure, IReadOnlyList<RowWindowFetchRequest> Queued)> RunWithFailingLookAsync()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(DateTime.UtcNow);
        for (var retriesDone = 0; ; retriesDone++)
        {
            var look = new LookFails();
            await using var failing = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(sql.ConnectionString).AddInterceptors(look).Options);
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => new RowWindowRefetchJob(failing, jobs, clock)
                .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None));

            const int commandTimeout = -2;
            Assert.Equal(commandTimeout, look.ServerError);
            if (!JobRetryPolicy.ShouldRetry(retriesDone, failure))
            {
                return (failure, [.. jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>()]);
            }
        }
    }

    /// <summary>The look for emptied cells runs into the time limit of its command, as on a big installation: the server says it itself.</summary>
    private sealed class LookFails : DbCommandInterceptor
    {
        /// <summary>The number of the error the server gave.</summary>
        public int? ServerError { get; private set; }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            ServerError = (eventData.Exception as SqlException)?.Number;
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INTO #tables", StringComparison.Ordinal))
            {
                command.CommandText = "WAITFOR DELAY '00:01:00'; SELECT 1;";
                command.CommandTimeout = 1;
            }

            return ValueTask.FromResult(result);
        }
    }

    private static Task<(long Commands, long Pages)> LookAsync(EcrDbContext db)
        => CostOfLookAsync(db, () => EmptiedWindowCells.TablesAsync(db, false, 1, DateTime.UtcNow, null, CancellationToken.None));

    /// <summary>Round trips of one look and its pages without those of compiling.</summary>
    private static async Task<(long Commands, long Pages)> CostOfLookAsync(EcrDbContext db, Func<Task> look)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            var connection = (SqlConnection)db.Database.GetDbConnection();
            var (pages, commands) = await PagesOf.SmallestAsync(db, async () =>
            {
                connection.StatisticsEnabled = true;
                connection.ResetStatistics();
                await look();
                var trips = (long)connection.RetrieveStatistics()["ServerRoundtrips"]!;
                connection.StatisticsEnabled = false;
                return trips;
            });
            return (commands, pages);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>One portion of one row; returns how many sources still have rows to be read.</summary>
    private static async Task<int> PortionAsync(Stand stand, FakeWindowSource source, DateTime began, DateTime now)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now);
        var job = new RowWindowFetchJob(
            services.GetRequiredService<EcrDbContext>(), [source], services.GetRequiredService<ICellPatcher>(),
            services.GetRequiredService<IntegrationActor>(), clock)
        { RowsPerRun = 1 };
        return (await job.FetchPortionAsync(
            new RowWindowFetchRequest(stand.InstanceId, 202601), began, Substitute.For<IJobProgress>(), CancellationToken.None)).Count;
    }

    private async Task<bool> IsQueuedHourlyAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(DateTime.UtcNow);
        await using var scope = stand.Provider.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<IMonthColumnRouter>();
        await new RowWindowRefetchJob(db, jobs, clock, router).ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        return jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>().Any(r => r.TableInstanceId == stand.InstanceId);
    }

    private async Task<decimal?> NumberAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == stand.VolumeColumn).Select(c => c.ValueNumeric).SingleOrDefaultAsync();
    }

    private async Task ApproveJanuaryAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var sheet = await db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == stand.InstanceId)
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).SingleAsync();
        var january = new ApprovalState(stand.DocumentId, sheet, 202601);
        january.Submit(userId: 1, Now);
        january.Approve(userId: 1, Now);
        db.ApprovalStates.Add(january);
        await db.SaveChangesAsync();
    }
}
