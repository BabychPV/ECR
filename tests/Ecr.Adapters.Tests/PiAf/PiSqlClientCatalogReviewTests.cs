using System.Collections;
using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using Ecr.Adapters.PiAf;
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
/// Огляд #1089 і PI-FLOW-C: обрізаний вузол каталогу видно позначкою, пошук іде в SQL, корінь читає колонки в
/// будь-якому порядку, вузол елемента адресується <c>ID</c>, збір старої сутності й атрибута шаблону.
/// </summary>
/// <remarks>
/// Живого RTQP немає: команди каталогу перевіряються через шов <c>RootCommands</c>/<c>TemplateCommand</c>/
/// <c>ElementCommand</c> (текст і параметри окремо від ODBC), рядки — через <see cref="DataTableReader"/>, а
/// <see cref="CommandBehavior.SequentialAccess"/> — обгорткою <see cref="SequentialReader"/>, що, як ODBC, не дає
/// читати колонку лівіше вже прочитаної.
/// <para>
/// Мутаційні докази (2026-12-09, worktree <c>integ-pi-data-flow-2</c>, кожна окремо, після — відкат):
/// М1 — у <c>ReadTemplateNodeAsync</c> не додавати позначку → червоніє <see cref="Вузол_шаблону_понад_стелю_закінчується_позначкою_обрізання"/>;
/// М2 — у <c>Command</c> не вставляти умову пошуку → червоніє <see cref="Пошук_іде_в_SQL_параметром_з_екрануванням"/>;
/// М3 — у <c>ReadRootNamesAsync</c> читати <c>reader["ViewName"]</c>, потім <c>reader["TemplateName"]</c> (як до
/// огляду) → червоніє <see cref="Корінь_читає_колонки_вʼюх_у_будь_якому_порядку"/>;
/// М4 — шлях елемента = ім'я → червоніє <see cref="Вузол_елемента_адресується_ID_а_атрибути_фільтруються_за_ElementID"/>;
/// М5 — прибрати гілку коду в <c>CollectionRunner.Paths</c> → червоніє <see cref="Стара_сутність_плаского_каталогу_збирається_за_кодом"/>;
/// М6 — у <c>PathsAsync</c> не розгортати атрибут шаблону → червоніє <see cref="Атрибут_шаблону_розгортається_на_елементи_шаблону"/>;
/// М7 — у <c>Paths</c> не повертати порожньо для шаблонів → червоніє <see cref="Шаблон_не_збирається_прогін_успішний_з_нулем_точок"/>;
/// М8 (2026-12-10, огляд #1092) — вузол без ID під ключем <c>CatalogElementByIdQuery</c> → червоніє
/// <see cref="Ключ_CatalogElementQuery_лишається_за_іменем_а_запит_за_ID_має_власний_ключ"/>.
/// </para>
/// </remarks>
public sealed class PiSqlClientCatalogReviewTests
{
    private const string Requirement = "ФВ-13.13";

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузол_шаблону_понад_стелю_закінчується_позначкою_обрізання()
    {
        using var rows = TemplateRows();
        for (var i = 0; i <= PiSqlClientDataSource.MaxCatalogRows; i++)
        {
            rows.Rows.Add($"E{i:D5}", "Name_En", DBNull.Value, "String", Guid.NewGuid());
        }

        var items = await PiSqlClientDataSource.ReadTemplateNodeAsync(rows.CreateDataReader(), "PermitMetaDataArea", CancellationToken.None);

        var marker = items[^1];
        Assert.Equal(
            (SourceCatalogKinds.TruncatedCode, SourceCatalogKinds.Truncated, (string?)null),
            (marker.Code, marker.Kind, marker.EntityPath));
        Assert.Equal((items.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), marker.DisplayName);
        Assert.Single(items, i => i.Kind == SourceCatalogKinds.Truncated);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузол_у_межах_стелі_без_позначки()
    {
        using var rows = TemplateRows();
        rows.Rows.Add("0001", "Name_En", DBNull.Value, "String", Guid.NewGuid());

        var items = await PiSqlClientDataSource.ReadTemplateNodeAsync(rows.CreateDataReader(), "PermitMetaDataArea", CancellationToken.None);

        Assert.DoesNotContain(items, i => i.Kind == SourceCatalogKinds.Truncated);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Читач_каталогу_одна_позначка_останньою_і_стеля_рівня()
    {
        var world = new ReaderWorld();
        var many = Enumerable.Range(0, PiAfCatalogReader.MaxNodesPerLevel + 5)
            .Select(i => new SourceEntityDescriptor($"T{i:D5}", null, $"?template=T{i:D5}", null, null, null, SourceCatalogKinds.ElementTemplate))
            .Append(PiAfCatalogReader.TruncatedMarker(3))
            .Append(PiAfCatalogReader.TruncatedMarker(7))
            .ToList();
        world.Source.BrowseAsync(5, null, "T0", Arg.Any<CancellationToken>()).Returns(many);

        var level = await world.Reader.BrowseAsync(5, null, "T0", CancellationToken.None);

        Assert.Equal(PiAfCatalogReader.MaxNodesPerLevel + 1, level.Count);
        Assert.Equal(SourceCatalogKinds.Truncated, level[^1].Kind);
        Assert.Single(level, i => i.Kind == SourceCatalogKinds.Truncated);
        Assert.Equal(PiAfCatalogReader.MaxNodesPerLevel.ToString(System.Globalization.CultureInfo.InvariantCulture), level[^1].DisplayName);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Пошук_іде_в_SQL_параметром_з_екрануванням()
    {
        var adapter = Adapter();

        var template = adapter.TemplateCommand("PIAF", "Permit", "50%_[a]");

        Assert.Contains("(e.Name LIKE ? OR a.Name LIKE ?)", template.Text, StringComparison.Ordinal);
        Assert.True(
            template.Text.IndexOf("LIKE", StringComparison.Ordinal) < template.Text.IndexOf("ORDER BY", StringComparison.Ordinal),
            template.Text);
        Assert.Equal(["Permit", "%50[%][_][[]a]%", "%50[%][_][[]a]%"], template.Parameters.Select(p => p.Value));
        Assert.DoesNotContain("50", template.Text, StringComparison.Ordinal);

        var root = adapter.RootCommands("PIAF", " Air ");
        Assert.All(root, c => Assert.Contains("Name LIKE ?", c.Text, StringComparison.Ordinal));
        Assert.All(root, c => Assert.Equal(["%Air%"], c.Parameters.Select(p => p.Value)));

        var element = adapter.ElementCommand("PIAF", PiSqlClientDataSource.ElementNode(Guid.Empty.ToString()), "Name");
        Assert.Contains("AND a.Name LIKE ?", element.Text, StringComparison.Ordinal);

        // Без пошуку — типовий текст як є.
        Assert.Equal(PiSqlClientDataSource.DefaultCatalogTemplateQuery, adapter.TemplateCommand("PIAF", "Permit", "  ").Text);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Перевизначений_текст_пошуком_не_змінюється()
    {
        var adapter = Adapter(("PiSqlClient:CatalogTemplateQuery", "SELECT custom WHERE x = ?"));

        var command = adapter.TemplateCommand("PIAF", "Permit", "Air");

        Assert.Equal("SELECT custom WHERE x = ?", command.Text);
        Assert.Equal(["Permit"], command.Parameters.Select(p => p.Value));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Корінь_читає_колонки_вʼюх_у_будь_якому_порядку()
    {
        // Перевизначений адміністратором запит віддав TemplateName ПЕРЕД ViewName.
        using var views = new DataTable();
        views.Columns.Add("TemplateName", typeof(string));
        views.Columns.Add("ViewName", typeof(string));
        views.Rows.Add("HSE_401_Air", "HSE_401_Air_V");

        var view = Assert.Single(await PiSqlClientDataSource.ReadRootNamesAsync(
            new SequentialReader(views.CreateDataReader()), SourceCatalogKinds.TemplateView, CancellationToken.None));

        Assert.Equal(("HSE_401_Air_V", "HSE_401_Air › HSE_401_Air_V"), (view.Code, view.DisplayName));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузли_й_атрибути_читаються_під_SequentialAccess_у_будь_якому_порядку_колонок()
    {
        using var rows = new DataTable();
        rows.Columns.Add("ElementId", typeof(Guid));
        rows.Columns.Add("DataType", typeof(string));
        rows.Columns.Add("AttributeName", typeof(string));
        rows.Columns.Add("ElementName", typeof(string));
        rows.Columns.Add("Uom", typeof(string));
        rows.Rows.Add(Guid.NewGuid(), "Double", "Region", "0001", "km2");

        var node = await PiSqlClientDataSource.ReadTemplateNodeAsync(new SequentialReader(rows.CreateDataReader()), "P", CancellationToken.None);
        var attributes = await PiSqlClientDataSource.ReadElementAttributesAsync(new SequentialReader(rows.CreateDataReader()), CancellationToken.None);

        Assert.Equal(2, node.Count);
        Assert.Equal(("0001|Region", "km2"), (attributes[0].Code, attributes[0].SourceUnitSymbol));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузол_елемента_адресується_ID_а_атрибути_фільтруються_за_ElementID()
    {
        var id = Guid.NewGuid();
        using var rows = TemplateRows();
        rows.Rows.Add("0001", "Name_En", DBNull.Value, "String", id);

        var items = await PiSqlClientDataSource.ReadTemplateNodeAsync(rows.CreateDataReader(), "PermitMetaDataArea", CancellationToken.None);

        var element = Assert.Single(items, i => i.Kind == SourceCatalogKinds.Element);
        Assert.Equal(("0001", PiSqlClientDataSource.ElementNode(id.ToString())), (element.Code, element.EntityPath));

        var command = Adapter().ElementCommand("PIAF", element.EntityPath!, null);
        Assert.Contains("WHERE a.ElementID = ?", command.Text, StringComparison.Ordinal);
        var parameter = Assert.Single(command.Parameters);
        Assert.Equal((OdbcType.UniqueIdentifier, (object)id), (parameter.Type, parameter.Value));

        // EntityPath вузла — НАВІГАЦІЙНИЙ токен (`?` заборонений в іменах AF), а не адреса збору: ідентичність
        // елемента для збору — Code (ім'я), тож клієнт зберігає такий рядок без entityPath (огляд #1092).
        Assert.StartsWith("?", element.EntityPath, StringComparison.Ordinal);

        // Вузол без ID (перевизначений запит без ElementId) — за іменем, як раніше.
        var byName = Adapter().ElementCommand("PIAF", "0001", null);
        Assert.Equal(PiSqlClientDataSource.DefaultCatalogElementQuery, byName.Text);
        Assert.Equal(["0001"], byName.Parameters.Select(p => p.Value));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Ключ_CatalogElementQuery_лишається_за_іменем_а_запит_за_ID_має_власний_ключ()
    {
        // Наявне перевизначення замовника за ІМЕНЕМ (до #1092) не має отримати ID і тихо повертати порожнє.
        var adapter = Adapter(
            ("PiSqlClient:CatalogElementQuery", "BY-NAME"),
            ("PiSqlClient:CatalogElementByIdQuery", "BY-ID"));

        Assert.Equal("BY-NAME", adapter.ElementCommand("PIAF", "0001", null).Text);
        Assert.Equal("BY-ID", adapter.ElementCommand("PIAF", PiSqlClientDataSource.ElementNode(Guid.NewGuid().ToString()), null).Text);
        Assert.Equal(
            PiSqlClientDataSource.DefaultCatalogElementByIdQuery,
            Adapter(("PiSqlClient:CatalogElementQuery", "BY-NAME"))
                .ElementCommand("PIAF", PiSqlClientDataSource.ElementNode(Guid.NewGuid().ToString()), null).Text);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Вузол_елемента_за_ID_не_звертається_до_джерела_як_дитина()
    {
        var store = Substitute.For<ICollectionStore>();
        var adapter = new PiSqlClientDataSource(store, Substitute.For<ISecretProvider>(), Substitute.For<ISecretProvider>());

        Assert.Empty(await adapter.BrowseAsync(1, PiSqlClientDataSource.ElementNode(Guid.Empty.ToString()), CancellationToken.None));
        await store.DidNotReceiveWithAnyArgs().FindDataSourceAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Ключ_джерела_перекриває_спільний_для_шаблонів_кореня()
    {
        var adapter = Adapter(
            (PiSqlClientDataSource.CatalogTemplatesQueryKey, "SHARED"),
            ("PiSqlClient:PIAF:CatalogTemplatesQuery", "OWN"));

        Assert.Equal("OWN", adapter.RootCommands("PIAF", null)[0].Text);
        Assert.Equal("SHARED", adapter.RootCommands("OTHER", null)[0].Text);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Без_ключа_вʼюх_запиту_вʼюх_немає()
    {
        var without = Adapter().RootCommands("PIAF", null);
        Assert.Equal([SourceCatalogKinds.ElementTemplate, SourceCatalogKinds.EventTemplate], without.Select(c => c.Kind));

        var with = Adapter(("PiSqlClient:PIAF:CatalogViewsQuery", "SELECT v")).RootCommands("PIAF", null);
        Assert.Equal(
            [SourceCatalogKinds.ElementTemplate, SourceCatalogKinds.TemplateView, SourceCatalogKinds.EventTemplate],
            with.Select(c => c.Kind));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Ім_я_шаблону_параметром_а_не_в_тексті()
    {
        const string hostile = "X'; DROP TABLE t; --";

        var command = Adapter().TemplateCommand("PIAF", hostile, null);

        Assert.DoesNotContain(hostile, command.Text, StringComparison.Ordinal);
        var parameter = Assert.Single(command.Parameters);
        Assert.Equal((OdbcType.NVarChar, (object)hostile), (parameter.Type, parameter.Value));
        Assert.Equal(hostile, Assert.Single(Adapter().TemplateElementsCommand("PIAF", hostile).Parameters).Value);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Стара_сутність_плаского_каталогу_збирається_за_кодом()
    {
        // FEATURE-PI-DATA-FLOW §2.9: плаский каталог зберіг код 0001|Name_En і шлях 0001.
        var entity = new SourceEntity(5, "0001|Name_En", RegistrySourceKind.External);
        entity.Describe("Name_En", "0001");

        Assert.Equal(["0001|Name_En"], CollectionRunner.Paths(entity, []));

        // Шлях — справжня адреса (з |) чи не префікс коду — як і доти.
        var tag = new SourceEntity(5, "TAG1", RegistrySourceKind.External);
        tag.Describe(null, @"\\AF\DB\E1|Flow");
        Assert.Equal([@"\\AF\DB\E1|Flow"], CollectionRunner.Paths(tag, []));

        var other = new SourceEntity(5, "0001X|Name_En", RegistrySourceKind.External);
        other.Describe(null, "0001");
        Assert.Equal(["0001"], CollectionRunner.Paths(other, []));
    }

    [Theory]
    [Trait("Requirement", Requirement)]
    [InlineData(SourceEntityKind.ElementTemplate)]
    [InlineData(SourceEntityKind.TemplateView)]
    [InlineData(SourceEntityKind.EventTemplate)]
    [InlineData(SourceEntityKind.EventTemplateAttribute)]
    public void Шаблони_й_вʼюхи_точками_не_збираються(SourceEntityKind kind)
    {
        var entity = new SourceEntity(5, "HSE_401_Air", RegistrySourceKind.External, kind);

        Assert.Empty(CollectionRunner.Paths(entity, []));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Атрибут_шаблону_розгортається_на_елементи_шаблону()
    {
        var entity = new SourceEntity(5, "PermitMetaDataArea|Name_En", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute);
        var adapter = Substitute.For<IExternalDataSource>();
        adapter.ExpandTemplateAttributeAsync(5, "PermitMetaDataArea|Name_En", Arg.Any<CancellationToken>())
            .Returns(["0001|Name_En", "0004|Name_En", "0001|Name_En"]);

        var paths = await CollectionRunner.PathsAsync(adapter, entity, [], CancellationToken.None);

        Assert.Equal(["0001|Name_En", "0004|Name_En"], paths);

        // Звичайний атрибут не розгортається.
        var attribute = new SourceEntity(5, "0001|Name_En", RegistrySourceKind.External, SourceEntityKind.Attribute);
        Assert.Equal(["0001|Name_En"], await CollectionRunner.PathsAsync(adapter, attribute, [], CancellationToken.None));
        await adapter.ReceivedWithAnyArgs(1).ExpandTemplateAttributeAsync(default, default!, default);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Елементи_шаблону_кожен_раз_і_код_без_роздільника_нічого_не_дає()
    {
        using var rows = new DataTable();
        rows.Columns.Add("ElementName", typeof(string));
        rows.Rows.Add("0001");
        rows.Rows.Add("0001");
        rows.Rows.Add(DBNull.Value);
        rows.Rows.Add("0004");

        Assert.Equal(["0001", "0004"], await PiSqlClientDataSource.ReadTemplateElementsAsync(rows.CreateDataReader(), CancellationToken.None));

        var store = Substitute.For<ICollectionStore>();
        var adapter = new PiSqlClientDataSource(store, Substitute.For<ISecretProvider>());
        Assert.Empty(await adapter.ExpandTemplateAttributeAsync(1, "NoSeparator", CancellationToken.None));
        await store.DidNotReceiveWithAnyArgs().FindDataSourceAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Шаблон_не_збирається_прогін_успішний_з_нулем_точок()
    {
        var store = Substitute.For<ICollectionStore>();
        var entity = new SourceEntity(5, "PermitMetaDataArea", RegistrySourceKind.External, SourceEntityKind.ElementTemplate);
        var from = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        store.FindSourceEntityAsync(42, Arg.Any<CancellationToken>()).Returns(entity);
        store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DataSource(
            EcrCode.Create("PIAF"),
            new LocalizedText(new Dictionary<string, string> { ["uk"] = "PI AF" }),
            ExternalTransport.PiSqlClient,
            "pi-sql.example",
            "PiAf.Primary"));
        store.GetFieldMapsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        store.GetCoverageAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([new TimeInterval(from.AddDays(-60), from)]);
        store.StartRunAsync(default, default, default, default, default, default).ReturnsForAnyArgs(77L);

        var source = Substitute.For<IExternalDataSource>();
        source.Transport.Returns(ExternalTransport.PiSqlClient);
        var catalog = Substitute.For<IUnitCatalog>();
        catalog.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.Ordinal)));
        var progress = Substitute.For<IJobProgress>();

        var runner = new CollectionRunner(
            [source],
            new SourceUnitConverter(new UnitConverter(), catalog),
            new CatchUpPlanner(store, new TestClock(from.AddDays(1))),
            store);

        var summary = await runner.RunAsync(42, from, from.AddDays(1), progress, CancellationToken.None);

        // ✎ Огляд #1092: нічого не прочитано — підсумок NothingRead (watermark не рухається), не Degraded; рядок — Succeeded.
        Assert.Equal((0, false, true), (summary.PointsWritten, summary.Degraded, summary.NothingRead));
        await source.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
        await store.Received(1).FinishRunAsync(77L, "Succeeded", 0, null, Arg.Any<CancellationToken>());
        await progress.Received(1).ReportAsync(
            100, Arg.Is<string>(m => m.Contains("jobs.collectionNothingToRead", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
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

    private static DataTable TemplateRows()
    {
        var table = new DataTable();
        table.Columns.Add("ElementName", typeof(string));
        table.Columns.Add("AttributeName", typeof(string));
        table.Columns.Add("Uom", typeof(string));
        table.Columns.Add("DataType", typeof(string));
        table.Columns.Add("ElementId", typeof(Guid));
        return table;
    }

    /// <summary>Читач каталогу з адаптером, що шукає в запиті.</summary>
    private sealed class ReaderWorld
    {
        public ReaderWorld()
        {
            var dataSource = new DataSource(
                EcrCode.Create("PIAF"),
                new LocalizedText(new Dictionary<string, string> { ["uk"] = "PI AF" }),
                ExternalTransport.PiSqlClient,
                "pi-sql.example",
                "PiAf.Primary");

            Store.FindDataSourceAsync(5, Arg.Any<CancellationToken>()).Returns(dataSource);
            Source.Transport.Returns(ExternalTransport.PiSqlClient);
            Reader = new PiAfCatalogReader([Source], Store);
        }

        public ICollectionStore Store { get; } = Substitute.For<ICollectionStore>();

        public ISearchableSource Source { get; } = Substitute.For<ISearchableSource>();

        public PiAfCatalogReader Reader { get; }
    }

    /// <summary>Адаптер із пошуком у запиті — для підставки читачу.</summary>
    public interface ISearchableSource : IExternalDataSource, ISearchableCatalogSource;

    /// <summary>
    /// Читач, що поводиться як ODBC під <see cref="CommandBehavior.SequentialAccess"/>: колонку лівіше вже прочитаної
    /// в цьому рядку читати не можна.
    /// </summary>
    private sealed class SequentialReader(DbDataReader inner) : DbDataReader
    {
        private int last = -1;

        public override int FieldCount => inner.FieldCount;

        public override bool HasRows => inner.HasRows;

        public override bool IsClosed => inner.IsClosed;

        public override int RecordsAffected => inner.RecordsAffected;

        public override int Depth => inner.Depth;

        public override object this[int ordinal] => GetValue(ordinal);

        public override object this[string name] => GetValue(GetOrdinal(name));

        public override bool Read()
        {
            last = -1;
            return inner.Read();
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

        public override bool NextResult() => inner.NextResult();

        public override object GetValue(int ordinal)
        {
            if (ordinal < last)
            {
                throw new InvalidOperationException($"SequentialAccess: колонка {ordinal} після {last}.");
            }

            last = ordinal;
            return inner.GetValue(ordinal);
        }

        public override int GetValues(object[] values)
        {
            var count = Math.Min(values.Length, FieldCount);
            for (var i = 0; i < count; i++)
            {
                values[i] = GetValue(i);
            }

            return count;
        }

        public override string GetName(int ordinal) => inner.GetName(ordinal);

        public override int GetOrdinal(string name) => inner.GetOrdinal(name);

        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);

        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;

        public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);

        public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
            => throw new NotSupportedException();

        public override char GetChar(int ordinal) => (char)GetValue(ordinal);

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
            => throw new NotSupportedException();

        public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);

        public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);

        public override double GetDouble(int ordinal) => (double)GetValue(ordinal);

        public override float GetFloat(int ordinal) => (float)GetValue(ordinal);

        public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

        public override short GetInt16(int ordinal) => (short)GetValue(ordinal);

        public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

        public override long GetInt64(int ordinal) => (long)GetValue(ordinal);

        public override string GetString(int ordinal) => (string)GetValue(ordinal);

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
    }
}
