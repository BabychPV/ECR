// tests/Ecr.Infrastructure.Tests/Persistence/MoveFormulaMapTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-move-formula-map: a move to another template version pairs the formulas of both versions, for the stored errors of the formulas. The
/// statement compared each formula of the document with each formula of the database and stood for minutes while the project was
/// locked. The new one gives exactly the pairs of the old one, whose text is kept here.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-move-formula-map")]
public sealed partial class MoveFormulaMapTests(SqlServerFixture sql)
{
    /// <summary>Columns and rows of a table: 1,680 formulas a version, so that comparing all with all is seen in the pages.</summary>
    private const int Size = 40;

    private const string OldSql = """
        DECLARE @formulaMap TABLE (o int NOT NULL, m int NOT NULL, n int NOT NULL, PRIMARY KEY (o, m, n));
        INSERT @formulaMap (o, m, n)
        SELECT fo.Id, ISNULL(mm.m, 0), MIN(fn.Id)
        FROM   cfg.FormulaDef fo
        JOIN   @tableMap tm       ON tm.o = fo.TableDefId
        LEFT JOIN @monthColumnMap mm ON mm.o = fo.ColumnDefId
        LEFT JOIN @columnMap cm   ON cm.o = fo.ColumnDefId
        LEFT JOIN @rowMap rm      ON rm.o = fo.RowDefId
        JOIN   cfg.FormulaDef fn  ON fn.TableDefId = COALESCE(mm.t, cm.t, tm.n) AND fn.Scope = fo.Scope AND fn.IsDeleted = 0
                                 AND (fn.ColumnDefId = COALESCE(mm.n, cm.n) OR (fo.ColumnDefId IS NULL AND fn.ColumnDefId IS NULL))
                                 AND (fn.RowDefId = rm.n OR (fo.RowDefId IS NULL AND fn.RowDefId IS NULL))
        GROUP BY fo.Id, ISNULL(mm.m, 0);
        """;

    /// <summary>
    /// Formulas of a column, a row and a cell; two for one cell, deleted ones on both sides, a column that becomes twelve months,
    /// a column and a row without a pair, a column that moves to another table.
    /// </summary>
    [Fact]
    public async Task Gives_the_same_pairs_as_the_old_statement()
    {
        var s = await ArrangeAsync();

        var before = await PairsAsync(s, OldSql);
        var after = await PairsAsync(s, DocumentVersionMigrationStore.FormulaMapSql);

        // The comparison says something only if the old answer has all of it.
        Assert.True(before.Pairs.Count > 50, $"{before.Pairs.Count} pairs");
        Assert.Contains(before.Pairs, p => p.Month == 0);
        Assert.Contains(before.Pairs, p => p.Month == 12);
        Assert.Contains(before.Pairs, p => s.OtherTable.Contains(p.New));
        Assert.Contains(before.Pairs, p => s.OfRows.Contains(p.Old));
        Assert.DoesNotContain(before.Pairs, p => s.Deleted.Contains(p.New));
        Assert.Equal(before.Pairs, after.Pairs);
    }

    /// <summary>
    /// 3,000 formulas of other templates are read once and never compared with those of the document: the pages grow by their own ones and by a
    /// look-up each at most. The old statement is the control: it joins the whole table with itself. The formulas are read by one scan of the table or by one seek
    /// for each of the three tables of the move (<c>IX_FormulaDef_Table</c>): STATISTICS IO counts both as scans.
    /// </summary>
    [Fact]
    public async Task Formulas_of_other_templates_are_read_once()
    {
        var s = await ArrangeAsync();
        var small = await PairsAsync(s, DocumentVersionMigrationStore.FormulaMapSql);
        const int others = 3000;
        await using (var db = sql.CreateContext())
        {
            db.FormulaDefs.AddRange(Enumerable.Range(0, others).Select(i => Formula(s.Foreign, FormulaScope.Column, s.Foreign.ColumnDefIds[i % 3], null)));
            await db.SaveChangesAsync();
        }

        var large = await PairsAsync(s, DocumentVersionMigrationStore.FormulaMapSql);

        Assert.Equal(small.Pairs, large.Pairs);
        const int tablesOfMove = 3;
        Assert.InRange(large.ScansOfFormulas, 1, tablesOfMove);
        Assert.True(large.Pages - small.Pages <= 4 * others, $"{small.Pages} -> {large.Pages} pages");
        Assert.True(small.Pages <= 80 * s.Formulas, $"{small.Pages} pages for {s.Formulas} formulas of each version");
        var old = (await PairsAsync(s, OldSql)).ScansOfFormulas;
        Assert.True(old > tablesOfMove, $"The old statement joins the table with itself: {old} scans");
    }

    /// <summary>A document without a stored error pairs nothing and doesn't read the formulas.</summary>
    [Fact]
    public async Task Without_an_error_nothing_is_read()
    {
        var s = await ArrangeAsync();

        var none = await PairsAsync(s, DocumentVersionMigrationStore.FormulaMapSql, withError: false);

        Assert.Empty(none.Pairs);
        Assert.Equal(0, none.ScansOfFormulas);
    }

    private sealed record Scene(
        TestDocument Old, TestDocument New, TestDocument Second, TestDocument Foreign, IReadOnlySet<int> Deleted, IReadOnlySet<int> OtherTable,
        IReadOnlySet<int> OfRows, int ErrorFormula, int Formulas);

    private async Task<Scene> ArrangeAsync()
    {
        Task<TestDocument> Build() => new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: Size, rowCount: Size);
        var (old, target, second, foreign) = (await Build(), await Build(), await Build(), await Build());
        await using var db = sql.CreateContext();
        List<FormulaDef> Of(TestDocument d)
        {
            List<FormulaDef> all =
            [
                .. d.ColumnDefIds.Select(c => Formula(d, FormulaScope.Column, c, null)),
                .. d.RowDefIds.Select(r => Formula(d, FormulaScope.Row, null, r)),
                .. d.ColumnDefIds.SelectMany(c => d.RowDefIds.Select(r => Formula(d, FormulaScope.Cell, c, r))),
                Formula(d, FormulaScope.Cell, d.ColumnDefIds[2], d.RowDefIds[2]),
                Formula(d, FormulaScope.Column, d.ColumnDefIds[3], null),
            ];
            foreach (var formula in all.Where((_, i) => i % 7 == 3))
            {
                formula.SoftDelete();
            }

            db.FormulaDefs.AddRange(all);
            return all;
        }

        var (ofOld, ofNew, ofSecond) = (Of(old), Of(target), Of(second));
        await db.SaveChangesAsync();
        return new Scene(
            old, target, second, foreign,
            ofNew.Concat(ofSecond).Where(f => f.IsDeleted).Select(f => f.Id).ToHashSet(), ofSecond.Select(f => f.Id).ToHashSet(),
            ofOld.Where(f => f.Scope == FormulaScope.Row).Select(f => f.Id).ToHashSet(), ofOld[1].Id, ofOld.Count);
    }

    private static FormulaDef Formula(TestDocument d, FormulaScope scope, int? column, int? row)
    {
        var formula = new FormulaDef(d.TableDefId, scope, "1", ExpressionDialect.Template);
        switch (scope)
        {
            case FormulaScope.Column:
                formula.AssignColumn(column!.Value);
                break;
            case FormulaScope.Row:
                formula.AssignRow(row!.Value);
                break;
            default:
                formula.AssignCell(row!.Value, column!.Value);
                break;
        }

        return formula;
    }

    private sealed record Answer(IReadOnlyList<(int Old, int Month, int New)> Pairs, long Pages, int ScansOfFormulas);

    /// <summary>
    /// Column 1 becomes twelve months, column 2 moves to the table of another sheet, the last column and the last row have no pair, all others
    /// have one.
    /// </summary>
    private async Task<Answer> PairsAsync(Scene s, string statement, bool withError = true)
    {
        static string Values(IEnumerable<string> rows) => string.Join(", ", rows);
        var columns = Enumerable.Range(2, Size - 3).Select(i => $"({s.Old.ColumnDefIds[i]}, {s.New.ColumnDefIds[i]}, {s.New.TableDefId})")
            .Append($"({s.Old.ColumnDefIds[1]}, {s.Second.ColumnDefIds[1]}, {s.Second.TableDefId})");
        var months = Enumerable.Range(1, 12).Select(m => $"({s.Old.ColumnDefIds[0]}, {m}, {s.New.ColumnDefIds[m % 9]}, {s.New.TableDefId})");
        var rows = Enumerable.Range(0, Size - 1).Select(i => $"({s.Old.RowDefIds[i]}, {s.New.RowDefIds[i]})");
        await using var connection = new SqlConnection(sql.ConnectionString);
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON; BEGIN TRANSACTION;
            DECLARE @tableMap TABLE (o int PRIMARY KEY, n int NOT NULL); INSERT @tableMap VALUES ({s.Old.TableDefId}, {s.New.TableDefId});
            DECLARE @columnMap TABLE (o int PRIMARY KEY, n int NOT NULL, t int NOT NULL); INSERT @columnMap VALUES {Values(columns)};
            DECLARE @monthColumnMap TABLE (o int NOT NULL, m int NOT NULL, n int NOT NULL, t int NOT NULL, PRIMARY KEY (o, m));
            INSERT @monthColumnMap VALUES {Values(months)};
            DECLARE @rowMap TABLE (o int PRIMARY KEY, n int NOT NULL); INSERT @rowMap VALUES {Values(rows)};
            DECLARE @instances TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, TableDefId int NOT NULL, PRIMARY KEY (PeriodKey, Id));
            INSERT @instances VALUES (202601, {s.Old.TableInstanceId}, {s.Old.TableDefId});
            {(withError
                ? $"""
                   INSERT calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, ColumnDefId, FormulaDefId, Kind, ErrorCode, Since)
                   VALUES ({s.Old.DocumentId}, 202601, {s.Old.TableInstanceId}, {s.Old.TableDefId}, {s.Old.RowIds[0]}, N'r', {s.Old.ColumnDefIds[2]}, {s.ErrorFormula},
                           N'Error', N'#REF', SYSUTCDATETIME());
                   """
                : string.Empty)}
            SET STATISTICS IO ON;
            {statement}
            SET STATISTICS IO OFF;
            SELECT o, m, n FROM @formulaMap ORDER BY o, m, n;
            ROLLBACK;
            """;
        var pairs = new List<(int, int, int)>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                pairs.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)));
            }
        }

        var tables = messages.SelectMany(m => Reads().Matches(m)).ToList();
        Assert.NotEmpty(tables);
        return new Answer(
            pairs, tables.Sum(t => long.Parse(t.Groups["pages"].Value, CultureInfo.InvariantCulture)),
            tables.Where(t => t.Groups["table"].Value == "FormulaDef").Sum(t => int.Parse(t.Groups["scans"].Value, CultureInfo.InvariantCulture)));
    }

    [GeneratedRegex(@"Table '(?<table>[^']*)'\. Scan count (?<scans>\d+), logical reads (?<pages>\d+)")]
    private static partial Regex Reads();
}
