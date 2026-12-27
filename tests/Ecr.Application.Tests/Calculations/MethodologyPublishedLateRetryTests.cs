using System.Text.Json.Nodes;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>G06: the intent of a publication is dispatched long after it, because it has failed or the process was stopped.</summary>
public sealed class MethodologyPublishedLateRetryTests
{
    private static readonly DateTime PublishedAt = new(2099, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Three hours after the publication a month is calculated for the first time. It is queued only when its calculation began before the commit:
    /// a later one has read the new version.
    /// </summary>
    /// <remarks>Mutation: look for the calculations up to now - red for the later one.</remarks>
    /// <param name="secondsAfterPublication">Begin of the calculation.</param>
    /// <param name="queued">It may have read the version from before.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "G06")]
    [InlineData(30, true)]
    [InlineData(3 * 3600, false)]
    public async Task A_late_retry_queues_only_a_first_calculation_that_began_before_the_commit(int secondsAfterPublication, bool queued)
    {
        var methodology = new Methodology(
            EcrCode.Create("LATE_RETRY"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Late retry" }));
        var version = new MethodologyVersion(methodology.Id, "1.0.0.0", CalculationLevel.Configuration, 7, PublishedAt);
        methodology.AddVersion(version);
        methodology.PublishVersion(version, 9, "late retry", new DateOnly(2099, 1, 1), testsPassed: true, PublishedAt);
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.FindByVersionAsync(version.Id, Arg.Any<CancellationToken>()).Returns(methodology);
        var bindings = Substitute.For<ICalculationBindingStore>();
        bindings.ListReachedTablesAsync(methodology.Id, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<int>)[100]);
        bindings.ListBoundDocumentPeriodsAsync(default, default, default, default, default)
            .ReturnsForAnyArgs((IReadOnlyList<BoundDocumentPeriod>)[]);
        var months = Substitute.For<IBindingMonthStore>();
        IReadOnlyList<CalculatedTableMonth> running = [new CalculatedTableMonth(700, 209902, new DateOnly(2099, 2, 28), Approved: false)];
        IReadOnlyList<CalculatedTableMonth> none = [];
        months.ListCalculatedDuringAsync(default!, default, default, default)
            .ReturnsForAnyArgs(call => PublishedAt.AddSeconds(secondsAfterPublication) <= call.ArgAt<DateTime>(2) ? running : none);
        IReadOnlyList<RecalcIntent> parts = [];
        var outbox = Substitute.For<IRecalcOutbox>();
        await outbox.AddDueAsync(Arg.Any<string>(), Arg.Do<IReadOnlyList<RecalcIntent>>(p => parts = p), Arg.Any<CancellationToken>());
        var payload = JsonNode.Parse(
            RecalcIntents.ForMethodologyPublish(methodology.Id, version.Id, PublishedAt, marked: true).PayloadJson)!.AsObject();
        payload["stored"] = PublishedAt.AddSeconds(20);

        var outcome = await new MethodologyPublishedIntentHandler(
                methodologies, bindings, outbox, months, clock: new TestClock(PublishedAt.AddHours(3)))
            .DispatchAsync(payload.ToJsonString(), CancellationToken.None);

        Assert.True(outcome.Done);
        string[] expected = queued ? ["700: 209902"] : [];
        Assert.Equal(
            expected,
            parts.Select(p => RecalcIntents.Read<PublishRecalculationPart>(p.PayloadJson))
                .Select(p => $"{p.DocumentId}: {string.Join(',', p.PeriodKeys)}"));
    }
}
