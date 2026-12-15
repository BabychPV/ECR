// tests/Ecr.Infrastructure.Tests/Persistence/SourceLinksQueryShapeTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ⚡ fx-source-links-perf-b75: «таблиці джерела» — гарячий запит (проблеми документа, ціль подання, оцінка впливу). Після
/// fx-source-tables-month-rule правило «є місячна колонка» стояло корельованим <c>EXISTS</c> по <c>cfg.ColumnDef</c> усередині
/// <c>IN (SELECT … FROM cfg.TableDef …)</c>: на копії live (1473 таблиці, 150 тис. колонок) — ~3,4 млн логічних читань і ~19 с
/// на виклик. Сторож форми SQL (детермінований, без таймінгу) і сторож правила після переписування.
/// </summary>
/// <remarks>
/// ⛔ Мутація: <c>ReadableTableIds</c> назад на «<c>TableDefs</c> + <c>ColumnDefs.Any(…)</c>» — <see cref="Таблиці_джерела_без_корельованого_EXISTS_по_колонках"/> червоний.
/// Без умови <c>!c.IsDeleted</c> або <c>!d.IsDeleted</c> — <see cref="Прибрана_місячна_колонка_чи_таблиця_не_робить_таблицю_джерелом"/> червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class SourceLinksQueryShapeTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Таблиці_джерела_без_корельованого_EXISTS_по_колонках()
    {
        await using var db = sql.CreateContext();

        var text = SourceLinks.TableIdsQuery(db, 1).ToQueryString();

        // Місячні колонки — один напівз'єднаний набір (одне сканування), а не EXISTS на кожен рядок cfg.TableDef.
        Assert.DoesNotContain("EXISTS", text, StringComparison.OrdinalIgnoreCase);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, @"\[ColumnDef\]"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Прибрана_місячна_колонка_чи_таблиця_не_робить_таблицю_джерелом()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, monthColumns: 2, ct: ct);
        var deletedColumn = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);
        var deletedTable = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 2, ct: ct);

        await using var db = sql.CreateContext();
        await db.ColumnDefs.Where(c => c.TableDefId == deletedColumn.TableDefId && c.IsMonthColumn)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);
        await db.TableDefs.Where(d => d.Id == deletedTable.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(d => d.IsDeleted, true), ct);

        var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, ct);

        // Кожна таблиця — один раз, навіть із кількома місячними колонками.
        Assert.Equal([source.TableDefId], tables);
    }
}
