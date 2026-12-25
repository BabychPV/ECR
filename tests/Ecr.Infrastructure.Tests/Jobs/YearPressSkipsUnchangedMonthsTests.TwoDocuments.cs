// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.TwoDocuments.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>F88: the job keeps the project of the document it calculates. Another document has a project of its own.</content>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// One job object calculates March of two documents of two projects. Nobody reads what changed, so the later months stay out for both:
    /// with the project of the first document the second one would find no runs and calculate all months that read March. Every run and
    /// every number belongs to its own document and project.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    [Trait("AC", "AC-D")]
    public async Task One_job_object_keeps_two_documents_of_two_projects_apart()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var documents = new List<TestDocument>();
        var versions = new Dictionary<int, int>();
        TestDocumentBuilder? builder = null;
        for (var i = 0; i < 2; i++)
        {
            (builder, var document) = await ArrangeAsync();
            var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
            await ReadsAsync(document, read, kind: 5, offset: 3);
            await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
            documents.Add(document);
            await using var db = Sql.CreateContext();
            versions[await db.MethodologyVersions.Where(v => v.Id == _methodologyVersionId).Select(v => v.MethodologyId).SingleAsync()] =
                _methodologyVersionId;
        }

        Assert.NotEqual(documents[0].ProjectId, documents[1].ProjectId);
        _versionsByMethodology = versions;
        var before = await MaxRunIdAsync();

        await using var host = NewHost();
        var lease = new MovingLease();
        await using var jobDb = builder!.CreateContext();
        var job = NewJob(builder, jobDb, Press, Scheduler(host), lease, host.Queue);
        foreach (var document in documents)
        {
            await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year), CascadePayload(document, [202603]), CancellationToken.None);
            while (await ClaimAsync(host) is { } step)
            {
                lease.Current = step.Claim;
                try
                {
                    await job.ExecuteAsync(step.PayloadJson, new Progress(null), CancellationToken.None);
                    Assert.True(await host.Queue.CompleteAsync(step.Claim, CancellationToken.None));
                }
                catch (JobContinuedException continued)
                {
                    Assert.True(await host.Queue.ContinueAsync(
                        step.Claim, continued.PayloadJson, continued.Delay, continued.SettleThrough, CancellationToken.None));
                }
            }
        }

        await using var check = Sql.CreateContext();
        foreach (var document in documents)
        {
            Assert.Equal([202603], await NewRunPeriodsAsync(document.DocumentId, before));
            var run = await check.CalculationRuns.AsNoTracking().SingleAsync(r => r.DocumentId == document.DocumentId && r.Id > before);
            Assert.Equal(document.ProjectId, run.ProjectId);
            var written = await check.CalculationResults.AsNoTracking()
                .Where(r => r.CalculationRunId == run.Id)
                .Select(r => new { r.PeriodKey, r.DocumentId })
                .ToListAsync();
            Assert.Equal((202603, (long?)document.DocumentId), Assert.Single(written.Select(r => (r.PeriodKey, (long?)r.DocumentId))));
        }
    }

    private sealed class MovingLease : IJobLeaseContext
    {
        public JobClaimToken? Current { get; set; }
    }
}
