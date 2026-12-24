// tests/Ecr.Infrastructure.Tests/Jobs/SourceCascadePendingGateExcludeFromSourcesTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR6 (L-огляд #1216, LOW): ворота каскаду не обирають джерелом прямого посилання документ проєкту з
/// прапором «не джерело даних» (<c>Project.ExcludeFromSources</c>, колишній код HSE400_GOLD). На реальній базі.
/// </summary>
/// <remarks>Мутація: <c>where !p.ExcludeFromSources</c> → <c>where true</c> у <c>ChosenDirectAsync</c> — червоне.</remarks>
[Collection("SqlServer")]
public sealed class SourceCascadePendingGateExcludeFromSourcesTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Документ_проєкту_не_джерела_не_обирається_джерелом_прямого_посилання()
    {
        var ct = CancellationToken.None;
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: ct);
        var edge = -source.TemplateId;
        var year = source.PeriodKey.Value / 100;

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        // ✎ fx-source-tables-month-rule: таблицю джерела робить місячна колонка (дані шаблону), а не код і не розкладка.
        await DependencyGraphTestKit.MakeSourceTableAsync(db, source.TableDefId, ct);
        var gate = new SourceCascadePendingGate(db, gateCache: null, Substitute.For<IDependencyGraphProvider>());

        var chosen = await gate.ChosenDirectAsync([edge], source.ProjectId, ct);
        Assert.Equal(source.DocumentId, chosen[(edge, year)]);
        Assert.Equal(source.DocumentId, (await gate.ChosenDirectAsync([edge], source.ProjectId, ct, year))[(edge, year)]);
        Assert.Empty(await gate.ChosenDirectAsync([edge], source.ProjectId, ct, year + 1));

        await db.Projects.Where(p => p.Id == source.ProjectId).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExcludeFromSources, true), ct);
        Assert.Empty(await gate.ChosenDirectAsync([edge], source.ProjectId, ct));
    }
}
