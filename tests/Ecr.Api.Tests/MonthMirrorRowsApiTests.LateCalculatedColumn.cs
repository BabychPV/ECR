// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateCalculatedColumn.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-common-column-added-mid-year, second part: the common column added after an approval is CALCULATED. The open months get the number, the
/// approved month is named: in the head of the column on the page, and in the overview of the results of the year next to the total.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    private const string LateFormula = "LF";

    /// <summary>
    /// One number serves the year and stands in January. The overview shows it in the first month that has the column and names the approved
    /// month as one without it; the total counts one month and not a zero. After the return nothing is named any more.
    /// </summary>
    /// <param name="approved">The month approved before the column was added.</param>
    /// <param name="shown">The month of the overview that has the number.</param>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(1, 2)]
    [InlineData(10, 1)]
    public Task A_calculated_column_added_later_gets_its_number_and_the_total_names_the_approved_month(int approved, int shown)
        => OnYearlyPageAsync(
            [approved],
            async (s, app, client, page) =>
            {
                await MarkLateAsync(s, LateFormula, approved).ConfigureAwait(true);
                await TypeNovemberAsync(app, client, page, "5").ConfigureAwait(true);

                using (var read = await TableRowsPagingApiTests.GetAsync(client, $"{Tables(s)}/{page.TableInstanceId}").ConfigureAwait(true))
                {
                    Assert.Equal((false, (202600 + approved).ToString(System.Globalization.CultureInfo.InvariantCulture)), LateHead(read.RootElement, LateFormula));
                    Assert.Equal(["10"], CellsOf(read.RootElement, LateFormula));
                }

                var line = await LineOfYearAsync(client, s).ConfigureAwait(true);
                Assert.Equal(('l', 'v', 10m, 1), (line.States[approved - 1], line.States[shown - 1], line.Total, line.Months));

                // Nobody is told that the approved number would be another one today: the approved month has no number here.
                await using (var db = s.Builder.CreateContext())
                {
                    var column = s.ColumnIds[LateFormula];
                    Assert.False(await db.FormulaErrors.AnyAsync(e => e.ColumnDefId == column).ConfigureAwait(true));
                }

                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, approved)).ConfigureAwait(true);

                line = await LineOfYearAsync(client, s).ConfigureAwait(true);
                Assert.DoesNotContain('l', line.States);
                Assert.Equal(('v', 10m), (line.States[0], line.Total));
            },
            beforeStart: s => AddLateFormulaAsync(s));

    /// <summary>
    /// The new column has no month in its formula, so the approved months would keep its number - but they were approved without the column.
    /// It gets the number for the open months, and no mark says that an approved month shows an old one.
    /// </summary>
    /// <param name="approved">The months approved before the column was added.</param>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 2, 3 })]
    public Task An_approval_from_before_the_column_does_not_keep_its_number(int[] approved)
        => OnYearlyPageAsync(
            approved,
            async (s, app, client, page) =>
            {
                await MarkLateAsync(s, LateFormula, approved).ConfigureAwait(true);
                await CalculateAllAsync(app, client, page).ConfigureAwait(true);

                using var read = await TableRowsPagingApiTests.GetAsync(client, $"{Tables(s)}/{page.TableInstanceId}").ConfigureAwait(true);
                var column = s.ColumnIds[LateFormula];
                await using var db = s.Builder.CreateContext();
                var marks = await db.FormulaErrors.Where(e => e.ColumnDefId == column).Select(e => e.ErrorCode).ToListAsync().ConfigureAwait(true);
                Assert.True(
                    CellsOf(read.RootElement, LateFormula) is ["500"] && marks.Count == 0,
                    $"Approved without the column: {string.Join(", ", approved)}. It shows [{string.Join(", ", CellsOf(read.RootElement, LateFormula))}] "
                    + $"instead of 500, marks: [{string.Join(", ", marks)}]. {await StateAsync(s).ConfigureAwait(true)}");
            },
            beforeStart: async s =>
            {
                await AddLateFormulaAsync(s, "250 + 250").ConfigureAwait(false);
                await using var db = s.Builder.CreateContext();
                var roleId = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
                    .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
                db.RolePermissions.Add(new RolePermission(roleId, "Calculation.Recalculate"));
                await db.SaveChangesAsync().ConfigureAwait(false);
            });

    /// <summary>November is open; the new column is made of it.</summary>
    private static async Task TypeNovemberAsync(EcrApiFactory app, HttpClient client, YearlyPage page, string value)
    {
        var s = page.S;
        using (var slice = JsonDocument.Parse(await ReadAsync(client, $"{Tables(s)}/{page.TableInstanceId}?periodKey={Jan}").ConfigureAwait(false)))
        {
            var row = slice.RootElement.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == s.RowKey);
            await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M11", value))).ConfigureAwait(false);
        }

        var column = s.ColumnIds[LateFormula];
        await using var db = s.Builder.CreateContext();
        for (var i = 0; i < 100; i++)
        {
            if (await db.CellValues.AsNoTracking().AnyAsync(c => c.ColumnDefId == column && c.ValueNumeric != null).ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        Assert.Fail($"The new column got no number: {app.ErrorsText}");
    }

    private static async Task<(string States, decimal Total, int Months)> LineOfYearAsync(HttpClient client, Scenario s)
    {
        var root = $"/api/v1/documents/{s.Doc.DocumentId}/calculation-results/year";
        using var summary = JsonDocument.Parse(await ReadAsync(client, $"{root}/summary?year=2026").ConfigureAwait(false));
        foreach (var table in summary.RootElement.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("key").GetString()))
        {
            using var page = JsonDocument.Parse(await ReadAsync(client, $"{root}/rows?year=2026&table={table}&limit=1000").ConfigureAwait(false));
            foreach (var row in page.RootElement.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("outputCode").GetString() == LateFormula))
            {
                return (
                    row.GetProperty("states").GetString()!, TableRowsPagingApiTests.Dec(row.GetProperty("yearTotal")),
                    row.GetProperty("monthsIncluded").GetInt32());
            }
        }

        Assert.Fail("The overview of the year has no line for the new column.");
        return default;
    }

    /// <summary>
    /// The column of the year with November * 2, in a unit that can be summed up, and the right to see the overview. A second formula writes
    /// December: a recalculation with January approved writes the numbers of the year only when a column of a month is calculated too.
    /// </summary>
    /// <param name="s">Scenario.</param>
    /// <param name="shared">A formula that reads nothing instead of November * 2.</param>
    private static async Task AddLateFormulaAsync(Scenario s, string? shared = null)
    {
        await using var db = s.Builder.CreateContext();
        var column = new ColumnDef(
            s.Doc.TableDefId, EcrCode.Create(LateFormula), new LocalizedText(new Dictionary<string, string> { ["en"] = "Added later" }), 90,
            CellDataType.Formula);
        column.SetUnit(await (
            from u in db.Units.AsNoTracking()
            join d in db.Dimensions.AsNoTracking() on u.DimensionId equals d.Id
            where d.Code == "Mass"
            orderby u.Id
            select u.Id).FirstAsync().ConfigureAwait(false));
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        s.ColumnIds[LateFormula] = column.Id;
        s.ColumnCodes[LateFormula] = LateFormula;

        var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, shared ?? $"[{s.ColumnCodes["M11"]}] * 2", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        var ofMonth = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
        ofMonth.AssignColumn(s.ColumnIds["M12"]);
        db.FormulaDefs.AddRange(formula, ofMonth);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (shared is null)
        {
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds["M11"], filterJson: null, periodOffset: null, sortOrder: 0));
        }

        var roleId = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, "Calculation.View"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
