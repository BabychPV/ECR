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

        // Огляд LOW: успішне відкидання пише MappingDeleted — один запис на зниклий мапінг, зі старим станом і без нового.
        var journal = await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId);
        var deleted = Assert.Single(journal, j => j.Operation == "MappingDeleted");
        Assert.Contains(stand.Field, deleted.OldJson, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(deleted.NewJson), deleted.NewJson);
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

        // Огляд HIGH-3: мапінг, що зник разом із чернеткою, — у журналі структурних змін, як і DELETE мапінгу.
        var journal = await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId);
        var deleted = Assert.Single(journal, j => j.Operation == "MappingDeleted");
        Assert.Contains(stand.Field, deleted.OldJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Рішення людини («роби як краще і логічне»): за мапінгом чернетки вже зібрано точки PI — чернетку відкинуто, а мапінг
    /// НЕ видалено: він тепер указує на колонку версії-джерела з тим самим кодом і одиницею; тег, одиниці й точки — ті самі;
    /// у журналі — MappingRepointed (старий і новий стан), MappingDeleted немає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Зібрані_точки_PI_мапінг_чернетки_переноситься_на_колонку_версії_джерела()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);
        var expected = await SourceTwinColumnAsync(before.Column);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.True(discard.StatusCode == HttpStatusCode.NoContent, $"{discard.StatusCode}: {await discard.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        var after = await MapStateAsync(mapId);
        Assert.Equal(expected, after.Column);
        Assert.NotEqual(before.Column, after.Column);
        Assert.Equal(before with { Column = after.Column }, after);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.RawDataPoint WHERE SourceEntityId = {stand.EntityId} AND SourcePath = N'{stand.Field}'"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));

        var journal = await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId);
        Assert.DoesNotContain(journal, j => j.Operation == "MappingDeleted");
        var moved = Assert.Single(journal, j => j.Operation == "MappingRepointed");
        Assert.Contains($"\"targetColumnDefId\":{before.Column}", moved.OldJson, StringComparison.Ordinal);
        Assert.Contains($"\"targetColumnDefId\":{expected}", moved.NewJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Та сама ситуація, але у версії-джерелі колонка з тим самим кодом має ІНШУ одиницю — переносити нікуди: відмова з дією
    /// для людини (опублікувати чернетку), з тегом і колонкою; нічого не змінено — ні чернетка, ні мапінг, ні журнал.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Зібрані_точки_PI_без_колонки_з_тією_ж_одиницею_у_версії_джерелі_відмова_і_нічого_не_змінено()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);
        await ExecuteAsync(
            $"UPDATE cfg.ColumnDef SET UnitId = (SELECT TOP (1) u.Id FROM uom.Unit u WHERE u.Id <> ISNULL(c.UnitId, -1) ORDER BY u.Id) "
            + $"FROM cfg.ColumnDef c WHERE c.Id = {before.Column};");

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await discard.Content.ReadAsStringAsync();
        Assert.True(discard.StatusCode == HttpStatusCode.Conflict, $"{discard.StatusCode}: {body}\n{app.ErrorsText}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal("err.ECR-TMPL-0409.discardCollectedNoSourceColumn", root.GetProperty("messageKey").GetString());
        Assert.Contains(stand.Field, body, StringComparison.Ordinal);

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(before, await MapStateAsync(mapId));
        Assert.Equal(12, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId} AND IsActive = 1"));
        Assert.DoesNotContain(
            await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId),
            j => j.Operation is "MappingDeleted" or "MappingRepointed");
    }

    /// <summary>
    /// Огляд HIGH-3, гілка NOT EXISTS: мапінг живлять і прив'язки ІНШОЇ версії — він не «якір лише чернетки»: чернетка
    /// у відкиданні не видаляється (як і досі — відмова «мапінги», без назв таблиць SQL); мапінг, прив'язки обох версій і
    /// чернетка лишаються, видалення мапінгу в журналі немає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Мапінг_спільний_з_прив_язкою_іншої_версії_відкидання_його_не_видаляє()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        var foreignId = await ForeignBindingAsync(stand, mapId);
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await discard.Content.ReadAsStringAsync();
        Assert.True(discard.StatusCode == HttpStatusCode.Conflict, $"{discard.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-TMPL-0409.discardUsedBy.mappings", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
        Assert.Equal(13, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE Id = {foreignId}"));
        Assert.Equal(before, await MapStateAsync(mapId));
        Assert.DoesNotContain(
            await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId),
            j => j.Operation is "MappingDeleted" or "MappingRepointed");

        await ExecuteAsync($"DELETE FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}; DELETE FROM ext.EntityFieldMap WHERE Id = {mapId};");
    }

    /// <summary>
    /// Огляд MED: DELETE мапінгу, поки інша транзакція вже вставила (і ще не закомітила) чинну прив'язку на нього. Під RCSI
    /// «порахував — видалив» не бачив її й падав FK_CSB_Map (500); тепер лічильник під UPDLOCK чекає коміту й відмовляє 409.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Гонка_видалення_мапінгу_з_незакоміченою_прив_язкою_дає_409_а_не_500()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);
        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        await using var racing = Db();
        await using var transaction = await racing.Database.BeginTransactionAsync();
        var userId = await ScalarAsync($"SELECT TOP (1) CreatedByUserId FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}");
        racing.CellSourceBindings.Add(CellSourceBinding.Create(
            mapId, stand.TableDefId, stand.Months[0], stand.Row, AggregationKind.Sum, false, CellWindowSpec.CalendarMonth, true, userId,
            new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc)));
        await racing.SaveChangesAsync();
        var racingSession = await racing.Database.SqlQuery<short>($"SELECT CAST(@@SPID AS smallint) AS [Value]").SingleAsync();

        var delete = admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        await WaitBlockedByAsync(racingSession, delete);
        await transaction.CommitAsync();

        using var response = await delete;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-INT-0409.mappingHasCellBindings", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
    }

    /// <summary>
    /// Огляд MED, зворотний порядок: мапінг уже видаляється (незакомічена транзакція тримає його рядок), а POST прив'язки
    /// знайшов його ще чинним. Вставка чекає на перевірці FK і після коміту отримує 404 fieldMap, а не 500.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Гонка_прив_язки_з_видаленням_мапінгу_дає_404_а_не_500()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);
        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        await using var removing = Db();
        await using var transaction = await removing.Database.BeginTransactionAsync();
        var map = await removing.EntityFieldMaps.SingleAsync(m => m.Id == mapId);
        await new CollectionStore(removing, new TestClock(new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc)))
            .RemoveFieldMapAsync(map, CancellationToken.None);
        var removingSession = await removing.Database.SqlQuery<short>($"SELECT CAST(@@SPID AS smallint) AS [Value]").SingleAsync();

        var create = admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        await WaitBlockedByAsync(removingSession, create);
        await transaction.CommitAsync();

        using var response = await create;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-INT-0404.fieldMap", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));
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

    /// <summary>Чекає, доки запит застрягне на блокуванні сесії <paramref name="session"/> (не таймінг, а стан сервера).</summary>
    private async Task WaitBlockedByAsync(short session, Task pending)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (await ScalarAsync($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {session}") == 0)
        {
            Assert.False(pending.IsCompleted, "запит завершився, не дочекавшись блокування чужої транзакції");
            Assert.True(DateTime.UtcNow < until, $"за 30 с жоден запит не став у чергу за сесією {session}");
            await Task.Delay(50);
        }
    }

    /// <summary>Одна зібрана точка PI за парою (сутність, поле) стенда — як від прогону збору.</summary>
    private async Task CollectedPointAsync(Stand stand)
    {
        var at = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = Db())
        {
            var run = new Ecr.Domain.Entities.Integration.CollectionRun(stand.EntityId, at, at.AddDays(1), isCatchUp: false, triggeredByUserId: null, at);
            db.CollectionRuns.Add(run);
            await db.SaveChangesAsync();
            await ExecuteAsync(
                "INSERT INTO ext.RawDataPoint (SourceEntityId, SourcePath, [Timestamp], ValueNumeric, ValueString, UnitId, Quality, RetrievedAt, CollectionRunId) "
                + $"VALUES ({stand.EntityId}, N'{stand.Field}', '2026-01-15', 650, NULL, NULL, N'Good', '2026-01-15', {run.Id});");
        }
    }

    /// <summary>Прив'язка того самого мапінгу на таблицю версії-джерела клону (інша версія) — як від сусіднього шаблону.</summary>
    private async Task<int> ForeignBindingAsync(Stand stand, int mapId)
    {
        await using var db = Db();
        var sourceVersion = await db.TemplateVersions.AsNoTracking().Where(v => v.Id == stand.DraftId).Select(v => v.ClonedFromVersionId).SingleAsync();
        var code = await db.TableDefs.AsNoTracking().Where(t => t.Id == stand.TableDefId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs.AsNoTracking()
            .Where(t => t.Code == code && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == sourceVersion))
            .Select(t => t.Id).SingleAsync();
        var column = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == table && c.IsMonthColumn && c.MonthNumber == 1).Select(c => c.Id).SingleAsync();
        var userId = await db.CellSourceBindings.AsNoTracking().Where(b => b.EntityFieldMapId == mapId).Select(b => b.CreatedByUserId).FirstAsync();

        var binding = CellSourceBinding.Create(
            mapId, table, column, stand.Row, AggregationKind.Sum, false, CellWindowSpec.CalendarMonth, true, userId,
            new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc));
        db.CellSourceBindings.Add(binding);
        await db.SaveChangesAsync();

        return binding.Id;
    }

    /// <summary>Те, що перенесення не сміє змінити (тег, одиниці, перетворення), і колонка-адресат.</summary>
    private sealed record MapState(int Column, int EntityId, string Field, int SourceUnit, int TargetUnit, string Transform);

    private async Task<MapState> MapStateAsync(int mapId)
    {
        await using var db = Db();
        return await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId)
            .Select(m => new MapState(
                m.TargetColumnDefId ?? 0, m.SourceEntityId, m.SourceField, m.SourceUnitId ?? 0, m.TargetUnitId ?? 0, m.TransformCode ?? ""))
            .SingleAsync();
    }

    /// <summary>Колонка версії-джерела клону з тим самим кодом аркуша, таблиці й колонки — очікуваний адресат перенесення.</summary>
    private Task<int> SourceTwinColumnAsync(int draftColumnId)
        => ScalarAsync(
            "SELECT sc.Id FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id = c.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId "
            + "JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId "
            + "JOIN cfg.SheetDef ss ON ss.TemplateVersionId = v.ClonedFromVersionId AND ss.Code = s.Code "
            + "JOIN cfg.TableDef st ON st.SheetDefId = ss.Id AND st.Code = t.Code "
            + $"JOIN cfg.ColumnDef sc ON sc.TableDefId = st.Id AND sc.Code = c.Code WHERE c.Id = {draftColumnId}");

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
