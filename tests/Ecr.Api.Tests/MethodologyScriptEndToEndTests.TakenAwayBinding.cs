// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.TakenAwayBinding.cs
using System.Globalization;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Point 61: what the page and the reports show of a column when its methodology binding is taken away.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// Bound and calculated; the binding is switched off and the next version is published without it. Nobody presses: the number leaves the page and every
    /// report. An approved month keeps the number it was approved with. A number that a formula left in the column before the methodology came does not
    /// come back in its place: in an open month it goes too, in an approved one it stays stored and is shown as little as at the approval.
    /// </summary>
    /// <param name="periodKey">Month.</param>
    /// <param name="approved">The month is approved before the binding is taken away.</param>
    /// <param name="hadFormula">A formula filled the column in an earlier version and its number is still stored.</param>
    /// <param name="after">What is shown in the end.</param>
    [Theory]
    [InlineData(209901, false, false, "page -; view -; results -")]
    [InlineData(209902, true, false, "page 20; view 20; results 20")]
    [InlineData(209903, false, true, "page -; view -; results -")]
    [InlineData(209904, true, true, "page 20; view 20; results 20")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_leaves_the_page_and_the_reports_when_its_binding_is_taken_away(
        int periodKey, bool approved, bool hadFormula, string after)
    {
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        if (hadFormula)
        {
            await using var db = s.Builder.CreateContext();
            db.CellValues.Add(new CellValue(
                new CellAddress(s.Document.PeriodKey, s.Document.RowIds[0], s.Calculated[0].Id), s.Document.TableDefId,
                new CellValueData { ValueNumeric = 5m, IsCalculated = true }));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var editor = await SignInAsync(app, ["Calculation.View", "Calculation.EditRule"], s, grant: null).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var m = await PublishedAsync(u, s, "TA", ["OUT_A"]).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal("page 20; view 20; results 20", await ShownAsync(u.Worker, s, m).ConfigureAwait(true));
        if (approved)
        {
            await using var db = s.Builder.CreateContext();
            var sheet = await db.TableDefs.Where(t => t.Id == s.Document.TableDefId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
            await ApprovedMonths.ApproveAsync(sql, s.Document.DocumentId, sheet, new PeriodKey(periodKey)).ConfigureAwait(true);
        }

        using (var saved = await editor.PutAsJsonAsync(
            new Uri($"/api/v1/methodologies/{m.MethodologyId}/bindings/{s.Calculated[0].Id}/OUT_A", UriKind.Relative),
            new { matchJson = "{}", isActive = false }).ConfigureAwait(true))
        {
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync().ConfigureAwait(true));
        }

        var next = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await PublishTemplateAsync(app, builder, next).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        Assert.Equal(after, await ShownAsync(u.Worker, s, m).ConfigureAwait(true));
        await using var check = s.Builder.CreateContext();
        var (row, column) = (s.Document.RowIds[0], s.Calculated[0].Id);
        var stored = await check.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == periodKey && c.TableRowId == row && c.ColumnDefId == column && c.ValueNumeric != null)
            .Select(c => c.ValueNumeric)
            .ToArrayAsync().ConfigureAwait(true);
        decimal?[] kept = hadFormula && approved ? [5m] : [];
        Assert.Equal(kept, stored);
    }

    /// <summary>The number of the first row on the page, in the report view of the table and in the view of the results.</summary>
    private async Task<string> ShownAsync(HttpClient reader, Stand s, Created m)
    {
        string view;
        await using (var db = s.Builder.CreateContext())
        {
            await DocumentVersionMigrationTests.GenerateViewsAsync(new ReportViewGenerator(db), s.Document.TemplateVersionId).ConfigureAwait(false);
            var template = await db.Templates.Where(t => t.Id == s.Document.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
            view = $"v_{template}_{s.Document.SheetCode}_{s.TableCode}";
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        async Task<decimal?> NumberAsync(string text)
        {
            await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Codes made by the test.
            command.CommandText = text;
#pragma warning restore CA2100
            command.Parameters.AddWithValue("@project", s.Document.ProjectId);
            command.Parameters.AddWithValue("@methodology", m.MethodologyId);
            return await command.ExecuteScalarAsync().ConfigureAwait(false) is decimal number ? number : null;
        }

        var shown = new (string Name, decimal? Value)[]
        {
            ("page", await SliceValueAsync(reader, s, 0, "OUT_A").ConfigureAwait(false)),
            ("view", await NumberAsync($"SELECT MAX(CAST([OUT_A] AS decimal(34, 16))) FROM rpt.[{view}] WHERE _ProjectId = @project").ConfigureAwait(false)),
            ("results", await NumberAsync(
                "SELECT MAX(Value) FROM rpt.v_CalculationResult WHERE ProjectId = @project AND MethodologyId = @methodology").ConfigureAwait(false)),
        };
        return string.Join("; ", shown.Select(n => $"{n.Name} {n.Value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "-"}"));
    }
}
