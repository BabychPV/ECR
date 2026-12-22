// tests/Ecr.Infrastructure.Tests/Jobs/DataIntegrityOperationsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-data-integrity-invariants (human 20.12): every risky operation the product allows, run through the product's own
/// switch/deletion/sync code, leaves the integrity invariants true - or, where today's code does not guarantee them, the
/// nightly check shows the violation instead of staying silent.
/// </summary>
/// <remarks>
/// Mutation proof (run locally, not committed): write one result row twice in any scenario - <c>CALC_DUPLICATE_CURRENT_RESULT</c>.
/// G2 (project run over a deleted document) has its own class, <see cref="ProjectRunDeletedDocumentTests"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class DataIntegrityOperationsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Double_press_two_runs_of_one_period_leave_one_set_of_numbers()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var old = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-5), current: true);
        await world.FullResultsAsync(old);
        var first = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-2));
        var second = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-2));
        await world.FullResultsAsync(first);
        await world.FullResultsAsync(second);

        // The newer press finishes first; the older one arrives late and must not take the numbers back.
        Assert.Null(await world.CompleteAsync(second, Now.AddHours(-1)));
        Assert.Null(await world.CompleteAsync(first, Now.AddMinutes(-50)));

        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(second));
        Assert.Equal(CalculationRun.SupersededStatus, await world.StatusAsync(first));
        Assert.Equal(CalculationRun.SupersededStatus, await world.StatusAsync(old));
        Assert.Empty(await world.FindingsAsync(Now));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Cancel_in_the_middle_of_a_year_keeps_every_month_on_one_complete_run()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql, periodKey: 202601);
        var months = new List<(int Period, long Instance)> { (world.Period, world.Doc.TableInstanceId) };
        foreach (var key in new[] { 202602, 202603 })
        {
            var instance = await world.Builder.AddPeriodInstanceAsync(world.Doc, new PeriodKey(key));
            months.Add((key, instance.TableInstanceId));
        }

        var olds = new List<long>();
        var news = new List<long>();
        foreach (var (period, instance) in months)
        {
            var old = await world.RunAsync(world.Doc.DocumentId, period, Now.AddHours(-5), current: true);
            await world.FullResultsAsync(old, period: period, instanceId: instance);
            olds.Add(old);
            var fresh = await world.RunAsync(world.Doc.DocumentId, period, Now.AddHours(-2));
            news.Add(fresh);
        }

        // Month 1 done; month 2 cancelled after half of its rows; month 3 never started writing.
        await world.FullResultsAsync(news[0], period: months[0].Period, instanceId: months[0].Instance);
        Assert.Null(await world.CompleteAsync(news[0], Now.AddHours(-1)));
        await world.ResultAsync(news[1], world.RowKeys[0], period: months[1].Period, instanceId: months[1].Instance);
        await CloseAsAbandonedAsync(world, news[1]);
        await CloseAsAbandonedAsync(world, news[2]);

        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(news[0]));
        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(olds[1]));
        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(olds[2]));
        Assert.Empty(await world.FindingsAsync(Now));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Crashed_run_closed_and_reclaimed_never_becomes_current()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var old = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-6), current: true);
        await world.FullResultsAsync(old);
        var crashed = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-4));
        await world.ResultAsync(crashed, world.RowKeys[0]);
        await CloseAsAbandonedAsync(world, crashed);

        var reclaimed = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-1));
        await world.FullResultsAsync(reclaimed);
        Assert.Null(await world.CompleteAsync(reclaimed, Now.AddMinutes(-30)));

        // The crashed process wakes up and tries to finish: refused, the reclaimed numbers stay.
        Assert.NotNull(await world.CompleteAsync(crashed, Now.AddMinutes(-20)));

        Assert.Equal("Failed", await world.StatusAsync(crashed));
        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(reclaimed));
        Assert.Empty(await world.FindingsAsync(Now));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Cell_edited_while_the_period_recalculates_leaves_the_numbers_marked_out_of_date()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-2));
        await world.FullResultsAsync(run);
        await world.ExecuteAsync($"""
            INSERT aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, ChangedByUserId, Origin)
            VALUES ('{Now.AddHours(-1):yyyy-MM-dd HH:mm:ss.fff}', {world.Period}, {world.Doc.DocumentId}, {world.Doc.RowIds[0]}, N'{world.RowKeys[0]}',
                    {world.Doc.ColumnDefIds[0]}, 1, N'UserEdit');
            """);
        Assert.Null(await world.CompleteAsync(run, Now.AddMinutes(-30)));

        await using var db = sql.CreateContext();
        var stale = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            StaleResultsQuery.Documents(db, world.Period).Where(d => d.DocumentId == world.Doc.DocumentId));
        Assert.Single(stale);
        Assert.Empty(await world.FindingsAsync(Now));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Row_deleted_while_the_period_recalculates_is_marked_stale_until_the_next_recalculation()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddHours(-3));
        await world.FullResultsAsync(run);
        await DataIntegrityInvariantsTests.DeleteRowAsync(world, world.RowKeys[1], Now.AddHours(-2));
        Assert.Null(await world.CompleteAsync(run, Now.AddMinutes(-110)));

        // fx-stale-on-row-delete (AC-D): the row journal is part of the stale predicate - the numbers of the deleted row are
        // shown as stale, so the check has no unmarked input change to report (the orphan result stays visible until healed).
        Assert.True(await StaleAsync(world));
        var findings = await world.FindingsAsync(Now);
        Assert.Contains(findings, f => f.RuleCode == DataIntegrityInvariantChecks.OrphanCurrentResultRule);
        Assert.DoesNotContain(findings, f => f.RuleCode == DataIntegrityInvariantChecks.UnmarkedInputChangeRule);

        // The recalculation queued by the deletion (EditAutoRecalculation) heals it.
        var next = await world.RunAsync(world.Doc.DocumentId, world.Period, Now.AddMinutes(-90));
        await world.FullResultsAsync(next, keys: [world.RowKeys[0], world.RowKeys[2]]);
        Assert.Null(await world.CompleteAsync(next, Now.AddMinutes(-80)));
        Assert.False(await StaleAsync(world));
        Assert.Empty(await world.FindingsAsync(Now));
    }

    private async Task<bool> StaleAsync(DataIntegrityWorld world)
    {
        await using var db = sql.CreateContext();
        var stale = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            StaleResultsQuery.Documents(db, world.Period).Where(d => d.DocumentId == world.Doc.DocumentId));
        return stale.Count > 0;
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Stream_sync_run_twice_stores_every_source_event_once()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var subject = (int)(await world.ScalarAsync($"""
            ALTER TABLE calc.CalcSubject NOCHECK CONSTRAINT ALL;
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, Grain, EventIdColumn)
            VALUES (N'DII{tag}', N'DII', 1, N'', N'EFID', 1, N'EFID');
            DECLARE @id int = CAST(SCOPE_IDENTITY() AS int);
            ALTER TABLE calc.CalcSubject WITH NOCHECK CHECK CONSTRAINT ALL;
            SELECT @id;
            """))!;

        var rows = Enumerable.Range(1, 3)
            .Select(i => new CalcSubjectRowWrite(
                $"E{i}", $"E{i}", new DateTime(2026, 1, i, 0, 0, 0, DateTimeKind.Utc), 202601, null, null, $$"""{"v":{{i}}}""", new string((char)('a' + i), 64)))
            .ToList();
        for (var pass = 0; pass < 2; pass++)
        {
            await using var db = sql.CreateContext();
            await new CalcSubjectSyncStore(db, null!).CommitSyncAsync(
                new CalcSubjectSyncWrite(subject, rows, [], [], "sig", null, true, rows.Count, 0, 0, null, Now), CancellationToken.None);
        }

        Assert.Equal(3, await world.CountAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceRow WHERE CalcSubjectId = {subject};"));
        Assert.Empty(await SubjectFindingsAsync(subject));

        // Mutation of the sync: the same event stored again under another key.
        await world.ExecuteAsync($"""
            INSERT calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, SourceTime, PeriodKey, ValuesJson, ValuesHash, SyncedAt)
            SELECT CalcSubjectId, N'E1-copy', EventId, SourceTime, PeriodKey, ValuesJson, ValuesHash, SyncedAt
              FROM calc.CalcSubjectSourceRow WHERE CalcSubjectId = {subject} AND RowKey = N'E1';
            """);
        var finding = Assert.Single(await SubjectFindingsAsync(subject));
        Assert.Equal(DataIntegrityInvariantChecks.DuplicateSourceRowRule, finding.RuleCode);
        Assert.Equal(subject, finding.EntityId);
    }

    /// <summary>What <c>AbandonedWorkSweeper.CloseCalculationRunsAsync</c> writes, for this run only (the sweeper is global).</summary>
    private static Task CloseAsAbandonedAsync(DataIntegrityWorld world, long runId)
        => world.ExecuteAsync($"""
            UPDATE calc.CalculationRun SET Status = N'Failed', FinishedAt = SYSUTCDATETIME(), ErrorMessage = N'abandoned'
             WHERE Id = {runId} AND Status = N'Running';
            """);

    private async Task<List<CalcFinding>> SubjectFindingsAsync(int subject)
    {
        await using var db = sql.CreateContext();
        var outcomes = await new DataIntegrityInvariantChecks(db, Now).RunAllAsync(100, CancellationToken.None, calcSubjectId: subject);
        return [.. outcomes.SelectMany(o => o.Findings)];
    }
}
