using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A version migration leaves its recalculation in the outbox as well. Until the jobs exist, the submit gate
/// holds the documents the intent names and the consumers of these documents.
/// </summary>
/// <remarks>Mutation: drop the rows <c>M</c> or <c>I</c> of <c>ProjectRecalcIntents</c> from the statement of the gate - red.</remarks>
public sealed partial class SourceCascadePendingGatePublishIntentTests
{
    [Theory]
    [InlineData("migration")]
    [InlineData("rows")]
    [InlineData("many rows")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Intent_of_a_project_holds_its_documents_and_their_consumers_until_dispatched(string change)
    {
        var w = await ArrangeConsumerAsync();
        Assert.Equal((CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None), await HeldAsync());

        // Projects whose numbers start with the number of this project, and another document or year of this one.
        await InsertAsync(ProjectIntent(change, (w.Source.ProjectId * 10) + 5, w.Source.DocumentId, March), Intent.Waiting);
        await InsertAsync(ProjectIntent(change, (w.Source.ProjectId * 10) + 6, w.Source.DocumentId, March), Intent.Claimed);
        if (change != "migration")
        {
            await InsertAsync(ProjectIntent(change, w.Source.ProjectId, w.Source.DocumentId, 202703), Intent.Waiting);
        }

        if (change.EndsWith("rows", StringComparison.Ordinal))
        {
            await InsertAsync(ProjectIntent(change, w.Source.ProjectId, w.Source.DocumentId + 5_000_000, March), Intent.Waiting);
        }

        Assert.Equal((CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None), await HeldAsync());

        var id = await InsertAsync(ProjectIntent(change, w.Source.ProjectId, w.Source.DocumentId, March), Intent.Waiting);
        foreach (var state in new[] { Intent.Waiting, Intent.Claimed, Intent.LeaseExpired })
        {
            await SetAsync(id, state);
            var held = await HeldAsync();
            Assert.True(
                held == (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None), $"{state}: {held}");

            // The shorter statement, of an installation without source links.
            Assert.Equal(CascadePendingReason.OwnRecalculation, await PlainReasonAsync(w.Source.DocumentId, 202601, graphWithEdges: false));
        }

        await SetAsync(id, Intent.Dispatched);
        Assert.Equal((CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None), await HeldAsync());

        async Task<(CascadePendingReason Own, CascadePendingReason Consumer, CascadePendingReason Other)> HeldAsync()
            => (await ConsumerReasonAsync(w, w.Source), await ConsumerReasonAsync(w, w.Consumer), await ConsumerReasonAsync(w, w.Other));
    }

    /// <summary>The document itself is held by one command; the payloads cost a second one only a document that has sources.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Intents_of_projects_do_not_add_commands_to_the_own_question()
    {
        var w = await ArrangeConsumerAsync();
        await InsertAsync(ProjectIntent("migration", w.Source.ProjectId, w.Source.DocumentId, March), Intent.Waiting);
        async Task<int> CommandsAsync(TestDocument document)
        {
            var recorder = new Recorder();
            await ConsumerReasonAsync(w, document, recorder);
            return recorder.Commands.Count;
        }

        Assert.Equal((1, 2, 1), (await CommandsAsync(w.Source), await CommandsAsync(w.Consumer), await CommandsAsync(w.Other)));
    }

    /// <summary>A payload that cannot be read refuses nobody: neither its own project nor the consumers.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Broken_payload_of_a_project_intent_holds_nobody(bool claimed)
    {
        var w = await ArrangeConsumerAsync();
        await InsertAsync(
            ProjectIntent("rows", w.Source.ProjectId, w.Source.DocumentId, March) with { PayloadJson = "not json" },
            claimed ? Intent.Claimed : Intent.Waiting);

        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Source));
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));
    }

    /// <summary>
    /// A source sheet was approved or returned: its consumer waits from the commit on, not only from the job on. A source that is read in
    /// any state wakes nobody at an approval, so it holds nobody.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Approval_of_a_source_sheet_holds_its_consumer_until_dispatched(bool overrideAsked)
    {
        var w = await ArrangeConsumerAsync();
        var id = await InsertAsync(
            RecalcIntents.ForSourceApproval(
                w.Source.DocumentId, w.Source.SheetDefId, March, SourceApprovalChange.Approved, 7,
                overrideAsked ? new ApprovedRecalculationOverride(7, "synthetic") : null, DateTime.UtcNow),
            Intent.Waiting);
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));

        await ExecuteAsync(
            sql.ConnectionString,
            FormattableString.Invariant($"UPDATE cfg.Template SET SourceState = 1, SourceRecalculateDependents = 1 WHERE Id = {w.Source.TemplateId};"));

        // A source wakes only the consumers of its own project.
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));
        await ExecuteAsync(
            sql.ConnectionString,
            FormattableString.Invariant(
                $"UPDATE doc.Document SET ProjectId = {w.Consumer.ProjectId}, TemplateId = {w.Source.TemplateId} WHERE Id = {w.Source.DocumentId};"));
        foreach (var state in new[] { Intent.Waiting, Intent.Claimed, Intent.LeaseExpired })
        {
            await SetAsync(id, state);
            Assert.True(CascadePendingReason.SourceCascade == await ConsumerReasonAsync(w, w.Consumer), $"{state}: not held");
            Assert.True(CascadePendingReason.None == await ConsumerReasonAsync(w, w.Other), $"{state}: a document that reads no source is held");
            Assert.True(CascadePendingReason.None == await ConsumerReasonAsync(w, w.Source), $"{state}: the source itself is held");
        }

        await SetAsync(id, Intent.Dispatched);
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));
    }

    private static RecalcIntent ProjectIntent(string change, int projectId, long documentId, int periodKey) => change switch
    {
        "migration" => RecalcIntents.ForMigration(projectId, 1, DateTime.UnixEpoch),
        "rows" => RecalcIntents.ForDocumentPeriods(projectId, [new(documentId, new PeriodKey(periodKey))])!,

        // More documents than the key can name.
        _ => RecalcIntents.ForDocumentPeriods(
            projectId, Enumerable.Range(0, 300).Select(i => new CalculationTarget(documentId + (i * 10_000L), new PeriodKey(periodKey))))!,
    };
}
