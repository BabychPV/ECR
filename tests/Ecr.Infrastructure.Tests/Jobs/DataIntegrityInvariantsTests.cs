// tests/Ecr.Infrastructure.Tests/Jobs/DataIntegrityInvariantsTests.cs
using System.Data.Common;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-data-integrity-invariants (human 20.12): every integrity rule sees its own violation on data created here, and a
/// cleanly calculated period has no findings. Mutation proof: drop the HAVING / the predicate of a rule in
/// <c>data-integrity-invariants.sql</c> - its case below goes red (no finding, or findings on clean data).
/// </summary>
[Collection("SqlServer")]
public sealed class DataIntegrityInvariantsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Clean_calculated_period_has_no_findings()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-3), current: true);
        await world.FullResultsAsync(run);

        Assert.Empty(await world.FindingsAsync(Now));
    }

    [Theory]
    [InlineData("duplicate", DataIntegrityInvariantChecks.DuplicateCurrentResultRule)]
    [InlineData("notSucceeded", DataIntegrityInvariantChecks.CurrentRunNotSucceededRule)]
    [InlineData("yearRunInMonth", DataIntegrityInvariantChecks.PeriodMixedRunsRule)]
    [InlineData("rowDeletedUnmarked", DataIntegrityInvariantChecks.OrphanCurrentResultRule)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Each_rule_reports_its_violation(string damage, string rule)
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-3), current: true);
        await world.FullResultsAsync(run);

        switch (damage)
        {
            case "duplicate":
                await world.ResultAsync(run, world.RowKeys[0]);
                break;
            case "notSucceeded":
                await world.ExecuteAsync($"UPDATE calc.CalculationRun SET ErrorMessage = N'x' WHERE Id = {run};");
                break;
            case "rowDeletedUnmarked":
                await DeleteRowAsync(world, world.RowKeys[1], Now.AddHours(-2));
                break;
            case "yearRunInMonth":
                var year = await world.RunAsync(world.Doc.DocumentId, period: null, Now.AddHours(-2), current: true);
                await world.ResultAsync(year, world.RowKeys[0], output: "OUT_B");
                break;
        }

        var findings = await world.FindingsAsync(Now);

        var finding = Assert.Single(findings, f => f.RuleCode == rule);
        Assert.Equal(DataIntegrityInvariantChecks.EntityTypeOf(rule), finding.EntityType);
        Assert.Contains("consistency.finding." + rule, finding.Message, StringComparison.Ordinal);
    }

    /// <summary>H04: in an archived month only the runs that the archive took are left out; the orphan of a current run it does not know is named.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task An_orphan_of_a_run_the_archive_does_not_know_is_reported_in_an_archived_month()
    {
        const int month = 208303;
        var world = await DataIntegrityWorld.ArrangeAsync(sql, periodKey: month);
        var run = await world.RunAsync(world.Doc.DocumentId, month, Now.AddHours(-3), current: true);
        await world.FullResultsAsync(run);
        await DeleteRowAsync(world, world.RowKeys[1], Now.AddHours(-2));
        try
        {
            await world.ExecuteAsync($"INSERT arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt) VALUES ({month}, -1, SYSUTCDATETIME());");

            Assert.Single(await world.FindingsAsync(Now), f => f.RuleCode == DataIntegrityInvariantChecks.OrphanCurrentResultRule);

            await world.ExecuteAsync($"INSERT arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, Status) VALUES ({month}, {run}, {world.Doc.ProjectId}, N'Current');");

            Assert.DoesNotContain(await world.FindingsAsync(Now), f => f.RuleCode == DataIntegrityInvariantChecks.OrphanCurrentResultRule);
        }
        finally
        {
            await world.ExecuteAsync($"DELETE arc.CalcSnapshotPeriod WHERE PeriodKey = {month}; DELETE arc.CalcSnapshotRun WHERE PeriodKey = {month};");
        }
    }

    /// <summary>
    /// ✎ sync-months-outside-project: a Current subject run with a newer Failed run. An older failure and a refused run (the period was
    /// approved, a newer run is current) are not findings. Nor is an approved month whose run failed BEFORE the approval: its numbers
    /// are what the owner approved, and nothing can be recalculated until the month is returned to work.
    /// </summary>
    [Theory]
    [InlineData(1, "{}", 1)]
    [InlineData(1, "{}", 0, true)]
    [InlineData(-1, "{}", 0)]
    [InlineData(1, "{\"calcSubject\":{\"failure\":\"periodApproved\"}}", 0)]
    [InlineData(1, "{\"calcSubject\":{\"failure\":\"newerRunCurrent\"}}", 0)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Current_subject_run_with_a_newer_failed_run_is_reported(int failedAfter, string summary, int expected, bool approvedLater = false)
    {
        var f = await Persistence.PurgeKit.ArrangeAsync(sql, 202805);
        await using var db = f.Builder.CreateContext();
        var subject = await Persistence.PurgeKit.AddSubjectAsync(db, f);
        foreach (var status in failedAfter > 0 ? ["Current", "Failed"] : new[] { "Failed", "Current" })
        {
            var run = await Persistence.PurgeKit.AddSubjectRunAsync(db, f, subject, status, Now.AddHours(-1), results: 1, issues: 0);
            if (status == "Failed")
            {
                await db.CalculationRuns.Where(r => r.Id == run).ExecuteUpdateAsync(s => s.SetProperty(r => r.ModulesProfileJson, summary));
            }
        }

        if (approvedLater)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows, LastRunId, ApprovedAt, ApprovedByUserId)
                SELECT CalcSubjectId, PeriodKey, 1, 1, 1, Id, {Now.AddHours(1)}, 1 FROM calc.CalculationRun WHERE CalcSubjectId = {subject} AND Status = N'Current'
                """);
        }

        var outcomes = await new DataIntegrityInvariantChecks(db, Now).RunAllAsync(100, CancellationToken.None, calcSubjectId: subject);

        Assert.Equal(expected, outcomes.SelectMany(o => o.Findings).Count(x => x.RuleCode == "CALC_SUBJECT_FAILED_AFTER_CURRENT"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Row_change_already_shown_as_stale_or_inside_the_grace_is_not_reported()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-3), current: true);
        await world.FullResultsAsync(run);

        // Deleted 10 minutes ago: the queued recalculation is still within the grace.
        await DeleteRowAsync(world, world.RowKeys[1], Now.AddMinutes(-10));
        Assert.Empty(await world.FindingsAsync(Now));

        // The same deletion an hour later, but a cell edit after the run already marks the period out of date.
        await world.ExecuteAsync($"""
            INSERT aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, ChangedByUserId, Origin)
            VALUES ('{Now.AddHours(-2):yyyy-MM-dd HH:mm:ss.fff}', {world.Period}, {world.Doc.DocumentId}, {world.Doc.RowIds[0]}, N'{world.RowKeys[0]}',
                    {world.Doc.ColumnDefIds[0]}, 1, N'UserEdit');
            """);
        var findings = await world.FindingsAsync(Now.AddHours(1));
        Assert.DoesNotContain(findings, f => f.RuleCode == DataIntegrityInvariantChecks.UnmarkedInputChangeRule);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task A_pass_is_one_command_per_rule_whatever_the_number_of_rows()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql, rowCount: 12);
        var run = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-3), current: true);
        await world.FullResultsAsync(run);

        var counter = new CommandCounter();
        await using (var db = sql.CreateContext(counter))
        {
            await new DataIntegrityInvariantChecks(db, Now).RunAllAsync(100, CancellationToken.None, projectId: world.Doc.ProjectId);
        }

        Assert.Equal(DataIntegrityInvariantChecks.Rules.Count, counter.Count);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public void Every_rule_has_a_read_only_section_and_is_known_to_the_job()
    {
        Assert.All(DataIntegrityInvariantChecks.Rules, r => Assert.Contains(r, ConsistencyCheckJob.KnownRules));
        foreach (var rule in DataIntegrityInvariantChecks.Rules)
        {
            var code = string.Join(
                '\n',
                DataIntegrityInvariantChecks.SqlOf(rule).Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));
            Assert.Contains("SELECT", code, StringComparison.Ordinal);
            Assert.False(
                Regex.IsMatch(code, @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)),
                $"{rule}: the integrity check must be read-only");
        }
    }

    /// <summary>Soft delete of a row with its row journal entry - what <c>DeleteRowHandler</c> writes (no cell journal).</summary>
    internal static Task DeleteRowAsync(DataIntegrityWorld world, string rowKey, DateTime at)
        => world.ExecuteAsync($"""
            UPDATE doc.TableRow SET IsDeleted = 1, ModifiedAt = '{at:yyyy-MM-dd HH:mm:ss.fff}'
             WHERE PeriodKey = {world.Period} AND TableInstanceId = {world.Doc.TableInstanceId} AND RowKey = N'{rowKey}';
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            SELECT '{at:yyyy-MM-dd HH:mm:ss.fff}', {world.Doc.DocumentId}, {world.Period}, {world.Doc.TableInstanceId}, {world.Doc.TableDefId}, r.Id, r.RowKey, 2, 1, N'UserEdit'
              FROM doc.TableRow AS r
             WHERE r.PeriodKey = {world.Period} AND r.TableInstanceId = {world.Doc.TableInstanceId} AND r.RowKey = N'{rowKey}';
            """);

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int count;

        public int Count => count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return ValueTask.FromResult(result);
        }
    }
}
