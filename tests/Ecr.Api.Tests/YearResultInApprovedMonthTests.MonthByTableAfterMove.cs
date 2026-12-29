// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.MonthByTableAfterMove.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// May was calculated under one version of the template, the document is moved to the next one, then January changes. The script names the table by its
    /// code, and the ids of the sheet, the table and its columns are others now: May is still told. An approved May keeps its number and is marked; an open
    /// one is refused until it is calculated again.
    /// </summary>
    /// <remarks>
    /// The clone, the move, the edit and the submission go over HTTP. A document with months in columns moves as a whole year (a move from the middle of the
    /// year starts in January), so the two versions are the one May was calculated with and the one January is edited in. Mutation:
    /// <c>ReaderMonthMarks.MarkByTablesAsync</c> that does nothing - both cases are red.
    /// </remarks>
    /// <param name="approved">May is approved before the move.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task May_calculated_before_a_move_is_told_that_January_changed_after_it(bool approved)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await AddTypedOfJanuaryAsync(w);
        var reader = await AddReaderSheetAsync(w, "T[1]");
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        await PatchCommonAsync(app, worker, w, "T_M01", 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        if (approved)
        {
            using var approver = await SignInAsync(app, w.Approver);
            var submitted = await SubmitMayAsync(worker, w, reader);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
            var answer = await ApproveMayAsync(approver, w, reader, null);
            Assert.True(answer.Status == HttpStatusCode.NoContent, $"{(int)answer.Status} {answer.Body}");
        }

        var moved = await MoveToNextVersionAsync(app, w, reader);
        Assert.NotEqual(reader, moved);
        Assert.Equal((2m, 0), ((await NumbersOfMayAsync(w)).Second, await MarksOfMayAsync(w, moved)));

        await PatchCommonAsync(app, worker, w, "T_M01", 5m);

        Assert.Equal((2m, 1), ((await NumbersOfMayAsync(w)).Second, await MarksOfMayAsync(w, moved)));
        if (!approved)
        {
            AssertRefused(await SubmitMayAsync(worker, w, moved), "err.ECR-SUB-4221.stale");
            await RecalculateSheetAsync(app, worker, w, null);
            Assert.Equal(6m, (await NumbersOfMayAsync(w)).Second);
            var submitted = await SubmitMayAsync(worker, w, moved);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        }
    }

    /// <summary>Clones the version of the template, publishes the clone and moves the document to it.</summary>
    /// <returns>The sheet of the new version with the code of <paramref name="sheetDefId"/>.</returns>
    private static async Task<int> MoveToNextVersionAsync(EcrApiFactory app, World w, int sheetDefId)
    {
        string name;
        await using (var db = w.Builder.CreateContext())
        {
            name = await AddUserAsync(db, w.Doc.ProjectId, GrantLevel.Manage, MigrateDocumentVersionHandler.Permission);
        }

        using var admin = await SignInAsync(app, name);
        using var cloned = await admin.PostAsJsonAsync(
            new Uri($"/api/v1/template-versions/{w.Doc.TemplateVersionId.ToString(CultureInfo.InvariantCulture)}/clone", UriKind.Relative),
            new { newVersion = "2.0.0.0" });
        await AssertOkAsync(app, "clone", cloned);
        await using var after = w.Builder.CreateContext();
        var next = await after.TemplateVersions.SingleAsync(v => v.TemplateId == w.Doc.TemplateId && v.Id != w.Doc.TemplateVersionId);
        next.Publish(1, Now);
        await after.SaveChangesAsync();

        using var moved = await admin.PostAsJsonAsync(Uri(w, "migrate-version"), new { targetVersionId = next.Id, mode = "Safe", dryRun = false });
        await AssertOkAsync(app, "move", moved);
        var report = await moved.Content.ReadAsStringAsync();
        Assert.True(JsonDocument.Parse(report).RootElement.GetProperty("applied").GetBoolean(), report);

        // The markers of moves are kept in memory for two seconds; a move may also order a calculation of the project.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        var project = "~" + MigrationRecalculation.TargetOf(w.Doc.ProjectId) + "~";
        for (var i = 0; i < 240 && await after.JobProgresses.AnyAsync(
                 j => j.JobId.Contains(project) && (j.State == "Queued" || j.State == "Running")); i++)
        {
            await Task.Delay(250);
        }

        await DrainAsync(app, w);
        var code = await after.SheetDefs.Where(s => s.Id == sheetDefId).Select(s => s.Code).SingleAsync();
        return await after.SheetDefs.Where(s => s.TemplateVersionId == next.Id && s.Code == code).Select(s => s.Id).SingleAsync();
    }
}
