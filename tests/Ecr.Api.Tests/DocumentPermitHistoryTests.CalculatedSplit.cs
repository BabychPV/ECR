using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F200: a person may divide a calculated number between the permits of its month. The number itself is never written; the parts must give it
/// exactly, and hold only while they do. An undivided calculated number never stops the submission.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    private const string PartsRule = "PERMIT-PARTS";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Parts_of_a_calculated_number_hold_while_they_give_it()
    {
        var s = await ArrangeCalculatedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        Assert.Equal((false, true, "null,null"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        var version = await RowVersionAsync(s).ConfigureAwait(true);

        using var saved = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true);

        Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal((true, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.Equal(Entered(5m, 7m), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal(version, await RowVersionAsync(s).ConfigureAwait(true));
        Assert.Contains("\"permit\":\"KZ-MIDJAN\"", await AuditAsync(s, "Split", "CellPermitPart").ConfigureAwait(true), StringComparison.Ordinal);
        Assert.DoesNotContain(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);

        // Calculated again: the parts stay, but they are not the parts of this number. A warning, never a stop.
        await NumberAsync(s, 14m).ConfigureAwait(true);
        Assert.Equal((false, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        var finding = Assert.Single(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);
        Assert.Equal((PartsRule, "Warning"), (finding.Rule, finding.Severity));
        Assert.Contains("12", finding.Message, StringComparison.Ordinal);
        Assert.Contains("14", finding.Message, StringComparison.Ordinal);
        Assert.Contains("KZ-MIDJAN", finding.Message, StringComparison.Ordinal);

        await NumberAsync(s, 12m).ConfigureAwait(true);
        Assert.Equal((true, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.DoesNotContain(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);
    }

    /// <summary>Another sum, a part missing: refused with the numbers, nothing is written.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [InlineData("5", "6", "err.ECR-REQ-0422.permitPartsSum")]
    [InlineData("5", null, "err.ECR-REQ-0422.permitPartsIncomplete")]
    public async Task Parts_that_do_not_give_the_calculated_number_are_refused(string a, string? b, string messageKey)
    {
        var s = await ArrangeCalculatedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);

        using var response = await SplitAsync(
            client, s, decimal.Parse(a, CultureInfo.InvariantCulture), b is null ? null : decimal.Parse(b, CultureInfo.InvariantCulture)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(messageKey, problem.GetProperty("messageKey").GetString());
        if (b is not null)
        {
            Assert.Equal(
                ("11", "12", "1"),
                (problem.GetProperty("entered").GetString(), problem.GetProperty("calculated").GetString(), problem.GetProperty("difference").GetString()));
        }

        Assert.DoesNotContain("{", problem.GetProperty("detail").GetString() ?? "{", StringComparison.Ordinal);
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
    }

    /// <summary>Emptied parts take the division away: the permit added from the 15th can be undone again.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Emptied_parts_remove_the_division_of_a_calculated_number()
    {
        var s = await ArrangeCalculatedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        using (var saved = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        using var emptied = await SplitAsync(client, s, null, null).ConfigureAwait(true);

        Assert.True(emptied.StatusCode == HttpStatusCode.OK, $"{await emptied.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
        using var undo = await UndoRowAsync(client, s).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
    }

    /// <summary>A person puts 20 in place of the formula's 12: the parts 5 + 7 are out of date and said to be, new parts have to give 20.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task A_manual_number_over_a_divided_formula_asks_for_a_new_division()
    {
        var s = await ArrangeCalculatedAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var formula = new FormulaDef(s.Document!.TableDefId, FormulaScope.Column, "12", ExpressionDialect.Template);
            formula.AssignColumn(s.DataColumnId);
            formula.SetAllowManualOverride(true);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await ExecAsync(
            "INSERT INTO sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, N'Document.OverrideFormula' FROM sec.RoleAssignment WHERE UserId = @id;",
            s.UserId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        using (var divided = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true))
        {
            Assert.True(divided.StatusCode == HttpStatusCode.OK, $"{await divided.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        using (var manual = await client.PatchAsJsonAsync(
                   new Uri($"/api/v1/documents/{s.Document.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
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
                               baseVersion = await RowVersionAsync(s).ConfigureAwait(true),
                               cells = new object[] { new { columnCode = s.DataColumnCode, value = "20", overrideReason = "Measured by hand" } },
                           },
                       },
                   }).ConfigureAwait(true))
        {
            Assert.True(manual.StatusCode == HttpStatusCode.OK, $"{await manual.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        Assert.Equal(20m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal((false, true, "5,7"), await HistoryCellAsync(client, s, asked: true).ConfigureAwait(true));

        // F04: one finding for the cell - the error that asks for the division, not also the warning about the old parts.
        var found = (await FindingsAsync(client, s).ConfigureAwait(true)).Where(f => f.Column == s.DataColumnCode && f.Rule is PartsRule or "PERMIT-SPLIT");
        // It names the number, what the parts give and the difference: "holds one value" would hide the parts 5 and 7.
        var (rule, _, _, message) = Assert.Single(found);
        Assert.Equal("PERMIT-SPLIT", rule);
        Assert.Contains("the number is 20, its parts give 12, the difference is 8", message, StringComparison.Ordinal);

        using var again = await SplitAsync(client, s, 8m, 12m).ConfigureAwait(true);
        Assert.True(again.StatusCode == HttpStatusCode.OK, $"{await again.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal((true, true, "8,12"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.Equal(20m, await CellAsync(s).ConfigureAwait(true));
    }

    /// <summary>What an approved month shows is not changed, and who may only read divides nothing.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calculated_number_is_divided_only_where_the_cells_may_be_changed(bool approved)
    {
        var s = await ArrangeCalculatedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        if (approved)
        {
            await ApproveAsync(s, 202601).ConfigureAwait(true);
        }
        else
        {
            await ExecAsync(
                $"UPDATE g SET Level = {(int)GrantLevel.Read} FROM sec.ResourceGrant AS g JOIN sec.RoleAssignment AS a ON a.RoleId = g.RoleId WHERE a.UserId = @id;",
                s.UserId).ConfigureAwait(true);
        }

        // A second application: nothing remembered from before the change.
        using var later = new EcrApiFactory(sql);
        using var reader = await SignedInAsync(later, s.UserName).ConfigureAwait(true);
        using var response = await SplitAsync(reader, s, 5m, 7m).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}\n{later.ErrorsText}");
        var reason = JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString();
        if (approved)
        {
            Assert.Equal("DocumentApproved", reason);
        }
        else
        {
            Assert.Contains(reason, GrantReasons);
        }

        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>A table without permits of its own: the row holding only a calculated number is offered under the header permit too.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task A_calculated_number_is_divided_between_the_permits_of_the_header()
    {
        var s = await ArrangeCalculatedAsync(rowBase: null, typed: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var added = await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.True(added.StatusCode == HttpStatusCode.OK, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        Assert.Equal((false, true, "null,null"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        using var saved = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true);

        Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{await saved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal((true, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));

        // A number that has become nothing keeps the row in sight while its parts are stored: they can still be taken away.
        await NumberAsync(s, 0m).ConfigureAwait(true);
        Assert.Equal((false, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.Contains(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Rule == PartsRule && f.Column == s.DataColumnCode);
    }

    /// <summary>The scenario on a formula column holding a calculated 12 in January, beside the typed column (<paramref name="typed"/>).</summary>
    private async Task<Scenario> ArrangeCalculatedAsync(string? rowBase = "year", bool typed = true)
    {
        var s = await ArrangeAsync(rowBase).ConfigureAwait(false);
        var document = s.Document!;
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var code = $"CALC{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        var column = new ColumnDef(document.TableDefId, EcrCode.Create(code), Text("Calculated"), 11, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CellValues.Add(new CellValue(
            new CellAddress(document.PeriodKey, s.RowId, column.Id), document.TableDefId, new CellValueData { ValueNumeric = 12m, IsCalculated = true }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (!typed)
        {
            await ExecAsync($"DELETE FROM doc.CellValue WHERE ColumnDefId = {s.DataColumnId.ToString(CultureInfo.InvariantCulture)} AND TableRowId = @id;", s.RowId)
                .ConfigureAwait(false);
        }

        return s with { DataColumnCode = code, DataColumnId = column.Id };
    }

    private static async Task ShareJanuaryAsync(HttpClient client, Scenario s, EcrApiFactory app)
    {
        using var added = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(false);
        Assert.True(added.StatusCode == HttpStatusCode.OK, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private Task NumberAsync(Scenario s, decimal value)
        => ExecAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {value.ToString(CultureInfo.InvariantCulture)} WHERE ColumnDefId = @id;", s.DataColumnId);

    /// <summary>The cell as the page gets it: divided, calculated, its parts.</summary>
    /// <param name="client">Client.</param>
    /// <param name="s">Scenario.</param>
    /// <param name="asked">The page names the cell among those still to divide: a number of a person, not one of the formula.</param>
    private static async Task<(bool IsSplit, bool IsCalculated, string Parts)> HistoryCellAsync(HttpClient client, Scenario s, bool asked = false)
    {
        using var response = await client.GetAsync(new Uri($"{Base(s)}?periodKey=202601", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        var month = Assert.Single(Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("rows").EnumerateArray()).GetProperty("splitMonths").EnumerateArray());
        Assert.Equal(asked, month.GetProperty("columnCodes").EnumerateArray().Any(c => c.GetString() == s.DataColumnCode));
        var cell = Assert.Single(month.GetProperty("cells").EnumerateArray(), c => c.GetProperty("columnCode").GetString() == s.DataColumnCode);
        var parts = cell.GetProperty("parts").EnumerateArray().Select(p => p.ValueKind switch
        {
            JsonValueKind.Null => "null",
            JsonValueKind.String => decimal.Parse(p.GetString()!, CultureInfo.InvariantCulture).ToString("0.####", CultureInfo.InvariantCulture),
            _ => p.GetDecimal().ToString("0.####", CultureInfo.InvariantCulture),
        });

        return (cell.GetProperty("isSplit").GetBoolean(), cell.GetProperty("isCalculated").GetBoolean(), string.Join(',', parts));
    }
}
