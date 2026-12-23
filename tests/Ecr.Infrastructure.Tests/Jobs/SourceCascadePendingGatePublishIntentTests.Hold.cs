using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What the gate says about the publish that holds a month.</summary>
public sealed partial class SourceCascadePendingGatePublishIntentTests
{
    private static readonly DateTime HoldNow = new(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The name in the language of the reader, the failed attempts (not the one that runs now) and the time of the next one.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Hold_names_the_methodology_the_attempts_and_the_next_one()
    {
        var methodologyId = await NamedMethodologyAsync("Flaring", "Synthetic flaring RU");
        var doc = NextDocument();
        var id = await InsertAsync(
            RecalcIntents.ForMethodologyDocument(new(doc, Year, [202601, 202602, March], methodologyId, [202601])), Intent.Waiting);

        await ScheduleAsync(id, attempts: 0, HoldNow.AddSeconds(-3), claimed: false);
        var waiting = await HoldAsync(doc, "en");
        Assert.Equal((id, "Flaring", 0, HoldNow, 1), (waiting!.IntentId, waiting.Methodology, waiting.FailedAttempts, waiting.NextAttemptAt, waiting.RetryInMinutes));
        Assert.Null(waiting.SourceDocument);

        await ScheduleAsync(id, attempts: 5, HoldNow.AddSeconds(570), claimed: false);
        var failing = await HoldAsync(doc, "ru");
        Assert.Equal(
            ("Synthetic flaring RU", 5, HoldNow.AddSeconds(570), 10),
            (failing!.Methodology, failing.FailedAttempts, failing.NextAttemptAt, failing.RetryInMinutes));
        Assert.Equal([202602, March], failing.PeriodKeys);

        await ScheduleAsync(id, attempts: 6, HoldNow.AddSeconds(-1), claimed: true);
        Assert.Equal(5, (await HoldAsync(doc, "en"))!.FailedAttempts);

        // Another year: nothing holds it.
        await using var db = Context(sql.ConnectionString);
        Assert.Null(await new SourceCascadePendingGate(db).GetPublishHoldAsync(doc, 202703, CancellationToken.None));
    }

    /// <summary>The refusal costs one more command than the question, and only the refusal.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Hold_is_one_command_after_the_question()
    {
        var methodologyId = await NamedMethodologyAsync("Venting", "Synthetic venting RU");
        var doc = NextDocument();
        await InsertAsync(RecalcIntents.ForMethodologyDocument(new(doc, Year, [March], methodologyId)), Intent.Waiting);
        var recorder = new Recorder();
        await using var db = Context(sql.ConnectionString, recorder);
        var gate = new SourceCascadePendingGate(db);

        Assert.Equal(CascadePendingReason.PublishedMethodology, await gate.GetPendingReasonAsync(doc, March, CancellationToken.None));
        Assert.Single(recorder.Commands);
        Assert.NotNull(await gate.GetPublishHoldAsync(doc, March, CancellationToken.None));
        Assert.Equal(2, recorder.Commands.Count);
    }

    /// <summary>The consumer is told which document has to be recalculated.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Hold_of_a_consumer_names_the_source_document()
    {
        var w = await ArrangeConsumerAsync();
        var methodologyId = await NamedMethodologyAsync("Source", "Synthetic source RU");
        await InsertAsync(RecalcIntents.ForMethodologyDocument(new(w.Source.DocumentId, Year, [March], methodologyId)), Intent.Waiting);
        await using var db = Context(sql.ConnectionString);
        var key = await db.Documents.Where(d => d.Id == w.Source.DocumentId).Select(d => d.BusinessKey).SingleAsync();
        var edge = -w.Source.TemplateId;
        var gate = new SourceCascadePendingGate(db, gateCache: null, Graph(w.Source.TemplateId, w.Consumer.TemplateId))
        {
            AutoBindingsProbe = _ => Edges(edge),
            ChosenSourcesProbe = (_, _) => Task.FromResult<IReadOnlyDictionary<(int Edge, int Year), long>>(
                new Dictionary<(int Edge, int Year), long> { [(edge, Year)] = w.Source.DocumentId }),
        };

        var hold = await gate.GetPublishHoldAsync(w.Consumer.DocumentId, March, CancellationToken.None);

        Assert.EndsWith($" / {key}", hold?.SourceDocument, StringComparison.Ordinal);
    }

    private async Task<PublishHold?> HoldAsync(long documentId, string language)
    {
        var reader = Substitute.For<ICurrentUser>();
        reader.Language.Returns(language);
        await using var db = Context(sql.ConnectionString);
        var gate = new SourceCascadePendingGate(db, clock: new TestClock(HoldNow), reader: reader);
        Assert.Equal(CascadePendingReason.PublishedMethodology, await gate.GetPendingReasonAsync(documentId, March, CancellationToken.None));
        return await gate.GetPublishHoldAsync(documentId, March, CancellationToken.None);
    }

    private async Task<int> NamedMethodologyAsync(string en, string ru)
    {
        await using var db = _builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"PH_{Guid.NewGuid():N}"[..12]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    private async Task ScheduleAsync(long id, int attempts, DateTime availableAt, bool claimed)
    {
        DateTime? claimedUntil = claimed ? HoldNow.AddMinutes(2) : null;
        await using var db = Context(sql.ConnectionString);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.RecalcOutbox SET Attempts = {attempts}, AvailableAt = {availableAt}, ClaimedUntil = {claimedUntil} WHERE Id = {id}"));
    }
}
