// tests/Ecr.Calculations.Tests/TraceOfTwoPassesTests.cs
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// A script that fills columns of a month and of the year goes over a row twice, and the explanation of a number comes from the pass the number is of.
/// </summary>
public sealed class TraceOfTwoPassesTests
{
    /// <summary>An output that does not apply has a step of its own kind, and the step names the output beside it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Why_an_output_does_not_apply_is_taken_from_its_own_pass()
    {
        var ofMonth = new TraceRecorder(TraceLevel.Full);
        ofMonth.Step("OutputNotApplicable", "M", value: null);
        ofMonth.Step("OutputNotApplicable", "Z", value: null);
        var ofYear = new TraceRecorder(TraceLevel.Full);
        ofYear.Step("Z", "Sum(Src.V) * 3", value: 90m);

        var joined = new TraceRecorder(TraceLevel.Full);
        joined.TakeOver(ofMonth, code => code != "Z");
        joined.TakeOver(ofYear, code => code == "Z");

        Assert.Equal(["OutputNotApplicable M", "Z Sum(Src.V) * 3"], joined.Steps.Select(s => $"{s.Code} {s.Expression}"));
    }
}
