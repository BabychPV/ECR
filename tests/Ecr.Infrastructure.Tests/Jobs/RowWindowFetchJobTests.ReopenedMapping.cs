// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.ReopenedMapping.cs
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F417: what was changed while a month was closed, and the numbers an approved sheet or the rule of a template refuses.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The window has its answer, the month is closed, the mapping or the row is changed: only open months are queued then. The opening asks the source.
    /// </summary>
    /// <remarks>Mutation: take a record with the status Fetched for the answer, whatever it was read from.</remarks>
    [Theory]
    [InlineData("source")]
    [InlineData("field")]
    [InlineData("summary")]
    [InlineData("unit")]
    [InlineData("selector")]
    [InlineData("noSourceBefore")]
    [InlineData("start")]
    [InlineData("end")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task An_answered_window_is_read_again_if_it_was_changed_while_its_month_was_closed(string changed)
    {
        await using var other = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await SetJanuaryAsync(stand, PeriodState.Closed);
        var map = Assert.Single(await ValuesAsync(stand)).RowWindowMapId;
        await ExecuteAsync(changed switch
        {
            "source" => $"UPDATE ext.RowWindowSource SET SourceEntityId = {other.SourceEntityId} WHERE RowWindowMapId = {map}",
            "field" => $"UPDATE ext.RowWindowSource SET SourceField = N'tag.other' WHERE RowWindowMapId = {map}",
            "summary" => $"UPDATE ext.RowWindowMap SET Summary = {(byte)RowWindowSummaryKind.Maximum} WHERE Id = {map}",
            "unit" => $"UPDATE ext.RowWindowMap SET TargetUnitId = {stand.PerHourId} WHERE Id = {map}",
            "selector" => $"""
                {SelectorSql(stand, map)}
                INSERT INTO ext.RowWindowSource (RowWindowMapId, SelectorValue, SourceEntityId, SourceField, SourceUnitId)
                SELECT RowWindowMapId, N'B', SourceEntityId, N'tag.b', SourceUnitId FROM ext.RowWindowSource WHERE RowWindowMapId = {map};
                """,
            "noSourceBefore" => $"UPDATE ext.RowWindowValue SET Status = N'NotApplicable' WHERE PeriodKey = 202601 AND TableInstanceId = {stand.InstanceId}",
            "start" => $"UPDATE doc.CellValue SET ValueDate = DATEADD(minute, -5, ValueDate) WHERE PeriodKey = 202601 AND ColumnDefId = {stand.StartColumn}",
            _ => $"UPDATE doc.CellValue SET ValueDate = DATEADD(minute, 5, ValueDate) WHERE PeriodKey = 202601 AND ColumnDefId = {stand.EndColumn}",
        });

        await SetJanuaryAsync(stand, PeriodState.Open);
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));

        // The load sees the same: it asks the source, whatever the age of the window, and the next opening has nothing to ask.
        var source = new FakeWindowSource(Result(7m));
        await RunAsync(stand, source, now: MuchLater);
        Assert.Single(source.Requests);
        if (changed != "unit")
        {
            Assert.Equal(7m, await NumberAsync(stand));
            Assert.Empty(await OpenedAsync(stand));
        }
    }

    /// <summary>A row whose selector has no source gets no record at a load, so an opening does not queue its table each time.</summary>
    /// <param name="read">The row had a number of a source before: that it has none now is recorded, once.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_row_without_a_source_for_its_selector_is_not_queued_at_each_opening(bool read)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        if (read)
        {
            await RunAsync(stand, new FakeWindowSource(Result(5m)));
        }

        await using var db = sql.CreateContext();
        var map = await db.RowWindowMaps.Where(m => m.TargetColumnDefId == stand.VolumeColumn).Select(m => m.Id).SingleAsync();
        await ExecuteAsync($"{SelectorSql(stand, map)} UPDATE ext.RowWindowSource SET SelectorValue = N'A' WHERE RowWindowMapId = {map};");

        List<long> expected = read ? [stand.InstanceId] : [];
        Assert.Equal(expected, await OpenedAsync(stand));
        var source = new FakeWindowSource(Result(7m));
        await RunAsync(stand, source, now: MuchLater);
        Assert.Empty(source.Requests);
        Assert.Empty(await OpenedAsync(stand));
    }

    /// <summary>
    /// The whole way: a number for an approved sheet is refused, the hourly runs leave the source and the journal alone, the sheet comes back and the
    /// number arrives.
    /// </summary>
    /// <remarks>Mutation: leave the look for approved sheets out of <see cref="RowWindowRefetchJob.LateSql"/>.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_number_refused_by_an_approved_sheet_waits_for_its_return_and_arrives()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ApproveJanuaryAsync(stand);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        var refused = Assert.Single(await ValuesAsync(stand));
        Assert.Equal((RowWindowValueStatus.SourceError, ErrorCodes.AccessDenied), (refused.Status, refused.ErrorCode));

        Assert.False(await HourlyAsync(stand, source, Now.AddHours(1)));
        Assert.False(await HourlyAsync(stand, source, Now.AddHours(2)));
        Assert.Equal((1, 1), (source.Requests.Count, (await ValuesAsync(stand)).Count));

        await using (var db = sql.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == stand.DocumentId).ExecuteDeleteAsync();
        }

        Assert.Equal([stand.InstanceId], await ReturnedAsync(stand));
        await RunAsync(stand, source, now: MuchLater);

        Assert.Equal(5m, await NumberAsync(stand));
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>The row lies in January, its column belongs to February, and February is approved: the hourly run leaves it alone as well.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_number_for_a_column_of_an_approved_month_is_not_asked_for_every_hour()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget: 2);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await using (var db = sql.CreateContext())
        {
            var sheet = await db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == stand.InstanceId)
                .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).SingleAsync();
            var february = new ApprovalState(stand.DocumentId, sheet, 202602);
            february.Submit(userId: 1, Now);
            february.Approve(userId: 1, Now);
            db.ApprovalStates.Add(february);
            await db.SaveChangesAsync();
        }

        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        Assert.Null(await NumberAsync(stand));
        Assert.Equal(ErrorCodes.AccessDenied, Assert.Single(await ValuesAsync(stand)).ErrorCode);

        Assert.False(await HourlyAsync(stand, source, Now.AddHours(1)));
        Assert.Single(source.Requests);
    }

    /// <summary>
    /// Nothing tells that a template lets its month be written again, so the hourly run asks. The same refusal of the same number adds no row to the
    /// journal, it only moves the time; another number does.
    /// </summary>
    /// <remarks>Mutation: record every refusal anew.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_number_refused_by_the_rule_of_a_template_is_asked_for_every_hour_without_a_new_record()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await CloseByTemplateAsync(stand);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        var first = Assert.Single(await ValuesAsync(stand));

        Assert.True(await HourlyAsync(stand, source, Now.AddHours(1)));
        Assert.True(await HourlyAsync(stand, source, Now.AddHours(2)));

        Assert.Equal(3, source.Requests.Count);
        var same = Assert.Single(await ValuesAsync(stand));
        Assert.Equal((first.Id, true, Now.AddHours(2)), (same.Id, same.IsCurrent, same.RetrievedAt));

        source.Result = Result(6m);
        Assert.True(await HourlyAsync(stand, source, Now.AddHours(3)));
        Assert.Equal(2, (await ValuesAsync(stand)).Count);
        Assert.NotEqual(first.Id, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Id);
    }

    /// <summary>The hourly run and the load it queues.</summary>
    /// <returns>The table of the stand was queued.</returns>
    private async Task<bool> HourlyAsync(Stand stand, FakeWindowSource source, DateTime now)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        await using var db = sql.CreateContext();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now);
        await new RowWindowRefetchJob(db, jobs, clock, scope.ServiceProvider.GetRequiredService<IMonthColumnRouter>())
            .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        var queued = jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>().Any(r => r.TableInstanceId == stand.InstanceId);
        if (queued)
        {
            await RunAsync(stand, source, now: now);
        }

        return queued;
    }

    /// <summary>The first free column of the table becomes the selector, and its row says B.</summary>
    private static string SelectorSql(Stand stand, int map)
        => $"""
            DECLARE @selector int = (SELECT MIN(c.Id) FROM cfg.ColumnDef AS c JOIN ext.RowWindowMap AS m ON m.TableDefId = c.TableDefId
                                      WHERE m.Id = {map} AND c.Id NOT IN (m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId));
            UPDATE ext.RowWindowMap SET SelectorColumnDefId = @selector WHERE Id = {map};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, @selector, m.TableDefId, N'B', 0, 0
              FROM doc.TableRow AS r CROSS JOIN ext.RowWindowMap AS m
             WHERE r.PeriodKey = 202601 AND r.TableInstanceId = {stand.InstanceId} AND m.Id = {map};
            """;
}
