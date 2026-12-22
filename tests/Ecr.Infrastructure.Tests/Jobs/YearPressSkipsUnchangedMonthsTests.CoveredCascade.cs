// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.CoveredCascade.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-queue PR 1, rule 1: a source cascade that waits while a chain of the same document runs is parked AS A WHOLE when
/// every one of its months is still ahead in that chain, and closed when the chain has computed all of them. Any other cascade
/// runs on its own, as before - a source change is never lost.
/// </summary>
/// <remarks>
/// Real queue, chain, result store and source reader; the source is written and the cascade queued from inside a running month.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private static readonly int[] CascadeMonths = [202603, 202605];

    /// <summary>
    /// The source changes while month <paramref name="writeIn"/> is computed (after its read). The months of the cascade end with the
    /// new value whatever the moment, and no month is computed twice when all of them were still ahead.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: a cascade is never parked - red (rows 202602); the cascade is closed at its last month without the months
    /// before it (rows 202603, 202604 keep the old March); <c>ForgetForeignData</c> dropped on parking - red (202602, values).
    /// </remarks>
    [Theory]
    [InlineData(202602, 0, true)]
    [InlineData(202602, 600_000, true)]
    [InlineData(202603, 600_000, false)]
    [InlineData(202604, 0, false)]
    [InlineData(202604, 600_000, false)]
    [InlineData(202605, 600_000, false)]
    [InlineData(202606, 600_000, false)]
    public async Task Cascade_ahead_of_the_chain_is_covered_by_it_and_no_source_change_is_lost(int writeIn, int stepBudget, bool covered)
    {
        var (builder, document) = await ArrangeAsync();
        var source = await builder.BuildAsync(periodKey: 202601, columnCount: 1, rowCount: 1, monthColumns: 1);
        string templateCode;
        await using (var db = builder.CreateContext())
        {
            templateCode = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        }

        await WriteSourceAsync(builder, source, 0.51m);
        var composition = new Hse400CompositionCache();
        string? cascade = null;
        _runnerFactory = at => new CompositionRunner(
            builder, _methodologyVersionId, _unitId, at, templateCode, source.ProjectId, composition,
            async period =>
            {
                if (period == writeIn && cascade is null)
                {
                    await WriteSourceAsync(builder, source, 0.52m);
                    cascade = await EnqueueCascadeAsync(document, CascadeMonths);
                }
            });
        _stepBudget = stepBudget;

        var steps = (await ClaimsOfPressAsync(builder, document, screen: 202601, full: true)).SelectMany(c => c).ToList();

        Assert.Equal(covered ? Months : [.. Months, .. CascadeMonths], steps);
        Assert.Equal("Succeeded", (await RowAsync(cascade!))!.State);
        var values = await CurrentValuesAsync(builder, document.DocumentId);
        Assert.All(values.Where(v => CascadeMonths.Contains(v.Period)), v => Assert.Equal(0.52m, v.Value));
    }

    /// <summary>A cascade that waits when the chain starts, its months ahead (the first one included), is done by the chain.</summary>
    [Fact]
    public async Task Cascade_waiting_at_the_start_of_the_chain_is_covered_from_the_first_month()
    {
        var (builder, document) = await ArrangeAsync();
        await using var host = NewHost();
        var claim = await ClaimedPressAsync(host, document);
        var cascade = await EnqueueCascadeAsync(document, 202601, 202604);
        _stepBudget = 600_000;

        var steps = new List<int>();
        await RunClaimedAsync(builder, host, claim, Press, steps, null);

        Assert.Equal(Months, steps);
        Assert.Equal("Succeeded", (await RowAsync(cascade))!.State);
    }

    /// <summary>The chain fails after one of the cascade's two months: the cascade is back in the queue with both.</summary>
    /// <remarks>MUTATION: a cascade is closed at its first computed month - red.</remarks>
    [Fact]
    public async Task Failed_chain_returns_the_covered_cascade_with_all_its_months()
    {
        var (builder, document) = await ArrangeAsync();
        await using var host = NewHost();
        var claim = await ClaimedPressAsync(host, document);
        var cascade = await EnqueueCascadeAsync(document, CascadeMonths);
        _stepBudget = 600_000;
        _failPeriod = 202604;

        await Assert.ThrowsAnyAsync<Exception>(() => RunClaimedAsync(builder, host, claim, Press, [], null));
        Assert.Equal(9999, (await RowAsync(cascade))!.AvailableAt!.Value.Year);
        Assert.True(await host.Queue.FailAsync(claim.Claim, "failing month", null, CancellationToken.None));

        var row = (await RowAsync(cascade))!;
        Assert.Equal("Queued", row.State);
        Assert.Null(row.Message);
        Assert.NotEqual(9999, row.AvailableAt!.Value.Year);
        Assert.Equal(CascadeMonths, Request(row.Payload).CascadePeriods!);
    }

    /// <summary>
    /// A month of the cascade is approved while the chain runs, so the chain skips it: the cascade is not reported as done by the
    /// chain, it runs itself (and computes the month that may still be computed).
    /// </summary>
    /// <remarks>MUTATION: settle a covered cascade when its last month has passed, computed or not - red (no own run).</remarks>
    [Fact]
    public async Task Month_the_chain_skipped_does_not_count_as_done_for_the_cascade()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        string? cascade = null;
        _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period == 202602 && cascade is null)
                {
                    cascade = await EnqueueCascadeAsync(document, CascadeMonths);
                }

                if (period == 202604)
                {
                    await ApproveMonthAsync(builder, document, 202605);
                }
            });

        var steps = (await ClaimsOfPressAsync(builder, document, screen: 202601, full: true)).SelectMany(c => c).ToList();

        Assert.Equal([202601, 202602, 202603, 202604, 202606, 202603], steps);
        Assert.Equal("Succeeded", (await RowAsync(cascade!))!.State);
    }

    /// <summary>
    /// A second change of the source merges into the parked cascade after its March was computed: the cascade is in the queue again
    /// and computes March once more (and May, which was not read yet, at most once more).
    /// </summary>
    /// <remarks>MUTATION: the merge leaves the row parked - red (March keeps the first change).</remarks>
    [Fact]
    public async Task Change_merged_into_the_covered_cascade_is_calculated()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        string? cascade = null, merged = null;
        _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period == 202602 && cascade is null)
                {
                    cascade = await EnqueueCascadeAsync(document, CascadeMonths);
                }

                if (period == 202604 && merged is null)
                {
                    merged = await EnqueueCascadeAsync(document, 202603);
                }
            });

        var steps = (await ClaimsOfPressAsync(builder, document, screen: 202601, full: true)).SelectMany(c => c).ToList();

        Assert.Equal(cascade, merged);
        Assert.Equal([.. Months, .. CascadeMonths], steps);
        Assert.Equal("Succeeded", (await RowAsync(cascade!))!.State);
    }

    /// <summary>
    /// The covered cascade would also compute later readers of its months ([Period:#3]); a chain narrower than the year adds them
    /// itself, so nothing is lost when it covers the cascade.
    /// </summary>
    [Fact]
    public async Task Later_readers_of_a_covered_cascade_are_computed_by_the_chain()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);
        _valueShift = 1;
        _stepBudget = 600_000;
        await using var host = NewHost();
        var claim = await ClaimedPressAsync(host, document, screen: 202603, full: false);
        var cascade = await EnqueueCascadeAsync(document, 202603);

        var steps = new List<int>();
        await RunClaimedAsync(builder, host, claim, Press, steps, null);
        while (await StepAsync(builder, host, Press, steps, null))
        {
        }

        Assert.Equal([202603, 202604, 202605, 202606], steps);
        Assert.Equal("Succeeded", (await RowAsync(cascade))!.State);
    }

    private async Task<string> EnqueueCascadeAsync(TestDocument document, params int[] periods)
    {
        await using var host = NewHost();
        return await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year), CascadePayload(document, periods),
            CancellationToken.None);
    }

    private static async Task<ClaimedJob> ClaimedPressAsync(Host host, TestDocument document, int screen = 202601, bool full = true)
    {
        var id = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, screen, full), CancellationToken.None, Presser);
        var claim = await ClaimAsync(host);
        Assert.Equal(id, claim?.Claim.JobId);
        return claim!;
    }

    private static async Task ApproveMonthAsync(TestDocumentBuilder builder, TestDocument document, int month)
    {
        await using var db = builder.CreateContext();
        if (await db.ApprovalStates.AnyAsync(a => a.DocumentId == document.DocumentId && a.PeriodKey == month))
        {
            return;
        }

        var approval = new ApprovalState(document.DocumentId, document.SheetDefId, month);
        approval.Submit(userId: 5, Press);
        approval.Approve(userId: 6, Press);
        db.ApprovalStates.Add(approval);
        await db.SaveChangesAsync();
    }

    private static RecalculationRequest Request(string? payload)
        => JsonSerializer.Deserialize<RecalculationRequest>(payload!, Web)!;
}
