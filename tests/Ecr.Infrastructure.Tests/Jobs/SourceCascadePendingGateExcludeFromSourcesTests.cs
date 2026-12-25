// tests/Ecr.Infrastructure.Tests/Jobs/SourceCascadePendingGateExcludeFromSourcesTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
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

    /// <summary>
    /// The search of one year chooses the document that the query over all years does: the newest one with a table of the source in the year,
    /// whether it names the template or has the main one of the project. A newer document without a table and one of another year are not chosen.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-1")]
    public async Task Search_of_one_year_chooses_the_same_document_as_of_all_years()
    {
        var ct = CancellationToken.None;
        var main = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: ct);
        var named = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(main.PeriodKey.Value, ct: ct);
        var year = main.PeriodKey.Value / 100;
        int[] keys = [-main.TemplateId, -named.TemplateId];
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await DependencyGraphTestKit.MakeSourceTableAsync(db, main.TableDefId, ct);
        await DependencyGraphTestKit.MakeSourceTableAsync(db, named.TableDefId, ct);
        var gate = new SourceCascadePendingGate(db, gateCache: null, Substitute.For<IDependencyGraphProvider>());
        await SameAsync((main.TemplateId, main.DocumentId));

        // Each next one is newer; the period 99 is a key of the year that is no month.
        var first = await AddAsync(named.TemplateId, named.TableDefId, (year * 100) + 1);
        await SameAsync((main.TemplateId, main.DocumentId), (named.TemplateId, first));
        var plain = await AddAsync(null, main.TableDefId, (year * 100) + 12);
        var second = await AddAsync(named.TemplateId, named.TableDefId, (year * 100) + 99);
        await SameAsync((main.TemplateId, plain), (named.TemplateId, second));
        await AddAsync(named.TemplateId, named.TableDefId, period: null);
        await AddAsync(named.TemplateId, named.TableDefId, ((year + 1) * 100) + 1);
        await SameAsync((main.TemplateId, plain), (named.TemplateId, second));

        async Task SameAsync(params (int Template, long Document)[] expected)
        {
            var all = await gate.ChosenDirectAsync([.. keys], main.ProjectId, ct);
            var one = await gate.ChosenDirectAsync([.. keys], main.ProjectId, ct, year);
            Assert.Equal(expected.OrderBy(e => e.Template), one.Select(c => (-c.Key.Edge, c.Value)).OrderBy(c => c.Item1));
            Assert.Equal(all.Where(c => c.Key.Year == year).OrderBy(c => c.Key.Edge), one.OrderBy(c => c.Key.Edge));
        }

        async Task<long> AddAsync(int? template, int table, int? period)
        {
            var document = new Document(main.ProjectId, $"CHS{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow, template);
            db.Documents.Add(document);
            await db.SaveChangesAsync(ct);
            if (period is { } key)
            {
                var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, ct);
                db.TableInstances.Add(new TableInstance(new PeriodKey(key), id, document.Id, table, DateTime.UtcNow));
                await db.SaveChangesAsync(ct);
            }

            return document.Id;
        }
    }
}
