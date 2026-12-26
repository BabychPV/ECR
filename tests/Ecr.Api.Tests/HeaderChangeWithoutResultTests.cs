using System.Net;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep A-1: the header of a document changes, a formula reads it and a methodology reads the formula. The recalculation that the change
/// queued fails for good or is cancelled: the month must not be submitted with the old number of the methodology as if it were the present one.
/// </summary>
[Collection("SqlServer")]
public sealed class HeaderChangeWithoutResultTests(SqlServerFixture sql, ITestOutputHelper output)
{
    /// <remarks>
    /// <c>Succeeds</c> is the control: the same way with a job that calculates. The others were red before the fix with
    /// "The recalculation of the month ended with ..., the month keeps the old number: submitted with 204 ; OUT_A 10, Stale = False".
    /// </remarks>
    [Theory]
    [InlineData(JobEnd.Succeeds)]
    [InlineData(JobEnd.FailsForGood)]
    [InlineData(JobEnd.IsCancelled)]
    [InlineData(JobEnd.IsLost)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-1")]
    public async Task Header_change_whose_recalculation_ends_without_a_result_leaves_no_old_number_that_looks_present(JobEnd end)
    {
        var (ended, calculated) = await new MethodologyScriptEndToEndTests(sql).HeaderChangeAsync(end);

        if (end != JobEnd.Succeeds)
        {
            Assert.True(ended.IsRefusedAsOld, $"The recalculation of the month ended with {end}, the month keeps the old number: {ended}");
        }

        Assert.True(
            calculated.Submitted == HttpStatusCode.NoContent && calculated.Shown is ["OUT_A 14, Stale = False"],
            $"After a calculation that succeeded, expected the number of the new header, 14: {calculated}");
    }

    /// <summary>A process stopped in order leaves the recalculation to the next one: the month waits for it, and not for ever.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-1")]
    public async Task Header_change_left_to_the_next_process_holds_the_month_until_it_is_calculated_there()
    {
        var (held, answer, shown) = await new MethodologyScriptEndToEndTests(sql).HeaderChangeLeftToTheNextProcessAsync(output);

        Assert.True(held, $"The month is not held for the recalculation left to this process: {answer}");
        Assert.Equal(["OUT_A 14, Stale = False"], shown);
    }

    /// <summary>
    /// The month has a calculation, and its table is bound to nothing any more: the job of the change has nothing to calculate there, but it
    /// is a calculation of the month all the same, and the mark goes.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-1")]
    public async Task Header_change_of_a_document_whose_bindings_were_switched_off_leaves_no_mark_for_good()
    {
        var (marked, status) = await new MethodologyScriptEndToEndTests(sql).HeaderChangeWithoutBindingsAsync();

        Assert.True(marked == 0, $"The mark stayed: {status}");
    }
}
