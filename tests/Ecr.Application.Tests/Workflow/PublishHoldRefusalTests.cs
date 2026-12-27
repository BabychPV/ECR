using System.Text.RegularExpressions;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// integ-recalc-self-heal: the refusal while a published methodology waits for the recalculation of a document says why, until when and
/// who can do what.
/// </summary>
public sealed class PublishHoldRefusalTests
{
    private const long DocumentId = 42;
    private const int Period = 202603;

    private static readonly PublishHold Waiting = new(7, "Flaring", 0, new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc), 1, [202602, 202603], null);

    private static readonly PublishHold Failing = Waiting with { FailedAttempts = 5, RetryInMinutes = 10 };

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Waiting_publish_asks_for_nothing_and_does_not_look_at_the_rights()
    {
        var asked = false;
        var refusal = await FindAsync(Waiting, _ => Task.FromResult(asked = true));

        Assert.Equal(SourceCascadePendingCheck.PublishWaitingMessageKey, refusal["messageKey"]);
        Assert.Equal("Flaring", refusal["methodology"]);
        Assert.False(refusal.ContainsKey("attempts"));
        Assert.False(asked);
    }

    /// <summary>Only somebody who may recalculate is told to do it; the others are told who may.</summary>
    [Theory]
    [InlineData(true, SourceCascadePendingCheck.PublishFailingMessageKey)]
    [InlineData(false, SourceCascadePendingCheck.PublishFailingNoRightMessageKey)]
    [InlineData(null, SourceCascadePendingCheck.PublishFailingNoRightMessageKey)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failing_publish_names_the_way_out_of_the_reader(bool? may, string key)
    {
        var refusal = await FindAsync(Failing, may is { } answer ? _ => Task.FromResult(answer) : null, months: SeesAll);

        Assert.Equal(key, refusal["messageKey"]);
        Assert.Equal(
            ("Flaring", "5", "10", "2026-02, 2026-03", "2026-05-04T10:00:00Z", "7"),
            (refusal["methodology"], refusal["attempts"], refusal["minutes"], refusal["months"], refusal["nextAttemptAt"], refusal["intentId"]));
    }

    /// <summary>
    /// The refusals of a failed publish and of an opened month name the periods as the project counts them. The kind is asked once for all names of a
    /// request, and only when a refusal names a period.
    /// </summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, "2026-02, 2026-03", "2026-04")]
    [InlineData(PeriodKind.Quarterly, "Q2 2026, Q3 2026", "Q4 2026")]
    [InlineData(PeriodKind.Yearly, "2026, 2026", "2026")]
    [InlineData(PeriodKind.Custom, "2026-P02, 2026-P03", "2026-P04")]
    [InlineData(null, "2026-02, 2026-03", "2026-04")]
    public async Task Periods_are_named_as_the_project_counts_them(PeriodKind? kind, string published, string opened)
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodKindAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(kind);
        var names = new PeriodNames(periods, DocumentId);
        var month = Substitute.For<ISourceCascadePendingGate>();
        month.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(CascadePendingReason.OwnRecalculation);
        month.GetQueueHoldAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new QueueHold(7, 5, new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc), 10, [202604]));

        await MonthsOfAsync(Gate(Waiting));
        await periods.DidNotReceive().FindPeriodKindAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        Assert.Equal(published, await MonthsOfAsync(Gate(Failing)));
        Assert.Equal(opened, await MonthsOfAsync(month));
        await periods.Received(1).FindPeriodKindAsync(DocumentId, Arg.Any<CancellationToken>());

        async Task<object?> MonthsOfAsync(ISourceCascadePendingGate gate)
            => (await SourceCascadePendingCheck.FindAsync(
                gate, DocumentId, Period, "Submit", CancellationToken.None, seesMonth: (_, _, _) => Task.FromResult(true), names: names))!
                .Details!.GetValueOrDefault("months");
    }

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Source_document_and_a_publish_without_a_list_have_their_own_texts()
    {
        var failing = Failing with { SourceDocument = "P1 / SRC", SourceDocumentId = 9 };
        var source = await FindAsync(failing, _ => Task.FromResult(true), (id, _) => Task.FromResult(id == 9), SeesAll);
        Assert.Equal(
            (SourceCascadePendingCheck.PublishSourceFailingMessageKey, "P1 / SRC", "2026-02, 2026-03"),
            (source["messageKey"], source["sourceDocument"], source["months"]));

        var undivided = await FindAsync(Failing with { PeriodKeys = [] }, _ => Task.FromResult(true));
        Assert.Equal(SourceCascadePendingCheck.PublishNotPreparedMessageKey, undivided["messageKey"]);
    }

    /// <summary>The source document is named by the rule of the Issues panel: only to a reader who may open it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Source_document_is_named_only_to_a_reader_who_may_open_it(bool? may)
    {
        var refusal = await FindAsync(
            Failing with { SourceDocument = "P1 / SRC", SourceDocumentId = 9 }, _ => Task.FromResult(true),
            may is { } answer ? (_, _) => Task.FromResult(answer) : null, SeesAll);

        Assert.Equal(SourceCascadePendingCheck.PublishSourceFailingHiddenMessageKey, refusal["messageKey"]);
        Assert.False(refusal.ContainsKey("sourceDocument"));
        Assert.False(refusal.ContainsKey("months"));
        Assert.DoesNotContain(refusal.Values, v => v is string text && text.Contains("SRC", StringComparison.Ordinal));
    }

    /// <summary>
    /// Months are a statement about a document: they are named when the reader sees them, of the document and of its source; the other
    /// texts are whole sentences without them.
    /// </summary>
    [Theory]
    [InlineData(false, "err.ECR-SUB-4221.publishFailingHidden")]
    [InlineData(true, "err.ECR-SUB-4221.publishSourceFailingHidden")]
    [Trait("Requirement", "fx-named-months-by-right")]
    public async Task Months_are_named_with_the_right_to_see_them(bool ofSource, string key)
    {
        var refusal = await FindAsync(
            ofSource ? Failing with { SourceDocument = "P1 / SRC", SourceDocumentId = 9 } : Failing, _ => Task.FromResult(true));

        Assert.Equal((key, "5"), (refusal["messageKey"], refusal["attempts"]));
        Assert.False(refusal.ContainsKey("months"));
        var texts = Texts();
        foreach (var language in new[] { "en", "ru", "kz" })
        {
            Assert.Equal("attempts,methodology,minutes", Names(texts[(key, language)]));
        }
    }

    /// <summary>«Validate» and Issues show the same refusal and count it anew every time.</summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Validate_shows_the_same_refusal()
    {
        var gates = await SheetMonthState.LiveGatesAsync(
            null, Gate(Failing), DocumentId, Period, CancellationToken.None, _ => Task.FromResult(true), seesMonth: SeesAll);

        var message = Assert.Single(gates!);
        Assert.Equal(SourceCascadePendingCheck.PublishFailingMessageKey, message.MessageKey);
        Assert.Equal("5", message.Params!["attempts"]);
        // A publish that keeps failing may last for hours: the document list counts it, as Issues does.
        Assert.All(SourceCascadePendingCheck.PublishMessageKeys, k => Assert.Contains(k, SheetMonthState.TransientGateKeys));
        Assert.Equal(
            [SourceCascadePendingCheck.PublishWaitingMessageKey],
            SourceCascadePendingCheck.PublishMessageKeys.Where(SheetMonthState.ShortLivedGateKeys.Contains));
    }

    /// <summary>
    /// Every text exists in the three languages with the same parameters, and calls the action, the permission and the page what they are
    /// called on the screen.
    /// </summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Texts_use_the_names_of_the_screen_in_every_language()
    {
        var texts = Texts();
        string Of(string key, string language) => texts[(key, language)];
        foreach (var language in new[] { "en", "ru", "kz" })
        {
            foreach (var key in SourceCascadePendingCheck.PublishMessageKeys)
            {
                Assert.Equal(Names(Of(key, "en")), Names(Of(key, language)));
                Assert.Contains("{methodology}", Of(key, language), StringComparison.Ordinal);
            }

            foreach (var key in new[]
                     {
                         SourceCascadePendingCheck.PublishFailingMessageKey, SourceCascadePendingCheck.PublishFailingNoRightMessageKey,
                         SourceCascadePendingCheck.PublishSourceFailingMessageKey, SourceCascadePendingCheck.PublishSourceFailingHiddenMessageKey,
                         SourceCascadePendingCheck.PublishFailingHiddenMessageKey, SourceCascadePendingCheck.PublishSourceFailingMonthsHiddenMessageKey,
                     })
            {
                Assert.Contains(Of("workflow.recalculateWholeDocument", language), Of(key, language), StringComparison.Ordinal);
                Assert.Contains(Of("nav.health", language), Of(key, language), StringComparison.Ordinal);
            }

            Assert.Contains(
                Of("permission.Calculation.Recalculate", language), Of(SourceCascadePendingCheck.PublishFailingNoRightMessageKey, language),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The queue failed after a version migration or a change of a source: the refusal does not say that something runs, it says when the
    /// next attempt is. While a job lives, the gate knows no failed attempt, and the old text stays.
    /// </summary>
    [Theory]
    [InlineData(CascadePendingReason.OwnRecalculation, SourceCascadePendingCheck.QueueFailingMessageKey, SourceCascadePendingCheck.OwnRecalculationMessageKey)]
    [InlineData(CascadePendingReason.SourceCascade, SourceCascadePendingCheck.QueueSourceFailingMessageKey, SourceCascadePendingCheck.MessageKey)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Recalculation_that_could_not_be_queued_is_not_called_running(CascadePendingReason reason, string failing, string running)
    {
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(reason);
        gate.GetQueueHoldAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns((QueueHold?)null);
        async Task<IReadOnlyDictionary<string, object?>> DetailsAsync()
            => (await SourceCascadePendingCheck.FindAsync(gate, DocumentId, Period, "Submit", CancellationToken.None))!.Details!;

        Assert.Equal(running, (await DetailsAsync())["messageKey"]);

        gate.GetQueueHoldAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new QueueHold(7, 5, new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc), 10));
        var refusal = await DetailsAsync();
        Assert.Equal(
            (failing, "5", "10", "2026-05-04T10:00:00Z", "7"),
            (refusal["messageKey"], refusal["attempts"], refusal["minutes"], refusal["nextAttemptAt"], refusal["intentId"]));

        // It may last for hours: read anew every time, and counted in the document list.
        Assert.Contains(failing, SheetMonthState.TransientGateKeys);
        Assert.DoesNotContain(failing, SheetMonthState.ShortLivedGateKeys);

        var texts = Texts();
        foreach (var language in new[] { "en", "ru", "kz" })
        {
            Assert.Equal("attempts,minutes", Names(texts[(failing, language)]));
            Assert.Contains(texts[("nav.health", language)], texts[(failing, language)], StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A month was opened and its recalculation cannot be queued: the refusal says so, names the months, and says what this reader can do about it.
    /// </summary>
    [Theory]
    [InlineData(true, 0, SourceCascadePendingCheck.OpenedMonthFailingMessageKey)]
    [InlineData(false, 0, SourceCascadePendingCheck.OpenedMonthFailingNoRightMessageKey)]
    [InlineData(true, 202604, SourceCascadePendingCheck.OpenedMonthFailingHiddenMessageKey)]
    [InlineData(true, 202605, SourceCascadePendingCheck.OpenedMonthFailingHiddenMessageKey)]
    [Trait("Requirement", "fx-opened-period-intent-not-proven")]
    public async Task Opened_month_that_cannot_be_queued_says_so(bool mayRecalculate, int hiddenMonth, string key)
    {
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(CascadePendingReason.OwnRecalculation);
        gate.GetQueueHoldAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new QueueHold(7, 5, new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc), 10, [202604, 202605]));

        var refusal = (await SourceCascadePendingCheck.FindAsync(
            gate, DocumentId, Period, "Submit", CancellationToken.None, _ => Task.FromResult(mayRecalculate),
            seesMonth: (document, month, _) => Task.FromResult(document == DocumentId && month != hiddenMonth)))!.Details!;

        var named = hiddenMonth == 0;
        Assert.Equal(
            (key, "5", "10", named ? "2026-04, 2026-05" : null),
            (refusal["messageKey"], refusal["attempts"], refusal["minutes"], refusal.GetValueOrDefault("months")));
        Assert.Contains(key, SheetMonthState.TransientGateKeys);
        Assert.DoesNotContain(key, SheetMonthState.ShortLivedGateKeys);
        var texts = Texts();
        foreach (var language in new[] { "en", "ru", "kz" })
        {
            Assert.Equal(named ? "attempts,minutes,months" : "attempts,minutes", Names(texts[(key, language)]));
            Assert.Contains(texts[("nav.health", language)], texts[(key, language)], StringComparison.Ordinal);
            Assert.Contains(texts[("workflow.recalculateWholeDocument", language)], texts[(key, language)], StringComparison.Ordinal);
        }
    }

    /// <summary>A job of many documents: the refusal says which one it is and how far, in every language.</summary>
    [Theory]
    [InlineData(false, SourceCascadePendingCheck.ProjectPendingMessageKey)]
    [InlineData(true, SourceCascadePendingCheck.RegistryPendingMessageKey)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Job_of_many_documents_is_named_with_its_progress(bool registry, string key)
    {
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(CascadePendingReason.OwnRecalculation);
        gate.GetQueueHoldAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns((QueueHold?)null);
        gate.GetSharedJobAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(new SharedJobHold(registry, 40, 12, 3));

        var refusal = (await SourceCascadePendingCheck.FindAsync(gate, DocumentId, Period, "Submit", CancellationToken.None))!.Details!;

        Assert.Equal((key, "40", "12", "3"), (refusal["messageKey"], refusal["percent"], refusal["ahead"], refusal["minutes"]));
        Assert.Contains(key, SheetMonthState.ShortLivedGateKeys);
        var texts = Texts();
        foreach (var language in new[] { "en", "ru", "kz" })
        {
            Assert.Equal("ahead,minutes,percent", Names(texts[(key, language)]));
        }
    }

    private static string Names(string text)
        => string.Join(',', Regex.Matches(text, "\\{(\\w+)\\}", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));

    /// <summary>The rows of the seed, as they are written there; of a changed text the new one.</summary>
    private static Dictionary<(string Key, string Language), string> Texts()
    {
        var assembly = typeof(EcrDbContext).Assembly;
        var texts = new Dictionary<(string Key, string Language), string>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("EcrSeed/", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            foreach (Match row in Regex.Matches(
                         reader.ReadToEnd(), @"\(N'(?<key>[\w.\-]+)',\s*N'(?<lang>en|ru|kz)',\s*N'(?<text>(?:[^']|'')*)'(?:,\s*N'(?<text>(?:[^']|'')*)')?",
                         RegexOptions.None, TimeSpan.FromSeconds(30)))
            {
                texts[(row.Groups["key"].Value, row.Groups["lang"].Value)] = row.Groups["text"].Value.Replace("''", "'", StringComparison.Ordinal);
            }
        }

        return texts;
    }

    private static async Task<IReadOnlyDictionary<string, object?>> FindAsync(
        PublishHold hold, Func<CancellationToken, Task<bool>>? may, Func<long, CancellationToken, Task<bool>>? see = null,
        Func<long, int, CancellationToken, Task<bool>>? months = null)
        => (await SourceCascadePendingCheck.FindAsync(Gate(hold), DocumentId, Period, "Submit", CancellationToken.None, may, see, months))!.Details!;

    private static Task<bool> SeesAll(long documentId, int month, CancellationToken ct) => Task.FromResult(true);

    private static ISourceCascadePendingGate Gate(PublishHold hold)
    {
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(CascadePendingReason.PublishedMethodology);
        gate.GetPublishHoldAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(hold);
        return gate;
    }
}
