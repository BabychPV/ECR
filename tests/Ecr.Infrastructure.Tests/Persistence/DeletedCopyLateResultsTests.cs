using System.Data.Common;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// I24: a calculation that read a copy of a sheet before its deletion writes the numbers of the copy after it. They must not become current,
/// or the reports add up a sheet that is no more; whatever comes first, the deletion or the switch of the run.
/// </summary>
/// <remarks>
/// Values: 10 stands on the original, 30 on the copy, 50 says nothing about its table (written before the tables were stored).
/// Mutations: leave the question about the tables out of the switch - the late calculation is counted again; read the row of the copy without a
/// lock - the deletion that is still open is not waited for; take READPAST from the deletion - it and the switch wait for each other.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "I24")]
public sealed class DeletedCopyLateResultsTests(SqlServerFixture sql)
{
    private const int Period = 202601;

    private const string DeleteOfTheSwitch = "DELETE cr FROM calc.CalculationResult";

    private static readonly TimeSpan NotBlocked = TimeSpan.FromSeconds(60);

    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Numbers_of_a_copy_written_after_its_deletion_do_not_become_current()
    {
        var w = await ArrangeAsync();
        await ResultsAsync(w, await RunAsync(w, current: true), (10, w.Original), (30, w.Copy), (50, null));
        var late = await RunAsync(w, current: false);

        await DeleteCopyAsync(w);
        await ResultsAsync(w, late, (10, w.Original), (30, w.Copy), (50, null));
        await SwitchAsync(late);

        Assert.Equal([10, 50], await SeenAsync(w));
    }

    /// <summary>The deletion is not committed yet when the run is switched, and the run has rows of its own that are not committed either.</summary>
    [Fact]
    public async Task The_switch_waits_for_a_deletion_that_is_still_open()
    {
        var w = await ArrangeAsync();
        var late = await RunAsync(w, current: false);
        await ResultsAsync(w, late, (10, w.Original), (30, w.Copy));

        await using var switching = sql.CreateContext();
        await using var ofSwitch = await switching.Database.BeginTransactionAsync();
        await AddAsync(switching, w, late, 31, w.Copy);

        await using var deleting = sql.CreateContext();
        await using var ofDeletion = await deleting.Database.BeginTransactionAsync();
        await new DocumentSheetCopyStore(deleting).DeleteCopyAsync(w.DocumentId, w.CopyId, CancellationToken.None).WaitAsync(NotBlocked);

        var (waiting, holding) = (await SessionAsync(switching), await SessionAsync(deleting));
        var switched = SwitchAsync(switching, late);
        await UntilWaitsAsync(waiting, holding, switched);
        await ofDeletion.CommitAsync();
        await switched.WaitAsync(NotBlocked);
        await ofSwitch.CommitAsync();

        Assert.Equal([10], await SeenAsync(w));
    }

    [Fact]
    public async Task A_deletion_after_the_switch_takes_the_numbers_of_that_run_too()
    {
        var w = await ArrangeAsync();
        var run = await RunAsync(w, current: false);
        await ResultsAsync(w, run, (10, w.Original), (30, w.Copy));

        await using var switching = sql.CreateContext();
        await using var ofSwitch = await switching.Database.BeginTransactionAsync();
        await AddAsync(switching, w, run, 31, w.Copy);
        await SwitchAsync(switching, run);

        await using var deleting = sql.CreateContext();
        await using var ofDeletion = await deleting.Database.BeginTransactionAsync();
        var (waiting, holding) = (await SessionAsync(deleting), await SessionAsync(switching));
        var deleted = new DocumentSheetCopyStore(deleting).DeleteCopyAsync(w.DocumentId, w.CopyId, CancellationToken.None);
        await UntilWaitsAsync(waiting, holding, deleted);
        await ofSwitch.CommitAsync();
        await deleted.WaitAsync(NotBlocked);
        await ofDeletion.CommitAsync();

        Assert.Equal([10], await SeenAsync(w));
    }

    /// <summary>
    /// The deletion of copy 2 gives its number to copy 3 while a run with numbers of both becomes current: both sides take the rows of the copies
    /// in the order of their ids, so neither waits for what the other holds.
    /// </summary>
    /// <remarks>
    /// The table of copy 3 has the lower id: a switch that goes by the tables would hold copy 3 and wait for copy 2, which the deletion has, and the
    /// deletion would then wait for copy 3 (1205).
    /// </remarks>
    [Fact]
    public async Task The_deletion_that_renumbers_the_next_copy_and_the_switch_do_not_block_each_other()
    {
        var w = await ArrangeAsync();
        var third = -w.Copy;
        await ExecuteAsync($"""
            DECLARE @copy TABLE (Id bigint NOT NULL);
            INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, CopyOfId, CopyOrdinal) OUTPUT inserted.Id INTO @copy
            SELECT DocumentId, SheetDefId, CopyOfId, 3 FROM doc.DocumentSheet WHERE Id = {w.CopyId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT ti.PeriodKey, {third}, ti.DocumentId, ti.TableDefId, ti.CreatedAt, ti.ModifiedAt, c.Id
              FROM doc.TableInstance AS ti CROSS JOIN @copy AS c WHERE ti.PeriodKey = {Period} AND ti.Id = {w.Copy}
            """);
        var late = await RunAsync(w, current: false);
        await ResultsAsync(w, late, (10, w.Original), (30, w.Copy), (40, third));

        var pause = new PauseAtTheTables();
        await using var switching = sql.CreateContext();
        await using var ofSwitch = await switching.Database.BeginTransactionAsync();
        await using var deleting = sql.CreateContext(pause);
        await using var ofDeletion = await deleting.Database.BeginTransactionAsync();
        var (waiting, holding) = (await SessionAsync(switching), await SessionAsync(deleting));

        var deleted = new DocumentSheetCopyStore(deleting).DeleteCopyAsync(w.DocumentId, w.CopyId, CancellationToken.None);
        await pause.Reached.WaitAsync(NotBlocked);
        var switched = SwitchAsync(switching, late);
        try
        {
            await UntilWaitsAsync(waiting, holding, switched);
        }
        finally
        {
            pause.GoOn();
        }

        await deleted.WaitAsync(NotBlocked);
        await ofDeletion.CommitAsync();
        await switched.WaitAsync(NotBlocked);
        await ofSwitch.CommitAsync();

        Assert.Equal([10, 40], await SeenAsync(w));
    }

    /// <summary>
    /// What an approved sheet has is taken over from the present run and stays, also where its table cannot be found; so does a number that
    /// does not say its table. Only what the late calculation itself wrote for the copy goes.
    /// </summary>
    [Fact]
    public async Task Numbers_taken_over_for_an_approved_sheet_stay()
    {
        var w = await ArrangeAsync();
        await ExecuteAsync($"INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status, ApprovedAt) VALUES ({w.DocumentId}, {w.SheetDefId}, {Period}, NULL, 2, '2026-01-20')");
        var unknown = w.Copy + 1_000_000_000;
        await ResultsAsync(w, await RunAsync(w, current: true), (10, w.Original), (20, unknown), (30, w.Copy), (50, null));
        var late = await RunAsync(w, current: false);
        await DeleteCopyAsync(w);

        await using (var db = sql.CreateContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.Equal(
                3, await new CalculationResultStore(db, new TestClock(Now)).CarryOverResultsAsync(late, w.DocumentId, [w.MethodologyId], CancellationToken.None));
            await AddAsync(db, w, late, 30, w.Copy);
            await SwitchAsync(db, late);
            await transaction.CommitAsync();
        }

        Assert.Equal([10, 20, 50], await SeenAsync(w));
    }

    /// <summary>A calculation that finds all its tables pays for no command more: the question is a part of the one that reads the state of the run.</summary>
    [Fact]
    public async Task Only_a_run_with_numbers_of_a_deleted_table_has_a_command_more()
    {
        var w = await ArrangeAsync();
        var usual = await RunAsync(w, current: false);
        await ResultsAsync(w, usual, (10, w.Original), (30, w.Copy), (50, null));
        Assert.Equal((1, 0), await CommandsAsync(usual));

        var late = await RunAsync(w, current: false);
        await DeleteCopyAsync(w);
        await ResultsAsync(w, late, (10, w.Original), (30, w.Copy), (50, null));
        Assert.Equal((1, 1), await CommandsAsync(late));

        async Task<(int State, int Delete)> CommandsAsync(long run)
        {
            var commands = new CommandRecorder();
            await using var db = sql.CreateContext(commands);
            await SwitchAsync(db, run);
            return (commands.Matching("doc.TableInstance AS ti").Count(c => c.Text.Contains("WITH (UPDLOCK, ROWLOCK)", StringComparison.Ordinal)),
                commands.Matching(DeleteOfTheSwitch).Count);
        }
    }

    private async Task<World> ArrangeAsync()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        await using var db = sql.CreateContext();
        var original = new DocumentSheet(doc.DocumentId, doc.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);

        var methodology = new Methodology(
            EcrCode.Create($"I24{Guid.NewGuid():N}"[..16].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Method" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        await ExecuteAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, DocumentId, TableDefId, CreatedAt, ModifiedAt, {copy.Id}
              FROM doc.TableInstance WHERE PeriodKey = {Period} AND Id = {doc.TableInstanceId}
            """);
        var ofCopy = await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == doc.DocumentId && i.SheetCopyId == copy.Id).Select(i => i.Id).SingleAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        return new World(doc.ProjectId, doc.DocumentId, doc.SheetDefId, doc.TableInstanceId, ofCopy, copy.Id, methodology.Id, version.Id, unit);
    }

    private async Task<long> RunAsync(World w, bool current)
    {
        await using var db = sql.CreateContext();
        var run = new CalculationRun(w.ProjectId, Period, triggeredByUserId: null, Now, w.DocumentId);
        if (current)
        {
            run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
        }

        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task ResultsAsync(World w, long run, params (int Value, long? Instance)[] results)
    {
        await using var db = sql.CreateContext();
        foreach (var (value, instance) in results)
        {
            await AddAsync(db, w, run, value, instance);
        }
    }

    private static Task<int> AddAsync(EcrDbContext db, World w, long run, int value, long? instance)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run}, {w.VersionId}, {Period}, {w.DocumentId}, {$"R{value}"}, N'OUT', {value}, {w.UnitId},
                    {instance})
            """);

    private async Task DeleteCopyAsync(World w)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await new DocumentSheetCopyStore(db).DeleteCopyAsync(w.DocumentId, w.CopyId, CancellationToken.None);
        await transaction.CommitAsync();
    }

    private async Task SwitchAsync(long run)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await SwitchAsync(db, run);
        await transaction.CommitAsync();
    }

    private static async Task SwitchAsync(EcrDbContext db, long run)
    {
        await new CalculationResultStore(db, new TestClock(Now)).SwitchCurrentRunAsync(run, "{}", CancellationToken.None);
        await db.SaveChangesAsync();
    }

    /// <summary>The numbers a report counts for the document.</summary>
    private async Task<List<int>> SeenAsync(World w)
    {
        await using var db = sql.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT CAST(r.Value AS int) AS [Value] FROM rpt.v_CalculationResult AS r WHERE r.DocumentId = {w.DocumentId}")
            .OrderBy(v => v)
            .ToListAsync();
    }

    private async Task UntilWaitsAsync(int waiting, int holding, Task work)
    {
        await using var look = sql.CreateContext();
        var waits = 0;
        for (var i = 0; i < 200 && waits == 0 && !work.IsCompleted; i++)
        {
            await Task.Delay(50);
            waits = await look.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE session_id = {waiting} AND blocking_session_id = {holding}")
                .SingleAsync();
        }

        Assert.True(waits > 0, "one session does not wait for the other");
    }

    private static Task<int> SessionAsync(EcrDbContext db)
        => db.Database.SqlQuery<int>($"SELECT CONVERT(int, @@SPID) AS [Value]").SingleAsync();

    private async Task ExecuteAsync(string text)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync(text);
    }

    /// <summary>Holds the deletion before it deletes the tables of the copy: it has the row of the copy by then and has renumbered nothing yet.</summary>
    private sealed class PauseAtTheTables : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _goOn = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void GoOn() => _goOn.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("DELETE", StringComparison.Ordinal)
                && command.CommandText.Contains("\nFROM [doc].[TableInstance]", StringComparison.Ordinal))
            {
                _reached.TrySetResult();
                await _goOn.Task.WaitAsync(NotBlocked, cancellationToken);
            }

            return result;
        }
    }

    private sealed record World(
        int ProjectId, long DocumentId, int SheetDefId, long Original, long Copy, long CopyId, int MethodologyId, int VersionId, int UnitId);
}
