// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MonthsJobReads.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the readers of the queue see: the gate among many other jobs, the list of the jobs of a project.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// The gate seeks the jobs of the project of the document: 500 other live jobs, among them jobs of the same type of other
    /// projects, do not make it more expensive.
    /// </summary>
    [Fact]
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
                      FROM GENERATE_SERIES(1, 500) AS n;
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

    /// <summary>
    /// Finding and marking the months reads as much per document in a large project as in a small one. Each document with its own runs
    /// used to look through the runs of every document of the month: 6 seconds for 150 documents with 12 months, with the project locked.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Marking_the_months_reads_no_more_per_document_in_a_large_project()
    {
        var few = await MarkReadsAsync(documents: 10).ConfigureAwait(true);
        var many = await MarkReadsAsync(documents: 100).ConfigureAwait(true);

        Console.WriteLine(FormattableString.Invariant($"MARK logical reads: {few} for 10 documents, {many} for 100"));
        Assert.True(many <= few * 15, $"10 documents: {few} logical reads, 100 documents: {many}");
    }

    /// <summary>The jobs of a project include its failed job of this type; the jobs of another project do not.</summary>
    [Fact]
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

    /// <summary>Logical reads of the marking of two months of every document; each month has a run older than the migration.</summary>
    private async Task<long> MarkReadsAsync(int documents)
    {
        var (s, all) = await ArrangeMigratedDocumentsAsync("window", documents).ConfigureAwait(false);
        int[] months = [s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1];
        var ids = JsonSerializer.Serialize(all);
        var periods = JsonSerializer.Serialize(months);
        using var app = QueueHost(database: true);
        await using var services = app.Services.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<EcrDbContext>();
        var unlocked = services.ServiceProvider.GetRequiredService<IUnlockedMonthRecalculation>();
        var older = new DateTime(2026, 1, 15, 11, 0, 0, DateTimeKind.Utc);
        foreach (var document in all)
        {
            foreach (var month in months)
            {
                var run = new Ecr.Domain.Entities.Calculations.CalculationRun(s.Doc.ProjectId, month, triggeredByUserId: null, older, document);
                run.Complete("Succeeded", older.AddSeconds(1), """{"inputsScope":"doc"}""", errorMessage: null);
                run.MakeCurrent();
                db.CalculationRuns.Add(run);
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET WindowOffsetDays = {Project.MaxWindowOffsetDays} WHERE Id = {s.Doc.ProjectId};").ConfigureAwait(false);
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        try
        {
            var reads = 0L;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
                var before = await SessionReadsAsync(db).ConfigureAwait(false);
                await unlocked.MarkAsync(new UnlockedMonths(s.Doc.ProjectId, PeriodKeys: months), CancellationToken.None).ConfigureAwait(false);
                reads = await SessionReadsAsync(db).ConfigureAwait(false) - before;
                await transaction.CommitAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);

            var marked = await db.Database.SqlQuery<int>($"""
                SELECT COUNT(DISTINCT CONCAT(rc.DocumentId, N'-', rc.PeriodKey)) AS Value FROM aud.RowChange AS rc
                 WHERE rc.DocumentId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON({ids}) AS j)
                   AND rc.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({periods}) AS j)
                """).SingleAsync().ConfigureAwait(false);
            Assert.Equal(documents * months.Length, marked);
            return reads;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            await EndMonthsJobsAsync(s).ConfigureAwait(false);
            await SupersedeRunsAsync(db, s).ConfigureAwait(false);
        }
    }

    private static Task<long> SessionReadsAsync(EcrDbContext db) => db.Database
        .SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID")
        .SingleAsync();

    /// <summary>15 were measured with 500 other jobs. Their payloads alone take thousands of pages, so a scan is far above this.</summary>
    private const long MostGateReads = 60;

    /// <summary>Logical reads of one question to the gate, the second one: the plan is ready.</summary>
    /// <remarks>Counted by the session: the messages of <c>STATISTICS IO</c> do not reach an asynchronous reader.</remarks>
    private async Task<long> GateReadsAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        var gate = new SourceCascadePendingGate(db);
        await AskAsync().ConfigureAwait(false);
        var before = await SessionReadsAsync(db).ConfigureAwait(false);
        await AskAsync().ConfigureAwait(false);
        var reads = await SessionReadsAsync(db).ConfigureAwait(false) - before;
        Assert.True(reads > 0, "no reads were reported");
        return reads;

        async Task AskAsync() => Assert.Equal(
            CascadePendingReason.OwnRecalculation,
            await gate.GetPendingReasonAsync(s.Doc.DocumentId, s.Doc.PeriodKey.Value, CancellationToken.None).ConfigureAwait(false));
    }
}
