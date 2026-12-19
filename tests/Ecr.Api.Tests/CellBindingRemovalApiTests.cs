// tests/Ecr.Api.Tests/CellBindingRemovalApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-pi-binding-next AC-0 (тестер, live b88): прив'язку до PI можна зняти ПОВНІСТЮ. Свій шаблон-чернетка, рядок
/// M1..M12 прив'язано одним запитом («сирий» мапінг заводиться разом), усі 12 знято — далі і «відкинути чернетку», і
/// «видалити мапінг» проходять, а не впираються в зняті (<c>IsActive = 0</c>) прив'язки чи в мапінг на колонку чернетки.
/// </summary>
/// <remarks>
/// Правило, а не випадок: шаблон, таблиця, сутність і тег створюються в тесті штатним шляхом (клон версії, HTTP).
/// Мутації: у <c>CollectionStore.RemoveFieldMapAsync</c> рахувати всі прив'язки, а не чинні — червоніє
/// <see cref="Зняті_прив_язки_не_тримають_мапінг_його_можна_видалити"/>; у <c>TemplateVersionDiscardStore</c> прибрати
/// множину <c>@M</c> з <c>UsageSql</c> — червоніє <see cref="Після_зняття_всіх_прив_язок_чернетку_відкинуто_а_мапінг_зник"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CellBindingRemovalApiTests(SqlServerFixture sql)
{
    private static readonly string[] Admin = ["Integration.Manage", "Template.View", "Template.Edit", "Template.Publish"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Після_зняття_всіх_прив_язок_чернетку_відкинуто_а_мапінг_зник()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.True(discard.StatusCode == HttpStatusCode.NoContent, $"{discard.StatusCode}: {await discard.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Зняті_прив_язки_не_тримають_мапінг_його_можна_видалити()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        using var delete = await admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        Assert.True(delete.StatusCode == HttpStatusCode.NoContent, $"{delete.StatusCode}: {await delete.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));

        // Після мапінгу чернетку тримати вже нічому.
        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, discard.StatusCode);
    }

    /// <summary>
    /// AC-R: зняті прив'язки, чиї значення PI лежать у документі (<c>ext.CellSourceValue</c>), тримають мапінг — видалити
    /// його не можна (409 <c>mappingHasBindingHistory</c>, штатний шлях — пауза), і НІЧОГО не зникає: ні мапінг, ні 12
    /// знятих прив'язок, ні значення. Відмова атомарна: прив'язки без даних теж лишаються.
    /// </summary>
    /// <remarks>
    /// Мутація (локально, збірка OK): у <c>CollectionStore.RemoveFieldMapAsync</c> прибрати <c>if (history &gt; 0)</c> —
    /// тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Зняті_прив_язки_зі_значеннями_PI_тримають_мапінг_409_і_нічого_не_зникає()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        var mapId = await BindAndRemoveAllAsync(app, admin, stand);
        var withData = await IdsAsync($"SELECT TOP (2) Id FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId} ORDER BY Id");
        Assert.Equal(2, withData.Count);
        foreach (var bindingId in withData)
        {
            await ExecuteAsync(
                "INSERT INTO ext.CellSourceValue (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt) "
                + $"VALUES ({bindingId}, {stand.TableInstanceId}, 202601, 650, 100, 31, '2026-01-01', '2026-02-01', '2026-02-01');");
        }

        using var delete = await admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        var body = await delete.Content.ReadAsStringAsync();
        Assert.True(delete.StatusCode == HttpStatusCode.Conflict, $"{delete.StatusCode}: {body}\n{app.ErrorsText}");
        var refusal = JsonDocument.Parse(body).RootElement;
        Assert.Equal("err.ECR-INT-0409.mappingHasBindingHistory", refusal.GetProperty("messageKey").GetString());

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
        Assert.Equal(12, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId} AND IsActive = 0"));
        Assert.Equal(2, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.CellSourceValue v JOIN ext.CellSourceBinding b ON b.Id = v.BindingId WHERE b.EntityFieldMapId = {mapId}"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Чинна_прив_язка_досі_тримає_мапінг_409_зі_зрозумілим_текстом()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();

        using var delete = await admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Equal("err.ECR-INT-0409.mappingHasCellBindings", (await JsonAsync(delete)).GetProperty("messageKey").GetString());

        // Чинні прив'язки чернетки — її конфігурація: відкидаються разом із нею, а «сирий» мапінг, який живили лише вони, зникає.
        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, discard.StatusCode);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
    }

    /// <summary>
    /// AC-2: мапінг поля, заведений людиною на колонку чернетки (без прив'язок), — досі причина відмови, але текст
    /// відмови людський, з каталогу, без назв таблиць SQL.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Відмова_відкинути_чернетку_з_мапінгом_без_назв_таблиць_SQL()
    {
        var stand = await ArrangeAsync();
        await using (var db = Db())
        {
            db.EntityFieldMaps.Add(EntityFieldMap.ToColumn(stand.EntityId, stand.Field, stand.Months[0]));
            await db.SaveChangesAsync();
        }

        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await JsonAsync(discard);
        Assert.Equal(HttpStatusCode.Conflict, discard.StatusCode);
        Assert.Equal("err.ECR-TMPL-0409.discardUsedBy.mappings", body.GetProperty("messageKey").GetString());
        var detail = body.GetProperty("detail").GetString() ?? string.Empty;
        Assert.DoesNotContain("ext.", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("EntityFieldMap", detail, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));

        await ExecuteAsync($"DELETE FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId}");
    }

    /// <summary>
    /// AC-1 / AC-U: річний шаблон (розкладка <c>YearWithMonthColumns</c>) — і «місяці в колонках», і «екземпляр на період»
    /// не прив'язуються, і сервер каже це ДО форми (<c>cell-binding-support</c>) тим самим роутером, що відмовляє запису;
    /// заголовок відмови — власний, не «mapping is not in that state». Таблиця звичайного шаблону — прив'язується.
    /// </summary>
    /// <remarks>Реєстр розкладок закріплено на версію тесту: справжній читає спільну базу (B121).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Річна_розкладка_прив_язку_не_пропонує_звичайна_пропонує()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var year = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic, monthColumns: 12,
            layoutKind: TableLayoutKind.MonthsInColumns, ct: CancellationToken.None);
        var perPeriod = await builder.AddTableAsync(year, TableLayoutKind.PerPeriodInstance, monthColumns: 12, rowCount: 1);
        var plain = await ArrangeAsync();

        using var app = new EcrApiFactory(sql) { LayoutRegistry = new PinnedYearRegistry(year.TemplateVersionId, year.SheetDefId) };
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        foreach (var tableId in new[] { year.TableDefId, perPeriod.TableDefId })
        {
            using var support = await admin.GetAsync(new Uri($"/api/v1/tables/{tableId}/cell-binding-support", UriKind.Relative));
            Assert.True(support.StatusCode == HttpStatusCode.OK, $"{support.StatusCode}: {app.ErrorsText}");
            var body = await JsonAsync(support);
            Assert.False(body.GetProperty("bindable").GetBoolean());
            Assert.Equal("piBinding.routedTable", body.GetProperty("reasonKey").GetString());
        }

        using var refused = await admin.PostAsJsonAsync(
            new Uri("/api/v1/cell-bindings", UriKind.Relative),
            Body(new Stand(0, year.TableDefId, [.. year.MonthColumnDefIds], plain.EntityId, plain.Field, plain.Row)) );
        var refusal = await JsonAsync(refused);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("err.ECR-INT-0409.bindingRoutedTable", refusal.GetProperty("messageKey").GetString());
        Assert.NotEqual("The mapping is not in that state", refusal.GetProperty("title").GetString());

        using var ok = await admin.GetAsync(new Uri($"/api/v1/tables/{plain.TableDefId}/cell-binding-support", UriKind.Relative));
        var okBody = await JsonAsync(ok);
        Assert.True(okBody.GetProperty("bindable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, okBody.GetProperty("reasonKey").ValueKind);

        using var missing = await admin.GetAsync(new Uri("/api/v1/tables/999999999/cell-binding-support", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    /// <summary>Реєстр розкладок з однією річною версією (і її аркушем) — лише для цього тесту.</summary>
    private sealed class PinnedYearRegistry(int versionId, int sheetId) : Ecr.Application.Ports.ITemplateLayoutRegistry
    {
        public bool HasAny => true;

        public bool IsYearVersion(int templateVersionId) => templateVersionId == versionId;

        public bool IsYearSheet(int sheetDefId) => sheetDefId == sheetId;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<int> BindAndRemoveAllAsync(EcrApiFactory app, HttpClient admin, Stand stand)
    {
        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {await created.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        var body = await JsonAsync(created);
        var mapId = body.GetProperty("fieldMap").GetProperty("id").GetInt32();
        var ids = body.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(12, ids.Count);

        foreach (var id in ids)
        {
            using var removed = await admin.DeleteAsync(new Uri($"/api/v1/cell-bindings/{id}", UriKind.Relative));
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        using var list = await admin.GetAsync(new Uri($"/api/v1/tables/{stand.TableDefId}/cell-bindings", UriKind.Relative));
        Assert.Equal(0, (await JsonAsync(list)).GetArrayLength());

        return mapId;
    }

    private static object Body(Stand stand)
        => new
        {
            rowKey = stand.Row,
            columnDefIds = stand.Months,
            sourceEntityId = stand.EntityId,
            sourceField = stand.Field,
            aggregation = "Sum",
            isStep = false,
            window = (object?)null,
            dryRun = false,
        };

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;

    private sealed record Stand(int DraftId, int TableDefId, int[] Months, int EntityId, string Field, string Row, long TableInstanceId = 0);

    /// <summary>
    /// Свій шаблон: версія з документом (джерело клону) і її клон-чернетка — прив'язки йдуть на таблицю ЧЕРНЕТКИ, як у
    /// тестера (шаблон 7, чернетка версії 30). Сутність і тег — нові на кожен прогін.
    /// </summary>
    private async Task<Stand> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic, monthColumns: 12, ct: CancellationToken.None);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = Db();
        var draftId = await new TemplateVersionStore(db).CloneAsync(
            doc.TemplateVersionId, $"7.{tag.GetHashCode() & 0xFFF}.0.1", 1,
            new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        var sourceTableCode = await db.TableDefs.AsNoTracking().Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var tableId = await db.TableDefs.AsNoTracking()
            .Where(t => t.Code == sourceTableCode && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == draftId))
            .Select(t => t.Id).SingleAsync();
        var months = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableId && c.IsMonthColumn)
            .OrderBy(c => c.MonthNumber).Select(c => c.Id).ToArrayAsync();
        Assert.Equal(12, months.Length);

        var source = new DataSource(
            EcrCode.Create($"CBRSRC{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "AC-0" }),
            ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"CbrTag{tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        return new Stand(draftId, tableId, months, entity.Id, $"Flare_{tag}.Volume", $"ROW_{tag}", doc.TableInstanceId);
    }

    private async Task<int> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;

        return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task<List<int>> IdsAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private EcrDbContext Db()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
