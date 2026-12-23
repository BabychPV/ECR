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
            => RecalcIntents.ForSourceApproval(1, 2, 202601, SourceApprovalChange.Approved, user, over, DateTime.UnixEpoch);

        RecalcIntent[] different =
        [
            Of(7, null), Of(8, null), Of(7, new(7, "Act 1")), Of(7, new(7, "Act 1", "impact 1")), Of(7, new(7, "Act 1", "impact 2")),
            // Confirmed again with the same words: a waiting intent keeps its first moment, so it must not swallow the new confirmation.
            Of(7, new(7, "Act 1", "impact 2", DateTime.UnixEpoch)), Of(7, new(7, "Act 1", "impact 2", DateTime.UnixEpoch.AddMinutes(1))),
            Of(7, new(7, "Act 2")), Of(7, new(8, "Act 1")),
            Of(7, new(7, new string('x', 400))), Of(7, new(7, new string('x', 401))),
        ];
        Assert.Equal(different.Length, different.Select(i => i.DedupKey).Distinct().Count());
        Assert.All(different, i => Assert.InRange(i.DedupKey.Length, 1, 200));
        Assert.Equal(Of(7, new(7, "Act 1")), Of(7, new(7, "Act 1")));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Document_periods_name_every_pair_and_no_pairs_give_no_intent()
    {
        static CalculationTarget T(long document, int period) => new(document, new(period));

        Assert.Null(RecalcIntents.ForDocumentPeriods(1, []));
        var intent = RecalcIntents.ForDocumentPeriods(1, [T(5, 202602), T(4, 202601), T(5, 202601), T(5, 202602)]);
        Assert.Equal(RecalcIntents.ForDocumentPeriods(1, [T(4, 202601), T(5, 202601), T(5, 202602)]), intent);
        Assert.NotEqual(RecalcIntents.ForDocumentPeriods(1, [T(4, 202601), T(5, 202602)])!.DedupKey, intent!.DedupKey);
        Assert.NotEqual(RecalcIntents.ForDocumentPeriods(2, [T(4, 202601), T(5, 202601), T(5, 202602)])!.DedupKey, intent.DedupKey);

        var payload = RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(intent.PayloadJson);
        Assert.Equal([(4L, 1), (5L, 2)], payload.Documents.Select(d => (d.DocumentId, d.PeriodKeys.Count)));

        // Thousands of pairs still have a key of the allowed length.
        var many = RecalcIntents.ForDocumentPeriods(1, Enumerable.Range(1, 5000).Select(d => T(d, 202601)));
        Assert.InRange(many!.DedupKey.Length, 1, 200);

        // The submit gate finds the intents of a project by the start of the key.
        Assert.StartsWith("project1:", many.DedupKey, StringComparison.Ordinal);
        Assert.NotEqual(many.DedupKey, RecalcIntents.ForDocumentPeriods(1, Enumerable.Range(1, 5001).Select(d => T(d, 202601)))!.DedupKey);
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
