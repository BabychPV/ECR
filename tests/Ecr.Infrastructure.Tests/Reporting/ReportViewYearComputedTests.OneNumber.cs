// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.OneNumber.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// fx-one-cell-two-numbers: a formula writes into columns of ENTERED values of a year sheet. The typed view, the stable view and the table
/// on the screen take the number from the month that owns the column. The rule is written in C# and in two procedures: this test holds them
/// together, cell by cell.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    private static readonly string[] MixedColumns = ["N_M09", "B_M09", "SHARED", "PLAIN_M09"];

    /// <summary>What each view and the screen show for a cell, whichever month is opened; <c>null</c> - nothing.</summary>
    private static readonly Dictionary<(string Row, string Column), decimal?> OneNumber = new()
    {
        [("R1", "N_M09")] = 5m,       // calculated in both months, a stale 7 in March
        [("R2", "N_M09")] = 6m,       // typed in September, a calculated 8 in March
        [("R1", "B_M09")] = 0m,       // no in September, a stale yes in March
        [("R2", "B_M09")] = null,
        [("R1", "SHARED")] = 11m,     // January, a stale 12 in March
        [("R2", "SHARED")] = null,    // nothing in January, a stale 13 in March
        [("R1", "PLAIN_M09")] = 21m,  // no formula at all: typed in September
        [("R2", "PLAIN_M09")] = 22m,
    };

    [Fact]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task A_formula_in_an_entered_column_gives_one_number_in_both_views_and_on_the_screen()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var rows = await SeedMixedAsync(doc, v);
            await GenerateAsync(v.VersionId, routing: false);

            var shown = new List<string>();
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                foreach (var row in await QueryAsync(
                             $"SELECT _PeriodKey, _RowKey, {string.Join(", ", MixedColumns.Select(c => $"CAST([{c}] AS decimal(34, 16))"))} "
                             + $"FROM rpt.[{view}] WHERE _DocumentId = {doc} ORDER BY _PeriodKey, _RowKey"))
                {
                    for (var i = 0; i < MixedColumns.Length; i++)
                    {
                        Compare(shown, view, (int)row[0]!, (string)row[1]!, MixedColumns[i], (decimal?)row[i + 2]);
                    }
                }
            }

            foreach (var (period, (instance, r1, _)) in rows)
            {
                var slice = await ScreenAsync(v.VersionId, instance, period);
                foreach (var ((rowKey, column), _) in OneNumber)
                {
                    var rowId = rowKey == "R1" ? r1 : rows[period].R2;
                    var cell = slice.SingleOrDefault(c => c.Address.TableRowId == rowId && c.Address.ColumnDefId == v.Cols[column]);
                    Compare(shown, "screen", period, rowKey, column, cell?.Value.ValueNumeric ?? (cell?.Value.ValueBool is { } b ? (b ? 1m : 0m) : null));
                }
            }

            // area-f-owner-month-once: the long view has every number once, under the month that owns it; five copies lie in March.
            var stored = await QueryAsync(
                         "SELECT PeriodKey, RowKey, ColumnCode, COALESCE(ValueNumeric, CAST(ValueBool AS decimal(34, 16))) "
                         + $"FROM rpt.v_DocumentCells WHERE DocumentId = {doc} ORDER BY PeriodKey, RowKey, ColumnCode");
            Assert.Equal(6, stored.Count);
            Assert.All(stored, row => Assert.Equal((string)row[2]! == "SHARED" ? 209901 : 209909, (int)row[0]!));
            foreach (var row in stored)
            {
                Compare(shown, "v_DocumentCells", (int)row[0]!, (string)row[1]!, (string)row[2]!, (decimal?)row[3]);
            }

            Assert.True(shown.Count == 0, string.Join("\n", shown));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A copy of the sheet keeps its own numbers, and the original does not take them over; the table has entered columns only.</summary>
    [Fact]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task A_copy_of_the_sheet_does_not_change_the_numbers_of_the_original()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await SeedMixedAsync(doc, v);

            long copyId;
            await using (var db = _sql.CreateContext())
            {
                var original = new DocumentSheet(doc, await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).FirstAsync());
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;
            }

            // Larger than every number of the original: a mixed read would show them.
            var march = await InstanceAsync(doc, 209903, v.TableId, copyId);
            var september = await InstanceAsync(doc, 209909, v.TableId, copyId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209909, {september.R1}, {v.Cols["N_M09"]}, {v.TableId}, 99, 1),
                       (209909, {september.R2}, {v.Cols["PLAIN_M09"]}, {v.TableId}, 98, 0),
                       (209903, {march.R1}, {v.Cols["N_M09"]}, {v.TableId}, 55, 1)
                """);
            await GenerateAsync(v.VersionId, routing: false);

            var wrong = new List<string>();
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                foreach (var row in await QueryAsync(
                             $"SELECT _PeriodKey, _RowKey, {string.Join(", ", MixedColumns.Select(c => $"CAST([{c}] AS decimal(34, 16))"))} "
                             + $"FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _SheetCopyOrdinal = 1 ORDER BY _PeriodKey, _RowKey"))
                {
                    for (var i = 0; i < MixedColumns.Length; i++)
                    {
                        Compare(wrong, view, (int)row[0]!, (string)row[1]!, MixedColumns[i], (decimal?)row[i + 2]);
                    }
                }

                var copies = (await QueryAsync(
                        $"SELECT _PeriodKey, _RowKey, [N_M09], [PLAIN_M09] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _SheetCopyOrdinal = 2"))
                    .ToDictionary(r => ((int)r[0]!, (string)r[1]!), r => ((decimal?)r[2], (decimal?)r[3]));
                Assert.Equal((55m, null), copies[(209903, "R1")]);
                Assert.Equal((99m, null), copies[(209909, "R1")]);
                Assert.Equal((null, 98m), copies[(209909, "R2")]);
            }

            Assert.True(wrong.Count == 0, string.Join("\n", wrong));

            // The long view: the copy keeps its numbers; a typed value of the owner is not called calculated.
            var cells = (await QueryAsync(
                    "SELECT SheetCopyOrdinal, PeriodKey, RowKey, ValueNumeric, IsCalculated FROM rpt.v_DocumentCells "
                    + $"WHERE DocumentId = {doc} AND ColumnCode = N'N_M09'"))
                .ToDictionary(r => ((short)r[0]!, (int)r[1]!, (string)r[2]!), r => ((decimal?)r[3], (bool)r[4]!));
            Assert.Equal((55m, true), cells[(2, 209903, "R1")]);
            Assert.Equal((5m, true), cells[(1, 209909, "R1")]);
            Assert.Equal((6m, false), cells[(1, 209909, "R2")]);
            Assert.DoesNotContain(cells.Keys, k => k.Item1 == 1 && k.Item2 != 209909);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static void Compare(List<string> wrong, string reader, int period, string row, string column, decimal? shown)
    {
        var expected = OneNumber[(row, column)];
        if (shown != expected)
        {
            wrong.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{reader}, opened in {period}: {row} {column} is '{shown}', its month holds '{expected}' (empty - nothing)"));
        }
    }

    private async Task<IReadOnlyList<CellRecord>> ScreenAsync(int versionId, long instanceId, int period)
    {
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(versionId).Returns(true);
        layouts.IsYearSheet(Arg.Any<int>()).Returns(true);
        await using var db = _sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var store = new MonthRoutedCellStore(
            new NormalizedCellStore(db), new MonthColumnRouter(db, new ConfigurationBuilder().Build(), layouts), new MetadataCache(memory, db), db);
        return await store.ReadSliceAsync(instanceId, new PeriodKey(period), CancellationToken.None);
    }

    /// <summary>Entered columns; a formula writes into all of them but PLAIN_M09.</summary>
    /// <param name="templateId">The template.</param>
    /// <param name="computed">
    /// Also calculated columns of September (K_M09) and of the year (Y_TOTAL), an entered one of January (N_M01), and a table T2 on a sheet S2.
    /// </param>
    /// <param name="number">Number of the version.</param>
    /// <param name="september">Kind of K_M09.</param>
    /// <param name="sharedInR2">SHARED is computed only in R2, by a formula of this scope; <c>null</c> - in every row, by a formula of the column.</param>
    /// <param name="layoutKind">Layout of the table T.</param>
    private async Task<Version> AddMixedVersionAsync(
        int templateId, bool computed = false, string number = "1", CellDataType september = CellDataType.Calculated,
        FormulaScope? sharedInR2 = null, TableLayoutKind layoutKind = TableLayoutKind.MonthsInColumns)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, layoutKind, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var columns = MixedColumns.Select((code, i) =>
        {
            var column = new ColumnDef(
                table.Id, EcrCode.Create(code), Name(code), i + 1, code == "B_M09" ? CellDataType.Bool : CellDataType.Decimal);
            if (code.EndsWith("_M09", StringComparison.Ordinal))
            {
                column.SetMonth(true, 9);
            }

            return column;
        }).ToList();
        var otherTableId = 0;
        if (computed)
        {
            var other = new SheetDef(version.Id, EcrCode.Create("S2"), Name("S2"), 2);
            db.SheetDefs.Add(other);
            await db.SaveChangesAsync();
            var otherTable = new TableDef(other.Id, EcrCode.Create("T2"), Name("T2"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
            db.TableDefs.Add(otherTable);
            await db.SaveChangesAsync();
            otherTableId = otherTable.Id;
            foreach (var (tableId, code, month, type) in new[]
                     {
                         (table.Id, "K_M09", (byte?)9, september), (table.Id, "Y_TOTAL", null, CellDataType.Calculated),
                         (table.Id, "N_M01", (byte?)1, CellDataType.Decimal), (otherTable.Id, "O_M09", (byte?)9, CellDataType.Decimal),
                     })
            {
                var column = new ColumnDef(tableId, EcrCode.Create(code), Name(code), columns.Count + 1, type);
                if (month is { } m)
                {
                    column.SetMonth(true, m);
                }

                columns.Add(column);
            }
        }

        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        foreach (var column in columns.Where(c => MixedColumns.Contains(c.Code) && c.Code != "PLAIN_M09"))
        {
            var formula = new FormulaDef(table.Id, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(column.Id);
            db.FormulaDefs.Add(formula);
        }

        await db.SaveChangesAsync();
        if (sharedInR2 is { } scope)
        {
            var shared = columns.Single(c => c.Code == "SHARED").Id;
            db.FormulaDefs.Remove(await db.FormulaDefs.SingleAsync(f => f.ColumnDefId == shared));
            var total = new RowDef(table.Id, RowKey.Create("R2"), 2, Name("R2"), RowKind.Item);
            db.RowDefs.Add(total);
            await db.SaveChangesAsync();
            var formula = new FormulaDef(table.Id, scope, "1", ExpressionDialect.Template);
            if (scope == FormulaScope.Cell)
            {
                formula.AssignCell(total.Id, shared);
            }
            else
            {
                formula.AssignRow(total.Id);
            }

            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal))
        {
            OtherTableId = otherTableId,
        };
    }

    private async Task<Dictionary<int, (long Instance, long R1, long R2)>> SeedMixedAsync(long documentId, Version table)
    {
        var rows = new Dictionary<int, (long Instance, long R1, long R2)>();
        foreach (var period in new[] { 209901, 209903, 209909 })
        {
            rows[period] = await InstanceAsync(documentId, period, table.TableId);
        }

        string Number(int period, long row, string column, int value, bool calculated)
            => $"({period}, {row}, {table.Cols[column]}, {table.TableId}, {value}, NULL, {(calculated ? 1 : 0)})";
        string Flag(int period, long row, string column, bool value)
            => $"({period}, {row}, {table.Cols[column]}, {table.TableId}, NULL, {(value ? 1 : 0)}, 1)";

        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueBool, IsCalculated)
            VALUES {Number(209909, rows[209909].R1, "N_M09", 5, true)},
                   {Number(209903, rows[209903].R1, "N_M09", 7, true)},
                   {Number(209909, rows[209909].R2, "N_M09", 6, false)},
                   {Number(209903, rows[209903].R2, "N_M09", 8, true)},
                   {Flag(209909, rows[209909].R1, "B_M09", false)},
                   {Flag(209903, rows[209903].R1, "B_M09", true)},
                   {Number(209901, rows[209901].R1, "SHARED", 11, true)},
                   {Number(209903, rows[209903].R1, "SHARED", 12, true)},
                   {Number(209903, rows[209903].R2, "SHARED", 13, true)},
                   {Number(209909, rows[209909].R1, "PLAIN_M09", 21, false)},
                   {Number(209909, rows[209909].R2, "PLAIN_M09", 22, false)}
            """);
        return rows;
    }
}
