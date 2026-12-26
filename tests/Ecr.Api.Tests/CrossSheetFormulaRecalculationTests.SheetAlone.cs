using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F216: formulas only. A value of sheet A is another one, and sheet A alone is calculated: sheet B, which reads its formula, keeps the number of before.
    /// The month is out of date and B is not submitted, until B is calculated: alone, or with the document. An approved B keeps its number; the calculation
    /// of the document says that it would be another one today.
    /// </summary>
    /// <param name="approved">Sheet B is approved before A is calculated.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task A_sheet_that_reads_a_sheet_calculated_alone_is_out_of_date_until_it_is_calculated(bool approved)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PutAsJsonAsync(
                    new Uri($"/api/v1/template-versions/{s.VersionId}/tables/{s.Document.TableDefId}/formulas/column/{column.Id}", UriKind.Relative),
                    new { dialect = "Template", expression = $"[{s.InputColumn}] * HDR.{HeaderField}" }))
            .ConfigureAwait(true);
        foreach (var (output, row) in new[] { (s.Out1ColumnId, s.RowKeys[0]), (s.Out2ColumnId, s.RowKeys[1]) })
        {
            var formula = $"[{s.SheetA}].[{s.TableA}].[{row}].[{column.Code}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, output, formula)).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        var (sheetA, sheetB) = (s.Document.SheetDefId, await SheetBAsync(s).ConfigureAwait(true));

        await RecalculateAsync(app, client, s, sheetA).ConfigureAwait(true);
        Assert.Empty(await SheetsBehindAsync(s).ConfigureAwait(true)); // No number of A is another one.
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet A has the numbers it had");

        if (approved)
        {
            await ApproveSheetBAsync(s).ConfigureAwait(true);
        }

        await ChangeInputUnseenAsync(s, from: 10m, to: 20m).ConfigureAwait(true);
        await RecalculateAsync(app, client, s, sheetA).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        Assert.Equal([sheetB], await SheetsBehindAsync(s).ConfigureAwait(true));
        Assert.True(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet B holds the number of A of before");
        if (!approved)
        {
            var (status, body) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);
            Assert.True(status == HttpStatusCode.UnprocessableEntity, $"An old number was submitted: {(int)status} {body}\n{app.ErrorsText}");
        }

        await RecalculateAsync(app, client, s, approved ? null : sheetB).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: approved ? 60m : 120m, out2: 0m).ConfigureAwait(true);
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet B was calculated, or keeps the number of its approval");
        Assert.Equal(approved ? [s.Out1ColumnId] : Array.Empty<int>(), await ApprovedMarksAsync(s).ConfigureAwait(true));
    }

    /// <summary>Asks for the calculation of the month, of one sheet or of the document, and waits for its end.</summary>
    private static async Task RecalculateAsync(EcrApiFactory app, HttpClient client, Scenario s, int? sheetDefId)
    {
        var accepted = await ExpectAsync(
                app, HttpStatusCode.Accepted,
                client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                    new { periodKey = s.PeriodKey.ToString(CultureInfo.InvariantCulture), sheetDefId }))
            .ConfigureAwait(false);
        var jobId = JsonDocument.Parse(accepted).RootElement.GetProperty("jobId").GetString()!;
        var state = await EndOfJobAsync(s, jobId).ConfigureAwait(false);
        Assert.True(state == "Succeeded", $"The calculation ended as {state}\n{app.ErrorsText}");
    }

    /// <summary>A value of sheet A is another one, and no job and no entry of the journal says so: only a calculation finds it.</summary>
    private static async Task ChangeInputUnseenAsync(Scenario s, decimal from, decimal to)
    {
        var column = s.Document.ColumnDefIds[1];
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.CellValues
            .Where(c => c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == column && c.ValueNumeric == from)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.ValueNumeric, to)).ConfigureAwait(false));
    }

    /// <summary>The sheets with a mark that their formulas have not been worked out, one entry each.</summary>
    private static async Task<List<int>> SheetsBehindAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>(
                $"""
                SELECT t.SheetDefId AS Value
                  FROM aud.RowChange AS m
                  JOIN cfg.TableDef AS t ON t.Id = m.TableDefId
                 WHERE m.DocumentId = {s.Document.DocumentId} AND m.PeriodKey = {s.PeriodKey} AND m.Origin = {CellChangeOrigins.FormulasNotWorkedOut}
                """)
            .ToListAsync().ConfigureAwait(false);
    }
}
