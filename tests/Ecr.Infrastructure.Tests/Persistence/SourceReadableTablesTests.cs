// tests/Ecr.Infrastructure.Tests/Persistence/SourceReadableTablesTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ no-hardcode-templates PR4 / fx-source-tables-month-rule: які таблиці шаблону-джерела читає <c>DOCVALUE</c> — з даних шаблону (є місячна
/// колонка; розкладка сама — ні: «місяці в колонках» = 0 є умовчанням), а не зі
/// списку кодів потоків; яке джерело показує сторінка здоров'я — з ребер <c>DOCVALUE</c>, а не з коду шаблону в налаштуваннях.
/// Коди таблиць і шаблонів — синтетичні (жоден не з колишнього списку). На реальній базі.
/// </summary>
/// <remarks>
/// ⛔ Мутації: <c>ReadableTableIds</c> з гілкою «розкладка MonthsInColumns» — <see cref="Таблиця_без_місячної_колонки_не_таблиця_джерела"/>
/// і <see cref="Шаблон_один_документ_з_місячною_колонкою_будь_якого_коду_є_джерелом"/> червоні; health без фільтра «є ребро DOCVALUE» — <see cref="Здоров_я_бере_джерело_з_ребра_DOCVALUE"/> червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class SourceReadableTablesTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Таблиця_без_місячної_колонки_не_таблиця_джерела()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);

        // Розкладка за умовчанням («місяці в колонках»), але без місячної колонки — читачеві нічого читати.
        var notes = await builder.AddTableAsync(source, TableLayoutKind.MonthsInColumns, monthColumns: 0, ct: ct);

        await using var db = sql.CreateContext();
        var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, ct);

        Assert.Equal([source.TableDefId], tables);
        Assert.DoesNotContain(notes.TableDefId, tables);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Шаблон_один_документ_з_місячною_колонкою_будь_якого_коду_є_джерелом()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var withMonths = await builder.BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);
        var withoutMonths = await builder.BuildAsync(layoutKind: TableLayoutKind.MonthsInColumns, ct: ct);

        await using var db = sql.CreateContext();
        await db.Templates.Where(t => t.Id == withMonths.TemplateId || t.Id == withoutMonths.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true), ct);

        var links = await SourceLinks.LoadAsync(db, ct);
        Assert.Contains(links, l => l.SourceTemplateId == withMonths.TemplateId);
        Assert.DoesNotContain(links, l => l.SourceTemplateId == withoutMonths.TemplateId);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Здоров_я_бере_джерело_з_ребра_DOCVALUE()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(periodKey: 203001, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 1, ct: ct);
        await using var db = sql.CreateContext();
        await db.Templates.Where(t => t.Id == source.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true), ct);
        var store = new SystemHealthStore(db, NullLogger<SystemHealthStore>.Instance) { OnlySourceTemplates = [source.TemplateId] };

        // Джерело є (LoadAsync), але його ніхто не читає — фактів немає.
        var before = await store.SourceDocumentAsync(2030, ct);

        await SourceDocumentReaderTests.ConsumerEdgeAsync(sql, source);
        var after = await store.SourceDocumentAsync(2030, ct);

        Assert.NotNull(after);
        Assert.NotNull(after.ApprovedMonths);
        Assert.Null(before);
    }
}
