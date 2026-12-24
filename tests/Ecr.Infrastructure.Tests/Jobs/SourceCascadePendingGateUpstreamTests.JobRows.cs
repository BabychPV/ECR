using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Rows of the queue that do not look like the others: the start of the night, and payloads with something else in them.</summary>
public sealed partial class SourceCascadePendingGateUpstreamTests
{
    /// <summary>
    /// The nightly recalculation of a project is started by the schedule, not by the queue: its row has no target, payload, document or lane,
    /// only the id of the schedule. While it decides which documents to queue, the documents of its project wait; others do not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Nightly_start_holds_the_documents_of_its_project(bool skipUnchanged)
    {
        var w = await ArrangeAsync();

        // Written out here on purpose: the id is what the running schedules have (IRecalculationJob:1679EF863878FC81 is project 1).
        var schedule = string.Create(
            CultureInfo.InvariantCulture,
            $$"""{"projectId":{{w.Source.ProjectId}},"periodKey":null,"triggeredByUserId":null,"nightly":true,"nightlySkipUnchanged":{{(skipUnchanged ? "true" : "false")}}}""");
        var id = "IRecalculationJob:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schedule)))[..16];
        await using var db = Context();
        try
        {
            Assert.Equal(NobodyHeld, await StateAsync());
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt)
                VALUES ({id}, {JobListKinds.RecalculationJobCode}, 'Running', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
                """);
            Assert.Equal((CascadePendingReason.OwnRecalculation, CascadePendingReason.None, CascadePendingReason.None), await StateAsync());

            await using (var context = Context())
            {
                var gate = new SourceCascadePendingGate(context);
                await gate.GetPendingReasonAsync(w.Source.DocumentId, w.Source.PeriodKey.Value, CancellationToken.None);
                Assert.Equal(
                    new SharedJobHold(false, 0, 0, 0),
                    await gate.GetSharedJobAsync(w.Source.DocumentId, w.Source.PeriodKey.Value, CancellationToken.None));
            }

            await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET [State] = 'Succeeded' WHERE JobId = {id}");
            Assert.Equal(NobodyHeld, await StateAsync());
        }
        finally
        {
            await db.JobProgresses.Where(j => j.JobId == id).ExecuteDeleteAsync();
        }

        async Task<(CascadePendingReason, CascadePendingReason, CascadePendingReason)> StateAsync()
            => (await ReasonAsync(w, w.Source), await ReasonAsync(w, w.Consumer), await ReasonAsync(w, w.Other));
    }

    /// <summary>A closed month reopened for one document is recalculated by the job of the year, so the gate counts it too.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Registry_job_of_a_year_holds_a_closed_month_reopened_for_the_document()
    {
        var w = await ArrangeAsync();
        var registry = await ReadRegistryAsync(w.Source);
        var clock = new TestClock(DateTime.UtcNow);
        await using var db = Context();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {w.Source.ProjectId} AND PeriodKey = {w.Source.PeriodKey.Value}");
        Assert.Equal(NobodyHeld, await HeldAsync());

        db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
            w.Source.DocumentId, w.Source.PeriodKey.Value, clock.UtcNow.AddDays(1), "test", 1, clock.UtcNow));
        await db.SaveChangesAsync();
        Assert.Equal((CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None), await HeldAsync());

        async Task<(CascadePendingReason, CascadePendingReason, CascadePendingReason)> HeldAsync()
            => await WhileAsync(
                w, RegistryImpactRecalculationTarget.ForYear([registry], w.Year), "Queued",
                new RegistryImpactRecalculationRequest(registry, [], "changed", w.Year), clock: clock);
    }

    /// <summary>
    /// A payload that holds something else than expected must not make every submit fail. What can be read of it counts; what cannot be read
    /// at all counts by the target, for five minutes: such a job never runs.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Damaged_payload_never_fails_the_question_and_ends()
    {
        var w = await ArrangeAsync();
        var registry = await ReadRegistryAsync(w.Source);
        var held = (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None);
        var (named, year) = (RegistryImpactRecalculationTarget.Of(900_001, [w.Source.DocumentId]), RegistryImpactRecalculationTarget.ForYear([registry], w.Year));

        Assert.Equal(held, await WhileAsync(w, named, "Queued", null, raw: $$"""{"registryDefId":900001,"documentIds":["x",{{w.Source.DocumentId}}]}"""));
        Assert.Equal(held, await WhileAsync(w, year, "Queued", null, raw: $$"""{"registryDefId":{{registry}},"year":{{w.Year}},"alsoRegistryDefIds":["x"]}"""));
        Assert.Equal(held, await WhileAsync(w, year, "Queued", null, raw: "not json"));
        Assert.Equal(NobodyHeld, await WhileAsync(w, year, "Queued", null, raw: "not json", minutesAgo: 6));

        var months = DbBackgroundJobScheduler.TargetKeyOf<IProjectMonthsRecalculationJob>(
            string.Create(CultureInfo.InvariantCulture, $"project{w.Source.ProjectId}-months-ABCDEF"));
        foreach (var (raw, expected) in new[]
                 {
                     ("not json", NobodyHeld),
                     ($$"""{"documents":[{"document":{{w.Source.DocumentId}},"months":["x"]}]}""", NobodyHeld),
                     ($$"""{"documents":[{"document":{{w.Source.DocumentId}},"months":["x",{{w.Source.PeriodKey.Value}}]}]}""", held),
                 })
        {
            await InsertAsync(months, "Queued", documentId: null, raw);
            try
            {
                Assert.Equal(expected, (await ReasonAsync(w, w.Source), await ReasonAsync(w, w.Consumer), await ReasonAsync(w, w.Other)));
            }
            finally
            {
                await SetStateAsync(months, "Succeeded");
            }
        }
    }
}
