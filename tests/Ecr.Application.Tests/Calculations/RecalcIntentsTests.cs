using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// integ-recalc-self-heal: same kind and key = the same work. The outbox merges a new intent into a waiting one of its key and
/// closes a failed one when a newer one waits, so everything the payload decides must be in the key.
/// </summary>
public sealed class RecalcIntentsTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Every_part_of_a_source_approval_that_decides_the_work_is_in_its_key()
    {
        static RecalcIntent Of(int? user, ApprovedRecalculationOverride? over)
            => RecalcIntents.ForSourceApproval(1, 2, 202601, SourceApprovalChange.Approved, user, over);

        RecalcIntent[] different =
        [
            Of(7, null), Of(8, null), Of(7, new(7, "Act 1")), Of(7, new(7, "Act 2")), Of(7, new(8, "Act 1")),
            Of(7, new(7, new string('x', 400))), Of(7, new(7, new string('x', 401))),
        ];
        Assert.Equal(different.Length, different.Select(i => i.DedupKey).Distinct().Count());
        Assert.All(different, i => Assert.InRange(i.DedupKey.Length, 1, 200));
        Assert.Equal(Of(7, new(7, "Act 1")), Of(7, new(7, "Act 1")));
    }

    /// <summary>Of a migration only the moment and the count for the log are not in the key: the job recalculates the whole project.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Periods_are_in_the_key_whatever_their_order()
    {
        Assert.Equal(RecalcIntents.ForOpenedPeriods(1, [202602, 202601]), RecalcIntents.ForOpenedPeriods(1, [202601, 202602, 202601]));
        Assert.NotEqual(RecalcIntents.ForOpenedPeriods(1, [202601]).DedupKey, RecalcIntents.ForOpenedPeriods(1, [202602]).DedupKey);
        Assert.Equal(
            RecalcIntents.ForMigration(1, 2, DateTime.UnixEpoch).DedupKey, RecalcIntents.ForMigration(1, 3, DateTime.UnixEpoch.AddDays(1)).DedupKey);
    }
}
