using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the opening of a month costs.</summary>
public sealed partial class OpenMonthOfPermitRowsTests
{
    private static readonly AsyncLocal<bool> Counted = new();

    /// <summary>
    /// The number of commands does not depend on the rows of the permit (rows are inserted 42 at a time, so those are counted apart), and
    /// February of a year sheet, whose rows are there already, costs no more than a month that gets them from the permit.
    /// </summary>
    [Fact]
    public async Task The_opening_of_February_has_as_many_commands_for_one_row_as_for_200()
    {
        var seen = new Dictionary<(bool Year, int Rows, int Period), CommandTallySnapshot>();
        foreach (var (year, rows) in new[] { (true, 1), (true, 200), (false, 1), (false, 200) })
        {
            var s = await ArrangeAsync(year, permitRows: rows);
            await using var _ = s.H;
            try
            {
                using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
                await OpenAsync(app, s, 202603);
                foreach (var period in new[] { January, February })
                {
                    try
                    {
                        seen[(year, rows, period)] = await MeasureAsync(app, s, period);
                        Assert.Equal(rows, (await RowsAsync(s, period)).Count);
                    }
                    finally
                    {
                        output.WriteLine($"year {year}, rows {rows}, {period}: {(seen.TryGetValue((year, rows, period), out var x) ? x.Total : -1)}");
                    }
                }
            }
            finally
            {
                await ResetAsync(s);
            }
        }

        output.WriteLine($"February, 1 row: {seen[(true, 1, February)].Format()}\nFebruary, 200 rows: {seen[(true, 200, February)].Format()}");
        output.WriteLine($"January, 1 row: {seen[(true, 1, January)].Format()}");
        Assert.Equal(WithoutRowInserts(true, 1, February), WithoutRowInserts(true, 200, February));
        Assert.True(
            WithoutRowInserts(true, 1, February) <= WithoutRowInserts(true, 1, January) + AnchorReads,
            $"February: {seen[(true, 1, February)].Format()}\nJanuary: {seen[(true, 1, January)].Format()}");

        int WithoutRowInserts(bool year, int rows, int period)
        {
            var tally = seen[(year, rows, period)];
            return tally.Total - tally["MERGE doc.TableRow"];
        }
    }

    /// <summary>What only a later month of a year sheet asks: the table and the rows of January.</summary>
    private const int AnchorReads = 4;

    private static async Task<CommandTallySnapshot> MeasureAsync(EcrApiFactory app, Scenario s, int period)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRowStore>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Counted.Value);
        counter.Tally.Reset();
        Counted.Value = true;
        try
        {
            await store.EnsureTableInstancesAsync(s.DocumentId, new PeriodKey(period), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{period} did not open after {counter.Tally.Snapshot().Format()}", ex);
        }
        finally
        {
            Counted.Value = false;
        }

        counter.AssertObserved();
        return counter.Tally.Snapshot();
    }
}
