using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ all1217-pi-data-flow: імена елементів AF не унікальні (живе джерело: два «1300-EDV-001» у різних гілках) — збір
/// адресує елемент його ID. AC-0 — однойменні елементи; AC-U — інший шаблон з унікальними іменами (адреси не змінюються).
/// </summary>
/// <remarks>
/// Мутації (кожна червоніє тут): (M1) <c>ElementAddresses</c> без суфікса <c>{ID}</c> для однойменних; (M2) запит без
/// <c>ElementId</c> (<c>ElementId = null</c> у <c>CollectionRunner.ReadAsync</c>); (M3) <c>Ambiguous</c> не відмовляє;
/// (M4) хвіст однойменних на межі сторінки не переноситься (<c>nextInclusive = false</c>).
/// </remarks>
public sealed class PiSqlClientElementIdTests
{
    private const string Requirement = "ФВ-13.13";

    private const string Duplicate = "1300-EDV-001";

    private static readonly DateTime From = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", Requirement)]
    public void AC0_однойменні_елементи_шаблону_дають_різні_адреси_з_ID()
    {
        var addresses = PiSqlClientDataSource.ElementAddresses(
            [new(Duplicate, "id-a"), new(Duplicate, "id-b"), new("1300-EDV-002", "id-c")], "Flow");

        Assert.Equal(
            [
                new SourceElementAddress($"{Duplicate}{{id-a}}|Flow", "id-a"),
                new SourceElementAddress($"{Duplicate}{{id-b}}|Flow", "id-b"),
                new SourceElementAddress("1300-EDV-002|Flow", "id-c"),
            ],
            addresses);
    }

    // ✎ огляд L #1312 MED-2: природний ключ точки НІКОЛИ не переїжджає. Елемент, що вже має ключ, лишає його; лише НОВИЙ
    // однойменний елемент отримує `ім'я{ID}`. Власники ключів (адреса → ID) — пам'ять збору (`ext.SourceElementKey`).
    // ⛔ Доказ: ігнорувати `owners` (правило до фіксу: однойменні → усі `{ID}`) — три тести нижче червоні.
    [Fact]
    [Trait("Requirement", Requirement)]
    public void MED2_однойменний_зʼявився_після_збору_наявний_ключ_не_переїжджає()
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [$"{Duplicate}|Flow"] = "id-a" };

        var addresses = PiSqlClientDataSource.ElementAddresses(
            [new(Duplicate, "id-b"), new(Duplicate, "id-a")], "Flow", owners);

        Assert.Equal(
            [
                new SourceElementAddress($"{Duplicate}{{id-b}}|Flow", "id-b"),
                new SourceElementAddress($"{Duplicate}|Flow", "id-a"),
            ],
            addresses);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void MED2_ключ_з_ID_лишається_після_зникнення_двійника_а_ключ_зниклого_нікому_не_передається()
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [$"{Duplicate}|Flow"] = "id-a",
            [$"{Duplicate}{{id-b}}|Flow"] = "id-b",
        };

        // id-a зник з AF: id-b лишає свій ключ `{id-b}`, а новий однойменний id-c не займає чужу історію `ім'я|атрибут`.
        var addresses = PiSqlClientDataSource.ElementAddresses([new(Duplicate, "ID-B"), new(Duplicate, "id-c")], "Flow", owners);

        Assert.Equal([$"{Duplicate}{{id-b}}|Flow", $"{Duplicate}{{id-c}}|Flow"], addresses.Select(a => a.Path));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void MED2_перейменований_елемент_лишає_свій_ключ()
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["0001|Flow"] = "g1" };

        var addresses = PiSqlClientDataSource.ElementAddresses([new("0001-renamed", "g1"), new("0001", "g2")], "Flow", owners);

        Assert.Equal(["0001|Flow", "0001{g2}|Flow"], addresses.Select(a => a.Path));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task MED2_збір_передає_адаптеру_власників_ключів_і_запамʼятовує_нові()
    {
        var world = new World(new SourceEntity(5, "FlareTemplate|Flow", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute));
        var keys = (ISourceElementKeyStore)world.Store;
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [$"{Duplicate}|Flow"] = "id-a" };
        keys.GetElementKeysAsync(42, Arg.Any<CancellationToken>()).Returns(known);
        ((ITemplateElementExpansionSource)world.Source)
            .ExpandTemplateAttributeElementsAsync(5, "FlareTemplate|Flow", Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new SourceElementAddress($"{Duplicate}|Flow", "id-a"),
                new SourceElementAddress($"{Duplicate}{{id-b}}|Flow", "id-b"),
                new SourceElementAddress("0001|Flow", null),
            ]);

        await world.RunAsync();

        await ((ITemplateElementExpansionSource)world.Source).Received(1).ExpandTemplateAttributeElementsAsync(
            5, "FlareTemplate|Flow", Arg.Is<IReadOnlyDictionary<string, string>>(o => o.Count == 1 && o[$"{Duplicate}|Flow"] == "id-a"),
            Arg.Any<CancellationToken>());
        await keys.Received(1).AddElementKeysAsync(
            42,
            Arg.Is<IReadOnlyCollection<SourceElementAddress>>(k => k.Count == 1 && k.Single() == new SourceElementAddress($"{Duplicate}{{id-b}}|Flow", "id-b")),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Requirement", Requirement)]
    [InlineData("1300-EDV-001{id-a}|Flow", "1300-EDV-001", "Flow")]
    [InlineData("0001|Name_En", "0001", "Name_En")]
    [InlineData("A|B|Flow", "A|B", "Flow")]
    public void Адреса_однойменного_елемента_розбирається_на_імʼя_без_ID(string path, string element, string attribute)
        => Assert.Equal((element, attribute), PiSqlClientDataSource.Split(path));

    [Fact]
    [Trait("Requirement", Requirement)]
    public void ACU_інший_шаблон_з_унікальними_іменами_зберігає_адреси()
    {
        var addresses = PiSqlClientDataSource.ElementAddresses(
            [new("0001", "g1"), new("0002", "g2"), new("0003", null)], "Name_En");

        Assert.Equal(["0001|Name_En", "0002|Name_En", "0003|Name_En"], addresses.Select(a => a.Path));
        Assert.Equal(["g1", "g2", null], addresses.Select(a => a.ElementId));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task AC0_збір_атрибута_шаблону_читає_кожен_однойменний_елемент_за_ID()
    {
        var world = new World(new SourceEntity(5, "FlareTemplate|Flow", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute));
        ((ITemplateElementExpansionSource)world.Source)
            .ExpandTemplateAttributeElementsAsync(5, "FlareTemplate|Flow", Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new SourceElementAddress($"{Duplicate}{{id-a}}|Flow", "id-a"),
                new SourceElementAddress($"{Duplicate}{{id-b}}|Flow", "id-b"),
            ]);

        await world.RunAsync();

        Assert.Equal(
            [($"{Duplicate}{{id-a}}|Flow", "id-a"), ($"{Duplicate}{{id-b}}|Flow", "id-b")],
            world.Requests.Select(r => (r.SourcePath, r.ElementId!)).Distinct().Order());
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Визначений_атрибут_елемента_читається_за_ID()
    {
        var entity = new SourceEntity(5, $"{Duplicate}|Flow", RegistrySourceKind.External, SourceEntityKind.Attribute);
        entity.SetElementId("id-b");
        var world = new World(entity);

        await world.RunAsync();

        Assert.All(world.Requests, r => Assert.Equal(("id-b", $"{Duplicate}|Flow"), (r.ElementId, r.SourcePath)));
        Assert.NotEmpty(world.Requests);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task ACU_невизначений_елемент_читається_за_іменем_як_раніше()
    {
        var world = new World(new SourceEntity(5, "0001|Name_En", RegistrySourceKind.External, SourceEntityKind.Attribute));

        await world.RunAsync();

        Assert.NotEmpty(world.Requests);
        Assert.All(world.Requests, r => Assert.Null(r.ElementId));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task AC0_неоднозначне_імʼя_не_вгадується_збір_відмовляє()
    {
        var entity = new SourceEntity(5, $"{Duplicate}|Flow", RegistrySourceKind.External, SourceEntityKind.Attribute);
        entity.MarkElementIdAmbiguous();

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => CollectionRunner.AddressesAsync(Substitute.For<IExternalDataSource>(), entity, [], CancellationToken.None));
        Assert.Equal(CollectionRunner.ElementAmbiguousKey, ex.Details!["messageKey"]);

        var world = new World(entity);
        var summary = await world.RunAsync();
        Assert.True(summary.Degraded);
        Assert.Empty(world.Requests);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Однойменні_на_межі_сторінки_не_губляться()
    {
        // Сторінка 1: 999 унікальних + перший «1300-EDV-001»; сторінка 2: другий «1300-EDV-001» і далі.
        var page = PiSqlClientDataSource.TemplateElementsPageSize;
        var rows = Enumerable.Range(0, page - 1).Select(i => ($"0{i:D5}", $"u{i}")).ToList();
        rows.Add((Duplicate, "id-a"));
        rows.Add((Duplicate, "id-b"));
        rows.Add(("2000-X", "id-z"));
        var commands = new List<PiSqlClientDataSource.CatalogCommand>();

        var result = await Adapter().ReadAllTemplateElementIdsAsync(
            "PIAF", "FlareTemplate", (command, read) => Serve(command, rows, commands, read), CancellationToken.None);

        Assert.Equal(rows.Count, result.Count);
        Assert.Equal(["id-a", "id-b"], result.Where(e => e.Name == Duplicate).Select(e => e.Id).Order());
        Assert.Contains("e.Name >= ?", commands[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Кандидати_за_іменем_групуються_за_ID()
    {
        var table = new DataTable();
        table.Columns.Add("ElementId", typeof(Guid));
        table.Columns.Add("Path", typeof(string));
        table.Columns.Add("Name", typeof(string));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        table.Rows.Add(a, @"\Flaring\North\", Duplicate);
        table.Rows.Add(b, @"\Flaring\South", Duplicate);
        table.Rows.Add(a, @"\Views\All", Duplicate);

        var candidates = await PiSqlClientDataSource.ReadElementCandidatesAsync(table.CreateDataReader(), CancellationToken.None);

        Assert.Equal(2, candidates.Count);
        Assert.Equal([$@"\Flaring\North\{Duplicate}", $@"\Views\All\{Duplicate}"], candidates[0].Paths);
        Assert.Equal(b.ToString(), candidates[1].ElementId);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Шаблони_за_ID_одним_запитом_частинами_до_500_параметрів_GUID()
    {
        var ids = Enumerable.Range(0, 1201).Select(_ => Guid.NewGuid().ToString()).ToList();

        var chunks = PiSqlClientDataSource.Chunks(ids).ToList();
        Assert.Equal([500, 500, 201], chunks.Select(c => c.Count));

        var (text, parameters) = Adapter().TemplatesByIdCommand("PIAF", chunks[2]);
        Assert.Contains("e.ID IN (" + string.Join(", ", Enumerable.Repeat("?", 201)) + ")", text, StringComparison.Ordinal);
        Assert.All(parameters, p => Assert.Equal(System.Data.Odbc.OdbcType.UniqueIdentifier, p.OdbcType));
        Assert.Equal(Guid.Parse(chunks[2][0]), parameters[0].Value);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Запит_значень_за_ID_фільтрує_e_ID_а_без_ID_за_іменем()
    {
        var byId = PiSqlClientDataSource.ByIdValueText(PiSqlClientDataSource.DefaultValueQuery, "id-b");
        Assert.NotNull(byId);
        Assert.Contains("e.ID = ?", byId, StringComparison.Ordinal);
        Assert.DoesNotContain("e.Name = ?", byId, StringComparison.Ordinal);

        Assert.Null(PiSqlClientDataSource.ByIdValueText(PiSqlClientDataSource.DefaultValueQuery, null));
        Assert.Null(PiSqlClientDataSource.ByIdValueText("SELECT custom WHERE x = ?", "id-b"));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Збір_готує_елементи_за_ID_один_раз_на_прогін()
    {
        var world = new World(new SourceEntity(5, "FlareTemplate|Flow", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute));
        ((ITemplateElementExpansionSource)world.Source)
            .ExpandTemplateAttributeElementsAsync(5, "FlareTemplate|Flow", Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new SourceElementAddress($"{Duplicate}{{id-a}}|Flow", "id-a"),
                new SourceElementAddress($"{Duplicate}{{id-b}}|Flow", "id-b"),
                new SourceElementAddress("0001|Flow", null),
            ]);

        await world.RunAsync();

        await ((IElementIdPrimingSource)world.Source).Received(1).PrimeElementIdsAsync(
            5, Arg.Is<IReadOnlyCollection<string>>(ids => string.Join(",", ids.Order()) == "id-a,id-b"), Arg.Any<CancellationToken>());
    }

    private const string IdA = "6f1c0e9a-0000-4000-8000-00000000000a";

    private const string IdB = "6f1c0e9a-0000-4000-8000-00000000000b";

    private const string NameFilterQuery = "SELECT TOP 1 Ts, Val FROM [{template}] v JOIN Element e ON e.ID = v.ElementID WHERE e.Name = ? AND {attribute}";

    [Theory]
    [Trait("Requirement", Requirement)]
    [InlineData($"{Duplicate}{{{IdA}}}|Flow", null, IdA)]
    [InlineData("0001|Name_En", null, null)]
    [InlineData("0001|Name_En", IdB, IdB)]
    [InlineData($"{Duplicate}{{{IdA}}}|Flow", IdB, IdB)]
    public void Вікно_ID_елемента_явний_або_з_адреси(string path, string? explicitId, string? expected)
        => Assert.Equal(expected, PiSqlClientDataSource.RequestElementId(explicitId, path));

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Вікно_summary_за_ID_фільтрує_e_ID_з_GUID_а_без_ID_за_іменем()
    {
        var summary = PiSqlClientDataSource.SummaryQuery(
            "SELECT {summary} FROM [{template}] v JOIN Element e ON e.ID = v.ElementID WHERE e.Name = ? AND {attribute}",
            "FlareTemplate", "Flow", SourceSummaryKind.Total);

        var (byId, idParameter) = PiSqlClientDataSource.ElementFilterCommand(summary, Duplicate, IdA);
        Assert.Contains("e.ID = ?", byId, StringComparison.Ordinal);
        Assert.DoesNotContain("e.Name = ?", byId, StringComparison.Ordinal);
        Assert.Equal((System.Data.Odbc.OdbcType.UniqueIdentifier, (object)Guid.Parse(IdA)), (idParameter.OdbcType, idParameter.Value));

        var (byName, nameParameter) = PiSqlClientDataSource.ElementFilterCommand(summary, Duplicate, null);
        Assert.Equal(summary, byName);
        Assert.Equal((System.Data.Odbc.OdbcType.NVarChar, (object)Duplicate), (nameParameter.OdbcType, nameParameter.Value));

        // Перевизначений текст без `e.Name = ?` — повністю за іменем, навіть з ID.
        var (custom, customParameter) = PiSqlClientDataSource.ElementFilterCommand("SELECT x WHERE n = ?", Duplicate, IdA);
        Assert.Equal(("SELECT x WHERE n = ?", (object)Duplicate), (custom, customParameter.Value));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Поточні_значення_однойменних_читаються_за_ID_а_без_ID_за_іменем()
    {
        var lookups = new List<(string Element, string? Id)>();
        var reads = new List<(string Element, string? Id)>();

        var result = await PiSqlClientDataSource.ReadCurrentPathsAsync(
            [$"{Duplicate}{{{IdA}}}|Name_En", $"{Duplicate}{{{IdB}}}|Name_En", $"{Duplicate}{{{IdB}}}|Region", "0001|Name_En"],
            (element, id) =>
            {
                lookups.Add((element, id));

                // За іменем «1300-EDV-001» неоднозначне — саме тому без ID шлях відмовляв (L4-10).
                return Task.FromResult(id is null && element == Duplicate
                    ? PiSqlClientDataSource.TemplateLookup.AmbiguousName
                    : PiSqlClientDataSource.TemplateLookup.Found("PermitMetaDataArea"));
            },
            (path, element, id, _, _) =>
            {
                reads.Add((element, id));
                return Task.FromResult<SourceDataPoint?>(new SourceDataPoint(path, From, 1m, null, null, "Good"));
            });

        Assert.Empty(result.Failures);
        Assert.Equal(4, result.Values.Count);
        Assert.Equal([(Duplicate, IdA), (Duplicate, IdB), ("0001", null)], lookups);
        Assert.Equal([(Duplicate, IdA), (Duplicate, IdB), (Duplicate, IdB), ("0001", null)], reads);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Запит_поточного_значення_за_ID_фільтрує_e_ID()
    {
        var (text, parameter) = PiSqlClientDataSource.ElementFilterCommand(NameFilterQuery, Duplicate, IdB);

        Assert.Contains("e.ID = ?", text, StringComparison.Ordinal);
        Assert.Equal(Guid.Parse(IdB), parameter.Value);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Перелік_елементів_дає_адресу_читання_з_ID_однойменні_розрізняються()
    {
        using var table = new DataTable();
        table.Columns.Add("ElementId", typeof(Guid));
        table.Columns.Add("ElementName", typeof(string));
        table.Rows.Add(Guid.Parse(IdA), Duplicate);
        table.Rows.Add(Guid.Parse(IdB), Duplicate);

        var listed = await PiSqlClientDataSource.ReadElementsAsync(table.CreateDataReader(), 100, CancellationToken.None);

        var addresses = listed.Elements.Select(e => e.ReadAddress).ToList();
        Assert.Equal([$"{Duplicate}{{{IdA}}}", $"{Duplicate}{{{IdB}}}"], addresses);
        Assert.All(addresses, a => Assert.Equal((Duplicate, "Name_En"), PiSqlClientDataSource.Split($"{a}|Name_En")));
        Assert.Equal([IdA, IdB], addresses.Select(a => PiSqlClientDataSource.RequestElementId(null, $"{a}|Name_En")));
    }

    /// <summary>Підставний RTQP: рядки, що задовольняють ключ сторінки (<c>&gt;</c> або <c>&gt;=</c>).</summary>
    private static Task<PiSqlClientDataSource.TemplateElementPage> Serve(
        PiSqlClientDataSource.CatalogCommand command,
        IReadOnlyList<(string Name, string Id)> rows,
        List<PiSqlClientDataSource.CatalogCommand> commands,
        Func<DbDataReader, Task<PiSqlClientDataSource.TemplateElementPage>> read)
    {
        commands.Add(command);
        var after = command.Parameters.FirstOrDefault(p => p.Name == "after")?.Value as string;
        var inclusive = command.Text.Contains(">= ?", StringComparison.Ordinal);
        var table = new DataTable();
        table.Columns.Add("ElementName", typeof(string));
        table.Columns.Add("ElementId", typeof(string));
        foreach (var (name, id) in rows.Where(r => after is null
                     || (inclusive ? string.CompareOrdinal(r.Name, after) >= 0 : string.CompareOrdinal(r.Name, after) > 0)))
        {
            table.Rows.Add(name, id);
        }

        return read(table.CreateDataReader());
    }

    private static PiSqlClientDataSource Adapter()
    {
        var settings = Substitute.For<ISecretProvider>();
        settings.Find(Arg.Any<string>()).Returns((string?)null);
        return new PiSqlClientDataSource(Substitute.For<ICollectionStore>(), Substitute.For<ISecretProvider>(), settings);
    }

    private sealed class World
    {
        public World(SourceEntity entity)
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
                .Returns([new TimeInterval(From.AddDays(-1), From)]);
            Store.StartRunAsync(default, default, default, default, default, default).ReturnsForAnyArgs(77L);
            Source.Transport.Returns(ExternalTransport.PiSqlClient);
            Source.ReadAsync(Arg.Do<CollectionRequest>(Requests.Add), Arg.Any<CancellationToken>())
                .Returns(new CollectionResult([], [], null));
        }

        public ICollectionStore Store { get; } = Substitute.For<ICollectionStore, ISourceElementKeyStore>();

        public IExternalDataSource Source { get; } = Substitute.For<IExternalDataSource, ITemplateElementExpansionSource, IElementIdPrimingSource>();

        public ConcurrentBag<CollectionRequest> Requests { get; } = [];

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
