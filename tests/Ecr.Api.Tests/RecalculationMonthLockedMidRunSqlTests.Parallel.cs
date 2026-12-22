using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Closing, reopening and approving against a running recalculation; and what a mixed month shows.</summary>
public sealed partial class RecalculationMonthLockedMidRunSqlTests
{
    /// <summary>
    /// 20 rounds: a year press runs while its month is closed and reopened (all periods of the project taken for update first,
    /// as <c>PeriodStateJob</c>) and its sheet approved and returned (document, header, sheet exclusively - as the approval).
    /// No deadlock and no lock timeout; a number read under the closing or the approval is there while it lasts.
    /// </summary>
    [Fact]
    public async Task Closing_reopening_and_approving_in_parallel_do_not_deadlock_with_the_recalculation()
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var outcomes = new List<string>();
        int closings = 0, approvals = 0;
        for (var round = 0; round < 20; round++)
        {
            await EditInputAsync(world, Target, 100m + round);
            using var stop = new CancellationTokenSource();
            var closing = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var closed = await LockedAsync(world, approve: false, PeriodState.Closed, null);
                    await Task.Delay(Random.Shared.Next(5, 40));
                    Assert.Equal(closed, await LockedAsync(world, approve: false, PeriodState.Open, null));
                    closings++;
                    await Task.Delay(Random.Shared.Next(5, 60));
                }
            });
            var approving = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var approved = await LockedAsync(world, approve: true, null, DocumentStatus.Approved);
                    await Task.Delay(Random.Shared.Next(5, 40));
                    Assert.Equal(approved, await LockedAsync(world, approve: true, null, DocumentStatus.Draft));
                    approvals++;
                    await Task.Delay(Random.Shared.Next(5, 60));
                }
            });
            outcomes.Add(await PressAsync(provider, world, round % 2 == 0 ? 0 : 600_000, new Hook((_, _) => false, () => Task.CompletedTask)));
            await stop.CancelAsync();
            await Task.WhenAll(closing, approving);
        }

        output.WriteLine($"{closings} closings, {approvals} approvals; " + string.Join("; ", outcomes.GroupBy(o => o).Select(g => $"{g.Count()} x {g.Key}")));
        Assert.True(closings >= 20 && approvals >= 20, "the disturbance did not run");
    }

    /// <summary>
    /// The mix left when a month is approved between the formula write and the switch (a new formula next to old results): what
    /// the document shows after the refused run, and after the job's repeat that skips the approved sheet.
    /// </summary>
    [Fact]
    public async Task Approved_month_with_a_new_formula_and_old_results_shows_out_of_date()
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var clock = (TestClock)provider.GetRequiredService<Ecr.Domain.Abstractions.IClock>();
        await PressAsync(provider, world, 0, new Hook((_, _) => false, () => Task.CompletedTask));

        clock.Advance(TimeSpan.FromMinutes(10));
        await EditInputAsync(world, Target, 1000m);
        await ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit) SELECT '{clock.UtcNow:yyyy-MM-ddTHH:mm:ss}', {Period(Target)}, {world.Doc.DocumentId}, {world.Rows[Target][0]}, N'R1', Id, N'2', N'1000', 1, N'UserEdit', 0 FROM cfg.ColumnDef WHERE TableDefId = {world.Doc.TableDefId} AND Code = N'{Code("IN", Target)}'"));
        clock.Advance(TimeSpan.FromMinutes(10));
        var refused = await PressAsync(provider, world, 0, new Hook((step, done) => step == Target && done, () => ApproveAsync(world)));
        var afterRefusal = await StaleAsync(provider, world);
        clock.Advance(TimeSpan.FromMinutes(10));
        var repeated = await PressAsync(provider, world, 0, new Hook((_, _) => false, () => Task.CompletedTask));
        var afterRepeat = await StaleAsync(provider, world);
        output.WriteLine($"{refused}: stale {afterRefusal}; repeat {repeated}: stale {afterRepeat}; formula {await FormulaAsync(world, Target)}, results {await ResultAsync(world, Target)}");

        Assert.True(afterRefusal, "after the refused run");
        Assert.True(afterRepeat, "after the repeat");
    }

    private static async Task<bool> StaleAsync(ServiceProvider provider, World world)
    {
        await using var scope = provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IMethodologyStore>()
            .GetCalculationFreshnessAsync(world.Doc.DocumentId, Period(Target), null, CancellationToken.None)).IsStale;
    }

    /// <summary>One closing/reopening or approval/return in its own transaction; the formula cell read under its locks.</summary>
    private static async Task<decimal?> LockedAsync(World world, bool approve, PeriodState? state, DocumentStatus? status)
    {
        await using var db = world.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        int project = world.Doc.ProjectId, period = Period(Target), sheet = world.Doc.SheetDefId;
        var document = world.Doc.DocumentId;
        if (approve)
        {
            var gate = new SheetEditGate(db);
            await gate.EnterStructureAsync(document, exclusive: false, CancellationToken.None);
            await gate.EnterHeaderAsync(document, exclusive: false, CancellationToken.None);
            await gate.EnterSubmitAsync(document, sheet, Key(Target), CancellationToken.None);
            var value = (byte)status!.Value;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE wf.ApprovalState SET Status = {value} WHERE DocumentId = {document} AND SheetDefId = {sheet} AND PeriodKey = {period};
                IF @@ROWCOUNT = 0 INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status) VALUES ({document}, {sheet}, {period}, {value});
                """);
        }
        else
        {
            var value = (byte)state!.Value;
            _ = await db.Periods.FromSql($"SELECT * FROM doc.Period WITH (UPDLOCK, ROWLOCK) WHERE ProjectId = {project}").AsNoTracking().ToListAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Period SET State = {value} WHERE ProjectId = {project} AND PeriodKey = {period}");
        }

        int column = world.Formulas[Target];
        var row = world.Rows[Target][0];
        var cell = await db.Database
            .SqlQuery<decimal?>($"SELECT ValueNumeric AS Value FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = {row} AND ColumnDefId = {column}")
            .SingleOrDefaultAsync();
        await transaction.CommitAsync();
        return cell;
    }
}
