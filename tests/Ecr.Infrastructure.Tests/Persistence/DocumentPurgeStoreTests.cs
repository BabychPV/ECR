using Ecr.Application.Documents;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ 29.11 (document-purge): факти видалення документа з даними (<see cref="DocumentPurgeStore"/>) — залежні B80 і мапи
/// подій з бази.
/// </summary>
/// <remarks>
/// ⛔ На відміну від видалення проєкту, залежний — будь-який ІНШИЙ документ, зокрема ТОГО САМОГО проєкту: проєкт лишається,
/// а з ним і його споживач.
/// Мутаційний доказ (локально): у <c>DocumentPurgeStore.ReadFactsAsync</c> передати <c>excludeProjectId: row.ProjectId</c>
/// (семантика проєкту) — червоніє <see cref="Документ_джерело_B80_дає_залежних_і_з_того_самого_проєкту"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentPurgeStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime At = new(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Документ_джерело_B80_дає_залежних_і_з_того_самого_проєкту()
    {
        const int Year = 2026;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(periodKey: (Year * 100) + 1, columnCount: 1, rowCount: 1);
        var consumer = await builder.BuildAsync(periodKey: (Year * 100) + 1, columnCount: 1, rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        long ownConsumerId;
        await using (var db = builder.CreateContext())
        {
            var table = new TableDef(
                source.SheetDefId, EcrCode.Create("FG_Internal"), Name("FG_Internal"), 50,
                TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            await DependencyGraphTestKit.MakeSourceTableAsync(db, table.Id);
            var instanceId = await new BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(source.PeriodKey, instanceId, source.DocumentId, table.Id, At));

            await db.Templates.Where(x => x.Id == source.TemplateId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.SingleDocumentPerProject, true));

            // Документ шаблону-споживача в ТОМУ САМОМУ проєкті, що й джерело: проєкт лишається — отже, залежний.
            var own = new Document(source.ProjectId, $"OWN{tag}", 1, At);
            db.Documents.Add(own);
            await db.SaveChangesAsync();
            var ownInstance = await new BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(source.PeriodKey, ownInstance, own.Id, consumer.TableDefId, At));
            await db.SaveChangesAsync();
            ownConsumerId = own.Id;
        }

        var graph = Graph(new TemplateDependency(source.TemplateId, consumer.TemplateId, default, true, false, Direct: true));

        await using var read = builder.CreateContext();
        var facts = await Store(read, graph).ReadFactsAsync(source.DocumentId, lockForDelete: false, CancellationToken.None);

        // Правило (координатор 30.11): пряме посилання зв'язує документи лише в межах проєкту; інший проєкт — не залежний.
        var sourceCode = await read.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        var dependant = Assert.Single(facts!.Dependants);
        Assert.Equal(ownConsumerId, dependant.DocumentId);
        Assert.Equal($"Source:{sourceCode}:{Year}", dependant.Reason);
        Assert.DoesNotContain(facts.Dependants, d => d.DocumentId == consumer.DocumentId);
        Assert.Equal(PurgeDocumentHandler.DependantsKey, PurgeDocumentHandler.BlockerKey(facts));

        // Споживач сам нікого не годує: його видаленню залежні не заважають.
        var consumerFacts = await Store(read, graph).ReadFactsAsync(consumer.DocumentId, lockForDelete: false, CancellationToken.None);
        Assert.Empty(consumerFacts!.Dependants);
        Assert.Null(PurgeDocumentHandler.BlockerKey(consumerFacts));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Мапа_подій_на_документ_блокує_а_неіснуючий_документ_null()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = builder.CreateContext();
        var source = new Ecr.Domain.Entities.External.DataSource(
            EcrCode.Create($"DSRC{tag}"), Name("purge"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new Ecr.Domain.Entities.External.SourceEntity(source.Id, $"DEnt{tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO ext.SourceEventMap (SourceEntityId, DocumentId, TableDefId, VolumeMode, IsActive) VALUES ({entity.Id}, {a.DocumentId}, {a.TableDefId}, 0, 1)");

        var facts = await Store(db, Graph()).ReadFactsAsync(a.DocumentId, lockForDelete: true, CancellationToken.None);
        Assert.Equal(a.DocumentId, Assert.Single(facts!.EventMaps).DocumentId);
        Assert.Equal(PurgeDocumentHandler.EventMapKey, PurgeDocumentHandler.BlockerKey(facts));

        Assert.Null(await Store(db, Graph()).ReadFactsAsync(long.MaxValue - 3, lockForDelete: false, CancellationToken.None));

        await db.Database.ExecuteSqlAsync($"DELETE FROM ext.SourceEventMap WHERE DocumentId = {a.DocumentId}");
    }

    /// <summary>
    /// ✎ hse400-direct-ref AC-22: документ-джерело прямого посилання (<c>DOCVALUE</c>) — залежний документ ТОГО САМОГО проєкту
    /// блокує видалення; документ того ж шаблону в іншому проєкті (він читає СВІЙ HSE400) — ні.
    /// І коли є новіший документ-джерело іншого проєкту (вибір «в усіх проєктах» узяв би його).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "hse400-direct-ref-AC-22")]
    public async Task Документ_джерело_DOCVALUE_блокує_споживач_свого_проєкту()
    {
        const int Year = 2026;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(periodKey: (Year * 100) + 1, columnCount: 1, rowCount: 1);
        var consumer = await builder.BuildAsync(periodKey: (Year * 100) + 1, columnCount: 1, rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        long ownConsumerId;
        await using (var db = builder.CreateContext())
        {
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            async Task InstanceAsync(long documentId, int tableId)
                => db.TableInstances.Add(new TableInstance(
                    source.PeriodKey, await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None), documentId, tableId, At));

            await db.Templates.Where(x => x.Id == source.TemplateId).ExecuteUpdateAsync(s => s.SetProperty(x => x.SingleDocumentPerProject, true));
            var table = new TableDef(
                source.SheetDefId, EcrCode.Create("FG_Internal"), Name("FG_Internal"), 50, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            await DependencyGraphTestKit.MakeSourceTableAsync(db, table.Id);
            await InstanceAsync(source.DocumentId, table.Id);

            var own = new Document(source.ProjectId, $"OWN{tag}", 1, At);

            // Новіший документ-джерело в ІНШОМУ проєкті (споживача): вибір «в усіх проєктах» бере його, а не наш.
            var foreignSource = new Document(consumer.ProjectId, $"FSRC{tag}", 1, At);
            db.Documents.AddRange(own, foreignSource);
            await db.SaveChangesAsync();
            await InstanceAsync(own.Id, consumer.TableDefId);
            await InstanceAsync(foreignSource.Id, table.Id);
            await db.SaveChangesAsync();
            ownConsumerId = own.Id;
        }

        TemplateDependency[] edges =
        [
            new TemplateDependency(source.TemplateId, consumer.TemplateId, default, true, false, Direct: true),
        ];
        var graph = Graph(edges);
        await using var read = builder.CreateContext();
        var facts = await Store(read, graph).ReadFactsAsync(source.DocumentId, lockForDelete: false, CancellationToken.None);

        Assert.Equal([ownConsumerId], facts!.Dependants.Select(d => d.DocumentId));
        Assert.Equal(PurgeDocumentHandler.DependantsKey, PurgeDocumentHandler.BlockerKey(facts));
    }

    private static DocumentPurgeStore Store(EcrDbContext db, IDependencyGraphProvider graph)
        => new(db, new DocumentDeletionStore(db), graph);

    private static IDependencyGraphProvider Graph(params TemplateDependency[] dependencies)
    {
        var snapshot = new DependencyGraphSnapshot("test", [], [], dependencies, [], [], []);
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        graph.GetFreshAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return graph;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
