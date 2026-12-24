// tests/Ecr.Infrastructure.Tests/Jobs/CrossReadRulesSqlTests.cs
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The dependencies that can cross months (<see cref="CrossReadRulesSql"/>): the answers for every kind of dependency, and what is read.
/// Every recalculation job once read all columns of all templates two or three times for them.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "cross-read-rules")]
public sealed class CrossReadRulesSqlTests(SqlServerFixture sql, ITestOutputHelper output)
{
    /// <summary>A table that no dependency names itself: only its columns are named, with another table.</summary>
    private const string ByColumnOnly = "named by its columns only";

    /// <summary>
    /// Every table (months calculated, entered, deleted, none) with every column (type, month, deleted), every offset and kind; a column
    /// of another table than the one named, a table without a column, names of nothing. The answers are the ones of the first rule.
    /// </summary>
    /// <remarks>
    /// MUTATION (each tried, each red): <c>f.IsDeleted = 0</c> dropped in the last part; the tables of the named columns not taken;
    /// <c>m.IsDeleted = 0</c> dropped; only <c>Formula</c> counted as calculated; <c>rc</c> joined by the named table.
    /// </remarks>
    [Fact]
    public async Task Every_kind_of_dependency_gets_the_answer_of_the_first_rule()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var first = await builder.BuildAsync(ct: ct);
        var second = await builder.BuildAsync(ct: ct);
        var foreign = await builder.BuildAsync(ct: ct);
        await using var db = sql.CreateContext();

        // The months of a table: type and whether deleted.
        var tables = new Dictionary<string, (CellDataType Type, bool Deleted)[]>
        {
            ["calculated months"] = [(CellDataType.Calculated, false)],
            ["formula months"] = [(CellDataType.Decimal, false), (CellDataType.Formula, false)],
            ["entered months"] = [(CellDataType.Decimal, false)],
            ["deleted months"] = [(CellDataType.Formula, true)],
            ["entered months, calculated deleted"] = [(CellDataType.Decimal, false), (CellDataType.Formula, true)],
            ["no months"] = [],
            // Last, so that its columns lie outside the ones of the tables above.
            [ByColumnOnly] = [(CellDataType.Calculated, false)],
        };
        var ids = new Dictionary<string, int>();
        var columns = new List<(string Table, int Id)>();
        foreach (var (name, months) in tables)
        {
            var table = (await builder.AddTableAsync(name == "no months" ? foreign : first, TableLayoutKind.MonthsInColumns, monthColumns: 0, ct: ct)).TableDefId;
            ids[name] = table;
            var ordinal = 100;
            foreach (var (type, month, deleted) in months.Select((m, i) => (m.Type, (byte?)(i + 1), m.Deleted))
                         .Concat([
                             (CellDataType.Decimal, null, false), (CellDataType.Formula, null, false), (CellDataType.Calculated, null, false),
                             (CellDataType.Formula, null, true),
                         ]))
            {
                columns.Add((name, await ColumnAsync(db, table, ordinal++, type, month, deleted, ct)));
            }
        }

        var formula = await FormulaAsync(db, first.TableDefId, first.ColumnDefIds[1], ct);
        var deletedFormula = await FormulaAsync(db, first.TableDefId, first.ColumnDefIds[2], ct);
        var otherFormula = await FormulaAsync(db, second.TableDefId, second.ColumnDefIds[1], ct);
        await db.FormulaDefs.Where(f => f.Id == deletedFormula).ExecuteUpdateAsync(x => x.SetProperty(f => f.IsDeleted, true), ct);

        var nothing = await db.ColumnDefs.MaxAsync(c => c.Id, ct) + 1_000_000;
        var named = columns.Where(c => c.Table != ByColumnOnly).Select(c => (Table: (int?)ids[c.Table], Column: (int?)c.Id))
            .Concat(ids.Where(t => t.Key != ByColumnOnly).Select(t => ((int?)t.Value, (int?)null)))
            .Concat([(null, null), (nothing, null), (null, columns[1].Id), (ids["calculated months"], nothing), (null, nothing)])
            // The column is of another table than the one named: each has its own answer.
            .Concat(columns.Select(c => ((int?)ids[c.Table == "calculated months" ? "no months" : "calculated months"], (int?)c.Id)))
            .ToList();
        foreach (var (table, column) in named)
        {
            foreach (var offset in new short?[] { null, 0, -1, 2 })
            {
                foreach (var kind in new byte[] { 0, 1, 5 })
                {
                    await DependencyAsync(db, formula, kind, table, column, offset, ct);
                }
            }
        }

        // Of a deleted formula and of another version: the first is never told, the second only when its version is asked.
        await DependencyAsync(db, deletedFormula, 3, ids["calculated months"], null, 7, ct);
        await DependencyAsync(db, otherFormula, 3, ids["calculated months"], null, 9, ct);

        foreach (var versions in new[] { new[] { first.TemplateVersionId }, [second.TemplateVersionId], [first.TemplateVersionId, second.TemplateVersionId], [foreign.TemplateVersionId] })
        {
            var expected = (await FirstRuleAsync(db, versions, ct)).Select(x => x.ToString()).Order(StringComparer.Ordinal).ToList();
            var found = (await CrossReadRulesSql.ReadAsync(db, versions, ct)).Select(x => x.ToString()).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(expected, found);

            // Not a comparison of two empty lists; the deleted formula is in none.
            Assert.Equal(versions.Contains(first.TemplateVersionId), found.Count > 100);
            Assert.Equal(versions.Contains(second.TemplateVersionId), found.Any(x => x.Contains("Offset = 9", StringComparison.Ordinal)));
            Assert.DoesNotContain(found, x => x.Contains("Offset = 7", StringComparison.Ordinal));
        }
    }

    /// <summary>Tables of other templates are not read, however many month columns they have.</summary>
    [Fact]
    public async Task Columns_of_other_templates_add_nothing()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var own = await builder.BuildAsync(ct: ct);
        var other = await builder.BuildAsync(ct: ct);
        await using var db = sql.CreateContext();
        await FillAsync(db, own.SheetDefId, tables: 10, columns: 20, dependencies: 3, ct);
        await db.Database.OpenConnectionAsync(ct);

        var before = await PagesAsync(db, own.TemplateVersionId, ct);
        await FillAsync(db, other.SheetDefId, tables: 300, columns: 30, dependencies: 0, ct);
        try
        {
            var after = await PagesAsync(db, own.TemplateVersionId, ct);

            output.WriteLine($"{before} pages before, {after} after");

            // The 9,000 columns are about 300 pages. A deeper index may cost a page for each of the few seeks.
            Assert.True(after <= before + 60, $"{before} pages before, {after} after 300 tables of another template");
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE c FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId WHERE t.SheetDefId = {other.SheetDefId} AND t.Code LIKE N'FILL%'", ct);
        }
    }

    /// <summary>
    /// Many dependencies: they are read as ranges, not by a seek for each of them, their formulas or their columns; deleted formulas
    /// among the others do not break the ranges.
    /// </summary>
    [Fact]
    public async Task Many_dependencies_are_read_as_ranges()
    {
        var ct = CancellationToken.None;
        var own = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: ct);
        await using var db = sql.CreateContext();
        await FillAsync(db, own.SheetDefId, tables: 60, columns: 30, dependencies: 8, ct);
        await db.Database.OpenConnectionAsync(ct);
        var count = await db.FormulaDependencies.CountAsync(
            d => db.FormulaDefs.Any(f => f.Id == d.FormulaDefId && db.TableDefs.Any(t => t.Id == f.TableDefId && t.SheetDefId == own.SheetDefId)), ct);

        var pages = await PagesAsync(db, own.TemplateVersionId, ct);

        output.WriteLine($"{pages} pages for {count} dependencies");
        Assert.True(count > 7000, $"{count} dependencies");
        Assert.True(pages <= count / 5, $"{pages} pages for {count} dependencies");

        await db.FormulaDefs.Where(f => f.Id % 2 == 0 && db.TableDefs.Any(t => t.Id == f.TableDefId && t.SheetDefId == own.SheetDefId))
            .ExecuteUpdateAsync(x => x.SetProperty(f => f.IsDeleted, true), ct);
        var half = await PagesAsync(db, own.TemplateVersionId, ct);
        output.WriteLine($"{half} pages with every second formula deleted");
        Assert.True(half <= pages + 60, $"{pages} pages, {half} with every second formula deleted");
    }

    /// <summary>
    /// Old statistics that call every table almost empty: the server then takes a whole read for cheap and may do it for every outer row.
    /// What is read stays the same. In a database of its own, because the statistics are made wrong.
    /// </summary>
    [Fact]
    public async Task Statistics_of_an_almost_empty_table_do_not_change_what_is_read()
    {
        var ct = CancellationToken.None;
        var alone = SqlServerFixture.WithOwnDatabase("_crrstats");
        try
        {
            await alone.InitializeAsync();
            var builder = new TestDocumentBuilder(alone.ConnectionString);
            var own = await builder.BuildAsync(ct: ct);
            var other = await builder.BuildAsync(ct: ct);
            await using var db = alone.CreateContext();
            await FillAsync(db, own.SheetDefId, tables: 60, columns: 30, dependencies: 8, ct);
            await FillAsync(db, other.SheetDefId, tables: 300, columns: 30, dependencies: 1, ct);
            await db.Database.OpenConnectionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE STATISTICS cfg.SheetDef WITH FULLSCAN;
                UPDATE STATISTICS cfg.TableDef WITH FULLSCAN;
                UPDATE STATISTICS cfg.ColumnDef WITH FULLSCAN;
                UPDATE STATISTICS cfg.FormulaDef WITH FULLSCAN;
                UPDATE STATISTICS cfg.FormulaDependency WITH FULLSCAN;
                """, ct);

            var good = await PagesAsync(db, own.TemplateVersionId, ct);
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE STATISTICS cfg.SheetDef WITH ROWCOUNT = 1, PAGECOUNT = 1;
                UPDATE STATISTICS cfg.TableDef WITH ROWCOUNT = 1, PAGECOUNT = 1;
                UPDATE STATISTICS cfg.ColumnDef WITH ROWCOUNT = 1, PAGECOUNT = 1;
                UPDATE STATISTICS cfg.FormulaDef WITH ROWCOUNT = 1, PAGECOUNT = 1;
                UPDATE STATISTICS cfg.FormulaDependency WITH ROWCOUNT = 1, PAGECOUNT = 1;
                """, ct);

            var wrong = await PagesAsync(db, own.TemplateVersionId, ct);

            output.WriteLine($"{good} pages, {wrong} with statistics of one row");
            Assert.True(wrong <= good + 60, $"{good} pages, {wrong} with statistics of one row");
        }
        finally
        {
            await alone.DisposeAsync();
        }
    }

    /// <summary>The lowest of five reads, after one that pays for the plan.</summary>
    private static async Task<long> PagesAsync(EcrDbContext db, int version, CancellationToken ct)
    {
        async Task<long> SessionAsync()
            => (await db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").ToListAsync(ct)).Single();

        Assert.NotEmpty(await CrossReadRulesSql.ReadAsync(db, [version], ct));
        var lowest = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var start = await SessionAsync();
            await CrossReadRulesSql.ReadAsync(db, [version], ct);
            lowest = Math.Min(lowest, await SessionAsync() - start);
        }

        return lowest;
    }

    /// <summary>
    /// Tables of one sheet: 12 month columns each (calculated in every second table), of the others every second one is calculated; a
    /// formula for each calculated column, with so many dependencies on columns spread over all these tables.
    /// </summary>
    private static async Task FillAsync(EcrDbContext db, int sheet, int tables, int columns, int dependencies, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($$"""
            SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N INTO #n FROM sys.all_columns;
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            SELECT {{sheet}}, CONCAT(N'FILL', N), N'{"en":"table"}', 1000 + N, 0, 0 FROM #n WHERE N <= {{tables}} ORDER BY N;
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
            SELECT t.Id, CONCAT(N'C', n.N), N'{"en":"The heading of a column","ru":"The heading of a column"}', n.N,
                   CASE WHEN n.N <= 12 THEN IIF(t.Ordinal % 2 = 0, 6, 2) ELSE IIF(n.N % 2 = 0, 8, 2) END, IIF(n.N <= 12, 1, 0), IIF(n.N <= 12, n.N, NULL)
              FROM cfg.TableDef AS t JOIN #n AS n ON n.N <= {{columns}}
             WHERE t.SheetDefId = {{sheet}} AND t.Code LIKE N'FILL%'
             ORDER BY t.Id, n.N;
            IF {{dependencies}} > 0
            BEGIN
                INSERT INTO cfg.FormulaDef (TableDefId, Scope, Expression, ColumnDefId)
                SELECT c.TableDefId, 0, N'1', c.Id FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                 WHERE t.SheetDefId = {{sheet}} AND t.Code LIKE N'FILL%' AND c.DataType IN (6, 8) ORDER BY c.Id;
                WITH c AS (SELECT c.Id, c.TableDefId, ROW_NUMBER() OVER (ORDER BY c.Id) AS N FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                            WHERE t.SheetDefId = {{sheet}} AND t.Code LIKE N'FILL%')
                INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
                SELECT 0, f.Id, 0, c.TableDefId, c.Id, n.N
                  FROM cfg.FormulaDef AS f JOIN cfg.TableDef AS t ON t.Id = f.TableDefId JOIN #n AS n ON n.N <= {{dependencies}}
                  JOIN c ON c.N = 1 + (f.Id * 7 + n.N * 101) % ({{tables}} * {{columns}})
                 WHERE t.SheetDefId = {{sheet}} AND t.Code LIKE N'FILL%';
            END
            """, ct);
    }

    private static async Task<int> ColumnAsync(EcrDbContext db, int table, int ordinal, CellDataType type, byte? month, bool deleted, CancellationToken ct)
    {
        var column = new ColumnDef(
            table, Domain.ValueObjects.EcrCode.Create(string.Create(CultureInfo.InvariantCulture, $"X{ordinal}")),
            new Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "x" }), ordinal, type);
        if (month is { } m)
        {
            column.SetMonth(true, m);
        }

        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync(ct);
        if (deleted)
        {
            await db.ColumnDefs.Where(c => c.Id == column.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);
        }

        return column.Id;
    }

    private static async Task<int> FormulaAsync(EcrDbContext db, int table, int column, CancellationToken ct)
    {
        var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(column);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync(ct);
        return formula.Id;
    }

    private static Task<int> DependencyAsync(EcrDbContext db, int formula, byte kind, int? table, int? column, short? offset, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, PeriodOffset, SortOrder)
            VALUES (0, {formula}, {kind}, {table}, {column}, {offset}, 0)
            """, ct);

    /// <summary>The rule as it was written first, with <c>EXISTS</c> for each dependency; kept here to compare with.</summary>
    private static async Task<List<RecalculationJob.CrossReadDependency>> FirstRuleAsync(EcrDbContext db, int[] versions, CancellationToken ct)
    {
        const CellDataType formula = CellDataType.Formula;
        const CellDataType calculated = CellDataType.Calculated;
        var found = await (
                from d in db.FormulaDependencies.AsNoTracking()
                join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals f.Id
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
                where versions.Contains(sh.TemplateVersionId) && !f.IsDeleted
                join c in db.ColumnDefs.AsNoTracking() on d.ColumnDefId equals (int?)c.Id into cs
                from c in cs.DefaultIfEmpty()
                select new
                {
                    Kind = d.DependsOnKind,
                    Offset = d.PeriodOffset,
                    Column = (int?)c.Id,
                    Computed = c == null || c.DataType == formula || c.DataType == calculated,
                    MonthColumn = c != null && c.IsMonthColumn,
                    Month = c == null ? null : c.MonthNumber,
                    TableHasComputedMonths = d.TableDefId != null
                        && db.ColumnDefs.Any(x => x.TableDefId == d.TableDefId && !x.IsDeleted && x.IsMonthColumn
                                                  && (x.DataType == formula || x.DataType == calculated)),
                    AnnualOfRoutedTable = c != null && !c.IsMonthColumn
                        && db.ColumnDefs.Any(x => x.TableDefId == c.TableDefId && !x.IsDeleted && x.IsMonthColumn),
                })
            .Where(x => x.Computed && ((x.Offset != null && x.Offset != 0) || x.MonthColumn || x.AnnualOfRoutedTable
                                       || (x.Column == null && x.TableHasComputedMonths)))
            .Distinct()
            .ToListAsync(ct);
        return [.. found.Select(x => new RecalculationJob.CrossReadDependency(
            x.Kind, x.Offset, x.Column, x.MonthColumn, x.Month, x.TableHasComputedMonths, x.AnnualOfRoutedTable))];
    }
}
