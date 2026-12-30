using System.Globalization;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A range that lost a deadlock, in the three steps of the application: the marker of the project, the lease, the watermark.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The repeats are spread over time: background work that wins every deadlock has to end meanwhile.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_pauses_longer_before_each_repeat()
    {
        await using var db = Context();
        Assert.Equal([1, 2, 5, 10], new DocumentVersionMigrationStore(db).RangeRepeatPauses.Select(p => p.TotalSeconds));
    }

    /// <summary>On its last attempt the range no longer gives way: the other side, which has written less, is the victim, and the range ends.</summary>
    /// <remarks>MUTATION: the low priority on the last attempt too - the range loses for the sixth time, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_has_the_usual_priority_on_its_last_attempt()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var row = await LastRowAsync(s).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await HoldRowAsync(other, s, row).ConfigureAwait(true);
        var move = MoveRangesAsync(s, targetRows, []);
        for (var i = 0; i < DocumentVersionMigrationStore.RangeDeadlockRepeats; i++)
        {
            await StandsBehindAsync(other, move).ConfigureAwait(true);
            await AskCellAsync(other, s, row).ConfigureAwait(true);
        }

        await StandsBehindAsync(other, move).ConfigureAwait(true);
        var lost = await Assert.ThrowsAsync<SqlException>(() => AskCellAsync(other, s, row)).ConfigureAwait(true);

        Assert.Equal(1205, lost.Number);
        await move.ConfigureAwait(true);
        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
    }

    /// <summary>A person who stops the migration does not wait for the end of a pause.</summary>
    /// <remarks>MUTATION: the pause without the token - red by the time limit.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_is_stopped_in_its_pause()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2);
        await BeginAsync(s, plan).ConfigureAwait(true);
        var row = await LastRowAsync(s).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await HoldRowAsync(other, s, row).ConfigureAwait(true);
        using var stop = new CancellationTokenSource();
        await using var db = Context();
        var log = new RangeLog();
        var move = Task.Run(() => new DocumentVersionMigrationStore(db, log) { RangeRepeatPauses = [TimeSpan.FromMinutes(5)] }
            .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, stop.Token));
        await StandsBehindAsync(other, move).ConfigureAwait(true);
        await ShortenLeaseAsync(s).ConfigureAwait(true);
        await AskCellAsync(other, s, row).ConfigureAwait(true);
        await UntilLeaseIsWholeAsync(s).ConfigureAwait(true); // the last thing before the pause

        await stop.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(true);

        var json = await ProjectJsonAsync(s).ConfigureAwait(true);
        Assert.Contains("\"migratingTo\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("leaseUntil", json, StringComparison.Ordinal);
        Assert.Equal(0, CountMovedCells(s));
        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
    }

    /// <summary>
    /// A range that used up its repeats stops the migration: the marker stays, nobody holds the lease, and a new start goes on
    /// from the watermark.
    /// </summary>
    /// <remarks>MUTATION: the lease not released after the error - the new start is refused, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_that_used_up_its_repeats_leaves_a_migration_that_can_be_started_again()
    {
        const int size = 20;
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var before = await AggregatesAsync(s).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2);
        await BeginAsync(s, plan).ConfigureAwait(true);
        var row = await LastRowAsync(s).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await RunAsync(other, "SET DEADLOCK_PRIORITY HIGH").ConfigureAwait(true);
        var first = new List<MigrationRangeStat>();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void AfterRange(MigrationRangeStat stat)
        {
            first.Add(stat);
            if (stat is { Kind: "cells", Index: 0 })
            {
                // Only now: on a few rows a range may read this one as well, whatever its bounds.
                HoldRowAsync(other, s, row).Wait(TimeSpan.FromSeconds(30));
                held.TrySetResult();
            }
        }

        await using (var db = Context())
        {
            var move = Task.Run(() => new DocumentVersionMigrationStore(db) { RangeRows = size, RangeObserver = AfterRange, RangeRepeatPauses = ShortPauses }
                .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None));
            await held.Task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(true);
            for (var i = 0; i <= DocumentVersionMigrationStore.RangeDeadlockRepeats; i++)
            {
                await StandsBehindAsync(other, move).ConfigureAwait(true);
                await AskCellAsync(other, s, row).ConfigureAwait(true);
            }

            var lost = await Assert.ThrowsAsync<SqlException>(() => move.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(true);
            Assert.Equal(1205, lost.Number);
        }

        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        var json = await ProjectJsonAsync(s).ConfigureAwait(true);
        Assert.Contains("\"migratingTo\"", json, StringComparison.Ordinal);
        Assert.Contains("\"wmCellsHi\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("leaseUntil", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"owner\"", json, StringComparison.Ordinal);
        var done = first.Where(x => x.Kind == "cells").Max(x => x.Index);

        var second = new List<MigrationRangeStat>();
        await BeginAsync(s, plan).ConfigureAwait(true);
        await using (var db = Context())
        {
            await new DocumentVersionMigrationStore(db) { RangeRows = size, RangeObserver = second.Add }
                .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);
        }

        Assert.Equal(done + 1, second.Where(x => x.Kind == "cells").Min(x => x.Index));
        await CompleteMoveAsync(s, plan).ConfigureAwait(true);
        Assert.Equal(before, await AggregatesAsync(s).ConfigureAwait(true));
        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
        Assert.Null(await ProjectJsonAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// Somebody else took the lease between two attempts (before the range takes it anew, or in its pause), or the project is on its way
    /// to another version by now: the range stops, moves nothing and leaves the lease to its new owner.
    /// </summary>
    /// <remarks>
    /// MUTATION: the lease taken anew without a look at its owner - the first case is red; without the target version - the last one is.
    /// </remarks>
    [Theory]
    [InlineData("before")]
    [InlineData("pause")]
    [InlineData("version")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_whose_lease_was_taken_between_two_attempts_stops(string when)
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2);
        await BeginAsync(s, plan).ConfigureAwait(true);
        var row = await LastRowAsync(s).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await HoldRowAsync(other, s, row).ConfigureAwait(true);
        await using var db = Context();
        var move = Task.Run(() => new DocumentVersionMigrationStore(db) { RangeRepeatPauses = [TimeSpan.FromSeconds(1)] }
            .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None));
        await StandsBehindAsync(other, move).ConfigureAwait(true);
        const string thief = "UPDATE doc.Project SET ExternalSettingsJson = JSON_MODIFY(JSON_MODIFY(ExternalSettingsJson, '$.owner', 'other'), "
            + "'$.leaseUntil', CONVERT(varchar(30), DATEADD(MINUTE, 10, SYSUTCDATETIME()), 126)) WHERE Id = ";
        if (when == "before")
        {
            ExecuteSql(thief + s.Doc.ProjectId);
        }
        else if (when == "version")
        {
            // Under the same owner: only the version tells.
            ExecuteSql("UPDATE doc.Project SET ExternalSettingsJson = JSON_MODIFY(ExternalSettingsJson, '$.migratingTo', -1) WHERE Id = " + s.Doc.ProjectId);
        }
        else
        {
            await ShortenLeaseAsync(s).ConfigureAwait(true);
        }

        await AskCellAsync(other, s, row).ConfigureAwait(true);
        if (when == "pause")
        {
            await UntilLeaseIsWholeAsync(s).ConfigureAwait(true);
            ExecuteSql(thief + s.Doc.ProjectId);
            await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        }

        // In the other two cases the row is still held: the range has to stop before it comes to it again.
        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => move.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(true);
        Assert.Equal("ECR-DOC-4091", refused.ErrorCode);
        Assert.Equal(0, CountMovedCells(s));
        Assert.Equal(s.Doc.TemplateVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
        if (when != "version")
        {
            Assert.Contains("\"owner\":\"other\"", await ProjectJsonAsync(s).ConfigureAwait(true), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A range loses the deadlock at its very end, when it has written all it writes: the removed row is in the journal once and its month
    /// is in the marker once, the search index moves once.
    /// </summary>
    /// <remarks>
    /// The other connection holds the row of the project, the last thing a range asks for. It takes it while the range waits for its turn:
    /// before that the migration takes its lease on the same row.
    /// </remarks>
    [Theory]
    [InlineData("cells")]
    [InlineData("index")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task A_range_that_is_repeated_from_its_end_writes_everything_once(string kind)
    {
        var s = await ArrangeAsync(Target.DropsRow2).ConfigureAwait(true);
        await ProjectWindowAsync(s, open: true).ConfigureAwait(true);
        var target = Assert.Single(await TargetRowDefsAsync(s).ConfigureAwait(true));
        var plan = OnlyLabelsPlan(s, [target, target], 2) with { Rows = new Dictionary<int, int> { [s.Doc.RowDefIds[0]] = target } };
        await using var read = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await ResultRunAsync(
            read, s, await ResultVersionAsync(read).ConfigureAwait(true), DateTime.UtcNow.AddHours(-1), s.Doc.TableInstanceId, $"R2_{s.Tag}")
            .ConfigureAwait(true);
        ExecuteSql(string.Create(CultureInfo.InvariantCulture, $"INSERT doc.DocumentIndexValue (DocumentId, ColumnDefId, ValueString) VALUES ({s.Doc.DocumentId}, {s.Doc.ColumnDefIds[0]}, N'i1'), ({s.Doc.DocumentId}, {s.Doc.ColumnDefIds[1]}, N'i2')"));
        await BeginAsync(s, plan).ConfigureAwait(true);

        await using var gate = await OpenAsync().ConfigureAwait(true);
        await TakeTurnAsync(gate, kind, s.Doc.PeriodKey.Value).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        using var watch = new SqlDeadlockWatch("sp_getapplock");
        var log = new RangeLog();
        var stats = new List<MigrationRangeStat>();
        await using var db = Context();
        var store = new DocumentVersionMigrationStore(db, log) { RangeObserver = stats.Add, RangeRepeatPauses = ShortPauses };
        var move = Task.Run(() => store.MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None));
        await StandsBehindAsync(gate, move).ConfigureAwait(true);
        await RunAsync(other, $"BEGIN TRANSACTION; UPDATE doc.Project SET ExternalSettingsJson = ExternalSettingsJson WHERE Id = {s.Doc.ProjectId};").ConfigureAwait(true);
        await RunAsync(gate, "ROLLBACK").ConfigureAwait(true);
        await StandsBehindAsync(other, move).ConfigureAwait(true);
        await RunAsync(
            other,
            kind == "cells"
                ? $"UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND TableRowId IN ({s.Doc.RowIds[0]}, {s.Doc.RowIds[1]});"
                : $"UPDATE doc.DocumentIndexValue SET ValueString = ValueString WHERE DocumentId = {s.Doc.DocumentId};").ConfigureAwait(true);
        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        await move.ConfigureAwait(true);

        Assert.Single(watch.Victims);
        var repeated = Assert.Single(log.Lines, l => l.Contains("lost a deadlock", StringComparison.Ordinal));
        Assert.Contains($"({kind})", repeated, StringComparison.Ordinal);
        Assert.Single(stats, x => x.Kind == kind && x.Rows > 0);
        Assert.Equal(
            [$"{s.Doc.PeriodKey.Value}/{s.Doc.TableInstanceId}/{s.Doc.RowIds[1]}/R2_{s.Tag}/2/VersionMigration/0"],
            await RowJournalAsync(read, s.Doc.DocumentId).ConfigureAwait(true));
        var start = await store.ReadMigrationStartAsync(s.Doc.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(new CalculationTarget(s.Doc.DocumentId, s.Doc.PeriodKey), Assert.Single(start!.RemovedRowMonths));
        Assert.Equal(2, await ScalarAsync(
            "SELECT COUNT(*) FROM doc.DocumentIndexValue WHERE DocumentId = @doc AND ColumnDefId IN (SELECT Id FROM cfg.ColumnDef WHERE TableDefId = @td)",
            s, target: true).ConfigureAwait(true));
        Assert.Contains("\"wmIndexHi\"", await ProjectJsonAsync(s).ConfigureAwait(true), StringComparison.Ordinal);
        await CompleteMoveAsync(s, plan).ConfigureAwait(true);
        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
    }

    private EcrDbContext Context() => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private Task<int> LastRowAsync(Scenario s)
        => ScalarAsync("SELECT CAST(MAX(Id) AS int) FROM doc.TableRow WHERE PeriodKey = @pk AND TableInstanceId = @ti", s);

    /// <summary>The row that a range asks for after the cells.</summary>
    private static Task HoldRowAsync(SqlConnection other, Scenario s, int row)
        => RunAsync(other, string.Create(CultureInfo.InvariantCulture, $"BEGIN TRANSACTION; UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND Id = {row};"));

    /// <summary>A cell that the waiting range has moved: a deadlock. The row stays held for the next attempt.</summary>
    private static Task AskCellAsync(SqlConnection other, Scenario s, int row)
        => RunAsync(other, string.Create(CultureInfo.InvariantCulture, $"SAVE TRANSACTION beforeCell; UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND TableRowId = {row}; ROLLBACK TRANSACTION beforeCell;"));

    private async Task ShortenLeaseAsync(Scenario s)
    {
        await using var third = await OpenAsync().ConfigureAwait(false);
        await RunAsync(third, string.Create(CultureInfo.InvariantCulture, $"""
            UPDATE doc.Project
            SET    ExternalSettingsJson = JSON_MODIFY(ExternalSettingsJson, '$.leaseUntil', CONVERT(varchar(30), DATEADD(MINUTE, 1, SYSUTCDATETIME()), 126))
            WHERE  Id = {s.Doc.ProjectId};
            """)).ConfigureAwait(false);
    }

    private async Task UntilLeaseIsWholeAsync(Scenario s)
    {
        await using var db = Context();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await db.Database.SqlQuery<int>(
            $"""
             SELECT DATEDIFF(SECOND, SYSUTCDATETIME(), TRY_CAST(JSON_VALUE(ExternalSettingsJson, '$.leaseUntil') AS datetime2)) AS Value
             FROM doc.Project WHERE Id = {s.Doc.ProjectId}
             """).SingleAsync().ConfigureAwait(false) < 120)
        {
            Assert.True(DateTime.UtcNow < until, "The range did not take its lease anew.");
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private async Task CompleteMoveAsync(Scenario s, VersionMigrationPlan plan)
    {
        await using var db = Context();
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await new DocumentVersionMigrationStore(db)
            .CompleteAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, null, CancellationToken.None).ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }
}
