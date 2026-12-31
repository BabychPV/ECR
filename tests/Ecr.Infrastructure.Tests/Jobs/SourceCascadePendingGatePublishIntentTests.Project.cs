using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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
    [InlineData("opened")]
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

    /// <summary>
    /// The recalculation of opened months cannot be queued, and a person recalculates the document: when every opened month has been calculated as a
    /// whole since then, the stored recalculation holds neither this document nor its consumer. The other documents of the project go on waiting.
    /// </summary>
    /// <remarks>Mutation: drop the condition on <c>calc.CalculationRun</c> from <c>ProjectRecalcIntents.Names</c> - the last answers are red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-opened-period-intent-not-proven")]
    public async Task Intent_of_opened_months_does_not_hold_a_document_recalculated_since(bool claimed)
    {
        var w = await ArrangeConsumerAsync();
        var id = await InsertAsync(ProjectIntent("opened", w.Source.ProjectId, w.Source.DocumentId, March), claimed ? Intent.Claimed : Intent.Waiting);
        DateTime stored;
        await using (var db = Context(sql.ConnectionString))
        {
            stored = await db.Database.SqlQuery<DateTime>($"SELECT CAST(CreatedAt AS datetime2(3)) AS Value FROM itg.RecalcOutbox WHERE Id = {id}").SingleAsync();
        }

        var held = (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade);
        await RunAsync(March, stored.AddMinutes(-1));
        await RunAsync(March + 1, stored.AddMinutes(1));
        Assert.Equal(held, await HeldAsync());

        // One sheet of March only: the rest of the month is still as it was.
        await RunAsync(March, stored.AddMinutes(1), fullAsOf: stored.AddMinutes(-1));
        Assert.Equal(held, await HeldAsync());

        await RunAsync(March, stored.AddMinutes(2));
        Assert.Equal((CascadePendingReason.None, CascadePendingReason.None), await HeldAsync());

        async Task<(CascadePendingReason Own, CascadePendingReason Consumer)> HeldAsync()
            => (await ConsumerReasonAsync(w, w.Source), await ConsumerReasonAsync(w, w.Consumer));

        Task RunAsync(int month, DateTime startedAt, DateTime? fullAsOf = null) => RunOfAsync(w.Source, month, startedAt, fullAsOf);
    }

    /// <summary>
    /// A sheet of the opened month was approved before the recalculation was stored, so no run of the document counts as full since then: since the approval
    /// if it is the first one, since the run before it otherwise. It has calculated every open sheet, and nobody waits for more. A run of one sheet has not.
    /// </summary>
    /// <param name="earlierRun">The month was calculated before.</param>
    /// <remarks>Mutation: ask <c>FullCalculation.Since</c> in <c>ProjectRecalcIntents.Names</c> - the last answers are red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-opened-period-intent-not-proven")]
    public async Task Intent_of_opened_months_lets_a_document_with_an_approved_sheet_go_once_recalculated(bool earlierRun)
    {
        const int Approved = 1;
        const int Open = 2;
        var w = await ArrangeConsumerAsync();
        var id = await InsertAsync(ProjectIntent("opened", w.Source.ProjectId, w.Source.DocumentId, March), Intent.Waiting);
        DateTime stored;
        await using (var db = Context(sql.ConnectionString))
        {
            stored = await db.Database.SqlQuery<DateTime>($"SELECT CAST(CreatedAt AS datetime2(3)) AS Value FROM itg.RecalcOutbox WHERE Id = {id}").SingleAsync();
        }

        var held = (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade);
        var since = stored.AddMinutes(-5); // the approval, or the run before it
        SheetMoments.PreviousRun? previous = null;
        if (earlierRun)
        {
            await RunOfAsync(w.Source, March, since);
            previous = new(since, null, Full: true);
        }

        await RunOfAsync(w.Source, March + 1, stored.AddMinutes(1));
        var sheetAt = stored.AddMinutes(1);
        var ofSheet = Profile($"sheet:{Open}", NumbersSince.AfterSheet(previous, sheetAt, Open));
        await RunOfAsync(w.Source, March, sheetAt, since, ofSheet);
        Assert.Equal(held, await HeldAsync());

        var documentAt = stored.AddMinutes(2);
        await RunOfAsync(
            w.Source, March, documentAt, since,
            Profile(ModuleProfile.DocumentInputsScope, NumbersSince.AfterDocument(new(sheetAt, ofSheet), documentAt, [Approved])));
        Assert.Equal((CascadePendingReason.None, CascadePendingReason.None), await HeldAsync());

        async Task<(CascadePendingReason Own, CascadePendingReason Consumer)> HeldAsync()
            => (await ConsumerReasonAsync(w, w.Source), await ConsumerReasonAsync(w, w.Consumer));

        static string Profile(string scope, NumbersSince numbers)
            => System.Text.Json.JsonSerializer.Serialize(
                new Dictionary<string, object> { ["inputsScope"] = scope, [NumbersSince.ProfileKey] = numbers.ToProfile() });
    }

    private Task RunOfAsync(TestDocument document, int month, DateTime startedAt, DateTime? fullAsOf = null, string? profile = null)
        => ExecuteAsync(sql.ConnectionString, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
            UPDATE calc.CalculationRun SET Status = N'Superseded'
             WHERE ProjectId = {document.ProjectId} AND PeriodKey = {month} AND DocumentId = {document.DocumentId} AND Status = N'Current';
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, StartedAt, FinishedAt, Status, FullAsOfUtc, ModulesProfileJson)
            VALUES ({document.ProjectId}, {month}, {document.DocumentId}, '{startedAt:yyyy-MM-ddTHH:mm:ss.fff}', '{startedAt:yyyy-MM-ddTHH:mm:ss.fff}',
                    N'Current', '{fullAsOf ?? startedAt:yyyy-MM-ddTHH:mm:ss.fff}', {(profile is null ? "NULL" : $"N'{profile}'")});
            """));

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

    /// <summary>
    /// A payload that cannot be read: nobody knows its documents, so it holds its own project, only for the limit, and no other project.
    /// While a dispatcher holds it, it is about to fail and holds nobody.
    /// </summary>
    /// <remarks>Mutation: drop <c>UnreadableIntentsSql</c> from the statement, or the limit - red.</remarks>
    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[1]")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Unreadable_intent_holds_its_own_project_up_to_the_limit(string payload)
    {
        var w = await ArrangeConsumerAsync();
        var id = await InsertAsync(
            ProjectIntent("rows", w.Source.ProjectId, w.Source.DocumentId, March) with { PayloadJson = payload }, Intent.Waiting);
        await ExecuteAsync(sql.ConnectionString, FormattableString.Invariant($"UPDATE itg.RecalcOutbox SET CreatedAt = '2099-03-01T10:00:00' WHERE Id = {id};"));
        var stored = new DateTime(2099, 3, 1, 10, 0, 0, DateTimeKind.Utc);

        Assert.Equal((CascadePendingReason.NotQueued, new WaitingRecalculation(id, 0, 5)), await AskAsync(w.Source, stored));
        Assert.Equal((CascadePendingReason.NotQueued, new WaitingRecalculation(id, 4, 1)), await AskAsync(w.Source, stored.AddSeconds(299)));
        Assert.Equal((CascadePendingReason.NotQueuedOverdue, new WaitingRecalculation(id, 5, 0)), await AskAsync(w.Source, stored.AddMinutes(5)));
        Assert.Equal((CascadePendingReason.None, null), await AskAsync(w.Consumer, stored));

        await SetAsync(id, Intent.Claimed);
        Assert.Equal((CascadePendingReason.None, null), await AskAsync(w.Source, stored));

        async Task<(CascadePendingReason Reason, WaitingRecalculation? Waiting)> AskAsync(TestDocument document, DateTime now)
        {
            var recorder = new Recorder();
            await using var db = Context(sql.ConnectionString, recorder);
            var gate = new SourceCascadePendingGate(db, clock: new TestClock(now));
            var reason = await gate.GetPendingReasonAsync(document.DocumentId, March, CancellationToken.None);
            var waiting = await gate.GetWaitingAsync(document.DocumentId, March, CancellationToken.None);
            Assert.Single(recorder.Commands);
            Assert.Equal(reason == CascadePendingReason.NotQueued, await gate.IsPendingAsync(document.DocumentId, March, CancellationToken.None));
            return (reason, waiting);
        }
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

    /// <summary>
    /// The attempts and the next one come with the question, without a further command. The first attempt still ahead, or a live job beside
    /// the failed intent: the recalculation is on its way, and nothing is said about failures.
    /// </summary>
    [Theory]
    [InlineData("migration")]
    [InlineData("rows")]
    [InlineData("opened")]
    [InlineData("source approval")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_attempts_are_known_until_a_job_lives(string change)
    {
        var w = await ArrangeConsumerAsync();
        var approval = change == "source approval";
        if (approval)
        {
            await ExecuteAsync(
                sql.ConnectionString,
                FormattableString.Invariant($"""
                    UPDATE cfg.Template SET SourceState = 1, SourceRecalculateDependents = 1 WHERE Id = {w.Source.TemplateId};
                    UPDATE doc.Document SET ProjectId = {w.Consumer.ProjectId}, TemplateId = {w.Source.TemplateId} WHERE Id = {w.Source.DocumentId};
                    """));
        }

        var document = approval ? w.Consumer : w.Source;
        var id = await InsertAsync(
            approval
                ? RecalcIntents.ForSourceApproval(
                    w.Source.DocumentId, w.Source.SheetDefId, March, SourceApprovalChange.Approved, 7, null, DateTime.UtcNow)
                : ProjectIntent(change, w.Source.ProjectId, w.Source.DocumentId, March),
            Intent.Waiting);
        async Task<QueueHold?> HoldAsync(bool jobLives = false)
        {
            var recorder = new Recorder();
            await using var db = Context(sql.ConnectionString, recorder);
            var edge = -w.Source.TemplateId;
            var gate = new SourceCascadePendingGate(db, gateCache: null, Graph(w.Source.TemplateId, w.Consumer.TemplateId), clock: new TestClock(HoldNow))
            {
                AutoBindingsProbe = _ => Edges(edge),
                ChosenSourcesProbe = (_, _) => Task.FromResult<IReadOnlyDictionary<(int Edge, int Year), long>>(
                    new Dictionary<(int Edge, int Year), long> { [(edge, Year)] = w.Source.DocumentId }),
            };
            Assert.Equal(
                approval || jobLives ? CascadePendingReason.SourceCascade : CascadePendingReason.OwnRecalculation,
                await gate.GetPendingReasonAsync(document.DocumentId, March, CancellationToken.None));
            var commands = recorder.Commands.Count;
            var hold = await gate.GetQueueHoldAsync(document.DocumentId, March, CancellationToken.None);
            Assert.Equal(commands, recorder.Commands.Count);
            return hold;
        }

        Assert.Null(await HoldAsync());

        await ScheduleAsync(id, attempts: 5, HoldNow.AddSeconds(570), claimed: false);
        var failing = await HoldAsync();
        Assert.Equal(new QueueHold(id, 5, HoldNow.AddSeconds(570), 10), failing! with { OpenedMonths = null });

        // The months a person may recalculate to release the document; no other change names any.
        IReadOnlyList<int>? months = change == "opened" ? [March, March + 1] : null;
        Assert.Equal(months, failing.OpenedMonths);

        // The attempt that runs at this moment has not failed.
        await ScheduleAsync(id, attempts: 1, HoldNow, claimed: true);
        Assert.Null(await HoldAsync());

        await ScheduleAsync(id, attempts: 5, HoldNow.AddSeconds(570), claimed: false);
        await ExecuteAsync(sql.ConnectionString, FormattableString.Invariant($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, TargetKey, Payload)
            VALUES (N'queue-hold-{id}', N'Ecr.Test.QueueHold', N'Running', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                    {document.DocumentId}, N'IRecalculationJob~doc{document.DocumentId}-y{Year}-dependents', N'null');
            """));
        try
        {
            Assert.Null(await HoldAsync(jobLives: true));
        }
        finally
        {
            await ExecuteAsync(sql.ConnectionString, FormattableString.Invariant($"DELETE FROM itg.JobProgress WHERE JobId = N'queue-hold-{id}';"));
        }
    }

    private static RecalcIntent ProjectIntent(string change, int projectId, long documentId, int periodKey) => change switch
    {
        "opened" => RecalcIntents.ForOpenedPeriods(projectId, [periodKey, periodKey + 1]),
        "migration" => RecalcIntents.ForMigration(projectId, 1, DateTime.UnixEpoch),
        "rows" => RecalcIntents.ForDocumentPeriods(projectId, [new(documentId, new PeriodKey(periodKey))])!,

        // More documents than the key can name.
        _ => RecalcIntents.ForDocumentPeriods(
            projectId, Enumerable.Range(0, 300).Select(i => new CalculationTarget(documentId + (i * 10_000L), new PeriodKey(periodKey))))!,
    };
}
