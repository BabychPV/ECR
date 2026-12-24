// tests/Ecr.Infrastructure.Tests/Persistence/SubmittedRunKeptTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-changed-cells-in-grid, the owner 24.12 (an exception to <c>D-560</c>): the one run that was current when a sheet was submitted
/// is kept until the decision, then cleaned up as any other; it never counts as the current one.
/// </summary>
[Collection("SqlServer")]
public sealed class SubmittedRunKeptTests(SqlServerFixture sql)
{
    private static readonly DateTime T0 = new(2026, 10, 5, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Of_several_runs_only_the_one_of_the_submission_is_kept_and_it_is_never_the_current_one()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202608);
        await using var db = f.Builder.CreateContext();
        var before = await SwitchAsync(f, null, 0, "BEFORE");

        // An older run that was refused at the switch finishes later than the one that took over: it has never been current.
        var refused = await PurgeKit.AddRunAsync(db, f, CalculationRun.SupersededStatus, T0.AddHours(0.5));
        var submitted = await SwitchAsync(f, before, 1, "SUBMITTED");
        await db.CalculationRuns.Where(r => r.Id == refused).ExecuteUpdateAsync(s => s.SetProperty(r => r.FinishedAt, T0.AddHours(1.4)));
        await SubmitAsync(f, T0.AddHours(1.5));
        var second = await SwitchAsync(f, submitted, 2, "SECOND");
        var third = await SwitchAsync(f, second, 3, "THIRD");
        var last = await SwitchAsync(f, third, 4, "LAST");
        await PurgeAsync(f, refused);

        Assert.Equal([submitted, last], await RunsAsync(f));
        Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, submitted));
        Assert.DoesNotContain(submitted, await EligibleAsync(f));

        // The readers of results see the present run alone.
        var read = await new CalculationResultStore(db, new TestClock(T0)).ReadCurrentAsync(f.Document.DocumentId, f.Period, CancellationToken.None);
        Assert.Equal(["LAST"], read.Select(r => r.OutputCode).Distinct());
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("return")]
    [InlineData("recall")]
    [InlineData("reopen")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Every_way_out_of_the_submission_releases_the_run(string way)
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202609);
        var submitted = await SwitchAsync(f, null, 0, "SUBMITTED");
        await SubmitAsync(f, T0.AddHours(0.5));
        var last = await SwitchAsync(f, submitted, 1, "LAST");
        Assert.Equal([submitted, last], await RunsAsync(f));

        await ChangeAsync(f, state =>
        {
            switch (way)
            {
                case "approve":
                    state.Approve(1, T0.AddHours(2));
                    break;
                case "return":
                    state.Reject(1, "again", T0.AddHours(2));
                    break;
                case "recall":
                    state.Recall("again", firstStepId: null);
                    break;
                default:
                    state.Approve(1, T0.AddHours(2));
                    state.Reopen(1, "again", T0.AddHours(3));
                    break;
            }
        });

        // The nightly pass takes what this list names.
        Assert.Contains(submitted, await EligibleAsync(f));
        await PurgeAsync(f, submitted);
        Assert.Equal([last], await RunsAsync(f));
    }

    /// <summary>A run of the whole project was in force: it is the one that is kept, the older run of the document isn't.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_run_of_the_whole_project_in_force_at_the_submission_is_kept_until_the_decision()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202611);
        await using var db = f.Builder.CreateContext();
        var early = await PurgeKit.AddRunAsync(db, f, CalculationRun.SupersededStatus, T0.AddHours(-1), documentScoped: false);
        var older = await PurgeKit.AddRunAsync(db, f, CalculationRun.SupersededStatus, T0);
        var project = await PurgeKit.AddRunAsync(db, f, CalculationRun.SupersededStatus, T0.AddHours(1), documentScoped: false);
        await PurgeKit.InsertRowsAsync(db, f, project, results: 2, steps: 1, inputs: 1, "PROJECT");
        await SubmitAsync(f, T0.AddHours(2));
        await PurgeKit.AddRunAsync(db, f, "Current", T0.AddHours(3));

        Assert.Equal([early, older], await EligibleOfProjectAsync(f));
        await PurgeAsync(f, project);
        Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, project));

        await ChangeAsync(f, state => state.Reject(1, "again", T0.AddHours(4)));
        Assert.Equal([early, older, project], await EligibleOfProjectAsync(f));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Ten_submissions_and_returns_leave_no_more_than_one_kept_run()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202610);
        var current = await SwitchAsync(f, null, 0, "R0");
        await SubmitAsync(f, T0.AddHours(0.5));
        for (var i = 1; i <= 10; i++)
        {
            var kept = current;
            current = await SwitchAsync(f, current, i, $"R{i}");
            current = await SwitchAsync(f, current, i + 0.2, $"R{i}b");
            Assert.Equal([kept, current], await RunsAsync(f));

            var at = T0.AddHours(i + 0.5);
            await ChangeAsync(f, state =>
            {
                state.Reject(1, "again", at);
                state.Submit(1, at.AddMinutes(1));
            });

            // The new submission has the present run; the old one is the business of the next pass.
            Assert.Equal([kept], await EligibleAsync(f));
            await PurgeAsync(f, kept);
            Assert.Equal([current], await RunsAsync(f));
        }
    }

    /// <summary>Both cases twenty times: only on this ref, not for main.</summary>
    public static TheoryData<int, bool, int> TwentyRounds()
    {
        var data = new TheoryData<int, bool, int>();
        for (var round = 1; round <= 20; round++)
        {
            data.Add(202707, false, round);
            data.Add(202708, true, round);
        }

        return data;
    }

    /// <summary>
    /// A submission has taken its moment and isn't committed yet, while a run finished after that moment takes over: the replaced run is the
    /// one of the submission, and nobody can see it. Nothing of it may go, or the rest of it is kept as if it were whole. Two connections;
    /// with and without a copy of the sheet.
    /// </summary>
    [Theory]
    [MemberData(nameof(TwentyRounds))]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_submission_that_is_not_committed_yet_keeps_its_run_whole(int period, bool ofACopy, int round)
    {
        Assert.InRange(round, 1, 20);
        var f = await PurgeKit.ArrangeAsync(sql, period);
        await using var db = f.Builder.CreateContext();
        var submitted = await PurgeKit.AddRunAsync(db, f, CalculationRun.SupersededStatus, T0);
        await PurgeKit.InsertRowsAsync(db, f, submitted, results: 2, steps: 1, inputs: 1, "SUBMITTED");
        await PurgeKit.AddRunAsync(db, f, "Current", T0.AddHours(2));
        long? copyId = null;
        if (ofACopy)
        {
            var original = new DocumentSheet(f.Document.DocumentId, f.Document.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            copyId = copy.Id;
            var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(new PeriodKey(period), instance, f.Document.DocumentId, f.Document.TableDefId, T0, copyId));
            await db.SaveChangesAsync();
        }

        await using (var submission = f.Builder.CreateContext())
        {
            await using var transaction = await submission.Database.BeginTransactionAsync();
            var resource = SheetEditGate.ResourceOf(f.Document.DocumentId, f.Document.SheetDefId, period, copyId);
            await submission.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0");
            var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, period, copyId);
            state.Submit(1, T0.AddHours(1));
            submission.ApprovalStates.Add(state);
            await submission.SaveChangesAsync();

            await PurgeAsync(f, submitted);
            Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, submitted));

            await transaction.CommitAsync();
        }

        await PurgeAsync(f, submitted);
        Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, submitted));

        // A submission that is given up releases the run: the next pass takes it.
        await ChangeAsync(f, state => state.Reject(1, "again", T0.AddHours(3)));
        await PurgeAsync(f, submitted);
        Assert.False(await PurgeKit.RunExistsAsync(db, submitted));
    }

    /// <summary>The condition as it was approved with the exception to D-560, one question per run: the list must stay the same.</summary>
    private const string KeptPerRun = """
        EXISTS (SELECT 1 FROM wf.ApprovalState AS sa
                  JOIN doc.Document AS sd ON sd.Id = sa.DocumentId AND sd.ProjectId = ru.ProjectId
                 WHERE (sa.DocumentId = ru.DocumentId OR ru.DocumentId IS NULL) AND sa.PeriodKey = ru.PeriodKey
                   AND sa.Status = 1 AND ru.FinishedAt <= sa.SubmittedAt
                   AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS nx
                                    WHERE nx.ProjectId = ru.ProjectId AND (nx.DocumentId = sa.DocumentId OR nx.DocumentId IS NULL)
                                      AND nx.PeriodKey = ru.PeriodKey AND nx.Id > ru.Id
                                      AND nx.Status IN (N'Current', N'Superseded') AND nx.FinishedAt <= sa.SubmittedAt))
        """;

    /// <summary>
    /// The runs of the document (D) and of the whole project (P), a minute long each, in this order: D 0, P 10, D 20, D 30 (superseded),
    /// D 40 (current); the sheet is submitted at the given minute. Kept is the last one finished by then, and nothing when the sheet
    /// doesn't wait. The list is one command, however many runs there are, and each listed run goes while the kept one refuses.
    /// </summary>
    [Theory]
    [InlineData(202702, 5, true, 0)]
    [InlineData(202703, 15, true, 1)]
    [InlineData(202704, 25, true, 2)]
    [InlineData(202705, 45, true, -1)]
    [InlineData(202706, 25, false, -1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task The_same_runs_go_and_the_list_is_one_command(int period, int submittedAt, bool waits, int kept)
    {
        var f = await PurgeKit.ArrangeAsync(sql, period);
        await using var db = f.Builder.CreateContext();
        var runs = new List<long>
        {
            await PurgeKit.AddRunAsync(db, f, "Superseded", T0),
            await PurgeKit.AddRunAsync(db, f, "Superseded", T0.AddMinutes(10), documentScoped: false),
            await PurgeKit.AddRunAsync(db, f, "Superseded", T0.AddMinutes(20)),
            await PurgeKit.AddRunAsync(db, f, "Superseded", T0.AddMinutes(30)),
        };
        await PurgeKit.AddRunAsync(db, f, "Current", T0.AddMinutes(40));
        var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
        state.Submit(1, T0.AddMinutes(submittedAt));
        if (!waits)
        {
            state.Reject(1, "again", T0.AddDays(1));
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        var perRun = await db.Database
            .SqlQueryRaw<long>(
                $"SELECT ru.Id AS [Value] FROM calc.CalculationRun AS ru WHERE ru.Status = N'Superseded' AND ru.ProjectId = {{0}} AND NOT {KeptPerRun}",
                f.Document.ProjectId)
            .ToListAsync();
        var expected = runs.Where((_, index) => index != kept).ToList();
        Assert.Equal(expected, perRun.Order());

        var purger = new SupersededResultsPurger(db, PurgeKit.On(), new TestClock(T0.AddDays(2)), NullLogger.Instance);
        var own = db.Database.GetDbConnection().Database;
        List<SupersededResultsPurger.EligibleRun> listed;
        using (var counter = new SqlClientCommandCounter(
                   new CommandTally(), command => command.CommandText.Contains("ISNULL(ru.PeriodKey, 0)", StringComparison.Ordinal)
                                                  && command.Connection?.Database == own))
        {
            listed = await purger.ListEligibleRunsAsync(CancellationToken.None);
            Assert.Equal(1, counter.Tally.Snapshot().Total);
        }

        Assert.Equal(expected, listed.Select(r => r.RunId).Where(runs.Contains));

        foreach (var run in runs)
        {
            await purger.PurgeRunAsync(run, new SupersededResultsPurger.Budget(100), betweenBatches: null, CancellationToken.None);
        }

        Assert.Equal(
            runs.Except(expected),
            await db.CalculationRuns.AsNoTracking().Where(r => runs.Contains(r.Id)).Select(r => r.Id).ToListAsync());
    }

    /// <summary>A new run takes over and the replaced one goes to the fast cleaning, as the recalculation does.</summary>
    private static async Task<long> SwitchAsync(PurgeStand f, long? replaced, double hour, string code)
    {
        await using var db = f.Builder.CreateContext();
        if (replaced is { } old)
        {
            await db.CalculationRuns.Where(r => r.Id == old)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
        }

        var run = await PurgeKit.AddRunAsync(db, f, "Current", T0.AddHours(hour));
        await PurgeKit.InsertRowsAsync(db, f, run, results: 2, steps: 1, inputs: 1, code);
        if (replaced is { } gone)
        {
            await PurgeAsync(f, gone);
        }

        return run;
    }

    private static async Task PurgeAsync(PurgeStand f, long run)
    {
        await using var db = f.Builder.CreateContext();
        await new CalculationResultStore(db, new TestClock(T0.AddDays(2)), purgeOptions: PurgeKit.On())
            .PurgeSupersededRunsAsync([new SupersededRun(run, f.Period, f.Document.DocumentId)], CancellationToken.None);
    }

    private static async Task<List<long>> EligibleAsync(PurgeStand f)
    {
        await using var db = f.Builder.CreateContext();
        var purger = new SupersededResultsPurger(db, PurgeKit.On(), new TestClock(T0.AddDays(2)), NullLogger.Instance);
        var all = (await purger.ListEligibleRunsAsync(CancellationToken.None)).Select(r => r.RunId).ToHashSet();
        return [.. (await RunsAsync(f)).Where(all.Contains)];
    }

    private static async Task<List<long>> EligibleOfProjectAsync(PurgeStand f)
    {
        await using var db = f.Builder.CreateContext();
        var purger = new SupersededResultsPurger(db, PurgeKit.On(), new TestClock(T0.AddDays(2)), NullLogger.Instance);
        var all = (await purger.ListEligibleRunsAsync(CancellationToken.None)).Select(r => r.RunId).ToHashSet();
        var own = await db.CalculationRuns.AsNoTracking().Where(r => r.ProjectId == f.Document.ProjectId).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
        return [.. own.Where(all.Contains)];
    }

    private static async Task<List<long>> RunsAsync(PurgeStand f)
    {
        await using var db = f.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking().Where(r => r.DocumentId == f.Document.DocumentId).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
    }

    private static async Task SubmitAsync(PurgeStand f, DateTime at)
    {
        await using var db = f.Builder.CreateContext();
        var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
        state.Submit(1, at);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private static async Task ChangeAsync(PurgeStand f, Action<ApprovalState> change)
    {
        await using var db = f.Builder.CreateContext();
        var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == f.Document.DocumentId && a.PeriodKey == f.Period);
        change(state);
        await db.SaveChangesAsync();
    }
}
