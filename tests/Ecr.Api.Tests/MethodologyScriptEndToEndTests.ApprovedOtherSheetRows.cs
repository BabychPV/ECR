using System.Globalization;
using System.Net.Http.Json;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The methodology of sheet B reads the rows of sheet A. Sheet B of the month is approved, then a row of sheet A is deleted or added in the
/// same month: the approved result stays, and the month is marked, as it is when a number of a row is changed.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-input-row-added-or-deleted")]
    public async Task An_approved_result_whose_input_row_was_deleted_or_added_stays_and_the_month_is_marked(bool deleted)
    {
        var s = await ArrangeAsync(deleted ? 209907 : 209908, ["OUT_A"], [("gas", 10m), ("gas", 5m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        await RowsOfPeopleAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        // Deleted: the sum is 15 and would be 10. Added: the number of rows is 2 and would be 3.
        var (expression, approved, today) = deleted
            ? ($"Sum(Src.{s.ValueColumn})", 15m, 10m)
            : ("Count(Src)", 2m, 3m);
        var m = await CreateScriptVersionAsync(u.Author, deleted ? "RD" : "RA").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\ntable Src = {s.TableCode};\noutput OUT_B : t = {expression};").ConfigureAwait(true);
        await AddGoldenAsync(
                u.Author, m, b, rowIndex: 0, value: 4m, extra: [],
                expected: string.Create(CultureInfo.InvariantCulture, $$"""{"OUT_B":{{approved}}}"""))
            .ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(approved, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        Assert.Empty(await StaleMonthsAsync(admin, s).ConfigureAwait(true));

        var rows = $"/api/v1/documents/{s.Document.DocumentId}/";
        using var response = deleted
            ? await u.Worker.DeleteAsync(new Uri($"{rows}tables/{s.Document.TableInstanceId}/rows/{s.RowKeys[1]}", UriKind.Relative)).ConfigureAwait(true)
            : await u.Worker.PostAsJsonAsync(
                new Uri(rows + "rows", UriKind.Relative), new { tableInstanceId = s.Document.TableInstanceId, rowKey = "ADDED" }).ConfigureAwait(true);
        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        // The answer of the calculation status is kept for a few seconds.
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var stale = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        Assert.Equal(approved, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        // What the number would be: the same month returned to draft and calculated.
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Approve).ConfigureAwait(true);
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        var recalculated = await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true);
        Assert.Equal(today, recalculated);

        Assert.True(
            stale is [var only] && only == $"{s.PeriodKey}:approved:False",
            $"A row of the input sheet was {(deleted ? "deleted" : "added")} after the approval. The approved month shows {approved:0.##}, today it "
            + $"would be {recalculated:0.##}, and nothing says so: marked months: [{string.Join(", ", stale)}]. {app.ErrorsText}");
    }

    /// <summary>Lets people add and delete rows of the first sheet: the stand is built with rows of the template.</summary>
    private static async Task RowsOfPeopleAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {s.Document.TemplateVersionId};
            UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Dynamic} WHERE Id = {s.Document.TableDefId};
            DELETE FROM cfg.RowDef WHERE TableDefId = {s.Document.TableDefId};
            UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published} WHERE Id = {s.Document.TemplateVersionId};
            """).ConfigureAwait(false);
    }
}
