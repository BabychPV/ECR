using System.Data;
using System.Data.Common;
using Ecr.Adapters.PiAf;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// Огляд #1092 (L): навігаційний токен елемента не є адресою збору, мапінги — першими за будь-якого виду, порожній
/// перелік адрес не рухає watermark, розгортання атрибута шаблону — всередині прогону, елементи шаблону без стелі.
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-10, worktree <c>integ-pi-data-flow-2</c>, кожна окремо, після — відкат):
/// Р1 — у <c>Paths</c> не відкидати шлях із <c>?</c> → червоніє <see cref="Збережений_токен_елемента_читається_за_кодом"/>;
/// Р2 — у <c>Paths</c> перевірка виду перед мапінгами → червоніє <see cref="Мапінги_читаються_за_будь_якого_виду"/>;
/// Р3 — порожні адреси: підсумок без <c>NothingRead</c> → червоніє <see cref="Без_адрес_прогін_не_рухає_watermark"/>;
/// Р4 — <c>PathsAsync</c> перед <c>StartRunAsync</c> без обробки → червоніє <see cref="Відмова_PI_при_розгортанні_закриває_прогін_Degraded"/>;
/// Р5 — <c>ReadAllTemplateElementsAsync</c> лише перша сторінка → червоніє <see cref="Елементи_шаблону_читаються_сторінками_без_стелі"/>.
/// </remarks>
public sealed class PiSqlClientCatalogReview2Tests
{
    private const string Requirement = "ФВ-13.13";

    private static readonly DateTime From = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Збережений_токен_елемента_читається_за_кодом()
    {
        // Рядки, збережені до виправлення клієнта: EntityPath = `?element=<ID>` (навігаційний токен).
        var element = new SourceEntity(5, "0001", RegistrySourceKind.External, SourceEntityKind.Element);
        element.Describe(null, PiSqlClientDataSource.ElementNode(Guid.NewGuid().ToString()));

        Assert.Equal(["0001"], CollectionRunner.Paths(element, []));

        var attribute = new SourceEntity(5, "0001|Name_En", RegistrySourceKind.External, SourceEntityKind.Attribute);
        attribute.Describe(null, "?template=PermitMetaDataArea");
        Assert.Equal(["0001|Name_En"], CollectionRunner.Paths(attribute, []));
    }

    [Theory]
    [Trait("Requirement", Requirement)]
    [InlineData(SourceEntityKind.EventTemplate)]
    [InlineData(SourceEntityKind.EventTemplateAttribute)]
    [InlineData(SourceEntityKind.ElementTemplate)]
    [InlineData(SourceEntityKind.TemplateView)]
    public void Мапінги_читаються_за_будь_якого_виду(SourceEntityKind kind)
    {
        var entity = new SourceEntity(5, "HSE_401_Air", RegistrySourceKind.External, kind);

        Assert.Equal(
            ["E1|Flow", "E2|Flow"],
            CollectionRunner.Paths(entity, [EntityFieldMap.ToColumn(1, "E1|Flow", 10), EntityFieldMap.ToColumn(1, "E2|Flow", 11)]));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Без_адрес_прогін_не_рухає_watermark()
    {
        var world = new RunWorld(new SourceEntity(5, "PermitMetaDataArea", RegistrySourceKind.External, SourceEntityKind.ElementTemplate));

        var summary = await world.RunAsync();

        // Задача фіксує прогін без watermark за `NothingRead`; рядок прогону — чесний «Succeeded», не Degraded.
        Assert.Equal((0, false, true), (summary.PointsWritten, summary.Degraded, summary.NothingRead));
        await world.Store.Received(1).FinishRunAsync(77L, "Succeeded", 0, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Відмова_PI_при_розгортанні_закриває_прогін_Degraded()
    {
        var world = new RunWorld(
            new SourceEntity(5, "PermitMetaDataArea|Name_En", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute));
        world.Source.ExpandTemplateAttributeAsync(default, default!, default)
            .ThrowsAsyncForAnyArgs(new HttpRequestException("pi-sql.example:5461 refused"));

        var summary = await world.RunAsync();

        Assert.Equal((0, true), (summary.PointsWritten, summary.Degraded));
        await world.Store.ReceivedWithAnyArgs(1).StartRunAsync(default, default, default, default, default, default);
        await world.Store.Received(1).FinishRunAsync(
            77L, "Degraded", 0, Arg.Is<string>(m => m.Contains("ECR-INT-0503", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
        await world.Source.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Елементи_шаблону_читаються_сторінками_без_стелі()
    {
        var names = Enumerable.Range(0, (PiSqlClientDataSource.TemplateElementsPageSize * 2) + 500)
            .Select(i => $"E{i:D5}")
            .ToList();
        var commands = new List<PiSqlClientDataSource.CatalogCommand>();

        var result = await Adapter().ReadAllTemplateElementsAsync(
            "PIAF", "PermitMetaDataArea", (command, read) => Serve(command, names, commands, read), CancellationToken.None);

        Assert.Equal(names, result);
        Assert.Equal(3, commands.Count);
        Assert.DoesNotContain("e.Name > ?", commands[0].Text, StringComparison.Ordinal);
        Assert.Contains("e.Name > ?", commands[1].Text, StringComparison.Ordinal);
        Assert.Equal(
            [names[PiSqlClientDataSource.TemplateElementsPageSize - 1], names[(PiSqlClientDataSource.TemplateElementsPageSize * 2) - 1]],
            commands.Skip(1).Select(c => c.Parameters[^1].Value));

        // Перевизначений текст — одним читанням, але теж без стелі.
        commands.Clear();
        var custom = await Adapter(("PiSqlClient:TemplateElementsQuery", "SELECT custom WHERE t = ?"))
            .ReadAllTemplateElementsAsync(
                "PIAF", "PermitMetaDataArea", (command, read) => Serve(command, names, commands, read), CancellationToken.None);
        Assert.Equal(names.Count, custom.Count);
        Assert.Equal("SELECT custom WHERE t = ?", Assert.Single(commands).Text);
    }

    /// <summary>Підставний RTQP: рядки з іменем, більшим за ключ сторінки (останній параметр <c>after</c>).</summary>
    private static Task<PiSqlClientDataSource.TemplateElementPage> Serve(
        PiSqlClientDataSource.CatalogCommand command,
        IReadOnlyList<string> names,
        List<PiSqlClientDataSource.CatalogCommand> commands,
        Func<DbDataReader, Task<PiSqlClientDataSource.TemplateElementPage>> read)
    {
        commands.Add(command);
        var after = command.Parameters.FirstOrDefault(p => p.Name == "after")?.Value as string;
        var table = new DataTable();
        table.Columns.Add("ElementName", typeof(string));
        foreach (var name in names.Where(n => after is null || string.CompareOrdinal(n, after) > 0))
        {
            table.Rows.Add(name);
        }

        return read(table.CreateDataReader());
    }

    private static PiSqlClientDataSource Adapter(params (string Key, string? Value)[] values)
    {
        var settings = Substitute.For<ISecretProvider>();
        settings.Find(Arg.Any<string>()).Returns((string?)null);
        foreach (var (key, value) in values)
        {
            settings.Find(key).Returns(value);
        }

        return new PiSqlClientDataSource(Substitute.For<ICollectionStore>(), Substitute.For<ISecretProvider>(), settings);
    }

    /// <summary>Прогін збору з підставним сховищем і джерелом PI SQL Client.</summary>
    private sealed class RunWorld
    {
        public RunWorld(SourceEntity entity)
        {
            Store.FindSourceEntityAsync(42, Arg.Any<CancellationToken>()).Returns(entity);
            Store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DataSource(
                EcrCode.Create("PIAF"),
                new LocalizedText(new Dictionary<string, string> { ["uk"] = "PI AF" }),
                ExternalTransport.PiSqlClient,
                "pi-sql.example",
                "PiAf.Primary"));
            Store.GetFieldMapsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
            Store.GetCoverageAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns([new TimeInterval(From.AddDays(-60), From)]);
            Store.StartRunAsync(default, default, default, default, default, default).ReturnsForAnyArgs(77L);
            Source.Transport.Returns(ExternalTransport.PiSqlClient);
        }

        public ICollectionStore Store { get; } = Substitute.For<ICollectionStore>();

        public IExternalDataSource Source { get; } = Substitute.For<IExternalDataSource>();

        public Task<CollectionRunSummary> RunAsync()
        {
            var catalog = Substitute.For<IUnitCatalog>();
            catalog.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
                new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, int>(StringComparer.Ordinal)));

            var runner = new CollectionRunner(
                [Source],
                new SourceUnitConverter(new UnitConverter(), catalog),
                new CatchUpPlanner(Store, new TestClock(From.AddDays(1))),
                Store);

            return runner.RunAsync(42, From, From.AddDays(1), Substitute.For<IJobProgress>(), CancellationToken.None);
        }
    }
}
