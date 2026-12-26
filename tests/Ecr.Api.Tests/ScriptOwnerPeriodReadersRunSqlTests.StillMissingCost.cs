// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.StillMissingCost.cs
using System.Collections.Concurrent;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>
/// fx-missing-marks: what the approved sheets of the month cost a run. A run asks for its own document only, so with 1,000 documents each pays
/// for itself; how many approved sheets it has must not count.
/// </content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private static readonly AsyncLocal<bool> CountedRun = new();

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", StillMissing)]
    public async Task The_commands_of_a_run_do_not_grow_with_the_approved_sheets_that_read_its_number()
    {
        var one = await CommandsOfARunAsync(approvedReaders: 1);
        var four = await CommandsOfARunAsync(approvedReaders: 4);

        Assert.Single(four, c => c.Contains("INSERT aud.StructureChange", StringComparison.Ordinal) && c.Contains("@takenOver", StringComparison.Ordinal));
        Assert.True(
            four.Count <= one.Count,
            $"{one.Count} -> {four.Count}\nONE\n{string.Join("\n--\n", one)}\nFOUR\n{string.Join("\n--\n", four)}");
    }

    private async Task<List<string>> CommandsOfARunAsync(int approvedReaders)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.PerMonthCopies);
        var (other, source) = await OtherSheetInFebruaryAsync(world, reader: "Sum(Src.Q[period.Month])", dependent: true);
        var sheets = new List<int>();
        for (var i = 1; i < approvedReaders; i++)
        {
            var more = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], Code("Q", 2));
            var reader = await PublishOnAsync(
                world, more.TableDefId, more.Columns[Code("Q", 2)], "Y02",
                $"rows from {more.Code};\ntable Src = {other.Code};\noutput Y02: kg = Sum(Src.Q[period.Month]);");
            await DependAsync(world, reader, source);
            sheets.Add(more.SheetDefId);
        }

        await RunMonthAsync(world, 2, minutes: 1);
        await ApproveAsync(world, 2);
        await using (var db = world.Builder.CreateContext())
        {
            foreach (var sheet in sheets)
            {
                var state = new ApprovalState(world.Doc.DocumentId, sheet, Period(2));
                state.Submit(5, Now.AddMinutes(1));
                state.Approve(6, Now.AddMinutes(1));
                db.ApprovalStates.Add(state);
            }

            await db.SaveChangesAsync();
        }

        await PublishVersionAsync(world, source, "Q02", $"rows from {other.Code};\noutput Q02: kg = row.V[period.Month] * 6;");
        var seen = new ConcurrentQueue<string>();
        using (var counter = new SqlClientCommandCounter(
                   new CommandTally(),
                   command =>
                   {
                       if (CountedRun.Value)
                       {
                           seen.Enqueue(command.CommandText);
                       }

                       return CountedRun.Value;
                   }))
        {
            CountedRun.Value = true;
            await RunMonthAsync(world, 2, minutes: 10);
            CountedRun.Value = false;
            counter.AssertObserved();
        }

        Assert.Equal([Period(2)], await MarkedAsync(world));
        return [.. seen];
    }
}
