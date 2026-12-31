using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What else goes with a held result: its readers, an approval during the run, an administrator, rows added later.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// The numbers of the open months that are worked out from the held one use the number on the screen: in the same run (January) and in
    /// the run of another month (May).
    /// </summary>
    [Fact]
    public async Task Open_months_calculate_with_the_held_number()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, withReader: true);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);

        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, 21m, 21m), await WithReadersAsync(writer, w));

        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, 21m, 21m), await WithReadersAsync(writer, w));

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((60m, 61m, 61m), await WithReadersAsync(writer, w));
    }

    /// <summary>
    /// March is approved after the run of the year has read the states and calculated, right before its switch. The switch is refused, and the
    /// repeated run keeps the number March was approved with.
    /// </summary>
    [Fact]
    public async Task A_month_approved_while_the_run_calculates_keeps_its_number()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var approvals = 0;
        Func<Task>? approve = null;
        using var app = Boot(services => services.AddScoped<ICalculationRunner>(sp => new MeanwhileRunner(
            sp.GetRequiredService<CalculationOrchestrator>(),
            async (documentId, period) =>
            {
                if (documentId == w.Doc.DocumentId && period == Period(1) && approve is { } once && Interlocked.Increment(ref approvals) == 1)
                {
                    await once();
                }
            })));
        using var writer = await SignInAsync(app, w.Writer);

        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);

        // The state is written directly: the product refuses an approval while a calculation of the document waits or runs.
        approve = async () =>
        {
            await using var db = w.Builder.CreateContext();
            Assert.Equal(1, await db.ApprovalStates
                .Where(a => a.DocumentId == w.Doc.DocumentId && a.PeriodKey == Period(3))
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, DocumentStatus.Approved).SetProperty(a => a.ApprovedAt, DateTime.UtcNow)));
        };
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.True(approvals > 1, "The run of the year was not repeated after the approval");
        Assert.Equal((20m, 90m), (await ShownAsync(writer, w, 3), await MonthResultAsync(writer, w)));
    }

    /// <summary>
    /// The approval and the calculation of a new number at the same moment, five times: the number on the screen right after the approval is
    /// the number that stays.
    /// </summary>
    [Fact]
    public async Task An_approval_and_a_calculation_at_the_same_moment_leave_the_approved_number()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        using var reader = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 1m);
        await RecalculateAsync(app, writer, w);

        for (var round = 1; round <= 5; round++)
        {
            await SubmitMarchAsync(app, writer, w);

            var edit = PatchMayAsync(app, writer, w, 1m + round);
            var approval = ApproveAsSoonAsPossibleAsync(app, approver, w);
            await approval;
            var atApproval = await ShownAsync(reader, w, 3);
            await edit;
            await RunYearAsync(app, w);
            Assert.True(atApproval == await ShownAsync(reader, w, 3), $"round {round}: approved with {atApproval}");

            await ReopenMarchAsync(app, approver, w);
            await RunYearAsync(app, w);
        }
    }

    /// <summary>
    /// The switch of the run of the year waits for March, which is being submitted, without holding January: an editor or a submission of
    /// January goes on at once.
    /// </summary>
    [Fact]
    public async Task The_run_of_the_year_holds_no_month_while_it_waits_for_another()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var armed = false;
        var marchTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var march = w.Builder.CreateContext();
        await using var submissionOfMarch = await march.Database.BeginTransactionAsync();
        using var app = Boot(services => services.AddScoped<ICalculationRunner>(sp => new MeanwhileRunner(
            sp.GetRequiredService<CalculationOrchestrator>(),
            async (documentId, period) =>
            {
                if (armed && documentId == w.Doc.DocumentId && period == Period(1) && !marchTaken.Task.IsCompleted)
                {
                    await new SheetEditGate(march).EnterSubmitAsync(documentId, w.Doc.SheetDefId, new PeriodKey(Period(3)), CancellationToken.None);
                    marchTaken.SetResult();
                }
            })));
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);

        await PatchMayAsync(app, writer, w, 30m);
        armed = true;
        var run = RunYearAsync(app, w);
        await marchTaken.Task.WaitAsync(TimeSpan.FromMinutes(2));

        // Long enough for the switch to reach its locks; it then either waits for March or was refused and comes again.
        await Task.Delay(TimeSpan.FromSeconds(2));
        Exception? january;
        await using (var db = w.Builder.CreateContext())
        {
            await using var submission = await db.Database.BeginTransactionAsync();
            january = await Record.ExceptionAsync(() => new SheetEditGate(db, new SheetEditGatePolicy(TimeSpan.FromSeconds(5)))
                .EnterSubmitAsync(w.Doc.DocumentId, w.Doc.SheetDefId, new PeriodKey(Period(1)), CancellationToken.None));
            await submission.RollbackAsync();
        }

        await submissionOfMarch.RollbackAsync();
        await run;
        Assert.Null(january);
        Assert.Equal(60m, await ShownAsync(writer, w, 3));
    }

    /// <summary>The calculation of the year as the button queues it, but without the limit of presses per minute.</summary>
    private static async Task RunYearAsync(EcrApiFactory app, World w)
    {
        string job;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            job = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                Ecr.Application.Documents.RecalculateDocumentHandler.YearScopedTargetOf(w.Doc.DocumentId, Year, null),
                new { w.Doc.DocumentId, PeriodKey = (int?)null, Year, SheetDefId = (int?)null },
                CancellationToken.None);
        }

        await DrainAsync(app, w);
        await AssertSucceededAsync(app, w, job);
    }

    /// <summary>The calculation of the first month as an administrator confirms it for approved months, one hour before or after now.</summary>
    private static async Task RunApprovedTooAsync(EcrApiFactory app, World w, bool approvedLater)
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                $"~doc{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}-{Period(1).ToString(CultureInfo.InvariantCulture)}-approved-too",
                new
                {
                    w.Doc.DocumentId,
                    PeriodKey = Period(1),
                    TriggeredByUserId = (int?)null,
                    SheetDefId = (int?)null,
                    RecalculateSubmitted = true,
                    IncludeApproved = true,
                    OverrideUserId = (int?)1,
                    OverrideReason = "test",
                    OverrideConfirmedAt = DateTime.UtcNow.AddHours(approvedLater ? -1 : 1),
                },
                CancellationToken.None);
        }

        await DrainAsync(app, w);
    }

    /// <summary>"Approved too", confirmed by an administrator, writes the number; a month approved after the confirmation still keeps it.</summary>
    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 20)]
    public async Task An_administrator_writes_the_months_that_were_approved_when_it_was_confirmed(bool approvedLater, int expected)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 30m);

        await RunApprovedTooAsync(app, w, approvedLater);
        Assert.Equal(expected, await ShownAsync(writer, w, 3));
        Assert.Equal(approvedLater ? 0 : 1, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedApproved));
    }

    /// <summary>A row added after the approval is no part of the approved month: it gets its number, the approved row keeps the old one.</summary>
    [Fact]
    public async Task A_row_added_after_the_approval_gets_its_result()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, rowMode: TableRowMode.Mixed);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        await AddRowAsync(app, writer, w);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(
            (20m, 14m),
            (Value(await RowAsync(writer, w, w.Results[5], w.RowKey), "ZRES"), Value(await RowAsync(writer, w, w.Results[5], "ADDED"), "ZRES")));
    }

    /// <summary>
    /// The first month is approved: its sheet is left out of every run, so the results of the year of a row added later wait until the month
    /// is reopened. The number does not come by itself; the empty cell is named with its column and the month to reopen.
    /// </summary>
    [Fact]
    public async Task A_row_added_after_the_first_month_was_approved_says_why_it_has_no_result()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, rowMode: TableRowMode.Mixed);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        Assert.Empty(await HeldAsync(writer, w));

        await AddMayRowAsync(app, writer, w, "ADDED", 7m);
        await RecalculateAsync(app, writer, w);

        Assert.Null(Value(await RowAsync(writer, w, w.Results[5], "ADDED"), "ZRES"));
        var held = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("ADDED", "100000000000", "ZRES"),
            (held.GetProperty("rowKey").GetString(), held.GetProperty("errorCode").GetString(), held.GetProperty("stepCode").GetString()));

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), reason = "correction" });
        Assert.Equal(14m, Value(await RowAsync(writer, w, w.Results[5], "ADDED"), "ZRES"));
        Assert.Empty(await HeldAsync(writer, w));
    }

    /// <summary>
    /// The methodology leaves an inactive row out, so reopening the first month would give it nothing: the list and the number in the list of
    /// documents speak only of the rows it counts.
    /// </summary>
    [Fact]
    public async Task An_inactive_row_added_after_the_first_month_was_approved_asks_nobody_to_reopen_it()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, rowMode: TableRowMode.Mixed, withStatus: true);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), approved = true });
        var before = await IssuesInListAsync(writer, w);

        await AddMayRowAsync(app, writer, w, "A_OFF", 7m, "OFF");
        await AddMayRowAsync(app, writer, w, "B_EMPTY", 7m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((0, 0), ((await HeldAsync(writer, w)).Count, await IssuesInListAsync(writer, w) - before));

        await AddMayRowAsync(app, writer, w, "C_ON", 7m, "ON");
        await RecalculateAsync(app, writer, w);
        var held = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("C_ON", 1, 1),
            (held.GetProperty("rowKey").GetString(), held.GetProperty("affectedCount").GetInt32(), await IssuesInListAsync(writer, w) - before));

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(1), reason = "correction" });
        Assert.Equal(
            (null, null, 14m),
            (Value(await RowAsync(writer, w, w.Results[5], "A_OFF"), "ZRES"), Value(await RowAsync(writer, w, w.Results[5], "B_EMPTY"), "ZRES"),
             Value(await RowAsync(writer, w, w.Results[5], "C_ON"), "ZRES")));
    }

    /// <summary>The warnings of the document in the list of the year.</summary>
    private static async Task<int> IssuesInListAsync(HttpClient client, World w)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(new Uri(
            $"/api/v1/documents?projectId={w.Doc.ProjectId}&year={Year}", UriKind.Relative));
        var row = page.GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == w.Doc.DocumentId);
        return row.GetProperty("warningCount") is { ValueKind: JsonValueKind.Number } count ? count.GetInt32() : 0;
    }

    private static async Task AddMayRowAsync(EcrApiFactory app, HttpClient writer, World w, string rowKey, decimal value, string? status = null)
    {
        using var added = await writer.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Inputs[5],
            periodKey = Period(5),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey, baseVersion = (string?)null,
                    cells = new[]
                    {
                        new { columnCode = "IN_M05", value = (object)value.ToString(CultureInfo.InvariantCulture) },
                        new { columnCode = "STATUS", value = (object)(status ?? string.Empty) },
                    }.Take(status is null ? 1 : 2),
                },
            },
        });
        await AssertOkAsync(app, "new row", added);
        await DrainAsync(app, w);
    }

    private static async Task<(decimal? Shared, decimal? January, decimal? May)> WithReadersAsync(HttpClient client, World w)
        => (await ShownAsync(client, w, 5), await ResultAsync(client, w, 1, "Y_M01"), await ResultAsync(client, w, 5, "Y_M05"));

    private static Task SubmitMarchAsync(EcrApiFactory app, HttpClient writer, World w)
        => WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), acknowledgeWarnings = true });

    private static Task ApproveMarchAsync(EcrApiFactory app, HttpClient approver, World w)
        => WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), approved = true });

    private static Task ReopenMarchAsync(EcrApiFactory app, HttpClient approver, World w)
        => WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), reason = "correction" });

    /// <summary>Approves March the moment the product lets it: it refuses while a calculation of the document waits or runs.</summary>
    private static async Task ApproveAsSoonAsPossibleAsync(EcrApiFactory app, HttpClient approver, World w)
    {
        var until = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            using var response = await approver.PostAsJsonAsync(
                Uri(w, "approve"), new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), approved = true });
            if (response.StatusCode is not (HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict) || DateTime.UtcNow > until)
            {
                await AssertOkAsync(app, "approve", response);
                return;
            }

            await Task.Delay(20);
        }
    }

    /// <summary>The product's own calculation; right after it, and before the switch, something else happens.</summary>
    private sealed class MeanwhileRunner(ICalculationRunner inner, Func<long, int, Task> meanwhile) : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
            => RunAsync(calculationRunId, documentId, periodKey, bindings, progress, null, ct);

        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, DateTime? registryAsOfUtc, CancellationToken ct)
        {
            var profile = await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, registryAsOfUtc, ct);
            await meanwhile(documentId, periodKey.Value);
            return profile;
        }

        public Task EnsureSchedulableAsync(
            long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, CancellationToken ct)
            => inner.EnsureSchedulableAsync(documentId, periodKey, bindings, ct);

        public void HoldResults(long calculationRunId, IReadOnlyList<HeldYearResults> held) => inner.HoldResults(calculationRunId, held);

        public void KeepHiddenGivesReason(long calculationRunId, bool givesReason) => inner.KeepHiddenGivesReason(calculationRunId, givesReason);
    }
}
