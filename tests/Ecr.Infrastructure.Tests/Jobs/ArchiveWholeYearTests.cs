using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F329: a year is in the archive or outside of it. A call that would leave it in both places is refused before any change and names the call to
/// run; a call that ends such a state passes; the nightly check names a year that is in both places.
/// </summary>
/// <remarks>
/// Every test has a far year of its own and returns it at the end.
/// Mutations: no call of <c>arc.usp_RefusePartOfYear</c> in one of the procedures - its refusal is red; the lock is not given back - the call after
/// a refusal is red; <c>ArchiveJob</c> takes the range of its own project - the quarters test is red.
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchiveWholeYearTests(SqlServerFixture sql)
{
    private const int PartRefused = 50026;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F329")]
    public async Task A_part_of_a_year_is_refused_both_ways_and_nothing_changes()
    {
        const int first = 208401;
        var doc = await YearAsync(first);
        try
        {
            var archive = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc, first, first));
            Assert.Equal(PartRefused, archive.Number);
            Assert.Contains("outside of the archive: 208402, 208403.", archive.Message, StringComparison.Ordinal);
            Assert.Contains($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = 208401, @ToPeriodKey = 208403;", archive.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PartOfYear", archive.Message, StringComparison.Ordinal);
            Assert.Equal((0, 0, 3), await StateAsync(doc, first));

            // The refusal gave the lock back: the whole year follows on another connection.
            await ArchiveAsync(doc, first, first + 2);
            Assert.Equal((1, 3, 0), await StateAsync(doc, first));

            var back = await Assert.ThrowsAsync<SqlException>(() => ReturnAsync(doc, first + 1, first + 1));
            Assert.Equal(PartRefused, back.Number);
            Assert.Contains("stay in the archive: 208401, 208403.", back.Message, StringComparison.Ordinal);
            Assert.Contains($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = 208401, @ToPeriodKey = 208403;", back.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PartOfYear", back.Message, StringComparison.Ordinal);
            Assert.Equal((1, 3, 0), await StateAsync(doc, first));

            await ReturnAsync(doc, first, first + 2);
            Assert.Equal((2, 0, 3), await StateAsync(doc, first));
        }
        finally
        {
            await ReturnAsync(doc, first, first + 2);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F329")]
    public async Task The_rest_of_a_half_year_may_follow_or_come_back()
    {
        const int first = 208501;
        var doc = await YearAsync(first);
        try
        {
            await ArchiveAsync(doc, first, first, partOfYear: true);
            await ArchiveAsync(doc, first + 1, first + 2);
            Assert.Equal((2, 3, 0), await StateAsync(doc, first));

            await ReturnAsync(doc, first + 2, first + 2, partOfYear: true);
            await ReturnAsync(doc, first, first + 1);
            Assert.Equal((4, 0, 3), await StateAsync(doc, first));

            // An archived month between two others: no range takes both of them, so the year has to come back first.
            await ArchiveAsync(doc, first + 1, first + 1, partOfYear: true);
            var error = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc, first, first));
            Assert.Equal(PartRefused, error.Number);
            Assert.Contains(
                $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = 208502, @ToPeriodKey = 208502; then archive the whole year.",
                error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ReturnAsync(doc, first, first + 2);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F329")]
    public async Task The_archive_job_of_a_project_with_quarters_takes_the_months_of_the_others_too()
    {
        const int first = 208601;
        var quarters = await YearAsync(first, months: 1);
        await ExecuteAsync($"UPDATE doc.Project SET PeriodKind = 1 WHERE Id = {quarters.ProjectId}");
        var monthly = await YearAsync(first + 7, months: 1);
        await PartitionBounds.EnsureAsync(sql.ConnectionString, first, first + 11);
        try
        {
            await using var db = sql.CreateContext();
            await new ArchiveJob(db, Capabilities(), new TestClock(new DateTime(2090, 1, 1, 0, 0, 0, DateTimeKind.Utc)))
                .ExecuteAsync(new ArchiveRequest(quarters.ProjectId, first / 100), Substitute.For<IJobProgress>(), CancellationToken.None);

            var run = await db.ArchiveRuns.AsNoTracking().SingleAsync(r => r.ProjectId == quarters.ProjectId);
            Assert.Equal((first, first + 11, "Completed"), (run.FromPeriodKey, run.ToPeriodKey, run.Status));
            Assert.Equal(0, await CountAsync("doc", monthly));
        }
        finally
        {
            await ReturnAsync(quarters, first, first + 11);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F329")]
    public async Task The_nightly_check_names_a_half_year_until_it_is_whole(bool openProject)
    {
        const int first = 208701;
        var doc = await YearAsync(first);
        var projects = $"SELECT ProjectId FROM doc.Period WHERE PeriodKey BETWEEN {first} AND {first + 11}";
        try
        {
            await ArchiveAsync(doc, first, first, partOfYear: true);
            if (openProject)
            {
                // A project that still works in the rest of the year: only the return can end the state.
                var other = await YearAsync(first + 1, months: 1);
                await ExecuteAsync($"UPDATE doc.Project SET Status = 1, ClosedAt = NULL WHERE Id = {other.ProjectId}");
            }

            // The first project of the year: the other case leaves its projects behind.
            var project = await ScalarAsync($"SELECT MIN(x.ProjectId) FROM ({projects}) AS x");
            await CheckAsync(day: 18);
            Assert.True(JobProgressMessageCodec.TryDecode(Assert.Single(await FindingsAsync(first / 100)), out var found));
            Assert.Equal("consistency.finding.ARCHIVE_PART_OF_YEAR", found.Key);
            Assert.Equal(
                ($"{first / 100}", $"{first}", $"{first + 1}, {first + 2}"), (found.Params!["year"], found.Params["archived"], found.Params["live"]));
            Assert.Equal(
                openProject
                    ? $"EXEC arc.usp_RestoreYear @ProjectId = {project}, @FromPeriodKey = {first}, @ToPeriodKey = {first};"
                    : $"EXEC arc.usp_ArchiveYear @ProjectId = {project}, @FromPeriodKey = {first + 1}, @ToPeriodKey = {first + 2};",
                found.Params["call"]);

            await ExecuteAsync(found.Params["call"]);
            // The next night: only a finding older than the run can go away.
            await CheckAsync(day: 19);
            Assert.Empty(await FindingsAsync(first / 100));
        }
        finally
        {
            await ExecuteAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id IN ({projects})");
            await ReturnAsync(doc, first, first + 2);
        }
    }

    /// <summary>An archived project with a table in each of the months.</summary>
    private async Task<TestDocument> YearAsync(int first, int months = 3)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, first, first + months - 1);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: first, rowCount: 1);
        for (var month = 1; month < months; month++)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(first + month));
        }

        await ExecuteAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId}");
        return doc;
    }

    private Task ArchiveAsync(TestDocument doc, int from, int to, bool partOfYear = false) => MoveAsync("usp_ArchiveYear", doc, from, to, partOfYear);

    private Task ReturnAsync(TestDocument doc, int from, int to, bool partOfYear = false) => MoveAsync("usp_RestoreYear", doc, from, to, partOfYear);

    private Task MoveAsync(string procedure, TestDocument doc, int from, int to, bool partOfYear)
        => ExecuteAsync(
            $"EXEC arc.{procedure} @ProjectId = {doc.ProjectId}, @FromPeriodKey = {from}, @ToPeriodKey = {to}" + (partOfYear ? ", @PartOfYear = 1" : string.Empty));

    /// <summary>Runs in the journal, tables of the document in the archive, tables outside of it.</summary>
    private async Task<(int Runs, int Archived, int Live)> StateAsync(TestDocument doc, int first)
    {
        await using var db = sql.CreateContext();
        var runs = await db.ArchiveRuns.AsNoTracking().CountAsync(r => r.ProjectId == doc.ProjectId && r.FromPeriodKey >= first);
        return (runs, await CountAsync("arc", doc), await CountAsync("doc", doc));
    }

    private Task<int> CountAsync(string schema, TestDocument doc)
        => ScalarAsync($"SELECT COUNT(*) FROM {schema}.TableInstance WHERE DocumentId = {doc.DocumentId}");

    private async Task<int> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task CheckAsync(int day)
    {
        await using var db = sql.CreateContext();
        await new ConsistencyCheckJob(
                db, Substitute.For<IOrphanScanner>(), new TestClock(new DateTime(2026, 11, day, 3, 0, 0, DateTimeKind.Utc)),
                Substitute.For<IConsistencyMetrics>(), dependencyGraph: DependencyGraphTestKit.Provider(db))
            .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private async Task<List<string>> FindingsAsync(int year)
    {
        await using var db = sql.CreateContext();
        return await db.Database.SqlQuery<string>(
            $"SELECT Message AS Value FROM aud.ConsistencyIssue WHERE RuleCode = {ConsistencyCheckJob.ArchivePartOfYearRule} AND EntityId = {year}").ToListAsync();
    }

    private static ISqlCapabilities Capabilities()
    {
        var capabilities = Substitute.For<ISqlCapabilities>();
        capabilities.ArchiveBatchSize.Returns(500_000);
        return capabilities;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}
