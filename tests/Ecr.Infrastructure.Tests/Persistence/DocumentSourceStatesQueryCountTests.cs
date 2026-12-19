// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStatesQueryCountTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ integ-recalc-source-skew (огляд L #1353, MED 1): знімок стану джерел споживача
/// (<see cref="DocumentSourceIssues.SourceStatesJsonAsync"/>, кожне натискання кнопки року й старт прогону) — один набір
/// запитів на всі зв'язки: обраний документ, токен і відбиток кожного джерела не читаються окремим запитом на зв'язку.
/// </summary>
/// <remarks>
/// Мутація: у <c>SourceStatesJsonAsync</c> рахувати <c>CurrentStatesAsync</c> по одному джерелу в циклі → три джерела дають
/// на 4 звернення більше, ніж одне, — тест червоніє.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DocumentSourceStatesQueryCountTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Кількість_звернень_до_БД_не_росте_з_кількістю_джерел()
    {
        var one = await WorldAsync(extraSources: 0);
        var three = await WorldAsync(extraSources: 2);

        var (oneCount, oneJson) = await CountAsync(one.Land.DocumentId);
        var (threeCount, threeJson) = await CountAsync(three.Land.DocumentId);

        Assert.Single(Keys(oneJson));
        Assert.Equal(3, Keys(threeJson).Count);
        Assert.True(
            threeCount.Total <= oneCount.Total,
            $"3 джерела: {threeCount.Total} звернень, 1 джерело: {oneCount.Total} — вартість росте з кількістю зв'язок.\n"
            + $"3: {threeCount.Format()}\n1: {oneCount.Format()}");
    }

    /// <summary>LOW огляду: префікс стану — одне правило для зв'язки і для ребра графа (<c>-EdgeKey</c>).</summary>
    [Fact]
    public void Префікс_стану_зв_язки_і_ребра_той_самий()
    {
        var link = new SourceLink(4321, "HSE400", DocumentSourceState.Any, default, RecalculateDependents: true);

        Assert.Equal("t4321", link.StatePrefix);
        Assert.Equal(link.StatePrefix, SourceLink.StatePrefixOfEdge(link.EdgeKey));
    }

    /// <summary>
    /// Правило «без хардкоду» (#1353): межа кешу відбитків — з налаштування
    /// (<see cref="DocumentSourceIssues.StateCacheLimitKey"/>) і справді діє: з межею в один запис друге читання трьох
    /// джерел знову рахує відбитки (на запит більше), із межею з <c>appsettings.json</c> — лише токени.
    /// </summary>
    /// <remarks>Мутація: у <c>NewStateCache</c> взяти <c>SizeLimit</c> із запасної константи замість налаштування — червоний.</remarks>
    [Fact]
    public async Task Межа_кешу_відбитків_з_налаштування_діє()
    {
        var world = await WorldAsync(extraSources: 2);
        var before = DocumentSourceIssues.CurrentStateCacheSettings;
        try
        {
            var roomy = await SecondReadCommandsAsync(world.Land.DocumentId);
            DocumentSourceIssues.ConfigureStateCache(before with { Limit = 1 });
            var tight = await SecondReadCommandsAsync(world.Land.DocumentId);

            Assert.True(
                tight > roomy,
                $"Межа 1: друге читання — {tight} звернень, межа {before.Limit}: {roomy} — налаштування межі не доходить до кешу.");
        }
        finally
        {
            DocumentSourceIssues.ConfigureStateCache(before);
        }
    }

    private async Task<int> SecondReadCommandsAsync(long documentId)
    {
        DocumentSourceIssues.ClearStateCache();
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var issues = new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db));
        await issues.SourceStatesJsonAsync(documentId, [2099], CancellationToken.None);
        counter.Tally.Reset();
        await issues.SourceStatesJsonAsync(documentId, [2099], CancellationToken.None);
        return counter.Tally.Snapshot().Total;
    }

    private static List<string> Keys(string json)
        => [.. System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json)!.Keys.Select(k => k[..k.LastIndexOf(':')]).Distinct()];

    private async Task<SourceIssueWorld.World> WorldAsync(int extraSources)
    {
        var extras = new List<TestDocument>();
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any, async (db, land, code) =>
        {
            var codes = new List<string> { code };
            var builder = new TestDocumentBuilder(sql.ConnectionString);
            for (var k = 0; k < extraSources; k++)
            {
                var source = await builder.BuildAsync(periodKey: SourceIssueWorld.March, monthColumns: 12);
                await Jobs.SourceDependencyWorld.MakeSourceAsync(sql, source.TemplateId);
                codes.Add(await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync());
                extras.Add(source);
            }

            var formula = new FormulaDef(
                land.TableDefId, FormulaScope.Column,
                string.Join(" + ", codes.Select(c => $"DOCVALUE('{c}', 'FG_Internal', 'Density20')")), ExpressionDialect.Template);
            formula.AssignColumn(land.ColumnDefIds[1]);
            db.FormulaDefs.Add(formula);
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == land.TemplateVersionId);
            if (version.Status == TemplateVersionStatus.Draft)
            {
                version.Publish(1, DateTime.UtcNow);
            }

            await db.SaveChangesAsync();
        });

        foreach (var extra in extras)
        {
            await Jobs.SourceDependencyWorld.MoveAsync(sql, extra.DocumentId, world.Source.ProjectId);
        }

        return world;
    }

    private async Task<(CommandTallySnapshot Count, string Json)> CountAsync(long documentId)
    {
        DocumentSourceIssues.ClearStateCache();
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var issues = new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db));
        counter.Tally.Reset();
        var json = await issues.SourceStatesJsonAsync(documentId, [2099], CancellationToken.None);
        return (counter.Tally.Snapshot(), json);
    }
}
