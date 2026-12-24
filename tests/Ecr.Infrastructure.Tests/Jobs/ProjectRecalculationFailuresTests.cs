using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: the project page says which documents a failed job of the project left without a recalculation. The number is
/// true when it is read, and only the call that asks for it pays for it.
/// </summary>
[Collection("SqlServer")]
public sealed class ProjectRecalculationFailuresTests(SqlServerFixture sql)
{
    private static readonly DateTime FailedAt = new(2031, 5, 6, 7, 0, 0, DateTimeKind.Utc);
    private static readonly int[] January = [203101];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failure_counts_the_documents_not_recalculated_since()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await using var db = sql.CreateContext();
        var failures = new ProjectRecalculationFailures(db);
        try
        {
            Assert.Null(await failures.LastAsync(doc.ProjectId, default));

            // Two jobs name the same document; a deleted document (no such number) is not counted.
            await FailAsync(db, doc.ProjectId, "A", FailedAt.AddMinutes(-5), doc.DocumentId);
            await FailAsync(db, doc.ProjectId, "B", FailedAt, doc.DocumentId, foreign.DocumentId, 9_000_000_000);
            Assert.Equal(
                new ProjectRecalculationFailure(FailedAt, 2, "ECR-JOB-0409"), await failures.LastAsync(doc.ProjectId, default));
            Assert.Null(await failures.LastAsync(foreign.ProjectId, default));

            // Queued before the failure or failed again: still without a recalculation.
            await OwnAsync(db, doc.DocumentId, "Succeeded", FailedAt.AddMinutes(-1));
            await OwnAsync(db, doc.DocumentId, "Failed", FailedAt.AddMinutes(1));
            Assert.Equal(2, (await failures.LastAsync(doc.ProjectId, default))?.Documents);

            await OwnAsync(db, doc.DocumentId, "Queued", FailedAt.AddMinutes(2));
            Assert.Equal(1, (await failures.LastAsync(doc.ProjectId, default))?.Documents);
            await OwnAsync(db, foreign.DocumentId, "Succeeded", FailedAt.AddMinutes(2));
            Assert.Null(await failures.LastAsync(doc.ProjectId, default));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM itg.JobProgress WHERE JobId LIKE N'%failtest%' OR DocumentId IN ({doc.DocumentId}, {foreign.DocumentId})");
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Calendar_without_the_flag_costs_the_same_commands_as_without_the_reader()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();

        var before = await CommandsAsync(doc.ProjectId, reader: false, flag: false);
        Assert.Equal(before, await CommandsAsync(doc.ProjectId, reader: true, flag: false));
        Assert.Equal(before + 1, await CommandsAsync(doc.ProjectId, reader: true, flag: true));
    }

    /// <summary>The number is of the whole project, so the notice goes to a reader of the whole project only.</summary>
    [Theory]
    [InlineData("whole project", true)]
    [InlineData("own documents", false)]
    [InlineData("some sheets", false)]
    [InlineData("some months", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Notice_goes_to_a_reader_of_the_whole_project(string reads, bool shown)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await using var db = sql.CreateContext();
        await FailAsync(db, doc.ProjectId, "N", FailedAt, doc.DocumentId);
        try
        {
            var calendar = await CalendarAsync(db, ReaderOf(reads, doc), doc.ProjectId, flag: true);

            Assert.Equal(shown, calendar.RecalculationFailure is not null);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId LIKE N'%failtest%'");
        }
    }

    private static AccessProfile ReaderOf(string reads, TestDocument doc)
    {
        var whole = new AccessBuilder
            {
                OwnerScopedProjects = reads == "own documents" ? new HashSet<int> { doc.ProjectId } : new HashSet<int>(),
            }
            .Role(5).Permission("Document.View").Grant(ResourceKind.Project, doc.ProjectId, GrantLevel.Read).Build();
        if (!reads.StartsWith("some", StringComparison.Ordinal))
        {
            return whole;
        }

        PeriodKey? month = reads == "some months" ? doc.PeriodKey : null;
        var layer = new NarrowedAccess(
            reads == "some sheets" ? new HashSet<string> { doc.SheetCode } : null, month, month, whole.Grants, new HashSet<string>(),
            new HashSet<int> { 5 }, whole.Permissions);
        return new AccessProfile
        {
            CacheKey = whole.CacheKey,
            UserId = whole.UserId,
            SecurityStamp = whole.SecurityStamp,
            Permissions = whole.Permissions,
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int> { 5 },
            OwnerScopedProjectIds = new HashSet<int>(),
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [doc.ProjectId] = new(new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = [layer],
                },
            },
        };
    }

    private static async Task<Ecr.Application.Periods.Dto.PeriodCalendarDto> CalendarAsync(EcrDbContext db, AccessProfile profile, int projectId, bool flag)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns(profile);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(7);
        return await new GetPeriodCalendarHandler(
                new PeriodStore(db), access, user, new CampaignSummaryStore(db), recalculationFailures: new ProjectRecalculationFailures(db))
            .HandleAsync(projectId, CancellationToken.None, withRecalculationFailure: flag);
    }

    /// <summary>
    /// Pages, not commands: failed jobs of other kinds stay for weeks, and neither the project page nor the page of a document may read
    /// them row by row.
    /// </summary>
    [Theory]
    [MemberData(nameof(TwentyRounds))]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Failed_jobs_of_others_cost_a_few_pages(int round)
    {
        Assert.InRange(round, 1, 20);
        const int others = 8_000;
        const int limit = 40; // the same rows as before; the indexes may be a level deeper
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection).Options);
        db.Database.SetCommandTimeout(120);
        try
        {
            await FailAsync(db, doc.ProjectId, "A", FailedAt, doc.DocumentId);
            var few = await PagesAsync();
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, CreatedAt, TargetKey, ErrorCode, Payload, DocumentId)
                SELECT TOP ({{others}}) CONCAT(N'IRecalculationJob-failtest', NEWID()), {{JobListKinds.RecalculationJobCode}}, 'Failed', 0,
                       {{FailedAt}}, {{FailedAt}}, {{FailedAt}}, CONCAT(N'IRecalculationJob~failtest', NEWID()), 'ECR-JOB-0409',
                       CONCAT(N'{"fill":"', REPLICATE(N'x', 1000), N'"}'), 900000000
                  FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
                UPDATE STATISTICS itg.JobProgress;
                """);
            var many = await PagesAsync();

            Assert.True(
                many.Project - few.Project <= limit && many.Document - few.Document <= limit,
                $"Pages with {others} more failed jobs: project {few.Project} -> {many.Project}, document {few.Document} -> {many.Document}.");
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId LIKE N'%failtest%'");
        }

        async Task<(long Project, long Document)> PagesAsync()
        {
            var status = new DocumentCalcStatusStore(db);
            for (var warm = 0; warm < 2; warm++)
            {
                Assert.NotNull(await new ProjectRecalculationFailures(db).LastAsync(doc.ProjectId, default));
                Assert.NotNull(await status.LastFailureAsync(doc.DocumentId, FailedAt.AddDays(-1), default));
            }

            var start = await ReadAsync();
            _ = await new ProjectRecalculationFailures(db).LastAsync(doc.ProjectId, default);
            var project = await ReadAsync();
            _ = await status.LastFailureAsync(doc.DocumentId, FailedAt.AddDays(-1), default);
            return (project - start, await ReadAsync() - project);
        }

        async Task<long> ReadAsync()
            => await db.Database.SqlQuery<long>($"SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>Probe, never merge.</summary>
    public static TheoryData<int> TwentyRounds() => [.. Enumerable.Range(1, 20)];

    private async Task<int> CommandsAsync(int projectId, bool reader, bool flag)
    {
        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 7 }.Permission("Document.View").Grant(ResourceKind.Project, projectId, GrantLevel.Read).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(7);
        await new GetPeriodCalendarHandler(
                new PeriodStore(db), access, user, new CampaignSummaryStore(db),
                recalculationFailures: reader ? new ProjectRecalculationFailures(db) : null)
            .HandleAsync(projectId, CancellationToken.None, withRecalculationFailure: flag);
        return counter.Tally.Snapshot().Total;
    }

    private static Task<int> FailAsync(EcrDbContext db, int projectId, string print, DateTime at, params long[] documents)
    {
        var target = ProjectMonthsJobs.TargetPrefixOf(projectId) + print;
        var payload = JsonSerializer.Serialize(
            new { projectId, documents = documents.Select(d => new { document = d, months = January }) });
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, CreatedAt, TargetKey, ErrorCode, Payload)
            VALUES ({"IProjectMonthsRecalculationJob-failtest" + Guid.NewGuid().ToString("N")}, {ProjectMonthsJobs.Code}, 'Failed', 0, {at}, {at}, {at}, {target}, 'ECR-JOB-0409', {payload})
            """);
    }

    private static Task<int> OwnAsync(EcrDbContext db, long documentId, string state, DateTime at)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, CreatedAt, DocumentId)
            VALUES ({"failtest" + Guid.NewGuid().ToString("N")}, {JobListKinds.RecalculationJobCode}, {state}, 0, {at}, {at}, {at}, {documentId})
            """);
}
