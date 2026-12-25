// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.LostJob.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-missed-month-looks-current: a month without a run, and the job that works out the formulas of an edit is lost. The next edit works out its
/// own rows only, so it asks for one recalculation of the month, and that one takes the mark away.
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    private const int Edits = 10;

    /// <summary>
    /// The lost edit was in row 0, the next one is in row 1. The month is marked in between; afterwards row 0 has the number of its lost edit
    /// and the mark is gone.
    /// </summary>
    /// <remarks>Mutation: no <c>RecalculateLostMonthsAsync</c> in <c>FormulaRecalculationJob</c> - row 0 keeps 42, and the month its mark.</remarks>
    [Theory]
    [InlineData("Database")]
    [InlineData("Quartz")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task An_edit_after_a_lost_job_brings_the_lost_number_and_takes_the_mark_away(string queue)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Host(queue);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);

        await LoseAnEditAsync(app, s, from: 21m, to: 30m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);
        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            Stale(status, s.PeriodKey) && freshness.Stale && freshness.Registries.Length == 0,
            "expected: the month is out of date after the lost job, and no registry is named; " + Describe(status, freshness));

        await PatchAsync(app, client, s, 1, s.InputCode, 5m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 1, s.FormulaCode, 10m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 60m).ConfigureAwait(true);

        // The values are stored before the run becomes the current one.
        var deadline = DateTime.UtcNow + RecalcDeadline;
        while ((freshness = await FreshnessAsync(s).ConfigureAwait(true)).Stale && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200).ConfigureAwait(true);
        }

        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);
        status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            !freshness.Stale && !Listed(status, s.PeriodKey),
            "expected: no mark after the recalculation; " + Describe(status, freshness));
    }

    /// <summary>
    /// The recalculation fails every time. Ten edits are saved and worked out, at most one recalculation waits at any time, none of them asks for
    /// itself again, and the mark stays.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task A_recalculation_that_fails_for_good_costs_the_edits_nothing_and_makes_no_loop()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var broken = new BrokenRecalculation(s.Document.DocumentId);
        using var app = Host("Database", broken);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await LoseAnEditAsync(app, s, from: 21m, to: 30m).ConfigureAwait(true);

        var target = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(
            CalculationTrigger.AutoTargetOf(s.Document.DocumentId, new PeriodKey(s.PeriodKey)));
        var waiting = new List<int>();
        for (var i = 1; i <= Edits; i++)
        {
            await PatchAsync(app, client, s, 1, s.InputCode, i).ConfigureAwait(true);
            await ExpectFormulaAsync(app, client, s, 1, s.FormulaCode, 2m * i).ConfigureAwait(true);
            waiting.Add(await JobsAsync(s, target, "Queued").ConfigureAwait(true));
        }

        // Each wait is longer than the one before an automatic recalculation.
        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        await QuietAsync(s).ConfigureAwait(true);
        var calls = broken.Calls;
        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        await QuietAsync(s).ConfigureAwait(true);

        Assert.All(waiting, w => Assert.InRange(w, 0, 1));
        Assert.InRange(calls, 1, Edits);
        Assert.Equal(calls, broken.Calls);
        Assert.InRange(await JobsAsync(s, target, "Failed").ConfigureAwait(true), 1, Edits);
        Assert.True((await FreshnessAsync(s).ConfigureAwait(true)).Stale, "the mark stays while nothing has recalculated the month");
        await ExpectNoRunAsync(s).ConfigureAwait(true);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private EcrApiFactory Host(string queue, IRecalculationJob? recalculation = null) => new(sql)
    {
        LayoutRegistry = EmptyLayoutRegistry.Instance,
        Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = queue },
        ExtraServices = services =>
        {
            if (recalculation is not null)
            {
                services.AddScoped(_ => recalculation);
            }
        },
    };

    /// <summary>A value is saved, and the job of its formulas ends without a result.</summary>
    private static async Task LoseAnEditAsync(EcrApiFactory app, Scenario s, decimal from, decimal to)
    {
        var column = s.Document.ColumnDefIds[1];
        await using var db = s.Builder.CreateContext();
        var row = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == column && c.ValueNumeric == from)
            .Select(c => c.TableRowId).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {to} WHERE PeriodKey = {s.PeriodKey} AND TableRowId = {row} AND ColumnDefId = {column}")
            .ConfigureAwait(false);

        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FailedFormulaJobMarks>()
            .OnNotDoneAsync(
                "lost",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(s.Document.TableInstanceId, s.PeriodKey, [new DirtyCell(row, column)])),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>No job of the document waits or runs any more.</summary>
    private static async Task QuietAsync(Scenario s)
    {
        var deadline = DateTime.UtcNow + RecalcDeadline;
        var target = string.Create(CultureInfo.InvariantCulture, $"doc{s.Document.DocumentId}-");
        while (true)
        {
            await using var db = s.Builder.CreateContext();
            var open = await db.JobProgresses.AsNoTracking()
                .CountAsync(j => (j.DocumentId == s.Document.DocumentId || (j.TargetKey != null && j.TargetKey.Contains(target)))
                                 && (j.State == "Queued" || j.State == "Running")).ConfigureAwait(false);
            if (open == 0)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, string.Create(CultureInfo.InvariantCulture, $"{open} jobs of the document are still open"));
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private static async Task<int> JobsAsync(Scenario s, string target, string state)
    {
        await using var db = s.Builder.CreateContext();
        return await db.JobProgresses.AsNoTracking().CountAsync(j => j.TargetKey == target && j.State == state).ConfigureAwait(false);
    }

    /// <summary>Fails for this document, as a month does that cannot be calculated: a verdict on its data, not repeated by the queue.</summary>
    private sealed class BrokenRecalculation(long documentId) : IRecalculationJob
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            if (payload?.ToString()?.Contains(documentId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) != true)
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref _calls);
            throw new BusinessRuleException(ErrorCodes.Internal, "The month cannot be calculated.");
        }
    }
}
