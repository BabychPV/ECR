// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStatesQueryCountTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ integ-recalc-source-skew (review L #1353, MED 1): the snapshot of consumer source states
/// (<see cref="DocumentSourceIssues.SourceStatesJsonAsync"/>, every year-press and run start) - one set of
/// queries for all links: the chosen document, token and fingerprint of each source are not read by a separate per-link query.
/// </summary>
/// <remarks>
/// Mutation: in <c>SourceStatesJsonAsync</c> compute <c>CurrentStatesAsync</c> per source in a loop -> three sources give
/// 4 more calls than one - the test goes red.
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
            $"3 sources: {threeCount.Total} calls, 1 source: {oneCount.Total} - cost grows with the number of links.\n"
            + $"3: {threeCount.Format()}\n1: {oneCount.Format()}");
    }

    /// <summary>Review LOW: the state prefix - one rule for a link and for a graph edge (<c>-EdgeKey</c>).</summary>
    [Fact]
    public void Префікс_стану_зв_язки_і_ребра_той_самий()
    {
        var link = new SourceLink(4321, "HSE400", DocumentSourceState.Any, default, RecalculateDependents: true);

        Assert.Equal("t4321", link.StatePrefix);
        Assert.Equal(link.StatePrefix, SourceLink.StatePrefixOfEdge(link.EdgeKey));
    }

    /// <summary>
    /// The "no hardcode" rule (#1353): the fingerprint cache limit comes from the setting
    /// (<see cref="DocumentSourceIssues.StateCacheLimitKey"/>) and really acts: with a limit of one entry the second read of three
    /// sources recomputes the fingerprints (one more query), with the limit from <c>appsettings.json</c> - tokens only.
    /// </summary>
    /// <remarks>Mutation: in <c>NewStateCache</c> take <c>SizeLimit</c> from the fallback constant instead of the setting - red.</remarks>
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
                $"Limit 1: second read - {tight} calls, limit {before.Limit}: {roomy} - the limit setting does not reach the cache.");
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
