// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.Unchanged.cs
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// H20: a recalculation that gives the same numbers writes no results. The present run keeps its rows and takes the moments of the new one.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string Unchanged = "H20-unchanged-results";

    /// <summary>The present run of a month with the ids of all it holds.</summary>
    private sealed record Held(long RunId, DateTime StartedAt, DateTime? FinishedAt, string Results, string Inputs);

    /// <summary>The rows of February are the same rows after a calculation that changed nothing, and the calculation is seen all the same.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_recalculation_without_a_change_keeps_the_results_and_moves_the_moment()
    {
        // A field read by the code of its column is an input of the calculation; row.IN[2] is kept in its steps only.
        var world = await ArrangeWithConstantAsync("row.IN_M02");
        var before = await HeldAsync(world, 2);
        Assert.NotEmpty(before.Results);

        await RunMonthAsync(world, 2, minutes: 10);

        var after = await HeldAsync(world, 2);
        Assert.Equal(Now.AddMinutes(10), after.StartedAt);
        Assert.Equal(Now.AddMinutes(10), after.FinishedAt);
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 2));
        Assert.Empty(await StaleMonthsAsync(world));
        Assert.Equal((before.Results, before.Inputs), (after.Results, after.Inputs));
    }

    /// <summary>Not written and taken back: the calculation sends no command that changes results or inputs.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_recalculation_without_a_change_sends_no_write_of_results()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        var unchanged = await WritesOfResultsAsync(world, minutes: 10);
        await SetInputAsync(world, month: 2, 30m);
        var changed = await WritesOfResultsAsync(world, minutes: 20);

        // Otherwise the empty list would say nothing: the same search finds the writes of a changed number.
        Assert.NotEmpty(changed);
        Assert.Equal("M02|60", await ReaderValueAsync(world, 2, "M02"));
        Assert.Empty(unchanged);
    }

    /// <summary>One methodology gives another number and the other one the old number: the month holds both, each once.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_change_of_one_methodology_leaves_the_numbers_of_the_other_in_the_month()
    {
        var world = await ArrangeWithConstantAsync();
        await RunMonthAsync(world, 2, minutes: 10);
        await SetInputAsync(world, month: 2, 30m);

        await RunMonthAsync(world, 2, minutes: 20);

        Assert.Equal("M02|60", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("W02|7", await ReaderValueAsync(world, 2, "W02"));
        Assert.Equal(Now.AddMinutes(20), (await HeldAsync(world, 2)).StartedAt);
    }

    /// <summary>A result that is not calculated any more goes, although every calculated number is the old one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_result_that_is_gone_is_a_change()
    {
        var world = await ArrangeWithConstantAsync();
        await RunMonthAsync(world, 2, minutes: 10);
        Assert.Equal("W02|7", await ReaderValueAsync(world, 2, "W02"));
        await using (var db = world.Builder.CreateContext())
        {
            await db.CalculationBindings
                .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "W02")
                .ExecuteDeleteAsync();
        }

        await RunMonthAsync(world, 2, minutes: 20);

        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("W02×0", await ReaderValueAsync(world, 2, "W02"));
    }

    /// <summary>The numbers of a month that reads February follow a change that comes after calculations without one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_change_after_calculations_without_one_reaches_the_reader_and_leaves_nothing_out_of_date()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        await RunMonthAsync(world, 2, minutes: 10);
        await RunMonthAsync(world, 3, minutes: 20);
        await SetInputAsync(world, month: 2, 30m);

        await RunMonthAsync(world, 2, minutes: 30);
        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        await RunMonthAsync(world, 3, minutes: 40);

        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        Assert.Empty(await OutOfDateMonthsAsync(world));

        // The press of the year has nothing left to do. January is calculated before February, which it reads, so it always gets one pass more,
        // and that pass writes nothing.
        var january = await HeldAsync(world, 1);
        Assert.Equal([Period(1)], await PressYearAsync(world, minutes: 50));
        Assert.Equal("Z|60", await ReaderValueAsync(world, 1));
        Assert.Equal(january.Results, (await HeldAsync(world, 1)).Results);
        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        Assert.Empty(await OutOfDateMonthsAsync(world));
    }

    /// <summary>
    /// A calculation that began before the one without a change and ends after it does not take over: the present numbers were confirmed later.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task An_older_calculation_that_ends_later_does_not_take_over()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        long older;
        await using (var db = world.Builder.CreateContext())
        {
            var run = new CalculationRun(world.Doc.ProjectId, Period(2), 7, Now.AddMinutes(5), world.Doc.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            older = run.Id;
        }

        await RunMonthAsync(world, 2, minutes: 10);
        await using (var harness = new Harness(sql.ConnectionString, Now.AddMinutes(15)))
        {
            await harness.UseAsync(async services =>
            {
                await services.GetRequiredService<RunCalculationHandler>().CompleteAsync(older, new ModuleProfile(), CancellationToken.None);
                return true;
            });
        }

        var present = await HeldAsync(world, 2);
        Assert.NotEqual(older, present.RunId);
        Assert.Equal(Now.AddMinutes(10), present.StartedAt);
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
    }

    /// <summary>The kept list of documents that are out of date lets the document go after a calculation that changed nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task The_kept_list_of_outdated_documents_sees_a_calculation_without_a_change()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        await JournalAsync(world, month: 2, "10", "30", minutes: 5);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.True(await IsOutdatedAsync());

        await RunMonthAsync(world, 2, minutes: 10);

        Assert.False(await IsOutdatedAsync());

        async Task<bool> IsOutdatedAsync()
        {
            await using var db = world.Builder.CreateContext();
            var maps = await new StaleResultsMapCache(db, cache, new TestClock(Now.AddMinutes(6)), new StaleCountsEpoch())
                .GetAsync(Period(2), [null], CancellationToken.None);
            return maps[0]!.ContainsKey(world.Doc.DocumentId);
        }
    }

    /// <summary>
    /// A present run that a decision of the month stands on is not changed: what was true for it stays readable, and the calculation gets a run of
    /// its own.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_run_that_a_decision_stands_on_is_not_changed(bool stillApproved)
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        var before = await HeldAsync(world, 2);
        if (stillApproved)
        {
            await ApproveOtherAsync(world, await AddSheetAsync(world), month: 2);
        }
        else
        {
            // The sheet was approved after that calculation and is open again: only the event tells of it.
            await using var db = world.Builder.CreateContext();
            db.ApprovalEvents.Add(new ApprovalEvent(
                world.Doc.DocumentId, world.Doc.SheetDefId, Period(2), DocumentStatus.Submitted, DocumentStatus.Approved, ApprovalAction.Approve,
                byUserId: 6, Now.AddMinutes(5)));
            await db.SaveChangesAsync();
        }

        await RunMonthAsync(world, 2, minutes: 10);

        var after = await HeldAsync(world, 2);
        Assert.NotEqual(before.RunId, after.RunId);
        Assert.Equal(Now.AddMinutes(10), after.StartedAt);
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));

        // The decision is older than the present run now: the next calculation without a change writes nothing.
        if (!stillApproved)
        {
            await RunMonthAsync(world, 2, minutes: 20);
            Assert.Equal(Now.AddMinutes(20), (await HeldAsync(world, 2)).StartedAt);
        }
    }

    /// <summary>
    /// Another calculation of the month begins while this one is at work: which of the two is the later one must stay clear from their numbers, so
    /// this one gets a run of its own with all its rows.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_calculation_beside_another_one_gets_a_run_of_its_own()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        var before = await HeldAsync(world, 2);

        var refused = await PressWithSomethingBeforeTheSwitchAsync(
            world,
            $"""
             INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt)
             SELECT ProjectId, PeriodKey, DocumentId, N'Running', DATEADD(minute, 20, StartedAt) FROM calc.CalculationRun WHERE Id = {before.RunId};
             """);

        Assert.Null(refused);
        var after = await HeldAsync(world, 2);
        Assert.True(after.RunId > before.RunId, $"{before.RunId} -> {after.RunId}");
        Assert.Equal(Now.AddMinutes(10), after.StartedAt);
        Assert.Equal(before.Results.Split(',').Length, after.Results.Split(',').Length);
        Assert.Equal(before.Inputs.Split(',').Length, after.Inputs.Split(',').Length);
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 2));
    }

    /// <summary>
    /// Another calculation takes over while this one is at work, and the rows this one was compared with are deleted: the month keeps all its numbers.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Unchanged)]
    public async Task A_present_run_that_is_replaced_before_the_switch_takes_no_number_away()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        var before = await HeldAsync(world, 2);
        long other;
        await using (var db = world.Builder.CreateContext())
        {
            var run = new CalculationRun(world.Doc.ProjectId, Period(2), 7, Now.AddMinutes(5), world.Doc.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            other = run.Id;
            var copied = await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT calc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId,
                                                SubstanceEntryId, Kind, TableInstanceId)
                 SELECT PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, {other}, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId,
                        SubstanceEntryId, Kind, TableInstanceId
                   FROM calc.CalculationResult WHERE CalculationRunId = {before.RunId}
                 """);
            Assert.NotEqual(0, copied);
        }

        var refused = await PressWithSomethingBeforeTheSwitchAsync(
            world,
            $"""
             UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {before.RunId};
             UPDATE calc.CalculationRun SET Status = N'Current', FinishedAt = StartedAt WHERE Id = {other};
             DELETE calc.CalculationResult WHERE CalculationRunId = {before.RunId};
             DELETE calc.CalculationInput WHERE CalculationRunId = {before.RunId};
             """);

        // Either it is right with rows of its own, or it is put off and the other one stays.
        Assert.True(refused is null or JobDeferredException, refused?.ToString());
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 2));
    }

    /// <summary>A calculation of February; <paramref name="statements"/> run on a connection of their own when its first transaction begins to work.</summary>
    private async Task<Exception?> PressWithSomethingBeforeTheSwitchAsync(World world, string statements)
    {
        var (created, done) = (false, false);
        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command =>
            {
                if (!CountedRun.Value || done)
                {
                    return CountedRun.Value;
                }

                if (!created)
                {
                    created = command.CommandText.Contains("INSERT INTO [calc].[CalculationRun]", StringComparison.Ordinal);
                }
                else if (command.Transaction is not null)
                {
                    done = true;
                    using var other = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
                    other.Open();
                    using var meanwhile = other.CreateCommand();
#pragma warning disable CA2100 // The statements are of the test itself.
                    meanwhile.CommandText = statements;
#pragma warning restore CA2100
                    meanwhile.ExecuteNonQuery();
                }

                return true;
            });
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await harness.RefreshRegistryAsync();
        CountedRun.Value = true;
        var refused = await Record.ExceptionAsync(() => harness.RunAsync(world, periodKey: Period(2)));
        CountedRun.Value = false;
        counter.AssertObserved();

        // Otherwise the test would say nothing.
        Assert.True(done, "Nothing was done before the switch.");
        return refused;
    }

    /// <summary>The year at rest with one more methodology in February whose number is 7 whatever the input is.</summary>
    private async Task<World> ArrangeWithConstantAsync(string read = "row.IN[2]")
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await using (var db = world.Builder.CreateContext())
        {
            var column = new ColumnDef(world.Doc.TableDefId, EcrCode.Create(Code("W", 2)), Name("W"), 100, CellDataType.Calculated);
            column.SetMonth(true, 2);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
        }

        await PublishRecordedAsync(world, "W02", Code("W", 2), read, " * 0 + 7", library: false);
        await CalculateYearAsync(world);
        return world;
    }

    /// <summary>The commands of a calculation of February that change results or inputs.</summary>
    private async Task<List<string>> WritesOfResultsAsync(World world, int minutes)
    {
        var writes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command =>
            {
                if (CountedRun.Value && WriteOfResults().IsMatch(command.CommandText))
                {
                    writes.Enqueue(Regex.Replace(command.CommandText, @"\s+", " "));
                }

                return CountedRun.Value;
            });
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes));
        await harness.RefreshRegistryAsync();
        CountedRun.Value = true;
        await harness.RunAsync(world, periodKey: Period(2));
        CountedRun.Value = false;
        counter.AssertObserved();
        return [.. writes];
    }

    [GeneratedRegex(
        @"\b(INSERT(\s+INTO)?|MERGE(\s+INTO)?|DELETE(\s+TOP\s*\([^)]*\))?(\s+FROM)?|UPDATE)\s+\[?calc\]?\.\[?Calculation(Result|Input)\]?[\s(]",
        RegexOptions.IgnoreCase)]
    private static partial Regex WriteOfResults();

    private static async Task<Held> HeldAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var run = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == world.Doc.DocumentId && r.PeriodKey == Period(month) && r.Status == CalculationRun.CurrentStatus)
            .SingleAsync();
        var results = await db.CalculationResults.AsNoTracking()
            .Where(r => r.CalculationRunId == run.Id).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
        var inputs = await db.CalculationInputs.AsNoTracking()
            .Where(r => r.CalculationRunId == run.Id).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
        return new Held(run.Id, run.StartedAt, run.FinishedAt, string.Join(",", results), string.Join(",", inputs));
    }
}
