// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.MonthRows.cs
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// fx-month-rows-two-numbers: a year table with its months in rows is kept in the first month, but both typed views keep showing its rows in
/// every month, as before - each time with the kept number, typed or calculated. Reports count on the number of rows.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Months_in_rows_are_shown_in_every_month_with_the_kept_number(bool rowMonths)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddRowMonthVersionAsync(templateId, rowMonths);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var january = await InstanceAsync(doc, 209901, v.TableId);
            var march = await InstanceAsync(doc, 209903, v.TableId);
            _ = await InstanceAsync(doc, 209909, v.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {january.R1}, {v.Cols["TYPED"]}, {v.TableId}, 3, 0),
                       (209901, {january.R2}, {v.Cols["CALC"]}, {v.TableId}, 6, 1)
                """);

            // A number worked out in March before the whole year was kept in January: it stays stored and is not shown.
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209903, {march.R2}, {v.Cols["CALC"]}, {v.TableId}, 7, 1)
                """);

            await GenerateAsync(v.VersionId, routing: false);

            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                var shown = (await QueryAsync(
                        "SELECT _PeriodKey, _RowKey, CAST([TYPED] AS decimal(34, 16)), CAST([CALC] AS decimal(34, 16)) "
                        + $"FROM rpt.[{view}] WHERE _DocumentId = {doc} ORDER BY _PeriodKey, _RowKey"))
                    .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {r[1]} {(decimal?)r[2]:0.#}/{(decimal?)r[3]:0.#}"))
                    .ToList();

                // Without months of rows the table belongs to the whole year and is shown in its first month.
                string[] expected = rowMonths
                    ? ["209901 R1 3/", "209901 R2 /6", "209903 R1 3/", "209903 R2 /6", "209909 R1 3/", "209909 R2 /6"]
                    : ["209901 R1 3/", "209901 R2 /6"];
                Assert.True(expected.SequenceEqual(shown), $"{view}: {string.Join("; ", shown)}");
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// fx-year-table-stale-copy-in-wide-view: whatever month the page is opened for, it shows such a table with the values of the first month
    /// (MonthColumnRouter), typed or calculated. So what lies in a later month is not shown, also when something is typed beside a leftover.
    /// A copy of the sheet and a project that is not kept by months have months of their own; there the row stays.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-year-table-stale-copy-in-wide-view")]
    public async Task A_year_table_shows_a_later_month_only_where_the_page_does()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddRowMonthVersionAsync(templateId, rowMonths: false);
            await SetLayoutAsync(v.VersionId, 1);
            var monthly = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var quarterly = await NewDocumentAsync(v.VersionId, PeriodKind.Quarterly);
            long copyId;
            await using (var db = _sql.CreateContext())
            {
                var sheetDefId = await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).FirstAsync();
                var original = new DocumentSheet(monthly, sheetDefId);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;
            }

            var january = await InstanceAsync(monthly, 209901, v.TableId);
            var march = await InstanceAsync(monthly, 209903, v.TableId);
            var copied = await InstanceAsync(monthly, 209903, v.TableId, copyId);
            var quarter = await InstanceAsync(quarterly, 209903, v.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {january.R1}, {v.Cols["TYPED"]}, {v.TableId}, 3, 0),
                       (209903, {march.R1}, {v.Cols["TYPED"]}, {v.TableId}, 5, 0),
                       (209903, {march.R1}, {v.Cols["CALC"]}, {v.TableId}, 7, 1),
                       (209903, {march.R2}, {v.Cols["CALC"]}, {v.TableId}, 7, 1),
                       (209903, {copied.R2}, {v.Cols["CALC"]}, {v.TableId}, 8, 1),
                       (209903, {quarter.R2}, {v.Cols["CALC"]}, {v.TableId}, 9, 1)
                """);

            await GenerateAsync(v.VersionId, routing: false);

            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                foreach (var (doc, expected) in new[] { (monthly, new[] { "1 R1 3/", "1 R2 /", "2 R2 /8" }), (quarterly, new[] { "1 R2 /9" }) })
                {
                    var shown = (await QueryAsync(
                            "SELECT _SheetCopyOrdinal, _RowKey, CAST([TYPED] AS decimal(34, 16)), CAST([CALC] AS decimal(34, 16)) "
                            + $"FROM rpt.[{view}] WHERE _DocumentId = {doc} ORDER BY _SheetCopyOrdinal, _RowKey"))
                        .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {r[1]} {(decimal?)r[2]:0.#}/{(decimal?)r[3]:0.#}"))
                        .ToList();
                    Assert.True(expected.SequenceEqual(shown), $"{view}: {string.Join("; ", shown)}");
                }
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// F71: something typed in another month of a year table, before the year was kept in one place. The page shows the value of the month that
    /// owns the cell, and so does the long view: the stored cell keeps its row, with the owner's value or empty. A copy of the sheet, a project
    /// not kept by months and an older layout keep what was typed.
    /// </summary>
    [Theory]
    [Trait("Requirement", "fx-year-table-typed-leftover-in-long-view")]
    [InlineData(1, "1 209901 R1 3; 1 209903 R1 3; 1 209903 R2 ; 2 209903 R2 8; quarter 9")]
    [InlineData(0, "1 209901 R1 3; 1 209903 R1 5; 1 209903 R2 7; 2 209903 R2 8; quarter 9")]
    public async Task The_long_view_shows_a_typed_cell_of_another_month_as_the_page_does(int layout, string expected)
    {
        try
        {
            var (templateId, _) = await NewTemplateAsync();
            var v = await AddRowMonthVersionAsync(templateId, rowMonths: false);
            await SetLayoutAsync(v.VersionId, layout);
            var monthly = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var quarterly = await NewDocumentAsync(v.VersionId, PeriodKind.Quarterly);
            long copyId;
            await using (var db = _sql.CreateContext())
            {
                var original = new DocumentSheet(monthly, await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).FirstAsync());
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;
            }

            var january = await InstanceAsync(monthly, 209901, v.TableId);
            var march = await InstanceAsync(monthly, 209903, v.TableId);
            var copied = await InstanceAsync(monthly, 209903, v.TableId, copyId);
            var quarter = await InstanceAsync(quarterly, 209903, v.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {january.R1}, {v.Cols["TYPED"]}, {v.TableId}, 3, 0),
                       (209903, {march.R1}, {v.Cols["TYPED"]}, {v.TableId}, 5, 0),
                       (209903, {march.R2}, {v.Cols["TYPED"]}, {v.TableId}, 7, 0),
                       (209903, {copied.R2}, {v.Cols["TYPED"]}, {v.TableId}, 8, 0),
                       (209903, {quarter.R2}, {v.Cols["TYPED"]}, {v.TableId}, 9, 0)
                """);

            var shown = (await QueryAsync(
                    "SELECT SheetCopyOrdinal, PeriodKey, RowKey, CAST(ValueNumeric AS decimal(34, 16)) FROM rpt.v_DocumentCells "
                    + $"WHERE DocumentId = {monthly} ORDER BY 1, 2, 3"))
                .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {r[1]} {r[2]} {(decimal?)r[3]:0.#}"))
                .ToList();
            var other = Assert.Single(await QueryAsync($"SELECT ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentId = {quarterly}"));
            shown.Add(string.Create(CultureInfo.InvariantCulture, $"quarter {(decimal?)other[0]:0.#}"));
            Assert.Equal(expected, string.Join("; ", shown));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>F71: the same for a month column; what is typed for September in the instance of March is not the September of the page.</summary>
    [Fact]
    [Trait("Requirement", "fx-year-table-typed-leftover-in-long-view")]
    public async Task The_long_view_shows_a_typed_month_column_from_its_own_month()
    {
        try
        {
            var (templateId, _) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var march = await InstanceAsync(doc, 209903, v.TableId);
            var september = await InstanceAsync(doc, 209909, v.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209903, {march.R1}, {v.Cols["PLAIN_M09"]}, {v.TableId}, 5, 0),
                       (209909, {september.R1}, {v.Cols["PLAIN_M09"]}, {v.TableId}, 6, 0)
                """);

            var shown = (await QueryAsync($"SELECT PeriodKey, ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentId = {doc} ORDER BY 1"))
                .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {(decimal?)r[1]:0.#}"));
            Assert.Equal("209903 6; 209909 6", string.Join("; ", shown));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private async Task<Version> AddRowMonthVersionAsync(int templateId, bool rowMonths)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, "1", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var typed = new ColumnDef(table.Id, EcrCode.Create("TYPED"), Name("TYPED"), 1, CellDataType.Decimal);
        var calculated = new ColumnDef(table.Id, EcrCode.Create("CALC"), Name("CALC"), 2, CellDataType.Decimal);
        db.ColumnDefs.AddRange(typed, calculated);
        var january = new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item);
        var march = new RowDef(table.Id, RowKey.Create("R2"), 2, Name("R2"), RowKind.Item);
        if (rowMonths)
        {
            january.SetMonthNumber(1);
            march.SetMonthNumber(3);
        }

        db.RowDefs.AddRange(january, march);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(calculated.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, new Dictionary<string, int>(StringComparer.Ordinal) { ["TYPED"] = typed.Id, ["CALC"] = calculated.Id });
    }
}
