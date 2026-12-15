// tests/Ecr.Infrastructure.Tests/Persistence/SystemHealthExcludeFromSourcesTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ no-hardcode-templates PR6 (L-огляд #1216, LOW): факти джерела HSE400 на сторінці здоров'я не беруть документ проєкту з
/// прапором «не джерело даних» (<c>Project.ExcludeFromSources</c>, колишній код HSE400_GOLD). На реальній базі.
/// </summary>
/// <remarks>Мутація: <c>where !project.ExcludeFromSources</c> → <c>where true</c> у <c>Hse400SourceAsync</c> — червоне.</remarks>
[Collection("SqlServer")]
public sealed class SystemHealthExcludeFromSourcesTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Документ_проєкту_не_джерела_не_дає_фактів_джерела()
    {
        var ct = CancellationToken.None;
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: ct);
        var year = source.PeriodKey.Value / 100;

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        // ✎ no-hardcode PR4: таблицю джерела робить розкладка «місяці в колонках» (дані шаблону), а не код зі списку потоків.
        await db.TableDefs.Where(t => t.Id == source.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns), ct);
        await db.Templates.Where(t => t.Id == source.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true), ct);
        await Hse400DocumentReaderTests.ConsumerEdgeAsync(sql, source);
        var store = new SystemHealthStore(db, NullLogger<SystemHealthStore>.Instance);

        var facts = await store.Hse400SourceAsync(year, ct);
        Assert.NotNull(facts);
        Assert.NotNull(facts.ApprovedMonths);

        await db.Projects.Where(p => p.Id == source.ProjectId).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExcludeFromSources, true), ct);
        var excluded = await store.Hse400SourceAsync(year, ct);
        Assert.NotNull(excluded);
        Assert.Null(excluded.ApprovedMonths);
    }
}
