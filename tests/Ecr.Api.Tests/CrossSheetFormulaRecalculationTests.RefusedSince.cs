using System.Net;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F95e: a version was published while the grammar still took a text that it refuses today, and the text is still in use. After a change of
    /// its input the person must not be left with the old number as if it were calculated: the cell carries a mark.
    /// </summary>
    /// <remarks>
    /// The only text of a template that a published version can hold and that is refused today is the calendar of another month
    /// (<c>[Period:-1].Days</c>, refused since C1-03). Saving, importing and publishing all refuse such a text now, so the test writes it
    /// into the published version directly, with the trigger that freezes a published version off, and starts a new host.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95e")]
    public async Task A_published_formula_whose_text_is_refused_today_does_not_leave_the_old_number_unmarked()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var input = $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[0]}].[{s.InputColumn}]";

        using (var before = new EcrApiFactory(sql))
        {
            using var author = await SignInAsync(before, s.UserName).ConfigureAwait(true);
            await ExpectAsync(before, HttpStatusCode.OK, SaveFormulaAsync(author, s, s.Out1ColumnId, $"{input} * 2")).ConfigureAwait(true);
            var other = $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[1]}].[{s.InputColumn}] * 2";
            await ExpectAsync(before, HttpStatusCode.OK, SaveFormulaAsync(author, s, s.Out2ColumnId, other)).ConfigureAwait(true);
            await ExpectAsync(before, HttpStatusCode.OK, PublishAsync(author, s.VersionId)).ConfigureAwait(true);
            await PatchAsync(before, author, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 20m)).ConfigureAwait(true);
            await ExpectSheetBAsync(before, author, s, out1: 20m, out2: 40m).ConfigureAwait(true);
            await DocumentRecalculationWait.UntilSettledAsync(before, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        }

        var refusedToday = $"{input} * [Period:-1].Days";
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DISABLE TRIGGER cfg.TR_FormulaDef_Immutable ON cfg.FormulaDef;
                UPDATE cfg.FormulaDef SET Expression = {refusedToday} WHERE TableDefId = {s.TableBId} AND ColumnDefId = {s.Out1ColumnId};
                ENABLE TRIGGER cfg.TR_FormulaDef_Immutable ON cfg.FormulaDef;
                COMMIT;
                """).ConfigureAwait(true);
            Assert.Equal(
                refusedToday,
                await db.FormulaDefs.Where(f => f.TableDefId == s.TableBId && f.ColumnDefId == s.Out1ColumnId)
                    .Select(f => f.Expression).SingleAsync().ConfigureAwait(true));
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 15m), (s.RowKeys[1], 25m)).ConfigureAwait(true);
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);

        var slice = await ExpectAsync(
            app, HttpStatusCode.OK,
            client.GetAsync(new Uri($"/api/v1/documents/{s.Document.DocumentId}/tables/{s.InstanceB}", UriKind.Relative))).ConfigureAwait(true);
        var issues = await ExpectAsync(
            app, HttpStatusCode.OK,
            client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/calculation-issues?periodKey={s.PeriodKey}", UriKind.Relative))).ConfigureAwait(true);

        using var json = JsonDocument.Parse(slice);
        var cells = json.RootElement.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == s.RowB).GetProperty("cells");

        // The run did take place: the formula beside it has its new number.
        Assert.True(Number(cells, s.Out2Code) == 50m, $"slice {slice}; {app.ErrorsText}");
        var marked = json.RootElement.TryGetProperty("calcErrors", out var errors)
            && errors.ValueKind == JsonValueKind.Object
            && errors.TryGetProperty($"{s.RowB}:{s.Out1Code}", out _);
        Assert.True(
            marked, $"the number {Show(Number(cells, s.Out1Code))} of {s.Out1Code} has no mark; issues {issues}; slice {slice}; {app.ErrorsText}");
        Assert.Contains(s.Out1Code, issues, StringComparison.Ordinal);
    }
}
