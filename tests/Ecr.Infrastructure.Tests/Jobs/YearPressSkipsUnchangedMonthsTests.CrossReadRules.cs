// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.CrossReadRules.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-recalc-chain (AC-2): перелік міжмісячних залежностей формул (<c>CrossReadRulesAsync</c>) — одним згрупованим
/// підзапитом таблиць із місячними колонками замість корельованого EXISTS на кожну залежність. Рядки ті самі, що давав
/// попередній запит (його копія — <see cref="LegacyRulesAsync"/>), на всіх формах залежності: зсув періоду, місячна колонка,
/// річна колонка маршрутизованої таблиці, залежність від таблиці з обчислюваними місяцями й без них, введена колонка.
/// </summary>
/// <remarks>
/// МУТАЦІЯ (локально): у новому запиті <c>AnnualOfRoutedTable</c> без умови <c>rc != null</c> — червоний (річна колонка
/// немаршрутизованої таблиці потрапляє в перелік).
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    [Fact]
    public async Task Перелік_міжмісячних_залежностей_той_самий_що_з_корельованим_EXISTS()
    {
        var (builder, document) = await ArrangeAsync();

        // Друга таблиця того самого аркуша — без місячних колонок (не маршрутизована).
        int plainTable;
        await using (var db = Sql.CreateContext())
        {
            var table = new TableDef(
                document.SheetDefId, EcrCode.Create($"PLAIN_{Guid.NewGuid().ToString("N")[..8]}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "plain" }), 2, TableLayoutKind.Static, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            plainTable = table.Id;
        }

        var monthCalc = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: 7);
        var annualCalc = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: null);
        var annualInput = await ColumnAsync(document.TableDefId, CellDataType.Decimal, month: null);
        var plainCalc = await ColumnAsync(plainTable, CellDataType.Formula, month: null);

        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: monthCalc, offset: null);
        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: annualCalc, offset: null);
        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: annualInput, offset: -1);
        await DependencyAsync(document.TableDefId, kind: 0, table: plainTable, column: plainCalc, offset: null);
        await DependencyAsync(document.TableDefId, kind: 0, table: plainTable, column: plainCalc, offset: 2);
        await DependencyAsync(document.TableDefId, kind: 1, table: document.TableDefId, column: null, offset: null);
        await DependencyAsync(document.TableDefId, kind: 1, table: plainTable, column: null, offset: null);
        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: document.MonthColumnDefIds[0], offset: 1);

        await using var read = builder.CreateContext();
        var job = NewJob(builder, read, Press, null, null, null);

        var actual = await job.CrossReadRulesAsync([document.TemplateVersionId], CancellationToken.None);
        var expected = await LegacyRulesAsync(read, document.TemplateVersionId);

        Assert.NotNull(actual);
        Assert.Equal(expected.Count, actual!.Count);
        Assert.Equal(
            expected.OrderBy(x => x.ToString(), StringComparer.Ordinal),
            actual.OrderBy(x => x.ToString(), StringComparer.Ordinal));

        // Перелік не вироджений: є і річна колонка маршрутизованої таблиці, і залежність від таблиці з обчислюваними місяцями,
        // а річна колонка таблиці без місяців (без зсуву) — ні.
        Assert.Contains(actual, x => x.Column == annualCalc && x.AnnualOfRoutedTable);
        Assert.Contains(actual, x => x.Column == null && x.TableHasComputedMonths);
        Assert.Contains(actual, x => x.Column == monthCalc && x.MonthColumn && x.Month == 7);
        Assert.DoesNotContain(actual, x => x.Column == plainCalc && (x.Offset ?? 0) == 0);
    }

    /// <summary>Колонка таблиці <paramref name="tableDefId"/>; <paramref name="month"/> — місячна колонка цього місяця.</summary>
    private async Task<int> ColumnAsync(int tableDefId, CellDataType type, byte? month)
    {
        await using var db = Sql.CreateContext();
        var column = new ColumnDef(
            tableDefId, EcrCode.Create($"C_{Guid.NewGuid().ToString("N")[..8]}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "c" }), 100, type);
        if (month is { } m)
        {
            column.SetMonth(true, m);
        }

        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        return column.Id;
    }

    /// <summary>Формула таблиці <paramref name="ownerTable"/> з однією залежністю.</summary>
    private async Task DependencyAsync(int ownerTable, byte kind, int table, int? column, short? offset)
    {
        var target = await ColumnAsync(ownerTable, CellDataType.Formula, month: null);
        await using var db = Sql.CreateContext();
        var formula = new FormulaDef(ownerTable, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(target);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula.Id, kind, table, null, column, null, offset, 0));
        await db.SaveChangesAsync();
    }

    /// <summary>Попередній запит (до AC-2) дослівно: корельовані EXISTS на <c>cfg.ColumnDef</c>.</summary>
    private static async Task<List<RecalculationJob.CrossReadDependency>> LegacyRulesAsync(EcrDbContext db, int versionId)
    {
        const CellDataType formula = CellDataType.Formula;
        const CellDataType calculated = CellDataType.Calculated;
        List<int> ids = [versionId];
        var found = await (
                from d in db.FormulaDependencies.AsNoTracking()
                join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals f.Id
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
                where ids.Contains(sh.TemplateVersionId) && !f.IsDeleted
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
            .ToListAsync();
        return [.. found.Select(x => new RecalculationJob.CrossReadDependency(
            x.Kind, x.Offset, x.Column, x.MonthColumn, x.Month, x.TableHasComputedMonths, x.AnnualOfRoutedTable))];
    }
}
