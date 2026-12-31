// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.SameTotal.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A number that is there already is divided: the total stays the same, but the parts are written beside it.</summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>
    /// 12 is divided into 5 and 7. Before the cells are written a source puts another number there, or somebody empties the cell: the division is refused, and
    /// no parts stand beside a number they do not give.
    /// </summary>
    /// <param name="theirs">What the cell holds then; <c>null</c> - nothing.</param>
    /// <remarks>Mutation: take <c>PermitSplitWrite.Active</c> out of <c>PatchCellsHandler.IsChange</c> - 200, and 5 + 7 stand beside 120.</remarks>
    [Theory]
    [InlineData(120)]
    [InlineData(null)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task A_number_that_changes_while_it_is_divided_gets_no_parts(int? theirs)
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var meanwhile = new BeforeTheCells();
        using var app = new EcrApiFactory(sql) { ExtraServices = meanwhile.Watch };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var added = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync().ConfigureAwait(true));
        meanwhile.Arm(() => WriteMeanwhileAsync(202601, s.RowId, s.DataColumnId, theirs));

        using var split = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true);

        Assert.True(meanwhile.Done);
        var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(split.StatusCode == HttpStatusCode.Conflict, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal(theirs, await CellAsync(s).ConfigureAwait(true));
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));

        // The same division again, over what the person sees now.
        using var again = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true);
        Assert.True(again.IsSuccessStatusCode, $"{await again.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
        Assert.Equal(Entered(5m, 7m), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>The same for a number that is kept in September and divided from the page of January: the version of the row of January says nothing of it.</summary>
    /// <param name="theirs">What the cell holds then; <c>null</c> - nothing.</param>
    /// <param name="setting">An ordinary monthly template with <c>Collection:MonthColumnRouting</c> on; otherwise a year layout.</param>
    [Theory]
    [InlineData(120, false)]
    [InlineData(null, false)]
    [InlineData(120, true)]
    [InlineData(null, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task A_number_of_another_month_that_changes_while_it_is_divided_gets_no_parts(int? theirs, bool setting)
    {
        var s = await ArrangeYearAsync(yearLayout: !setting).ConfigureAwait(true);
        try
        {
            var meanwhile = new BeforeTheCells();
            using var app = new EcrApiFactory(sql)
            {
                ExtraServices = meanwhile.Watch,
                Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = setting ? "true" : "false" },
            };
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var row = await HoldSeptemberAsync(s, new CellValueData { ValueNumeric = 12m }).ConfigureAwait(true);
            await AddSeptemberPermitAsync(client, app, s).ConfigureAwait(true);
            meanwhile.Arm(() => WriteMeanwhileAsync(YearSeptember, row, s.SepColumnId, theirs));

            var (status, body) = await DivideAsync().ConfigureAwait(true);

            Assert.True(meanwhile.Done);
            Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}\n{app.ErrorsText}");
            List<(int, decimal)> left = theirs is { } number ? [(YearSeptember, number)] : [];
            Assert.Equal(left, await StoredYearAsync(s).ConfigureAwait(true));
            Assert.Equal(0, await PartsAsync().ConfigureAwait(true));

            (status, body) = await DivideAsync().ConfigureAwait(true);
            Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
            Assert.Equal([(YearSeptember, 12m)], await StoredYearAsync(s).ConfigureAwait(true));
            Assert.Equal(2, await PartsAsync().ConfigureAwait(true));

            async Task<(HttpStatusCode Status, string Body)> DivideAsync()
            {
                var shown = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(false);
                using var split = await client.PutAsJsonAsync(new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative), new
                {
                    periodKey = YearAnchor,
                    items = new[]
                    {
                        new
                        {
                            tableInstanceId = s.AnchorInstanceId,
                            rowKey = s.RowKey,
                            columnCode = s.SepColumnCode,
                            baseVersion = shown.GetProperty("rowVersion").GetString(),
                            parts = new decimal?[] { 5m, 7m },
                            expectedParts = new decimal?[] { null, null },
                            expected = SeenCell.Of(shown, s.SepColumnCode),
                        },
                    },
                }).ConfigureAwait(false);
                return (split.StatusCode, await split.Content.ReadAsStringAsync().ConfigureAwait(false));
            }

            async Task<int> PartsAsync()
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                return await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM doc.CellPermitPart WHERE DocumentId = {s.DocumentId}")
                    .SingleAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await using var reset = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(reset, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A number of a workbook over the formula of a cell that is kept in another month: the journal says that it replaces the formula, and why, as it does in the
    /// opened month. The setting alone keeps a computed column in the opened month: the same words stand there.
    /// </summary>
    /// <param name="setting">An ordinary monthly template with <c>Collection:MonthColumnRouting</c> on; otherwise a year layout.</param>
    /// <remarks>Mutation: look for the reasons at the addresses of the opened month in <c>PatchCellsHandler.Workbook</c> - an ordinary import without a reason.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task A_workbook_over_a_formula_of_another_month_leaves_its_reason_in_the_journal(bool setting)
    {
        var s = await ArrangeYearAsync(yearLayout: !setting).ConfigureAwait(true);
        try
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var september = await db.ColumnDefs.SingleAsync(c => c.Id == s.SepColumnId).ConfigureAwait(true);
            db.Entry(september).Property(c => c.DataType).CurrentValue = CellDataType.Formula;
            var formula = new FormulaDef(september.TableDefId, FormulaScope.Column, "12", ExpressionDialect.Template);
            formula.AssignColumn(s.SepColumnId);
            formula.SetAllowManualOverride(true);
            db.FormulaDefs.Add(formula);
            var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
                .Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.RolePermissions.AddRange(new RolePermission(role, "Document.Import"), new RolePermission(role, "Document.OverrideFormula"));
            await db.SaveChangesAsync().ConfigureAwait(true);
            await HoldSeptemberAsync(s, new CellValueData { ValueNumeric = 12m, IsCalculated = true }).ConfigureAwait(true);
            using var app = new EcrApiFactory(sql)
            {
                Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = setting ? "true" : "false" },
            };
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var preview = await PreviewBookAsync(
                app, client, (s.DocumentId, s.AnchorInstanceId, YearAnchor, s.RowKey), null, [(s.SepColumnCode, 20m)]).ConfigureAwait(true);
            Assert.True(preview.GetProperty("changes").GetArrayLength() == 1, preview.ToString());
            using var applied = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.DocumentId}/import/apply", UriKind.Relative),
                new { previewToken = preview.GetProperty("previewToken").GetString() }).ConfigureAwait(true);
            Assert.True(applied.IsSuccessStatusCode, $"{await applied.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

            // Who keeps a computed column (IMonthColumnRouter): a year layout keeps it in the month of the column, the setting alone leaves it
            // in the opened month. So with the setting the number is January's own, and what September has computed stays.
            var owner = setting ? YearAnchor : YearSeptember;
            List<(int, decimal)> kept = setting ? [(YearAnchor, 20m), (YearSeptember, 12m)] : [(YearSeptember, 20m)];
            Assert.Equal(kept, await StoredYearAsync(s).ConfigureAwait(true));
            var journal = await db.Database.SqlQuery<string>(
                $"SELECT CONCAT(PeriodKey, N' ', Origin, N' ', Reason) AS Value FROM aud.CellChange WHERE DocumentId = {s.DocumentId} AND ColumnDefId = {s.SepColumnId}")
                .ToListAsync().ConfigureAwait(true);
            Assert.Equal([$"{owner} {CellChangeOrigins.FormulaOverride} {PatchCellsHandler.ExcelImportOverrideReason}"], journal);
        }
        finally
        {
            await using var reset = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(reset, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>What another writer leaves: the number and a new version of the row that keeps it.</summary>
    private async Task WriteMeanwhileAsync(int period, long row, int column, decimal? value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {period} AND Id = {row}").ConfigureAwait(false);
        var cells = db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == column);
        Assert.Equal(1, value is null
            ? await cells.ExecuteDeleteAsync().ConfigureAwait(false)
            : await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.CellValue SET ValueNumeric = {value} WHERE PeriodKey = {period} AND TableRowId = {row} AND ColumnDefId = {column}").ConfigureAwait(false));
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>A value in the cell of September, kept in September; the row that holds it.</summary>
    private async Task<long> HoldSeptemberAsync(YearScenario s, CellValueData value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var row = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == YearSeptember && r.TableInstanceId == s.SeptemberInstanceId)
            .Select(r => r.Id).SingleAsync().ConfigureAwait(false);
        var table = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(YearSeptember), row, s.SepColumnId), table, value));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return row;
    }
}
