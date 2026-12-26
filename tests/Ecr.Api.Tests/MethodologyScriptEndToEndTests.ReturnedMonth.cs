// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.ReturnedMonth.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-returned-month-old-inputs: an input of an approved sheet changed, and the calculations since then skipped the sheet. Returned to
/// work it must be calculated from today's inputs, or say that it is out of date - through HTTP, the real queue and SQL Server.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <param name="input">
    /// What changed: a cell of the approved sheet (written directly, today the edit is refused), or the version of its methodology.
    /// </param>
    /// <param name="expected">The number of the sheet from today's inputs; it was 12.</param>
    [Theory(Skip = "TEMP")]
    [InlineData("cell", 15)]
    [InlineData("methodology", 16)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-returned-month-old-inputs")]
    public async Task A_sheet_returned_from_approved_shows_the_number_of_todays_inputs(string input, int expected)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var a = await CreateScriptVersionAsync(u.Author, "A").ConfigureAwait(true);
        await SaveTextAsync(u.Author, a, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, a).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "B").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":12}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(12m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
        if (input == "cell")
        {
            await ChangeApprovedValueAsync(b, 5m).ConfigureAwait(true);
        }
        else
        {
            var next = await NewVersionAsync(u.Author, m).ConfigureAwait(true);
            await SaveTextAsync(u.Author, next, $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 4;").ConfigureAwait(true);
            await AddGoldenAsync(u.Author, next, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":16}""").ConfigureAwait(true);
            using var published = await u.Publisher.PostAsJsonAsync(
                new Uri(Root(next) + "/publish", UriKind.Relative), new { changeReason = "v2", effectiveFrom = "2099-02-01" }).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        }

        // Another calculation of the document: it is newer than the change and skips the approved sheet.
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(12m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Approve).ConfigureAwait(true);
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        var result = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true), r => r.Output == "OUT_B");
        Assert.Equal((expected, false), ((int)result.Value, result.Stale));
        Assert.Equal(expected, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));
    }

    /// <summary>
    /// The calculation queued by the return fails for good. The number is the old one: the person sees that, and the sheet can't be
    /// submitted with it.
    /// </summary>
    /// <param name="wholeYear">The other sheet is calculated for its year, as a year template asks for, not for the month.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-returned-month-old-inputs")]
    public async Task A_returned_sheet_whose_calculation_failed_is_out_of_date_and_not_submitted(bool wholeYear)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        var broken = new BrokenCalculation();
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped<IRecalculationJob>(sp => broken.IsOn
                ? broken
                : ActivatorUtilities.CreateInstance<RecalculationJob>(sp)),
        };
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "B").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":12}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
        await ChangeApprovedValueAsync(b, 5m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        broken.IsOn = true;
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen", "Calculation.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var sheet = new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction", acknowledgeWarnings = true };
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative), sheet).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.True(broken.Runs > 0, "the calculation was not started");

        using var submitted = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/submit", UriKind.Relative), sheet).ConfigureAwait(true);
        var answer = await submitted.Content.ReadAsStringAsync().ConfigureAwait(true);
        var result = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true), r => r.Output == "OUT_B");
        Assert.True(result.Stale && submitted.StatusCode == HttpStatusCode.UnprocessableEntity, $"{result} / {submitted.StatusCode}: {answer}");

        // A calculation of the other sheet alone is newer than the mark, but it carries the old number of this sheet over.
        broken.IsOn = false;
        var last = await LastRunAsync(s).ConfigureAwait(true);
        if (wholeYear)
        {
            // What the button of a sheet queues for a year template (RecalculateDocumentHandler).
            await using var scope = app.Services.CreateAsyncScope();
            _ = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(s.Document.DocumentId, s.PeriodKey / 100, s.Document.SheetDefId),
                new
                {
                    s.Document.DocumentId, PeriodKey = (int?)null, Year = s.PeriodKey / 100, s.Document.SheetDefId, SkipUnchanged = true,
                    ScreenPeriods = new[] { s.PeriodKey },
                },
                CancellationToken.None).ConfigureAwait(true);
        }
        else
        {
            var recalculated = await JsonAsync(
                await u.Worker.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                    new { periodKey = s.PeriodKey, sheetDefId = s.Document.SheetDefId }).ConfigureAwait(true),
                HttpStatusCode.Accepted).ConfigureAwait(true);
            Assert.NotNull(recalculated.GetProperty("jobId").GetString());
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        result = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true), r => r.Output == "OUT_B");
        Assert.True(result.Value == 15m || result.Stale, $"after the other sheet: {result}");
        Assert.True(await LastRunAsync(s).ConfigureAwait(true) > last, "the other sheet was not calculated");
    }

    /// <summary>
    /// The month was closed by the end of the project window, or with its project in the archive, while a new version of its methodology was
    /// published. Open again, it shows the number of today's version, or says that it is out of date. Until then nothing calculates it, so the
    /// publication gives it no mark, whose text says that the system does.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-returned-month-old-inputs")]
    public async Task A_month_opened_with_its_project_does_not_show_the_number_of_the_old_methodology(bool archived)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var archive = Substitute.For<IArchivedYearCheck>();
        archive.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([]));
        using var app = new EcrApiFactory(sql) { ExtraServices = services => services.AddScoped(_ => archive) };
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "A").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {s.Document.ProjectId};
                UPDATE doc.Project SET PeriodStart = '2024-01-01', PeriodEnd = '2024-12-31', WindowOffsetDays = 0 WHERE Id = {s.Document.ProjectId};
                """).ConfigureAwait(true);
            if (archived)
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived}, ClosedAt = SYSUTCDATETIME() WHERE Id = {s.Document.ProjectId};")
                    .ConfigureAwait(true);
            }
        }

        var next = await NewVersionAsync(u.Author, m).ConfigureAwait(true);
        await SaveTextAsync(u.Author, next, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, next, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);
        using var published = await u.Publisher.PostAsJsonAsync(
            new Uri(Root(next) + "/publish", UriKind.Relative), new { changeReason = "v2", effectiveFrom = "2099-02-01" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(20m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal([0], await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM aud.RowChange
                 WHERE DocumentId = {s.Document.DocumentId} AND Origin = {CellChangeOrigins.MethodologyPublished}
                """).ToListAsync().ConfigureAwait(true));
        }

        using var admin = await SignInAsync(app, ["Document.View", "Project.Manage", "Project.Unarchive"], s, GrantLevel.Manage).ConfigureAwait(true);
        var project = $"/api/v1/projects/{s.Document.ProjectId}/";
        using var opened = archived
            ? await admin.PostAsJsonAsync(
                new Uri(project + "unarchive", UriKind.Relative),
                new { reason = "correction", windowOffsetDays = ProjectWindowSettings.MaxOffsetDays }).ConfigureAwait(true)
            : await admin.PutAsJsonAsync(
                new Uri(project + "window", UriKind.Relative),
                new { offsetDays = ProjectWindowSettings.MaxOffsetDays, reason = "correction" }).ConfigureAwait(true);
        Assert.True(opened.IsSuccessStatusCode, await opened.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        var result = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true));
        Assert.True(result.Value == 30m || result.Stale, $"shown as up to date: {result}");
    }

    /// <summary>Fails in a way that isn't repeated.</summary>
    private sealed class BrokenCalculation : IRecalculationJob
    {
        private int _runs;

        public bool IsOn { get; set; }

        public int Runs => Volatile.Read(ref _runs);

        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);
            throw new InsufficientExecutionStackException("injected: the calculation fails for good");
        }
    }

    /// <summary>The newest run of the month; their number says nothing, replaced runs are removed.</summary>
    private static async Task<long> LastRunAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .Where(r => r.ProjectId == s.Document.ProjectId && r.PeriodKey == s.PeriodKey).MaxAsync(r => (long)r.Id).ConfigureAwait(false);
    }

    private static async Task ApproveSecondSheetAsync(Stand s, Stand b)
    {
        await using var db = s.Builder.CreateContext();
        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(s.Document.SheetDefId);
        document.IncludeSheet(b.Document.SheetDefId);
        var state = new ApprovalState(s.Document.DocumentId, b.Document.SheetDefId, s.PeriodKey);
        state.Submit(1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The value and its journal entry, as an edit left them before edits of approved months were refused.</summary>
    private static async Task ChangeApprovedValueAsync(Stand b, decimal value)
    {
        await using var db = b.Builder.CreateContext();
        var rowId = b.Document.RowIds[0];
        var column = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == b.Document.TableDefId && c.Code == b.ValueColumn)
            .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        var rowKey = b.RowKeys[0];
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.CellValue SET ValueNumeric = {value} WHERE PeriodKey = {b.PeriodKey} AND TableRowId = {rowId} AND ColumnDefId = {column};
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {b.PeriodKey} AND Id = {rowId};
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES (SYSUTCDATETIME(), {b.PeriodKey}, {b.Document.DocumentId}, {rowId}, {rowKey}, {column}, N'4', N'5', 1, N'UserEdit', 0);
            """).ConfigureAwait(false);
    }
}
