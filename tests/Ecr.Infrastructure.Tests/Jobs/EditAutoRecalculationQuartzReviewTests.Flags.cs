using System.Text.Json.Nodes;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal, Quartz: a job that waits takes over «a person's edit», «a changed setting» and «a full run» from the request merged into
/// it, as in the queue in the database (<c>DbJobQueue.MergePressFieldsSql</c>): either one is enough, a missing flag means no.
/// </summary>
public sealed partial class EditAutoRecalculationQuartzReviewTests
{
    [Theory]
    [InlineData("personEdit", "settingsChanged")]
    [InlineData("settingsChanged", "personEdit")]
    [InlineData("forceFull", "personEdit")]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Flag_of_either_request_stays_in_the_waiting_payload(string flag, string other)
    {
        var with = $$"""{"documentId":1,"{{flag}}":true}""";
        var without = """{"documentId":1}""";
        var no = $$"""{"documentId":1,"{{flag}}":false}""";

        // The new request brings the flag; then the other order: the waiting job has it and the new request does not take it away.
        Assert.True(Merged(without, with, flag));
        Assert.True(Merged(no, with, flag));
        Assert.True(Merged(with, without, flag));
        Assert.True(Merged(with, no, flag));
        Assert.True(Merged(with, with, flag));

        // Control: nobody has it - it does not appear, and one flag does not bring the other.
        Assert.False(Merged(without, without, flag));
        Assert.False(Merged(without, no, flag));
        Assert.False(Merged(no, without, flag));
        Assert.False(Merged(without, with, other));
        Assert.False(Merged(with, without, other));
    }

    private static bool Merged(string waiting, string added, string flag)
        => JsonNode.Parse(QuartzRecalculationMerge.Merge(waiting, added))![flag]?.GetValue<bool>() ?? false;
}
