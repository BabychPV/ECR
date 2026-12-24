using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>AC-P: SQL statements of a dispatcher cycle with the real handlers (every command of SqlClient is counted).</summary>
public sealed partial class RecalcOutboxRealHandlersTests
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>
    /// AC-P with the real handlers: statements of one cycle for 0, 1 and 50 due intents of a kind. The cost is linear in the due
    /// intents (own part: claim and mark) and zero of it depends on the intents that are not due.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sites))]
    [Trait("AC", "AC-P")]
    public async Task Cycle_cost_is_linear_in_due_intents(string site)
    {
        var target = await ArrangeAsync(site);
        var clock = new TestClock(Now);
        await using var app = Provider(clock);

        // Warm-up: caches of the product (metadata) must not blur the measurement.
        await MeasureAsync(app, clock, target, 1);
        var idle = await MeasureAsync(app, clock, target, 0);
        var one = await MeasureAsync(app, clock, target, 1);
        var fifty = await MeasureAsync(app, clock, target, RecalcOutbox.BatchSize);
        output.WriteLine($"{site}: idle {idle}, 1 intent {one}, 50 intents {fifty} statements ({(fifty - idle) / 50.0:0.##} per intent)");

        Assert.Equal(1, idle);
        Assert.True(fifty <= idle + (RecalcOutbox.BatchSize * (one - idle)), $"{site}: 1 → {one}, 50 → {fifty}");
    }

    /// <summary>
    /// AC-P: statements of a publish itself (the fast path runs inside the publish request, in one transaction) for a methodology bound
    /// to 1 and to 10 documents - the same. The documents are enqueued later, each in its own short transaction.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Publish_intent_cost_by_documents()
    {
        var costs = new Dictionary<int, int>();
        foreach (var documents in new[] { 1, 10 })
        {
            var target = await ArrangeAsync("A3 publish", documents);
            var clock = new TestClock(Now);
            await using var app = Provider(clock);
            await MeasureAsync(app, clock, target, 1);

            // The parts of the first publish would be due by now and would count as well.
            await ExecuteAsync($"DELETE FROM itg.RecalcOutbox");
            costs[documents] = await MeasureAsync(app, clock, target, 1);
        }

        output.WriteLine($"A3 publish: 1 document {costs[1]}, 10 documents {costs[10]} statements");
        Assert.Equal(costs[1], costs[10]);
    }

    /// <summary>AC-P: statements of one A2 intent for a project with 1 and with 20 documents in the opened month — the same.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Opened_period_intent_cost_by_documents()
    {
        var costs = new Dictionary<int, int>();
        foreach (var documents in new[] { 1, 20 })
        {
            var target = await ArrangeAsync("A2");
            await CopyDocumentAsync(target.Document, documents - 1);
            var clock = new TestClock(Now);
            await using var app = Provider(clock);
            await MeasureAsync(app, clock, target, 1);
            await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE Lane IS NOT NULL");
            costs[documents] = await MeasureAsync(app, clock, target, 1);
            await using var db = _builder.CreateContext();
            Assert.Equal(documents, await db.JobProgresses.CountAsync(j => j.Lane != null));
        }

        output.WriteLine($"A2: 1 document {costs[1]}, 20 documents {costs[20]} statements");
        Assert.Equal(costs[1], costs[20]);
    }

    /// <summary>AC-P: statements of one intent with given documents and months: one job of the project, the same for 1 and 10 documents.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Document_periods_intent_cost_by_documents()
    {
        var costs = new Dictionary<int, int>();
        foreach (var documents in new[] { 1, 10 })
        {
            var target = await ArrangeAsync("A1 rows");
            await CopyDocumentAsync(target.Document, documents - 1);
            await using var db = _builder.CreateContext();
            var ids = await db.Documents.Where(d => d.ProjectId == target.ProjectId).Select(d => d.Id).ToListAsync();
            Assert.Equal(documents, ids.Count);
            target = target with { Intent = RecalcIntents.ForDocumentPeriods(target.ProjectId, [.. ids.Select(id => new CalculationTarget(id, target.Document.PeriodKey))])! };
            var clock = new TestClock(Now);
            await using var app = Provider(clock);
            await MeasureAsync(app, clock, target, 1);
            await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE Lane IS NOT NULL");
            costs[documents] = await MeasureAsync(app, clock, target, 1);
            Assert.Single(await JobsAsync(target));
        }

        output.WriteLine($"A1 rows: 1 document {costs[1]}, 10 documents {costs[10]} statements");
        Assert.Equal(costs[1], costs[10]);
    }

    private static async Task<int> MeasureAsync(ServiceProvider app, TestClock clock, Target target, int intents)
    {
        for (var i = 0; i < intents; i++)
        {
            await CommitAsync(app, target, $"#{i.ToString(CultureInfo.InvariantCulture)}");
        }

        clock.Advance(RecalcOutbox.FastPathGrace);
        var tally = new CommandTally();
        using var counter = new SqlClientCommandCounter(tally, _ => Measuring.Value is { Value: true });
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            Assert.Equal(intents, await CycleAsync(app));
        }
        finally
        {
            Measuring.Value!.Value = false;
        }

        counter.AssertObserved();
        return tally.Snapshot().Total;
    }
}
