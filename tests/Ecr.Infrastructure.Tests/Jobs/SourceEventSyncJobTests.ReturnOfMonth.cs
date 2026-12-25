// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.ReturnOfMonth.cs
using System.Globalization;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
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
        var version = Convert.ToInt32(
            await ScalarAsync(
                $"SELECT s.TemplateVersionId FROM cfg.SheetDef s JOIN cfg.TableDef t ON t.SheetDefId = s.Id WHERE t.Id = {stand.TableDefId}"),
            CultureInfo.InvariantCulture);
        var sheetDefId = Convert.ToInt32(
            await ScalarAsync($"SELECT SheetDefId FROM cfg.TableDef WHERE Id = {stand.TableDefId}"), CultureInfo.InvariantCulture);
        await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {version}");
        try
        {
            await using (var approve = sql.CreateContext())
            {
                var state = new ApprovalState(stand.DocumentId, sheetDefId, 202602);
                var before = DateTime.UtcNow.AddDays(-1); // the row journal has the time of the real clock
                state.Submit(stand.HumanId, before);
                state.Approve(stand.HumanId, before);
                approve.ApprovalStates.Add(state);
                await approve.SaveChangesAsync();
            }

            var source = new FakeEventSource(Ev("E1", Start, End), Ev("E2", Start.AddHours(1), End.AddHours(1)));
            await RunAsync(stand, source);
            await ExecuteAsync($"""
                DECLARE @row bigint = NEXT VALUE FOR doc.TableRowSeq;
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                VALUES (202602, @row, {stand.FebruaryInstanceId}, N'EF-E1', 1, 1, 0, SYSUTCDATETIME());
                INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
                SELECT Id, @row FROM wf.ApprovalState WHERE DocumentId = {stand.DocumentId} AND PeriodKey = 202602;
                """);

            await using var db = sql.CreateContext();
            await db.Database.OpenConnectionAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET LANGUAGE us_english; SET DEADLOCK_PRIORITY LOW;");
            var returned = await db.ApprovalStates.SingleAsync(s => s.DocumentId == stand.DocumentId && s.PeriodKey == 202602);
            returned.Reopen(stand.HumanId, "Test", DateTime.UtcNow);
            await db.SaveChangesAsync();

            source.Result = new SourceEventResult([Ev("E2", Start.AddHours(1), End.AddHours(1))], false, null);
            var removal = Record.ExceptionAsync(() => RunAsync(stand, source));
            var waits = false;
            for (var i = 0; i < 600 && !waits && !removal.IsCompleted; i++)
            {
                waits = Convert.ToInt32(
                    await ScalarAsync(
                        $"SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {((SqlConnection)db.Database.GetDbConnection()).ServerProcessId}"),
                    CultureInfo.InvariantCulture) > 0;
                await Task.Delay(50);
            }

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
}
