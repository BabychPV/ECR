// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MonthsJobReads.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the readers of the queue see: the gate among many other jobs, the list of the jobs of a project.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// The gate seeks the jobs of the project of the document: 500 other live jobs, among them jobs of the same type of other
    /// projects, do not make it more expensive.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Gate_does_not_read_the_other_live_jobs()
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        using var app = QueueHost(database: true);
        var mark = $"mjc-{s.Tag}-";
        try
        {
            await EnqueueMonthsAsync(app, s, s.Doc.DocumentId).ConfigureAwait(true);
            var alone = await GateReadsAsync(s).ConfigureAwait(true);

            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                await db.Database.ExecuteSqlInterpolatedAsync($$"""
                    INSERT INTO itg.JobProgress
                        (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, Lane, AvailableAt, TargetKey, Payload)
                    SELECT CONCAT({{mark}}, n.[value]), N'Ecr.Test.MonthsGate', 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                           SYSUTCDATETIME(), CASE WHEN n.[value] > 100 THEN 900000000 + n.[value] END, 'default', '2099-01-01',
                           CASE WHEN n.[value] > 100 THEN CONCAT(N'IRecalculationJob~doc', 900000000 + n.[value], N'-y2026-dependents')
                                ELSE CONCAT(N'IProjectMonthsRecalculationJob~project', 900000000 + n.[value], N'-months-', {{mark}}) END,
                           CONCAT(N'{"projectId":1,"documents":[{"document":1,"months":[202601]}],"filler":"', REPLICATE(CAST(N'x' AS nvarchar(max)), 20000), N'"}')
                      FROM (SELECT TOP (500) CAST(ROW_NUMBER() OVER (ORDER BY o.object_id) AS int) AS [value] FROM sys.all_objects AS o) AS n;
                    """).ConfigureAwait(true);
            }

            var crowded = await GateReadsAsync(s).ConfigureAwait(true);

            Console.WriteLine(FormattableString.Invariant($"GATE logical reads: {alone} alone, {crowded} with 500 other live jobs"));
            Assert.InRange(crowded, 1, MostGateReads);
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.JobProgresses.Where(j => j.JobId.StartsWith(mark)).ExecuteDeleteAsync().ConfigureAwait(true);
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The jobs of a project include its failed job of this type; the jobs of another project do not.</summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Failed_job_of_the_project_is_in_the_jobs_of_the_project()
    {
        var s = await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(true);
        using var app = QueueHost(database: true);
        await EnqueueMonthsAsync(app, s, s.Doc.DocumentId).ConfigureAwait(true);
        await SetMonthsJobStateAsync(s, s.Doc.DocumentId, "Failed").ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new Ecr.Infrastructure.Persistence.JobProgressStore(db);
        var own = await store.ListRecentAsync(
            new JobListFilter(State: "Failed", ProjectId: s.Doc.ProjectId), 50, CancellationToken.None).ConfigureAwait(true);
        var other = await store.ListRecentAsync(
            new JobListFilter(State: "Failed", ProjectId: (s.Doc.ProjectId * 10) + 2), 50, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(s.Doc.ProjectId, Assert.Single(own, j => j.JobCode == MonthsJobCode).ProjectId);
        Assert.DoesNotContain(other, j => j.JobCode == MonthsJobCode);
    }

    /// <summary>15 were measured with 500 other jobs. Their payloads alone take thousands of pages, so a scan is far above this.</summary>
    private const long MostGateReads = 60;

    /// <summary>Logical reads of one question to the gate with the queue in the database, the least of three after the first.</summary>
    /// <remarks>
    /// Counted by the session: the messages of <c>STATISTICS IO</c> do not reach an asynchronous reader. The session counts the pages of a
    /// compilation too (39 were counted where the statement reads 16), and new statistics may bring one at any question: hence the least.
    /// </remarks>
    private async Task<long> GateReadsAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        var scheduler = NSubstitute.Substitute.For<IBackgroundJobScheduler>();
        NSubstitute.SubstituteExtensions.Returns(scheduler.EnlistsInCallerTransaction, true);
        var gate = new SourceCascadePendingGate(db, scheduler: scheduler);
        await AskAsync().ConfigureAwait(false);
        var reads = long.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var before = await SessionReadsAsync().ConfigureAwait(false);
            await AskAsync().ConfigureAwait(false);
            reads = Math.Min(reads, await SessionReadsAsync().ConfigureAwait(false) - before);
        }

        Assert.True(reads > 0, "no reads were reported");
        return reads;

        async Task AskAsync() => Assert.Equal(
            CascadePendingReason.OwnRecalculation,
            await gate.GetPendingReasonAsync(s.Doc.DocumentId, s.Doc.PeriodKey.Value, CancellationToken.None).ConfigureAwait(false));

        Task<long> SessionReadsAsync() => db.Database
            .SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID")
            .SingleAsync();
    }
}
