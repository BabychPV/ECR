using System.Data.Common;
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The month in the switch transaction, where the formulas are written too (#1431): sheets first, then the period - read and
/// held once - and no sheet is waited for afterwards.
/// </summary>
public sealed partial class RecalculationMonthLockedMidRunSqlTests
{
    /// <summary>Only the measured press is traced (the counter sees the whole process).</summary>
    private static readonly AsyncLocal<bool> Tracing = new();

    /// <summary>
    /// The switch waits for a sheet that only the formula write takes (no methodology, so nothing to guard). Meanwhile the
    /// period is free: closing it does not wait for the sheet. The month then keeps the number it was closed with, the run is
    /// refused with the document and the month in the reason, and the repeat ends without the month.
    /// </summary>
    /// <param name="budget">Step budget or <see cref="Quartz"/>.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(600_000)]
    [InlineData(Quartz)]
    public async Task Month_can_be_closed_while_the_switch_waits_for_a_formula_sheet_and_keeps_its_number(int budget)
    {
        var world = await ArrangeAsync(methodologies: false);
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await PressAsync(provider, world, budget, Hook.None);
        Assert.Equal(Target * 3m, await FormulaAsync(world, Target));
        await EditInputAsync(world, Target, 1000m);
        await EditInputAsync(world, Target + 1, 1000m);

        Task<decimal?>? closing = null;
        var tries = new List<int>();
        var hook = new Hook(At(budget, afterFormulas: true), async () =>
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = Task.Run(() => CloseWhileTheSheetIsHeldAsync(world, held, tries));
            await Task.WhenAny(held.Task, closing);
        });
        var outcome = await PressAsync(provider, world, budget, hook);
        Assert.NotNull(closing);
        var atClosing = await closing;

        output.WriteLine($"budget {budget}: {outcome}; period while waiting: {string.Join(", ", tries)}; "
            + $"cell at closing {atClosing}, end {await FormulaAsync(world, Target)}");
        Assert.Equal([0], tries);
        Assert.Equal(Target * 3m, atClosing);
        Assert.Equal(atClosing, await FormulaAsync(world, Target));
        AssertRefused(world, outcome);

        Assert.StartsWith("done", await PressAsync(provider, world, budget, Hook.None), StringComparison.Ordinal);
        Assert.Equal(atClosing, await FormulaAsync(world, Target));
        Assert.Equal(3000m, await FormulaAsync(world, Target + 1));
    }

    /// <summary>
    /// The order in the switch transaction of one month, read from its commands: at most the first sheet is waited for, the
    /// period is held exactly once and after that wait, and before the first formula cell is written.
    /// </summary>
    /// <param name="methodologies">With methodologies (the switch guards their sheet) or formulas only.</param>
    /// <param name="copy">The month's sheet has a copy: its formulas are a second pass with a sheet lock of its own.</param>
    /// <param name="budget">Step budget or <see cref="Quartz"/>.</param>
    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(true, false, Quartz)]
    [InlineData(false, false, 0)]
    [InlineData(false, false, Quartz)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, Quartz)]
    public async Task Switch_takes_the_sheets_then_holds_the_month_once(bool methodologies, bool copy, int budget)
    {
        var world = await ArrangeAsync(methodologies);
        if (copy)
        {
            await AddSheetCopyAsync(world);
        }

        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var sheets = SheetEditGate.ResourceOf(world.Doc.DocumentId, world.Doc.SheetDefId, Period(Target));
        var trace = new List<(DbTransaction Transaction, string Step)>();
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Tracing.Value && command.Transaction is { } transaction && StepOf(command, sheets) is { } step)
            {
                trace.Add((transaction, step));
            }

            return false;
        }))
        {
            Tracing.Value = true;
            try
            {
                Assert.StartsWith("done", await PressAsync(provider, world, budget, Hook.None), StringComparison.Ordinal);
            }
            finally
            {
                Tracing.Value = false;
            }
        }

        // The month's own transaction: the one that takes its sheet and writes cells.
        var steps = trace
            .GroupBy(t => t.Transaction, t => t.Step)
            .Select(g => g.ToList())
            .Where(g => g.Contains("write") && g.Exists(s => s.StartsWith("sheet", StringComparison.Ordinal)))
            .ToList();
        output.WriteLine(string.Join(" | ", steps.Select(g => string.Join(", ", g))));

        var month = Assert.Single(steps);
        Assert.Equal("sheet, waits", month[0]);
        Assert.DoesNotContain("sheet, waits", month.Skip(1));
        Assert.Single(month, "period held");
        Assert.True(month.IndexOf("period held") < month.IndexOf("write"), "written before the period was held");
        Assert.Equal(copy ? 2 : 1, month.Count(s => s == "write"));
        Assert.Equal(Target * 3m, await FormulaAsync(world, Target));
    }

    /// <summary>What a command does to the month: a sheet lock (with a wait or without), the held period read, a cell write.</summary>
    private static string? StepOf(DbCommand command, string sheets)
    {
        var text = command.CommandText;
        if (text.Contains("sp_getapplock", StringComparison.Ordinal))
        {
            return command.Parameters.Contains("@Resource")
                   && command.Parameters["@Resource"].Value is string resource
                   && (resource == sheets || resource.StartsWith(sheets + ":c", StringComparison.Ordinal))
                ? (int)command.Parameters["@LockTimeout"].Value! > 0 ? "sheet, waits" : "sheet, no wait"
                : null;
        }

        if (text.Contains("doc.Period WITH (REPEATABLEREAD", StringComparison.Ordinal))
        {
            return "period held";
        }

        return text.Contains("MERGE doc.CellValue", StringComparison.Ordinal) ? "write" : null;
    }

    /// <summary>
    /// A month without a row in the calendar: a run that names it calculates nothing, but it still switches, so a project
    /// that started archiving refuses it as well. Without archiving such a month is no reason to refuse.
    /// </summary>
    /// <param name="allowClosed">The writer may write a closed month; an archived one never.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Archiving_refuses_a_month_without_a_period_row_too(bool allowClosed)
    {
        const int Missing = 13;
        var world = await ArrangeAsync(methodologies: false);
        await using var db = world.Builder.CreateContext();
        var store = new PeriodStore(db, new TestClock(Now));
        Assert.False(await db.Periods.AnyAsync(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == Period(Missing)));

        Assert.Equal(
            RecalculationWriteDenial.None,
            await store.HoldForRecalculationAsync(world.Doc.DocumentId, Period(Missing), allowClosed, CancellationToken.None));

        await ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture, $"UPDATE doc.Project SET IsArchiving = 1 WHERE Id = {world.Doc.ProjectId}"));
        Assert.Equal(
            RecalculationWriteDenial.ProjectArchived,
            await store.HoldForRecalculationAsync(world.Doc.DocumentId, Period(Missing), allowClosed, CancellationToken.None));
    }

    /// <summary>A copy of the month's sheet: its own table instance, rows and input, no methodology.</summary>
    private static async Task AddSheetCopyAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var original = await db.DocumentSheets
            .SingleOrDefaultAsync(s => s.DocumentId == world.Doc.DocumentId && s.SheetDefId == world.Doc.SheetDefId && s.CopyOfId == null);
        if (original is null)
        {
            original = new DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
        }

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(Key(Target), instance, world.Doc.DocumentId, world.Doc.TableDefId, Now, copy.Id));
        db.TableRows.Add(new TableRow(Key(Target), row, instance, RowKey.Create("COPY1"), 1, Now));
        await db.SaveChangesAsync();

        var input = await db.Set<ColumnDef>()
            .Where(c => c.TableDefId == world.Doc.TableDefId && c.Code == Code("IN", Target))
            .Select(c => c.Id)
            .SingleAsync();
        db.CellValues.Add(new CellValue(
            new CellAddress(Key(Target), row, input), world.Doc.TableDefId, new CellValueData { ValueNumeric = 7m }));
        await db.SaveChangesAsync();
    }
}
