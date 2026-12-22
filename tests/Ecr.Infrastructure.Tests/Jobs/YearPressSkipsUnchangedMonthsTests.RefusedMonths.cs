// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.RefusedMonths.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-closed-month-reason-in-job: a month closed or approved while the recalculation runs is named, with the reason, in the last
/// message of the job, in both queue modes; the other months are calculated.
/// </summary>
/// <remarks>
/// MUTATIONS: a year a person asked for names only the month on screen - red (the job that waited); the refused months are not handed to the next step - red (it is refused before the last step); the reason is not
/// looked at - red (one of the two reasons).
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 600_000)]
    [InlineData(false, 0)]
    [InlineData(false, 600_000)]
    public async Task Month_refused_while_the_chain_runs_is_named_in_the_summary(bool approved, int stepBudget)
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = stepBudget;
        RefuseMonthDuring(builder, document, running: 202603, refused: 202604, approved);
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);

        var steps = new List<int>();
        var messages = new List<string?>();
        while (await StepAsync(builder, host, Press, steps, null, messages))
        {
        }

        Assert.Equal([202601, 202602, 202603, 202605, 202606], steps);
        AssertNamed(messages, approved);
    }

    /// <summary>Quartz: the step that meets the refused month fails, the job runs again and says what it left out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Month_refused_while_the_job_runs_is_named_without_the_database_queue(bool approved)
    {
        var (builder, document) = await ArrangeAsync();
        RefuseMonthDuring(builder, document, running: 202603, refused: 202604, approved);
        var payload = JsonSerializer.Serialize(PressPayload(document, 202601, full: true), Web);
        var messages = new List<string?>();
        var progress = new IdentifiedProgress($"refused-{Guid.NewGuid():N}", messages);

        await using (var db = builder.CreateContext())
        {
            await Assert.ThrowsAnyAsync<Exception>(
                () => NewJob(builder, db, Press, null, null, null).ExecuteAsync(payload, progress, CancellationToken.None));
        }

        await using (var db = builder.CreateContext())
        {
            await NewJob(builder, db, Press, null, null, null).ExecuteAsync(payload, progress, CancellationToken.None);
        }

        AssertNamed(messages, approved);
    }

    /// <summary>
    /// The month is closed or approved while the year job of a person still waits in the queue: it never was in the plan of the
    /// chain, and the person learns about it all the same. A system job for the year does not list the closed past.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Month_refused_while_the_job_waits_is_named_to_the_person_who_asked(bool approved, bool person)
    {
        var (builder, document) = await ArrangeAsync();
        await using var host = NewHost();
        var payload = JsonSerializer.SerializeToNode(PressPayload(document, 202601, full: true), Web)!.AsObject();
        payload["triggeredByUserId"] = person ? Presser : null;
        payload["screenPeriods"] = null;
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null), payload, CancellationToken.None,
            person ? Presser : null);
        await RefuseMonthAsync(builder, document, 202604, approved);

        var steps = new List<int>();
        var messages = new List<string?>();
        while (await StepAsync(builder, host, Press, steps, null, messages))
        {
        }

        Assert.Equal([202601, 202602, 202603, 202605, 202606], steps);
        if (person)
        {
            AssertNamed(messages, approved);
        }
        else
        {
            Assert.DoesNotContain(messages, m => m?.Contains("recalcMonths", StringComparison.Ordinal) == true);
        }
    }

    /// <summary>
    /// A job for one month whose month was closed or approved while it waited does not end as Succeeded: it fails with the month,
    /// the reason and what to do (the text of the error; the job itself shows its document).
    /// </summary>
    /// <remarks>MUTATION: a named month that is refused is left out silently - red.</remarks>
    [Theory]
    [InlineData(true, "err.ECR-CALC-4221.sheetsSubmitted")]
    [InlineData(false, "err.ECR-CALC-4221.windowClosed")]
    public async Task Job_for_one_refused_month_fails_with_the_reason(bool approved, string messageKey)
    {
        var (builder, document) = await ArrangeAsync();
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.TargetOf(document.DocumentId, new Ecr.Domain.ValueObjects.PeriodKey(202604)),
            new { document.DocumentId, PeriodKey = 202604, TriggeredByUserId = Presser }, CancellationToken.None, Presser);
        await RefuseMonthAsync(builder, document, 202604, approved);

        var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(
            () => StepAsync(builder, host, Press, [], null));

        Assert.Equal(messageKey, refused.Details!["messageKey"]);
        Assert.Equal("202604", refused.Details["period"]);
    }

    /// <summary>Nothing was refused - the job says nothing about it.</summary>
    [Fact]
    public async Task No_refused_month_no_word_about_it()
    {
        var (builder, document) = await ArrangeAsync();
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        var messages = new List<string?>();
        while (await StepAsync(builder, host, Press, [], null, messages))
        {
        }

        Assert.DoesNotContain(messages, m => m?.Contains("recalcMonths", StringComparison.Ordinal) == true);
    }

    /// <summary>Both reasons and the summary the job has anyway fit one message; what does not fit is not the reason.</summary>
    [Fact]
    public void Summary_names_both_reasons_first_and_always_fits()
    {
        var rest = new JobProgressMessageEnvelope("jobs.recalcSheetLog", new Dictionary<string, string> { ["skipped"] = "1" });
        var both = RecalculationJob.RefusedMonthsEnvelope(["202603:approved", "202604:closed", "202605:closed"], rest, "Emissions 2026");

        Assert.Equal((RecalculationJob.MonthsClosedKey + "More", "2026-04, 2026-05"), (both.Key, both.Params!["months"]));
        Assert.Equal((RecalculationJob.MonthsApprovedKey + "More", "2026-03"), (both.Inner!.Key, both.Inner.Params!["months"]));
        Assert.Equal("jobs.recalcSheetLog", both.Inner.Inner!.Key);
        Assert.Equal(("Emissions 2026", "Emissions 2026"), (both.Params["document"], both.Inner.Params["document"]));

        var tooLong = rest with { Params = new Dictionary<string, string> { ["skipped"] = new string('9', 390) } };
        var kept = RecalculationJob.RefusedMonthsEnvelope(["202604:closed"], tooLong, new string('x', 300));
        Assert.Equal(RecalculationJob.MonthsClosedKey, kept.Key);
        Assert.Null(kept.Inner);
        Assert.True(JobProgressMessageCodec.Encode(kept).Length <= JobProgressMessageCodec.MaxEncodedLength);
    }

    private void RefuseMonthDuring(TestDocumentBuilder builder, TestDocument document, int running, int refused, bool approved)
        => _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period != running)
                {
                    return;
                }

                await RefuseMonthAsync(builder, document, refused, approved);
            });

    private async Task RefuseMonthAsync(TestDocumentBuilder builder, TestDocument document, int month, bool approved)
    {
        if (approved)
        {
            await ApproveMonthAsync(builder, document, month);
            return;
        }

        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {document.ProjectId} AND PeriodKey = {month}");
    }

    private static void AssertNamed(List<string?> messages, bool approved)
    {
        Assert.True(JobProgressMessageCodec.TryDecode(messages[^1], out var envelope), messages[^1]);
        while (envelope!.Inner is not null && !envelope.Key.StartsWith("jobs.recalcMonths", StringComparison.Ordinal))
        {
            envelope = envelope.Inner;
        }

        var key = approved ? RecalculationJob.MonthsApprovedKey : RecalculationJob.MonthsClosedKey;
        Assert.StartsWith(key, envelope.Key, StringComparison.Ordinal);
        Assert.Equal("2026-04", envelope.Params!["months"]);
        Assert.False(string.IsNullOrWhiteSpace(envelope.Params["document"]));
    }

    private sealed class IdentifiedProgress(string jobId, List<string?> messages) : IJobProgress, IJobIdentity
    {
        public string JobId { get; } = jobId;

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            messages.Add(message);
            return Task.CompletedTask;
        }
    }
}
