// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.ReturnOfMonth.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class SourceEventSyncJobTests
{
    /// <summary>
    /// The event of a year row is gone and the job removes the row, while an approved month is returned to work: the row came after its approval,
    /// so the month hides it and the return shows it again. The return holds the state of the month and wants the row of the year, so the removal
    /// asks for the states first and for the row after them.
    /// </summary>
    /// <remarks>
    /// The return has <c>DEADLOCK_PRIORITY LOW</c> and no repetition, so that a ring is seen here: the job would repeat its own transaction silently.
    /// Mutation: in <c>SourceEventSyncJob.RecheckRemovalAsync</c> put the lock of the row before the states - red with 1205.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L4")]
    public async Task Removal_of_an_event_and_the_return_of_a_month_that_hides_its_row_both_end()
    {
        await using var stand = await ArrangeAsync();
        var (version, sheetDefId) = await YearSheetAsync(stand);
        try
        {
            await ApproveBeforeRowsAsync(stand, sheetDefId, 202602);
            var source = new FakeEventSource(Ev("E1", Start, End), Ev("E2", Start.AddHours(1), End.AddHours(1)));
            await RunAsync(stand, source);
            await HideAsync(stand, 202602, stand.FebruaryInstanceId, "EF-E1");

            await using var db = sql.CreateContext();
            await db.Database.OpenConnectionAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET LANGUAGE us_english; SET DEADLOCK_PRIORITY LOW;");
            var returned = await db.ApprovalStates.SingleAsync(s => s.DocumentId == stand.DocumentId && s.PeriodKey == 202602);
            returned.Reopen(stand.HumanId, "Test", DateTime.UtcNow);
            await db.SaveChangesAsync();

            source.Result = new SourceEventResult([Ev("E2", Start.AddHours(1), End.AddHours(1))], false, null);
            var removal = Record.ExceptionAsync(() => RunAsync(stand, source));
            var waits = await BlocksSomebodyAsync(((SqlConnection)db.Database.GetDbConnection()).ServerProcessId, removal);
            var shown = await Record.ExceptionAsync(() => new WorkflowStore(db).ShowHiddenRowsAsync(returned, CancellationToken.None));
            if (shown is null)
            {
                await transaction.CommitAsync();
            }
            else
            {
                await transaction.DisposeAsync();
            }

            var removed = await removal;
            Assert.True(waits, "The removal did not wait for the return.");
            Assert.True(shown is null, $"The return of the month: {shown?.Message}");
            Assert.True(removed is null, $"The removal of the event: {removed}");
            Assert.Equal(
                0,
                Convert.ToInt32(
                    await ScalarAsync(
                        $"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = 202601 AND TableInstanceId = {stand.JanuaryInstanceId} AND RowKey = N'EF-E1'"),
                    CultureInfo.InvariantCulture));
        }
        finally
        {
            await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)default(TemplateLayout)} WHERE Id = {version}");
        }
    }

    /// <summary>
    /// Two events of two months are removed in one transaction: January's is done and February's waits, when the approved March is returned to work.
    /// The return wants the row of January that the removal holds, so it must not get the state of March before the removal is over.
    /// </summary>
    /// <remarks>
    /// Somebody else holds the row of the second event, so that the removal stops between the two. The first event of a year sheet has asked for the
    /// states of all months of the year and holds them, so the return waits there, with nothing in its hands.
    /// Mutation: in <c>SourceEventSyncJob.RecheckRemovalAsync</c> read the states without <c>HOLDLOCK</c> - red, the return doesn't wait.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L4")]
    public async Task Removal_of_events_of_two_months_and_the_return_of_an_approved_one_both_end()
    {
        await using var stand = await ArrangeAsync();
        var (version, sheetDefId) = await YearSheetAsync(stand);
        try
        {
            var marchInstanceId = await AddMarchAsync(stand);
            await ApproveBeforeRowsAsync(stand, sheetDefId, 202603);
            var february = new DateTime(2026, 2, 2, 9, 0, 0, DateTimeKind.Utc);
            SourceEvent[] rest =
            [
                Ev("E2", Start.AddHours(1), End.AddHours(1)), Ev("E4", Start.AddHours(2), End.AddHours(2)), Ev("E5", Start.AddHours(3), End.AddHours(3)),
            ];
            var source = new FakeEventSource([Ev("E1", Start, End), Ev("E3", february, february.AddMinutes(10)), .. rest]);
            await RunAsync(stand, source);
            await HideAsync(stand, 202603, marchInstanceId, "EF-E1");
            Assert.Equal(
                1,
                Convert.ToInt32(
                    await ScalarAsync($"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = 202602 AND TableInstanceId = {stand.FebruaryInstanceId} AND RowKey = N'EF-E3'"),
                    CultureInfo.InvariantCulture));

            await using var holder = new SqlConnection(sql.ConnectionString);
            await holder.OpenAsync();
            await using var held = (SqlTransaction)await holder.BeginTransactionAsync();
            await using (var hold = holder.CreateCommand())
            {
                hold.Transaction = held;
                hold.CommandText =
                    $"SELECT Id FROM doc.TableRow WITH (UPDLOCK) WHERE PeriodKey = 202602 AND TableInstanceId = {stand.FebruaryInstanceId} AND RowKey = N'EF-E3'";
                await hold.ExecuteNonQueryAsync();
            }

            source.Result = new SourceEventResult(rest, false, null);
            var removal = Record.ExceptionAsync(() => RunAsync(stand, source));
            var waits = await BlocksSomebodyAsync(holder.ServerProcessId, removal);

            await using var db = sql.CreateContext();
            await db.Database.OpenConnectionAsync();
            var returnSpid = ((SqlConnection)db.Database.GetDbConnection()).ServerProcessId;
            var shown = Record.ExceptionAsync(() => Task.Run(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlRawAsync("SET LANGUAGE us_english; SET DEADLOCK_PRIORITY LOW;");
                var returned = await db.ApprovalStates.SingleAsync(s => s.DocumentId == stand.DocumentId && s.PeriodKey == 202603);
                returned.Reopen(stand.HumanId, "Test", DateTime.UtcNow);
                await db.SaveChangesAsync();
                await new WorkflowStore(db).ShowHiddenRowsAsync(returned, CancellationToken.None);
                await transaction.CommitAsync();
            }));
            var returnWaits = await WaitsAsync(returnSpid, shown);
            await held.RollbackAsync();

            var returnError = await shown.WaitAsync(TimeSpan.FromSeconds(120));
            var removalError = await removal.WaitAsync(TimeSpan.FromSeconds(120));
            Assert.True(waits, "The removal did not stop at the second event.");
            Assert.True(returnWaits, "The return did not have to wait for the removal.");
            Assert.True(returnError is null, $"The return of the month: {returnError?.Message}");
            Assert.True(removalError is null, $"The removal of the events: {removalError}");
        }
        finally
        {
            await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)default(TemplateLayout)} WHERE Id = {version}");
        }
    }

    /// <summary>
    /// F424: a person edits the row of an event that is gone and has not committed yet, when the job removes the row. The removal waits for the
    /// edit before it asks who changed the row last, and keeps the row.
    /// </summary>
    /// <remarks>
    /// Mutation: in <c>SourceEventSyncJob.RecheckRemovalAsync</c> count the row instead of reading it - the index of row keys answers, the edit is
    /// not seen, and the row goes away with it.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F424")]
    public async Task Removal_of_an_event_waits_for_an_edit_of_its_row_and_keeps_it()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("E1", Start, End, volume: 10m), Ev("E2", Start.AddHours(1), End.AddHours(1)));
        await RunAsync(stand, source);
        var rowId = Convert.ToInt64(
            await ScalarAsync($"SELECT Id FROM doc.TableRow WHERE PeriodKey = 202601 AND TableInstanceId = {stand.JanuaryInstanceId} AND RowKey = N'EF-E1'"),
            CultureInfo.InvariantCulture);

        await using var person = new SqlConnection(sql.ConnectionString);
        await person.OpenAsync();
        await using var edit = (SqlTransaction)await person.BeginTransactionAsync();
        await using (var write = person.CreateCommand())
        {
            write.Transaction = edit;
            write.CommandText = $"""
                SELECT Id FROM doc.TableRow WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK (PK_TableRow (PeriodKey, Id))) WHERE PeriodKey = 202601 AND Id = {rowId};
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                VALUES (SYSUTCDATETIME(), 202601, {stand.DocumentId}, {rowId}, N'EF-E1', {stand.VolumeColumn}, N'10', N'42', {stand.HumanId}, N'UserEdit');
                """;
            await write.ExecuteNonQueryAsync();
        }

        source.Result = new SourceEventResult([Ev("E2", Start.AddHours(1), End.AddHours(1))], false, null);
        var removal = Record.ExceptionAsync(() => RunAsync(stand, source));
        var waits = await BlocksSomebodyAsync(person.ServerProcessId, removal);
        await edit.CommitAsync();

        var error = await removal.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.True(waits, "The removal did not wait for the edit.");
        Assert.True(error is null, $"The removal of the event: {error}");
        Assert.Equal(["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
        Assert.Equal(0, await JournalCountAsync(stand));
    }

    private async Task<(int Version, int SheetDefId)> YearSheetAsync(Stand stand)
    {
        var sheetDefId = Convert.ToInt32(
            await ScalarAsync($"SELECT SheetDefId FROM cfg.TableDef WHERE Id = {stand.TableDefId}"), CultureInfo.InvariantCulture);
        var version = Convert.ToInt32(
            await ScalarAsync($"SELECT TemplateVersionId FROM cfg.SheetDef WHERE Id = {sheetDefId}"), CultureInfo.InvariantCulture);
        await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {version}");
        return (version, sheetDefId);
    }

    private async Task<long> AddMarchAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var march = new Period(stand.ProjectId, new PeriodKey(202603), 3, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));
        march.TransitionTo(PeriodState.Open, Now);
        db.Periods.Add(march);
        await db.SaveChangesAsync();
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(202603), id, stand.DocumentId, stand.TableDefId, Now));
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The month is approved before the rows of the test come: it does not keep them.</summary>
    private async Task ApproveBeforeRowsAsync(Stand stand, int sheetDefId, int month)
    {
        await using var db = sql.CreateContext();
        var state = new ApprovalState(stand.DocumentId, sheetDefId, month);
        var before = DateTime.UtcNow.AddDays(-1); // the row journal has the time of the real clock
        state.Submit(stand.HumanId, before);
        state.Approve(stand.HumanId, before);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>The month has the row of the year, hidden by its approval.</summary>
    private Task HideAsync(Stand stand, int month, long instanceId, string rowKey)
        => ExecuteAsync($"""
            DECLARE @row bigint = NEXT VALUE FOR doc.TableRowSeq;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            VALUES ({month}, @row, {instanceId}, N'{rowKey}', 1, 1, 0, SYSUTCDATETIME());
            INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
            SELECT Id, @row FROM wf.ApprovalState WHERE DocumentId = {stand.DocumentId} AND PeriodKey = {month};
            """);

    private Task<bool> BlocksSomebodyAsync(int spid, Task until) => WaitingAsync($"blocking_session_id = {spid}", until);

    private Task<bool> WaitsAsync(int spid, Task until) => WaitingAsync($"session_id = {spid} AND blocking_session_id <> {spid}", until);

    private async Task<bool> WaitingAsync(string filter, Task until)
    {
        for (var i = 0; i < 600 && !until.IsCompleted; i++)
        {
            if (Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE {filter}"), CultureInfo.InvariantCulture) > 0)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }
}
