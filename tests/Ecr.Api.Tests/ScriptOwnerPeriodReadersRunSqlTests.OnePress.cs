using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Is one press of the whole year enough when results of scripts read results of other months? Expected: yes. After the press and the passes
/// it queued, every number is what a second press gives.
/// </summary>
/// <remarks>
/// By reading: the first month of a chain is calculated before the last one, so it gets one more pass after the press; that pass
/// (<c>ForeignOwnerPass</c>) wakes no further readers of results. These tests decide whether a number stays old because of it.
/// They repair nothing and use the real job, engine and store; only the queue is a list, worked off in the order of the months.
/// All methodologies are bound to one table, so each of them runs in every month the table has, as in a real template.
/// The press runs as without the database queue: one chain of months inside one job.
/// </remarks>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>Month <paramref name="Month"/> shows the result of month <paramref name="Reads"/> times <paramref name="Factor"/>.</summary>
    private sealed record Link(int Month, int Reads, int Factor);

    /// <summary>Control: January reads December.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public Task One_press_settles_a_result_that_reads_a_later_month()
        => OnePressIsEnoughAsync(
            [new Link(Month: 1, Reads: 12, Factor: 3)],
            before: "M12=20, M01=60",
            after: "M12=60, M01=180");

    /// <summary>January reads December, February reads January: the second link goes forward, its pass comes after January's.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public Task One_press_settles_two_links_when_the_second_goes_forward()
        => OnePressIsEnoughAsync(
            [new Link(Month: 1, Reads: 12, Factor: 3), new Link(Month: 2, Reads: 1, Factor: 5)],
            before: "M12=20, M01=60, M02=300",
            after: "M12=60, M01=180, M02=900");

    /// <summary>
    /// February reads December, January reads February: both links go back, January's pass comes before February's. The order of the
    /// passes cannot help here as it may in the test above.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public Task One_press_settles_two_links_when_both_go_back()
        => OnePressIsEnoughAsync(
            [new Link(Month: 2, Reads: 12, Factor: 3), new Link(Month: 1, Reads: 2, Factor: 5)],
            before: "M12=20, M02=60, M01=300",
            after: "M12=60, M02=180, M01=900");

    private async Task OnePressIsEnoughAsync(Link[] links, string before, string after)
    {
        var world = await ArrangeLinksAsync(links);
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();

        // The start is settled on purpose with more presses than links: the test is about the press after the edit.
        await SetInputAsync(world, month: 12, 10m);
        for (var press = 0; press < 4; press++)
        {
            await PressAsync(world, harness);
        }

        Assert.Equal(before, await LinkValuesAsync(world, links));

        await SetInputAsync(world, month: 12, 30m);
        await PressAsync(world, harness);
        var first = await LinkValuesAsync(world, links);
        await PressAsync(world, harness);
        var second = await LinkValuesAsync(world, links);

        // The second press first: if it is wrong, the arrangement is wrong (or two presses are not enough either).
        Assert.Equal("second press: " + after, "second press: " + second);
        Assert.Equal("first press: " + after, "first press: " + first);
    }

    /// <summary>One press of the whole year and everything it queued.</summary>
    private static async Task PressAsync(World world, Harness harness)
    {
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        Assert.Empty(harness.Passes);
    }

    /// <summary>The numbers a person sees: each result in the month that owns its column.</summary>
    private static async Task<string> LinkValuesAsync(World world, Link[] links)
    {
        await using var db = world.Builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Now));
        var shown = new List<string>();
        foreach (var month in links.Select(l => l.Month).Prepend(12))
        {
            var output = Output(month);
            var rows = (await store.ReadCurrentAsync(world.Doc.DocumentId, Period(month), default))
                .Where(r => r.OutputCode == output && r.TableInstanceId == world.Instances[month])
                .Select(r => r.Value.ToString("0.####", CultureInfo.InvariantCulture))
                .ToList();
            shown.Add(output + "=" + (rows.Count == 1 ? rows[0] : $"({rows.Count} results)"));
        }

        return string.Join(", ", shown);
    }

    private static string Output(int month) => "M" + month.ToString("00", CultureInfo.InvariantCulture);

    /// <summary>
    /// January, February and December of one document; the table has an input and a result column for every month. December's result is
    /// its input times two; every link is a methodology of its own, bound to the result column of its month.
    /// </summary>
    private async Task<World> ArrangeLinksAsync(Link[] links)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 0);
        var instances = new Dictionary<int, long> { [1] = doc.TableInstanceId };
        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0] };
        foreach (var month in new[] { 2, 12 })
        {
            var other = await builder.AddPeriodInstanceAsync(doc, Key(month));
            instances[month] = other.TableInstanceId;
            rows[month] = other.RowIds[0];
        }

        await using var db = builder.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var tableCode = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var inputs = new Dictionary<int, ColumnDef>();
        var results = new Dictionary<int, ColumnDef>();
        for (var m = 1; m <= 12; m++)
        {
            inputs[m] = new ColumnDef(doc.TableDefId, EcrCode.Create(Code("IN", m)), Name("IN"), 10 + m, CellDataType.Decimal);
            inputs[m].SetMonth(true, (byte)m);
            results[m] = new ColumnDef(doc.TableDefId, EcrCode.Create(Code("X", m)), Name("X"), 30 + m, CellDataType.Calculated);
            results[m].SetMonth(true, (byte)m);
        }

        db.ColumnDefs.AddRange(inputs.Values);
        db.ColumnDefs.AddRange(results.Values);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var methodologies = new Dictionary<int, int>();
        async Task PublishMonthAsync(int month, string expression, string field, bool otherMonths)
        {
            var published = await PublishAsync(
                builder, doc, unitId, Output(month) + tag, $"rows from {tableCode};\noutput {Output(month)}: kg = {expression};",
                Output(month), results[month].Id);
            methodologies[month] = published.MethodologyId;

            // What publication records about the fields; without it a script counts as "reads anything".
            db.MethodologyReadFields.Add(new MethodologyReadField(
                published.VersionId, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(published.VersionId, field, otherMonths));
        }

        await PublishMonthAsync(12, "row.IN[12] * 2", "IN", otherMonths: true);
        foreach (var link in links)
        {
            await PublishMonthAsync(link.Month, $"row.X[{link.Reads}] * {link.Factor}", "X", otherMonths: true);
            db.MethodologyDependencies.Add(new MethodologyDependency(methodologies[link.Month], methodologies[link.Reads]));
        }

        await db.SaveChangesAsync();
        return new World(builder, doc, instances, rows, inputs.ToDictionary(p => p.Key, p => p.Value.Id), tableCode);
    }
}
