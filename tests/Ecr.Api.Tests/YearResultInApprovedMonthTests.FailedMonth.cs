using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A document with the months in columns: the recalculation of one month fails (<see cref="YearLayoutFailedMonthTests"/>).</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>The header changes, which queues a recalculation per month; one month fails, others calculate after it.</summary>
    /// <returns>The month that failed, whether the state of the calculation shows it, and that state.</returns>
    internal async Task<(int Month, bool Shown, string Status)> OneMonthFailsAsync()
    {
        var w = await ArrangeWithHeaderAsync();
        var order = new FailureFirst(w);
        using var app = BootWith(order.PassAsync);
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);

        order.Arm();
        await PatchNoteAsync(app, writer, w, "changed");
        await DrainAsync(app, w);

        // Set-up: a month failed for good and has no newer result; another month was calculated after the failure.
        await using (var db = w.Builder.CreateContext())
        {
            var failure = await FailedAt(db, w).MaxAsync();
            Assert.True(failure is not null && order.Month != 0, $"Set-up: no recalculation of the document failed\n{app.ErrorsText}");
            var later = await db.CalculationRuns.AsNoTracking()
                .Where(r => r.DocumentId == w.Doc.DocumentId && r.Status == CalculationRun.CurrentStatus && r.FinishedAt > failure)
                .Select(r => r.PeriodKey).ToListAsync();
            Assert.True(
                later.Count > 0 && !later.Contains(order.Month),
                $"Set-up: {order.Month} failed, calculated after it: {string.Join(", ", later)}\n{app.ErrorsText}");
        }

        var (shown, status) = await FailureIsShownAsync(writer, w, order.Month);
        return (order.Month, shown, status);
    }

    /// <summary>The header changes, and every recalculation of the document ends so. May is out of date until the next calculation of May.</summary>
    /// <returns>Whether May is out of date after the recalculation that ended so, and after the next one that succeeded.</returns>
    internal async Task<(bool WithoutResult, bool Calculated)> HeaderChangeWithoutResultAsync(JobEnd end)
    {
        var w = await ArrangeWithHeaderAsync();
        var ending = new JobEnding(w.Doc.DocumentId);
        var app = BootWith((documentId, _, ct) => ending.PassAsync(documentId, ct));
        try
        {
            var writer = await SignInAsync(app, w.Writer);
            await PatchMayAsync(app, writer, w, 10m);
            await RecalculateAsync(app, writer, w);
            Assert.False(await IsOutOfDateAsync(writer, w, Period(5)), "Set-up: May is calculated.");

            ending.Arm(end);
            await PatchNoteAsync(app, writer, w, "changed");
            await ending.Reached.WaitAsync(TimeSpan.FromMinutes(2));
            if (end == JobEnd.IsLost)
            {
                await ending.LoseAsync(app, w.Builder.CreateContext);
                app = BootWith((documentId, _, ct) => ending.PassAsync(documentId, ct));
                writer = await SignInAsync(app, w.Writer);
            }
            else
            {
                if (end == JobEnd.IsCancelled)
                {
                    await CancelAllAsync(app, w);
                }

                await DrainAsync(app, w);
                ending.Arm(JobEnd.Succeeds);
            }

            // The state is kept for some seconds under the jobs that are alive: none are, before the change and after its failure.
            var until = DateTime.UtcNow + (GetDocumentCalcStatusHandler.CacheLifetime * 2);
            while (!await IsOutOfDateAsync(writer, w, Period(5)) && DateTime.UtcNow < until)
            {
                await Task.Delay(500);
            }

            var withoutResult = await IsOutOfDateAsync(writer, w, Period(5));
            await RecalculateAsync(app, writer, w);
            return (withoutResult, await IsOutOfDateAsync(writer, w, Period(5)));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static async Task CancelAllAsync(EcrApiFactory app, World w)
    {
        var job = $"~doc{w.Doc.DocumentId}-";
        var until = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            await using var db = w.Builder.CreateContext();
            var live = await db.JobProgresses.AsNoTracking()
                .Where(j => (j.TargetKey!.Contains(job) || j.JobId.Contains(job)) && (j.State == "Queued" || j.State == "Running"))
                .Select(j => j.JobId).ToListAsync();
            if (live.Count == 0)
            {
                return;
            }

            await using var scope = app.Services.CreateAsyncScope();
            foreach (var id in live)
            {
                await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().CancelAsync(id, CancellationToken.None);
            }

            Assert.True(DateTime.UtcNow < until, $"Not cancelled: {string.Join(", ", live)}");
            await Task.Delay(300);
        }
    }

    /// <summary>Whether the state of the calculation counts the month among those with old results.</summary>
    private static async Task<bool> IsOutOfDateAsync(HttpClient client, World w, int periodKey)
    {
        using var response = await client.GetAsync(Uri(w, $"calc-status?periodKey={periodKey}"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"calc-status: {(int)response.StatusCode} {text}");
        using var status = JsonDocument.Parse(text);
        return status.RootElement.GetProperty("staleMonths").EnumerateArray().Any(m => m.GetProperty("periodKey").GetInt32() == periodKey);
    }

    /// <summary>The same document and the same kind of failure, and nothing is calculated after it.</summary>
    /// <returns>The month, whether the state of the calculation shows its failure, and that state.</returns>
    internal async Task<(int Month, bool Shown, string Status)> LastRecalculationFailsAsync()
    {
        var w = await ArrangeWithHeaderAsync();
        var ending = new JobEnding(w.Doc.DocumentId);
        using var app = BootWith((documentId, _, ct) => ending.PassAsync(documentId, ct));
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);

        ending.Arm(JobEnd.FailsForGood);
        await QueueAsync(app, writer, w);
        await DrainAsync(app, w);
        await using (var db = w.Builder.CreateContext())
        {
            Assert.True(await FailedAt(db, w).AnyAsync(), $"Set-up: the recalculation did not fail\n{app.ErrorsText}");
        }

        var (shown, status) = await FailureIsShownAsync(writer, w, Period(5));
        return (Period(5), shown, status);
    }

    /// <summary>Whether the state of the calculation names the failure, or says that the results of the month are old; and the state itself.</summary>
    private static async Task<(bool Shown, string Status)> FailureIsShownAsync(HttpClient client, World w, int periodKey)
    {
        using var response = await client.GetAsync(Uri(w, $"calc-status?periodKey={periodKey}"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"calc-status: {(int)response.StatusCode} {text}");
        using var status = JsonDocument.Parse(text);
        var failure = status.RootElement.TryGetProperty("lastFailure", out var last) && last.ValueKind == JsonValueKind.Object;
        var stale = status.RootElement.GetProperty("staleMonths").EnumerateArray().Any(m => m.GetProperty("periodKey").GetInt32() == periodKey);
        return (failure || stale, text);
    }

    private async Task<World> ArrangeWithHeaderAsync()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await using var db = w.Builder.CreateContext();
        db.HeaderFieldDefs.Add(new HeaderFieldDef(w.Doc.TemplateVersionId, EcrCode.Create("NOTE"), Name("note"), 0, CellDataType.String));
        await db.SaveChangesAsync();
        return w;
    }

    private EcrApiFactory BootWith(Func<long, PeriodKey, CancellationToken, Task> before)
        => Boot(services => services.AddScoped<ICalculationRunner>(sp => new JobEndingRunner(
            sp.GetRequiredService<Ecr.Calculations.CalculationOrchestrator>(), before)));

    private static async Task PatchNoteAsync(EcrApiFactory app, HttpClient client, World w, string note)
    {
        using var before = await client.GetAsync(Uri(w, "header"));
        await AssertOkAsync(app, "GET header", before);
        using var header = JsonDocument.Parse(await before.Content.ReadAsStringAsync());
        using var after = await client.PatchAsJsonAsync(Uri(w, "header"), new
        {
            fields = new[] { new { code = "NOTE", value = (object?)note, isEmpty = false } },
            baseVersion = header.RootElement.GetProperty("version").GetString(),
        });
        await AssertOkAsync(app, "PATCH header", after);
    }

    private static IQueryable<DateTime?> FailedAt(Ecr.Infrastructure.Persistence.EcrDbContext db, World w)
    {
        var job = $"IRecalculationJob~doc{w.Doc.DocumentId}-";
        return db.JobProgresses.AsNoTracking()
            .Where(j => (j.JobId.StartsWith(job) || j.TargetKey!.StartsWith(job)) && j.State == "Failed")
            .Select(j => (DateTime?)j.UpdatedAt);
    }

    /// <summary>When armed, the first month that comes to its methodologies fails for good; the others go on when the queue says that it failed.</summary>
    private sealed class FailureFirst(World w)
    {
        private volatile bool _armed;
        private int _month;

        /// <summary>The month that failed; 0 - none.</summary>
        public int Month => Volatile.Read(ref _month);

        public void Arm() => _armed = true;

        public async Task PassAsync(long documentId, PeriodKey period, CancellationToken ct)
        {
            if (!_armed || documentId != w.Doc.DocumentId)
            {
                return;
            }

            var first = Interlocked.CompareExchange(ref _month, period.Value, 0);
            if (first == 0 || first == period.Value)
            {
                throw new BusinessRuleException(ErrorCodes.RequestInvalid, "injected: the calculation of the month fails");
            }

            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until)
            {
                await using var db = w.Builder.CreateContext();
                if (await FailedAt(db, w).AnyAsync(ct))
                {
                    return;
                }

                await Task.Delay(100, ct);
            }
        }
    }
}
