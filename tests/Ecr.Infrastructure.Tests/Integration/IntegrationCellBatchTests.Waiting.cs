// tests/Ecr.Infrastructure.Tests/Integration/IntegrationCellBatchTests.Waiting.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>
/// fx-held-back-values: a value of a source that an approved month holds back is in <c>ext.WaitingCellValue</c> with its cell, number and
/// month, and goes when it is written.
/// </summary>
public sealed partial class IntegrationCellBatchTests
{
    private static readonly WaitingValueSource Brings = new(WaitingValueOrigin.Collection, 7001, 7002);

    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Values_held_back_by_an_approved_month_wait_and_are_written_after_its_return()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            var written = await WriteFromSourceAsync(stand);
            Assert.Equal(0, written.Written!.Applied);

            // The shared value lives in the instance of January, the value of May in that of May, whatever month the source came from.
            var waits = await WaitingAsync(stand);
            Assert.Equal(["202601 11 ApprovedMonth", $"{OwnerPeriod} 12 ApprovedMonth"], waits.Select(Describe));
            Assert.All(waits, w => Assert.Equal((stand.Chain.DocumentId, 7001, 7002), (w.DocumentId, w.SourceEntityId, w.MapId)));
            Assert.All(waits, w => Assert.Equal([OwnerPeriod], Assert.Single(WaitingBlockers.Parse(w.BlockersJson)).Periods));
            Assert.All(waits, w => Assert.Equal(stand.Chain.SheetDefId, Assert.Single(WaitingBlockers.Parse(w.BlockersJson)).SheetDefId));
            Assert.Equal([true, false], waits.Select(w => Assert.Single(WaitingBlockers.Parse(w.BlockersJson)).Shared));

            // The same again changes nothing; a newer number replaces the older one.
            _ = await WriteFromSourceAsync(stand);
            Assert.Equal(waits.Select(Describe), (await WaitingAsync(stand)).Select(Describe));
            _ = await WriteFromSourceAsync(stand, add: 0.50m);
            Assert.Equal(["202601 11.5 ApprovedMonth", $"{OwnerPeriod} 12.5 ApprovedMonth"], (await WaitingAsync(stand)).Select(Describe));

            await ReturnAsync(stand);
            written = await WriteFromSourceAsync(stand, add: 0.50m);
            Assert.Equal(2, written.Written!.Applied);
            Assert.Empty(await WaitingAsync(stand));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>The sheet of the instance itself is approved: the call is refused as before, and each value waits.</summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Values_of_an_approved_month_wait_though_the_write_is_refused()
    {
        var arranged = await ArrangeAsync([Case.Open, Case.OpenSecond]);
        try
        {
            var stand = arranged.Stands[0];
            await ApproveAsync(stand, stand.Chain.PeriodKey.Value);

            var written = await WriteFromSourceAsync(stand);
            Assert.Equal("DocumentApproved", (written.Refusal as Ecr.Application.Errors.AccessDeniedException)?.Details?["reason"]);
            var month = stand.Chain.PeriodKey.Value;
            var waits = await WaitingAsync(stand);
            Assert.Equal([$"{month} 11 ApprovedMonth", $"{month} 12 ApprovedMonth"], waits.Select(Describe));
            Assert.All(waits, w => Assert.False(Assert.Single(WaitingBlockers.Parse(w.BlockersJson)).Shared));

            // Another document of the same batch is written and has nothing waiting.
            Assert.Equal(2, (await WriteFromSourceAsync(arranged.Stands[1])).Written!.Applied);
            Assert.Empty(await WaitingAsync(arranged.Stands[1]));

            await ReturnAsync(stand);
            Assert.Equal(2, (await WriteFromSourceAsync(stand)).Written!.Applied);
            Assert.Empty(await WaitingAsync(stand));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>May is approved after the write has read the states: the number is neither written nor lost.</summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Month_approved_between_the_plan_and_the_locks_makes_the_value_wait()
    {
        var arranged = await ArrangeAsync([Case.Routed]);
        try
        {
            var stand = arranged.Stands[0];
            var fired = 0;
            var written = await WriteFromSourceAsync(stand, beforeLocks: async () =>
            {
                if (Interlocked.Exchange(ref fired, 1) == 0)
                {
                    await ApproveAsync(stand, OwnerPeriod);
                }
            });

            Assert.Equal(1, fired);
            Assert.Equal(0, written.Written!.Applied);
            Assert.Equal(["202601 11 ApprovedMonth", $"{OwnerPeriod} 12 ApprovedMonth"], (await WaitingAsync(stand)).Select(Describe));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The other order: May is returned after the plan and before the value is saved as waiting. The job of the return may have run
    /// already with an older number, so this run writes the number itself.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Month_returned_between_the_plan_and_the_locks_gets_the_value()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            var fired = 0;
            var written = await WriteFromSourceAsync(stand, beforeLocks: async () =>
            {
                if (Interlocked.Exchange(ref fired, 1) == 0)
                {
                    await ReturnAsync(stand);
                }
            });

            Assert.Equal(1, fired);
            Assert.Equal(2, written.Written!.Applied);
            Assert.Empty(await WaitingAsync(stand));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// A run settles a cell, and before it removes the line another run finds the very same number waiting again: the month was approved
    /// once more. The line stays: nothing else tells that the number waits.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Line_seen_again_by_another_run_is_not_removed_by_an_older_one()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            _ = await WriteFromSourceAsync(stand);
            var waits = (await WaitingAsync(stand)).Select(Describe).ToList();
            Assert.Equal(2, waits.Count);
            await ReturnAsync(stand);

            var fired = 0;
            var written = await WriteFromSourceAsync(stand, add: -5m, beforeRelease: async () =>
            {
                if (Interlocked.Exchange(ref fired, 1) == 0)
                {
                    await ExecuteAsync(
                        $"UPDATE wf.ApprovalState SET Status = {(byte)DocumentStatus.Approved} WHERE DocumentId = {stand.Chain.DocumentId}");
                    _ = await WriteFromSourceAsync(stand);
                }
            });

            Assert.Equal(1, fired);
            Assert.Equal(2, written.Written!.Applied);
            Assert.Equal(waits, (await WaitingAsync(stand)).Select(Describe));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The states change at every attempt, and the last one finds a month that has just been returned: the cells are neither written nor
    /// waiting, so they are named as a conflict and the job of the source comes again. One cell: every instance has a transaction of its own.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Cells_neither_written_nor_waiting_after_the_last_attempt_are_a_conflict()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            var approved = true;
            var written = await WriteFromSourceAsync(stand, onlyMonth: true, beforeLocks: async () =>
            {
                approved = !approved;
                var status = approved ? DocumentStatus.Approved : DocumentStatus.Draft;
                await ExecuteAsync($"UPDATE wf.ApprovalState SET Status = {(byte)status} WHERE DocumentId = {stand.Chain.DocumentId}");
            });

            Assert.Equal(0, written.Written!.Applied);
            Assert.Single(written.Written.WriteConflicts ?? []);
            Assert.Empty(await WaitingAsync(stand));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>The month was returned and closed before the number came: the value goes on waiting, with the new reason.</summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Value_not_written_for_another_reason_goes_on_waiting_with_that_reason()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            _ = await WriteFromSourceAsync(stand);
            await ReturnAsync(stand);
            await ExecuteAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {stand.Chain.ProjectId} AND PeriodKey = {OwnerPeriod}");

            Assert.Equal(1, (await WriteFromSourceAsync(stand, add: 1m)).Written!.Applied);
            Assert.Equal([$"{OwnerPeriod} 13 PeriodClosed"], (await WaitingAsync(stand)).Select(Describe));

            // Seen again with nothing new: the line still grows younger than the runs that began before.
            var before = Assert.Single(await WaitingAsync(stand)).RowVersion;
            _ = await WriteFromSourceAsync(stand, add: 1m);
            var after = Assert.Single(await WaitingAsync(stand)).RowVersion;
            Assert.True(after.AsSpan().SequenceCompareTo(before) > 0);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The nightly check: what an approved month still blocks waits; what nothing blocks is asked for again as after a return, and
    /// stays until its source has written it; what has no mapping any more goes.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Nightly_check_asks_again_for_what_nothing_blocks_and_removes_what_has_no_mapping()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];

            // The mapping 7002 does not exist: the values of the collection go. A permit is not a mapping of a source.
            _ = await WriteFromSourceAsync(stand);
            await ExecuteAsync(
                "INSERT INTO ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason, "
                + "BlockersJson, BlockersHash, SourceEntityId, MapId, Since, LastSeenAt) "
                + "SELECT PeriodKey, TableInstanceId, RowKey, ColumnDefId, 4, DocumentId, TableDefId, N'7', Reason, BlockersJson, BlockersHash, NULL, 1, Since, LastSeenAt "
                + $"FROM ext.WaitingCellValue WHERE DocumentId = {stand.Chain.DocumentId} AND PeriodKey = {OwnerPeriod}");

            var scheduler = Substitute.For<IMaterializationScheduler>();
            await SweepAsync(scheduler);
            Assert.Equal([$"{OwnerPeriod} 7 ApprovedMonth"], (await WaitingAsync(stand)).Select(Describe));
            await scheduler.DidNotReceive().EnqueueAfterSheetReturnAsync(
                stand.Chain.DocumentId, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());

            await ReturnAsync(stand);
            await SweepAsync(scheduler);
            Assert.Equal([$"{OwnerPeriod} 7 ApprovedMonth"], (await WaitingAsync(stand)).Select(Describe));
            await scheduler.Received(1).EnqueueAfterSheetReturnAsync(
                stand.Chain.DocumentId, stand.Chain.SheetDefId, OwnerPeriod, Arg.Any<CancellationToken>());
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The nightly check ends a decision to leave the approved value when the value is another now, or when no month holds it back and it has
    /// not come two days after the reopening; until then the decision stays.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Nightly_check_ends_decisions_that_are_over()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            _ = await WriteFromSourceAsync(stand);
            // The mapping 7002 does not exist: a line of a permit instead, which is not a mapping of a source.
            await ExecuteAsync(
                $"DELETE FROM ext.WaitingCellValue WHERE DocumentId = {stand.Chain.DocumentId} AND PeriodKey <> {OwnerPeriod}; "
                + $"UPDATE ext.WaitingCellValue SET Origin = 4, SourceEntityId = NULL WHERE DocumentId = {stand.Chain.DocumentId}");
            var scheduler = Substitute.For<IMaterializationScheduler>();

            async Task<bool> LeftAfterNightAsync()
            {
                await SweepAsync(scheduler);
                return Assert.Single(await WaitingAsync(stand)).LeftAt is not null;
            }

            await DecideAsync(stand, "N'another'");
            Assert.False(await LeftAfterNightAsync());

            await DecideAsync(stand, InCell);
            Assert.True(await LeftAfterNightAsync());
            await ReturnAsync(stand);
            await ReopenedAsync(stand, days: 1);
            Assert.True(await LeftAfterNightAsync());
            await ReopenedAsync(stand, days: 3);
            Assert.False(await LeftAfterNightAsync());
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The months of the blockers are stored in the transaction of the value: rolled back with it, waited for by the nightly check, and removed
    /// by it when no value names them.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Months_of_the_blockers_live_as_long_as_the_values_that_name_them()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            _ = await WriteFromSourceAsync(stand);
            var line = (await WaitingAsync(stand)).First(w => w.PeriodKey == OwnerPeriod);
            var month = Assert.Single(await SetAsync(line.BlockersHash));
            Assert.Equal((stand.Chain.SheetDefId, 0L), (month.SheetDefId, month.CopyKey));
            Assert.Equal([month.PeriodKey], Assert.Single(WaitingBlockers.Parse(line.BlockersJson)).Periods);

            await ExecuteAsync($"DELETE FROM ext.WaitingCellValue WHERE BlockersHash = {Hex(line.BlockersHash)}");
            await ForgetAsync();
            Assert.Empty(await SetAsync(line.BlockersHash));

            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                await using (var undone = await db.Database.BeginTransactionAsync())
                {
                    await SaveAsync(db);
                    await undone.RollbackAsync();
                }

                Assert.Empty(await SetAsync(line.BlockersHash));

                await using var transaction = await db.Database.BeginTransactionAsync();
                await SaveAsync(db);
                var night = ForgetAsync();
                Assert.NotSame(night, await Task.WhenAny(night, Task.Delay(TimeSpan.FromSeconds(1))));
                await transaction.CommitAsync();
                await night;
            }

            Assert.Single(await SetAsync(line.BlockersHash));

            Task SaveAsync(EcrDbContext db)
                => new WaitingValueStore(db).SaveAsync(
                    WaitingValuePlan.Of(
                        [],
                        new WaitingValueWrite(
                            line.DocumentId, line.TableDefId, line.TableInstanceId, line.PeriodKey, WaitingValueOrigin.Collection,
                            [
                                new WaitingCellOutcome(
                                    new WaitingCellAddress(line.RowKey, line.ColumnDefId), WaitingCellResult.Held, line.Reason, line.Value,
                                    WaitingBlockers.Parse(line.BlockersJson), line.SourceEntityId, line.MapId),
                            ]),
                        DateTime.UtcNow),
                    CancellationToken.None);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }

        static string Hex(byte[] hash) => "0x" + Convert.ToHexString(hash);

        async Task ForgetAsync()
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            _ = await db.Database.ExecuteSqlRawAsync(WaitingValueStore.ForgetSetsSql);
        }

        async Task<List<WaitingBlockerMonth>> SetAsync(byte[] hash)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            return await db.WaitingBlockerMonths.AsNoTracking().Where(k => k.BlockersHash == hash).ToListAsync();
        }
    }

    /// <summary>What stands in the cell of the waiting value <c>w</c>, a number.</summary>
    private const string InCell = """
        (SELECT CAST(v.ValueNumeric AS nvarchar(60))
           FROM doc.TableRow AS r JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.IsEmpty = 0
          WHERE r.PeriodKey = w.PeriodKey AND r.TableInstanceId = w.TableInstanceId AND r.RowKey = w.RowKey AND r.IsDeleted = 0
            AND v.ColumnDefId = w.ColumnDefId)
        """;

    private Task DecideAsync(Stand stand, string approved)
        => ExecuteAsync(
            $"UPDATE w SET LeftAt = SYSUTCDATETIME(), LeftByUserId = 1, LeftApproved = {approved} "
            + $"FROM ext.WaitingCellValue AS w WHERE w.DocumentId = {stand.Chain.DocumentId}");

    private Task ReopenedAsync(Stand stand, int days)
        => ExecuteAsync(
            $"UPDATE wf.ApprovalState SET ReopenedAt = DATEADD(DAY, -{days}, SYSUTCDATETIME()), ReopenedByUserId = 1, ReopenReason = N'test' "
            + $"WHERE DocumentId = {stand.Chain.DocumentId}");

    private async Task SweepAsync(IMaterializationScheduler scheduler)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        _ = await new WaitingValueSweep(db, scheduler, new SystemClock(), NullLogger<WaitingValueSweep>.Instance).RunAsync(CancellationToken.None);
    }

    /// <summary>With nothing waiting, the record of waiting values costs no command.</summary>
    [Fact]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Nothing_waiting_adds_no_command()
    {
        var arranged = await ArrangeAsync([Case.Open]);
        try
        {
            var stand = arranged.Stands[0];
            var commands = new List<string>();
            var written = await WriteFromSourceAsync(stand, commands: commands);

            Assert.Equal(2, written.Written!.Applied);
            Assert.NotEmpty(commands);
            var about = commands.Where(c => c.Contains("WaitingCellValue", StringComparison.Ordinal)).ToList();
            Assert.Contains("[TableInstance]", Assert.Single(about), StringComparison.Ordinal);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    private async Task<IntegrationBatchOutcome> WriteFromSourceAsync(
        Stand stand, decimal add = 0m, Func<Task>? beforeLocks = null, List<string>? commands = null, Func<Task>? beforeRelease = null,
        bool onlyMonth = false)
    {
        await using var provider = BuildProvider(beforeLocks: beforeLocks, beforeRelease: beforeRelease);
        await using var scope = provider.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
        var flag = new System.Runtime.CompilerServices.StrongBox<bool>(true);
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (commands is not null && ReferenceEquals(Measuring.Value, flag))
            {
                lock (commands)
                {
                    commands.Add(command.CommandText);
                }
            }

            return false;
        });
        var brings = Brings with { Mark = await scope.ServiceProvider.GetRequiredService<WaitingValueRecorder>().BeginAsync(CancellationToken.None) };
        Measuring.Value = flag;
        try
        {
            return Assert.Single(await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                [new IntegrationInstanceWrite(
                    stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey,
                    [.. Cells(stand).Skip(onlyMonth ? 1 : 0).Select(c => c with { Value = c.Value + add, Waiting = brings })])],
                CancellationToken.None));
        }
        finally
        {
            Measuring.Value = null;
        }
    }

    /// <summary>The store of waiting values with a step before it removes settled ones.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from this type at run time, so it can't be sealed.
    private class HookedWaitingStore : System.Reflection.DispatchProxy
#pragma warning restore CA1852
    {
        private IWaitingValueStore _inner = null!;
        private Func<Task> _before = null!;

        public static IWaitingValueStore Over(IWaitingValueStore inner, Func<Task> before)
        {
            var proxy = Create<IWaitingValueStore, HookedWaitingStore>();
            var hook = (HookedWaitingStore)(object)proxy;
            hook._inner = inner;
            hook._before = before;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IWaitingValueStore.ReleaseAsync))
            {
                Task.Run(_before).GetAwaiter().GetResult();
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    private async Task ApproveAsync(Stand stand, int period)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, period);
        state.Submit(userId: 1, Now);
        state.Approve(userId: 1, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private Task ReturnAsync(Stand stand)
        => ExecuteAsync($"UPDATE wf.ApprovalState SET Status = {(byte)DocumentStatus.Draft} WHERE DocumentId = {stand.Chain.DocumentId}");

    private async Task<List<WaitingCellValue>> WaitingAsync(Stand stand)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.WaitingCellValues.AsNoTracking()
            .Where(w => w.DocumentId == stand.Chain.DocumentId)
            .OrderBy(w => w.PeriodKey).ThenBy(w => w.ColumnDefId)
            .ToListAsync();
    }

    private static string Describe(WaitingCellValue value) => $"{value.PeriodKey} {value.Value} {value.Reason}";
}
