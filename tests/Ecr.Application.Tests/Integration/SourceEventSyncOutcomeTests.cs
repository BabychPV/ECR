// tests/Ecr.Application.Tests/Integration/SourceEventSyncOutcomeTests.cs
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// D-464: блок ліміту видалення синку подій читається з СИРОГО конверта підсумку (<c>JobStatus.eventRemovalBlocked</c>):
/// лише для <c>Succeeded</c>, лише ключ підсумку синку, лише коли видалення справді заблоковано.
/// </summary>
public sealed class SourceEventSyncOutcomeTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-464")]
    public void Заблоковане_видалення_дає_лічильники_інакше_null()
    {
        var blocked = Done(("removalBlocked", "2"), ("removalCount", "57"), ("removalLimit", "30"), ("removalLinked", "150"));

        Assert.Equal(new SourceEventRemovalBlock(2, 57, 30, 150), SourceEventSyncOutcome.RemovalBlockOf("Succeeded", blocked));

        // Не завершена, не заблоковано, інший ключ, старий конверт без параметра, не конверт — null.
        Assert.Null(SourceEventSyncOutcome.RemovalBlockOf("Running", blocked));
        Assert.Null(SourceEventSyncOutcome.RemovalBlockOf("Succeeded", Done(("removalBlocked", "0"))));
        Assert.Null(SourceEventSyncOutcome.RemovalBlockOf("Succeeded", Done(("created", "1"))));
        Assert.Null(SourceEventSyncOutcome.RemovalBlockOf(
            "Succeeded",
            JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                "jobs.formulaRecalcDone", new Dictionary<string, string> { ["removalBlocked"] = "1" }))));
        Assert.Null(SourceEventSyncOutcome.RemovalBlockOf("Succeeded", "Synchronization done"));
    }

    /// <summary>F373: the rows come back as they were written, a summary of a run before it has none, and a message has room for 400 characters.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "F373")]
    public void What_was_shown_comes_back_whole_and_the_message_fits()
    {
        Assert.Equal(SourceEventSyncOutcome.RowsOf([3, 10, 2]), SourceEventSyncOutcome.RowsOf([10, 2, 3]));
        Assert.Equal(5, new long[][] { [1, 23], [12, 3], [123], [1, 2, 3], [] }.Select(ids => SourceEventSyncOutcome.RowsOf(ids)).Distinct().Count());

        var maps = Enumerable.Range(1, 60).Select(i => new SourceEventRemovalConfirmation(100 + i, 40 + i, SourceEventSyncOutcome.RowsOf([i]))).ToList();
        foreach (var (count, changed) in new[] { (1, 0), (3, 1), (60, 60) })
        {
            var parameters = new Dictionary<string, string> { ["removalBlocked"] = $"{count}", ["removalCount"] = "57", ["created"] = "12345" };
            SourceEventSyncOutcome.AddMaps(parameters, maps.Take(count), changed);
            var message = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(SourceEventSyncOutcome.DoneKey, parameters));
            var block = SourceEventSyncOutcome.RemovalBlockOf("Succeeded", message)!;

            Assert.InRange(message.Length, 1, JobProgressMessageCodec.MaxEncodedLength);
            Assert.Equal(maps.Take(block.PerMap!.Count), block.PerMap);
            Assert.InRange(block.PerMap.Count, Math.Min(count, 10), count);
            Assert.Equal(changed > 0 ? true : null, block.Changed);
        }

        Assert.Equal(new SourceEventRemovalConfirmation[] { new(12, 37), new(15, 20) }, SourceEventSyncOutcome.ParseMaps("12:37,15:20"));
    }

    private static string Done(params (string Name, string Value)[] parameters)
        => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            SourceEventSyncOutcome.DoneKey, parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal)));
}
