// tests/Ecr.Api.Tests/DataLineageApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.DocumentDependencies;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>) на справжньому HTTP і справжній базі: граф залежностей несе вузли <c>source</c> /
/// <c>sourceEntity</c> і ребра <c>collects</c>; «Показати ланцюг» колонки звітного набору веде від колонки набору до
/// колонки шаблону, методології, що її пише, її входу і сутності PI, що цей вхід збирає. Право ланцюга —
/// <c>ReportDataset.View</c>.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>DataLineageReader.WritersAsync</c> не читати <c>MethodologyReadFields</c> — тест ланцюга червоний
/// (входи порожні); у <c>GetDependencyGraphHandler</c> не викликати <c>CollectionGraph.Append</c> — тест графа червоний;
/// прибрати <c>PermissionCheck</c> у <c>ReportDatasetColumnChainHandler</c> — тест 403 червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "D-600")]
public sealed class DataLineageApiTests(SqlServerFixture sql)
{
    private static readonly Uri Datasets = new("/api/v1/report-datasets", UriKind.Relative);

    private sealed record World(
        TestDocumentBuilder Builder,
        TestDocument Doc,
        string Template,
        string Sheet,
        string Table,
        string InputColumn,
        string OutputColumn,
        string SourceCode,
        int EntityId,
        string EntityCode,
        string MethodologyCode);

    [Fact]
    public async Task Ланцюг_колонки_набору_веде_до_методології_її_входу_і_сутності_PI()
    {
        var w = await ArrangeAsync();
        try
        {
            using var app = new EcrApiFactory(sql);
            using var author = await SystemHealthControllerTests.SignedInAsync(sql, app, "ReportDataset.View", "ReportDataset.Edit");
            var datasetId = await CreateDatasetAsync(author, w, app);

            var body = await JsonAsync(await author.GetAsync(ChainUri(datasetId, "Volume")));
            Assert.Equal("Volume", body.GetProperty("columnCode").GetString());
            Assert.True(body.GetProperty("fromDraft").GetBoolean());

            var branch = Assert.Single(body.GetProperty("branches").EnumerateArray());
            Assert.Equal(w.Template, branch.GetProperty("templateCode").GetString());
            Assert.Equal("column", branch.GetProperty("mapKind").GetString());
            var column = Assert.Single(branch.GetProperty("columns").EnumerateArray());
            Assert.Equal(w.OutputColumn, column.GetProperty("columnCode").GetString());
            Assert.True(column.GetProperty("found").GetBoolean());
            Assert.Empty(column.GetProperty("collectedBy").EnumerateArray());

            var writer = Assert.Single(column.GetProperty("writtenBy").EnumerateArray());
            Assert.Equal(w.MethodologyCode, writer.GetProperty("code").GetString());
            Assert.Equal("tons", writer.GetProperty("outputCode").GetString());
            var input = Assert.Single(writer.GetProperty("inputs").EnumerateArray());
            Assert.Equal(w.InputColumn, input.GetProperty("fieldCode").GetString());
            var collector = Assert.Single(input.GetProperty("collectedBy").EnumerateArray());
            Assert.Equal(w.SourceCode, collector.GetProperty("sourceCode").GetString());
            Assert.Equal(w.EntityCode, collector.GetProperty("entityCode").GetString());
            Assert.Equal("TemplateAttribute", collector.GetProperty("entityKind").GetString());
            Assert.Equal("Flow", collector.GetProperty("sourceField").GetString());

            // Колонка, яку збір пише напряму: збирач — у самій колонці, методологій немає.
            var direct = await JsonAsync(await author.GetAsync(ChainUri(datasetId, "Flow")));
            var directColumn = Assert.Single(Assert.Single(direct.GetProperty("branches").EnumerateArray()).GetProperty("columns").EnumerateArray());
            Assert.Equal(w.EntityId, Assert.Single(directColumn.GetProperty("collectedBy").EnumerateArray()).GetProperty("entityId").GetInt32());
            Assert.Empty(directColumn.GetProperty("writtenBy").EnumerateArray());

            // Невідома колонка набору — 404 зі своїм ключем.
            var missing = await author.GetAsync(ChainUri(datasetId, "Nope"));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(
                "err.ECR-RDS-0404.column",
                JsonDocument.Parse(await missing.Content.ReadAsStringAsync()).RootElement.GetProperty("messageKey").GetString());
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    [Fact]
    public async Task Без_права_перегляду_набору_ланцюг_403_і_кодів_не_розкриває()
    {
        var w = await ArrangeAsync();
        try
        {
            using var app = new EcrApiFactory(sql);
            using var author = await SystemHealthControllerTests.SignedInAsync(sql, app, "ReportDataset.View", "ReportDataset.Edit");
            var datasetId = await CreateDatasetAsync(author, w, app);
            using var stranger = await SystemHealthControllerTests.SignedInAsync(sql, app, "Calculation.ManageSourceBinding");

            var denied = await stranger.GetAsync(ChainUri(datasetId, "Volume"));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var text = await denied.Content.ReadAsStringAsync();
            Assert.Contains("ReportDataset.View", text, StringComparison.Ordinal);
            Assert.DoesNotContain(w.MethodologyCode, text, StringComparison.Ordinal);
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow (PI-FLOW v2, Q3 людини): «звідки методологія бере дані» — поле, яке читає скрипт версії, веде
    /// до сутності PI, що заповнює його колонку; право — <c>Calculation.View</c>. Мутація: у
    /// <c>ReadMethodologyInputsAsync</c> не кликати <c>CollectorsAsync</c> → червоне (збирачів немає).
    /// </summary>
    [Fact]
    public async Task PIFLOW2_поле_скрипту_методології_веде_до_сутності_PI_лише_з_правом_перегляду()
    {
        var w = await ArrangeAsync();
        try
        {
            await using var db = w.Builder.CreateContext();
            var methodologyId = await db.Methodologies.AsNoTracking().Where(m => m.Code == w.MethodologyCode).Select(m => m.Id).SingleAsync();
            var versionId = await db.MethodologyVersions.AsNoTracking().Where(v => v.MethodologyId == methodologyId).Select(v => v.Id).SingleAsync();
            var uri = new Uri($"/api/v1/methodologies/{methodologyId}/versions/{versionId}/input-sources", UriKind.Relative);

            using var app = new EcrApiFactory(sql);
            using var viewer = await SystemHealthControllerTests.SignedInAsync(sql, app, "Calculation.View");
            var body = await JsonAsync(await viewer.GetAsync(uri));

            Assert.Equal(versionId, body.GetProperty("methodologyVersionId").GetInt32());
            var field = Assert.Single(
                body.GetProperty("fields").EnumerateArray(), f => f.GetProperty("fieldCode").GetString() == w.InputColumn);
            var collector = Assert.Single(field.GetProperty("collectedBy").EnumerateArray());
            Assert.Equal(w.SourceCode, collector.GetProperty("sourceCode").GetString());
            Assert.Equal(w.EntityId, collector.GetProperty("entityId").GetInt32());
            Assert.Equal("TemplateAttribute", collector.GetProperty("entityKind").GetString());
            Assert.Equal("Flow", collector.GetProperty("sourceField").GetString());
            Assert.Empty(body.GetProperty("streams").EnumerateArray());

            using var stranger = await SystemHealthControllerTests.SignedInAsync(sql, app, "ReportDataset.View");
            var denied = await stranger.GetAsync(uri);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.DoesNotContain(w.SourceCode, await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    [Fact]
    public async Task Граф_несе_джерело_сутність_з_видом_і_власником_і_ребра_collects()
    {
        var w = await ArrangeAsync();
        try
        {
            using var app = new EcrApiFactory(sql);
            using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, GetDependencyGraphHandler.Permission);
            var root = await JsonAsync(await admin.GetAsync(new Uri("/api/v1/dependency-graph", UriKind.Relative)));
            var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
            var edges = root.GetProperty("edges").EnumerateArray().ToList();

            var source = Assert.Single(nodes, n => n.GetProperty("kind").GetString() == "source" && n.GetProperty("code").GetString() == w.SourceCode);
            var entity = Assert.Single(nodes, n => n.GetProperty("kind").GetString() == "sourceEntity" && n.GetProperty("id").GetInt32() == w.EntityId);
            Assert.Equal("TemplateAttribute", entity.GetProperty("entityKind").GetString());
            Assert.Equal("Owner" + w.EntityCode, entity.GetProperty("ownerCode").GetString());

            bool Collects(JsonElement e, string fromKind, int fromId, string toKind, int toId)
                => e.GetProperty("kind").GetString() == "collects"
                    && e.GetProperty("fromKind").GetString() == fromKind && e.GetProperty("fromId").GetInt32() == fromId
                    && e.GetProperty("toKind").GetString() == toKind && e.GetProperty("toId").GetInt32() == toId;

            Assert.Single(edges, e => Collects(e, "source", source.GetProperty("id").GetInt32(), "sourceEntity", w.EntityId));
            var into = Assert.Single(edges, e => Collects(e, "sourceEntity", w.EntityId, "template", w.Doc.TemplateId));
            Assert.Equal("entityFieldMap", into.GetProperty("evidence")[0].GetProperty("source").GetString());
            Assert.Contains(nodes, n => n.GetProperty("kind").GetString() == "template" && n.GetProperty("id").GetInt32() == w.Doc.TemplateId);
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    /// <summary>
    /// ✎ fx-low-followups-1312 (огляд #1101 MED): сутності й джерела читаються ОДИН раз на виклик, хоч би скільки адрес і методологій
    /// у ланцюгу (до правки — раз на кожну адресу і кожну методологію). ⛔ Доказ: повернути читання сутностей у
    /// <c>CollectorsAsync</c> — лічильник > 1, червоне.
    /// </summary>
    [Fact]
    public async Task Читач_ланцюга_читає_сутності_й_джерела_раз_на_виклик()
    {
        var w = await ArrangeAsync();
        try
        {
            var counter = new CatalogQueryCounter();
            await using var db = new Ecr.Infrastructure.Persistence.EcrDbContext(
                new DbContextOptionsBuilder<Ecr.Infrastructure.Persistence.EcrDbContext>()
                    .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            var address = new Ecr.Application.Ports.LineageColumnAddress(w.Template, w.Sheet, w.Table, w.OutputColumn);

            var columns = await new Ecr.Infrastructure.Persistence.DataLineageReader(db)
                .ReadColumnsAsync([address, address, address], default);

            Assert.Equal(3, columns.Count);
            Assert.All(columns, c => Assert.Single(c.WrittenBy));
            Assert.Equal(1, counter.Entities);
            Assert.Equal(1, counter.Sources);
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    /// <summary>
    /// ✎ fx-low-followups-1312 (огляд #1092 LOW): ребра збору для графа читаються з бази раз на вікно кешу, а не на кожен GET.
    /// ⛔ Доказ: прибрати <c>memory.Set</c> у <c>ReadCollectLinksAsync</c> — другий виклик знову ходить у базу, червоне.
    /// </summary>
    [Fact]
    public async Task Ребра_збору_для_графа_беруться_з_кешу_на_повторному_виклику()
    {
        var w = await ArrangeAsync();
        try
        {
            var counter = new CatalogQueryCounter();
            await using var db = new Ecr.Infrastructure.Persistence.EcrDbContext(
                new DbContextOptionsBuilder<Ecr.Infrastructure.Persistence.EcrDbContext>()
                    .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            using var memory = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
            var reader = new Ecr.Infrastructure.Persistence.DataLineageReader(db, memory);

            var first = await reader.ReadCollectLinksAsync(default);
            var afterFirst = counter.Entities;
            Assert.True(afterFirst >= 1);
            var second = await reader.ReadCollectLinksAsync(default);

            Assert.Same(first, second);
            Assert.Equal(afterFirst, counter.Entities);
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    /// <summary>
    /// A move has given the column another code, and with it the mapping of the source and the methodology stand on the new version. Asked by the former code,
    /// the reader names both; asked by the new one, too.
    /// </summary>
    /// <remarks>Known red: under the former code neither was named. Mutation: leave the lineage out of <c>ReadColumnsAsync</c>.</remarks>
    [Fact]
    [Trait("Finding", "F340")]
    public async Task A_renamed_column_names_its_source_under_both_codes()
    {
        var w = await ArrangeAsync();
        try
        {
            await using var db = w.Builder.CreateContext();
            var input = w.Doc.ColumnDefIds[1];
            var version = await new Ecr.Infrastructure.Persistence.TemplateVersionStore(db)
                .CloneAsync(w.Doc.TemplateVersionId, "2.0.0", 1, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), default);
            var table = await db.TableDefs.AsNoTracking()
                .Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version)).Select(t => t.Id).SingleAsync();
            var anew = new ColumnDef(
                table, EcrCode.Create("NAMED_ANEW"), new LocalizedText(new Dictionary<string, string> { ["en"] = "anew" }), 90, CellDataType.Decimal);
            db.ColumnDefs.Add(anew);
            await db.SaveChangesAsync();
            db.ColumnRenames.Add(new ColumnRename(input, anew.Id));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(input, anew.Id, w.Doc.ProjectId));
            await db.SaveChangesAsync();
            await db.EntityFieldMaps.Where(m => m.TargetColumnDefId == input).ExecuteUpdateAsync(s => s.SetProperty(m => m.TargetColumnDefId, (int?)anew.Id));

            var columns = await new Ecr.Infrastructure.Persistence.DataLineageReader(db).ReadColumnsAsync(
                [
                    new Ecr.Application.Ports.LineageColumnAddress(w.Template, w.Sheet, w.Table, w.InputColumn),
                    new Ecr.Application.Ports.LineageColumnAddress(w.Template, w.Sheet, w.Table, "NAMED_ANEW"),
                    new Ecr.Application.Ports.LineageColumnAddress(w.Template, w.Sheet, w.Table, w.OutputColumn),
                ],
                default);

            Assert.Equal(w.EntityId, Assert.Single(columns[0].CollectedBy).EntityId);
            Assert.Equal(w.EntityId, Assert.Single(columns[1].CollectedBy).EntityId);
            Assert.Empty(columns[2].CollectedBy);
        }
        finally
        {
            await DeactivateAsync(w);
        }
    }

    private sealed class CatalogQueryCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Entities { get; private set; }

        public int Sources { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[ext].[SourceEntity]", StringComparison.Ordinal))
            {
                Entities++;
            }

            if (command.CommandText.Contains("[ext].[DataSource]", StringComparison.Ordinal))
            {
                Sources++;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static Uri ChainUri(int datasetId, string column)
        => new($"/api/v1/report-datasets/{datasetId}/column-chain?column={column}", UriKind.Relative);

    /// <summary>
    /// Шаблон із таблицею: колонка 2 — вхід (її збирає атрибут шаблону PI з полем <c>Flow</c>), колонка 3 — вихід методології,
    /// чий опублікований скрипт читає колонку 2.
    /// </summary>
    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 3, rowCount: 1);
        var tag = $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "lineage" });

        await using var db = builder.CreateContext();
        var template = await db.Templates.AsNoTracking().Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs.AsNoTracking().Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var codes = await db.ColumnDefs.AsNoTracking().Where(c => doc.ColumnDefIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code);

        var source = new DataSource(EcrCode.Create($"LIN{tag}"), name, ExternalTransport.PiWebApi, "https://example.test", $"DataSource.LIN{tag}");
        source.Deactivate();
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        // Код власника — "Owner" + код сутності (так його шукає тест графа).
        var owner = new SourceEntity(source.Id, $"OwnerEnt{tag}", RegistrySourceKind.External, SourceEntityKind.ElementTemplate);
        db.SourceEntities.Add(owner);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"Ent{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute, owner.Id);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        db.EntityFieldMaps.Add(EntityFieldMap.ToColumn(entity.Id, "Flow", doc.ColumnDefIds[1]));

        var methodology = new Methodology(EcrCode.Create($"LIN_{tag}"), name);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at, MethodologyEngine.Script);
        version.Publish(2, "lineage", new DateOnly(2026, 1, 1), testsPassed: true, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyReadFields.AddRange(
            new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false),
            new MethodologyReadField(version.Id, codes[doc.ColumnDefIds[1]], otherMonths: false));
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[2], methodology.Id, "tons", "{}"));
        await db.SaveChangesAsync();

        return new World(
            builder, doc, template, doc.SheetCode, table, codes[doc.ColumnDefIds[1]], codes[doc.ColumnDefIds[2]],
            source.Code, entity.Id, entity.Code, methodology.Code);
    }

    private static async Task<int> CreateDatasetAsync(HttpClient client, World w, EcrApiFactory app)
    {
        var spec = new
        {
            schema = 1,
            code = $"Lin{Guid.NewGuid():N}"[..20],
            name = new Dictionary<string, string> { ["en"] = "Lineage" },
            columns = new object[] { new { code = "Volume", kind = 1 }, new { code = "Flow", kind = 1 } },
            sources = new object[]
            {
                new
                {
                    templateCode = w.Template,
                    sheetCode = w.Sheet,
                    tableCode = w.Table,
                    shape = 0,
                    map = new Dictionary<string, object>
                    {
                        ["Volume"] = new { kind = 0, column = w.OutputColumn },
                        ["Flow"] = new { kind = 0, column = w.InputColumn },
                    },
                },
            },
        };
        var response = await client.PostAsJsonAsync(Datasets, spec);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");
        return (await JsonAsync(response)).GetProperty("datasetId").GetInt32();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Сутності — неактивні після тесту (інакше <c>/health/ready</c> решти прогону бачить чуже джерело).</summary>
    private static async Task DeactivateAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        await db.SourceEntities.Where(e => e.Id == w.EntityId || e.Code == "Owner" + w.EntityCode)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.IsActive, false));
    }
}
