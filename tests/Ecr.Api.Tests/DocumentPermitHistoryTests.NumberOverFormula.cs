// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.NumberOverFormula.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F04: a number over a formula in a month two permits share. The parts have to give the number that is stored, so the new one is entered whole first;
/// then the page asks for its parts.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    [Theory]
    [InlineData(CellDataType.Formula, true)]
    [InlineData(CellDataType.Decimal, true)]
    [InlineData(CellDataType.Decimal, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F04")]
    public async Task A_number_over_a_formula_can_be_entered_in_a_month_that_is_shared_already(CellDataType type, bool monthColumn)
    {
        var s = await ArrangeOverridableAsync(type, monthColumn).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);

        using (var manual = await OverrideAsync(client, s, "20").ConfigureAwait(true))
        {
            Assert.True(manual.StatusCode == HttpStatusCode.OK, $"{await manual.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        Assert.Equal(20m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal((false, type == CellDataType.Formula, "null,null"), await HistoryCellAsync(client, s, asked: true).ConfigureAwait(true));

        using var divided = await SplitAsync(client, s, 8m, 12m).ConfigureAwait(true);
        Assert.True(divided.StatusCode == HttpStatusCode.OK, $"{await divided.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.True((await HistoryCellAsync(client, s).ConfigureAwait(true)).IsSplit);
        Assert.Equal(20m, await CellAsync(s).ConfigureAwait(true));
    }

    /// <summary>An entered number in such a column is one like any other: a second one is entered by its parts.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F04")]
    public async Task A_second_number_in_an_input_column_with_a_formula_is_entered_by_its_parts()
    {
        var s = await ArrangeOverridableAsync(CellDataType.Decimal, monthColumn: true).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var first = await OverrideAsync(client, s, "20").ConfigureAwait(true))
        {
            Assert.True(first.StatusCode == HttpStatusCode.OK, $"{await first.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        using var second = await OverrideAsync(client, s, "25").ConfigureAwait(true);
        var body = await second.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(second.StatusCode == HttpStatusCode.UnprocessableEntity, $"{second.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Contains("splitRequired", body, StringComparison.Ordinal);
        Assert.Equal(20m, await CellAsync(s).ConfigureAwait(true));
        using var parts = await SplitAsync(client, s, 10m, 15m).ConfigureAwait(true);
        Assert.True(parts.StatusCode == HttpStatusCode.OK, $"{await parts.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(25m, await CellAsync(s).ConfigureAwait(true));
    }

    /// <summary>A column with a formula that may be typed over, by a user who may do so. The formula has given 12.</summary>
    private async Task<Scenario> ArrangeOverridableAsync(CellDataType type, bool monthColumn)
    {
        var s = await ArrangeCalculatedAsync().ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var formula = new FormulaDef(s.Document!.TableDefId, FormulaScope.Column, "12", ExpressionDialect.Template);
        formula.AssignColumn(s.DataColumnId);
        formula.SetAllowManualOverride(true);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DataType = {(byte)type} WHERE Id = {s.DataColumnId}").ConfigureAwait(false);
        if (monthColumn)
        {
            (await db.ColumnDefs.SingleAsync(c => c.Id == s.DataColumnId).ConfigureAwait(false)).SetMonth(true, 1);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await ExecAsync(
            "INSERT INTO sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, N'Document.OverrideFormula' FROM sec.RoleAssignment WHERE UserId = @id;",
            s.UserId).ConfigureAwait(false);
        return s;
    }

    private async Task<HttpResponseMessage> OverrideAsync(HttpClient client, Scenario s, string value)
        => await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document!.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Document.TableInstanceId,
                periodKey = 202601,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = await RowVersionAsync(s).ConfigureAwait(false),
                        cells = new object[] { new { columnCode = s.DataColumnCode, value, overrideReason = "Measured by hand" } },
                    },
                },
            }).ConfigureAwait(false);
}
