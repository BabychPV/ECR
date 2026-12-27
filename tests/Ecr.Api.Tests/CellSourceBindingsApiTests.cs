// tests/Ecr.Api.Tests/CellSourceBindingsApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ D-603 крок 3: API прив'язок комірки місячної колонки до PI (<c>/api/v1/cell-bindings</c>,
/// <c>/api/v1/tables/{id}/cell-bindings</c>) на РЕАЛЬНОМУ HTTP і SQL Server: права (403), 404, головний сценарій
/// M1..M12 одним запитом з «сирим» мапінгом, пробний запуск, відмови 409/422, зміна з <c>rowVersion</c>, зняття й межі
/// вікна на рік.
/// </summary>
/// <remarks>
/// Мутаційні докази: у <c>CellSourceBindingStore.AddRangeAsync</c> прибрати гілку <c>UQ_CellSourceBinding_Cell</c> — гонку
/// тут не відтворено, але <c>bindingCellTaken</c> у <see cref="Прив_язка_рядка_відмови_зміна_і_зняття"/> тримає перевірка
/// обробника; у <c>ListCellBindingsHandler</c> прибрати <c>RequireAnyAsync</c> — червоніє
/// <see cref="Без_права_403_View_лише_читає_404_на_відсутню_таблицю"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CellSourceBindingsApiTests(SqlServerFixture sql)
{
    private const string Password = "Cell-Binding-Api-2026!";
    private static readonly Uri Bindings = new("/api/v1/cell-bindings", UriKind.Relative);
    private static readonly Uri Preview = new("/api/v1/cell-bindings/window-preview", UriKind.Relative);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Без_права_403_View_лише_читає_404_на_відсутню_таблицю()
    {
        await using var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var none = await SignedInAsync(app, ["System.ViewHealth"], null, null);
        using var viewer = await SignedInAsync(app, ["Integration.View"], null, null);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);

        var created = await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0]]));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var id = (await JsonAsync(created)).GetProperty("bindings")[0].GetProperty("id").GetInt32();
        var one = new Uri($"/api/v1/cell-bindings/{id}", UriKind.Relative);
        var list = new Uri($"/api/v1/tables/{stand.TableDefId}/cell-bindings", UriKind.Relative);

        HttpResponseMessage[] denied =
        [
            await none.GetAsync(list),
            await none.PostAsJsonAsync(Preview, new { year = 2026 }),
            await none.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[1]])),
            await none.PutAsJsonAsync(one, Change()),
            await none.DeleteAsync(one),
            await viewer.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[1]])),
            await viewer.PutAsJsonAsync(one, Change()),
            await viewer.DeleteAsync(one),
        ];

        Assert.All(denied, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(list)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.PostAsJsonAsync(Preview, new { year = 2026 })).StatusCode);

        var missing = await viewer.GetAsync(new Uri("/api/v1/tables/999999999/cell-bindings", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("err.ECR-INT-0405.table", (await JsonAsync(missing)).GetProperty("messageKey").GetString());

        // Жодна відмова нічого не змінила.
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId} AND IsActive = 1"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    [Trait("Requirement", "ФВ-12.10")]
    public async Task Прив_язка_рядка_відмови_зміна_і_зняття()
    {
        await using var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Write);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);

        // Без гранта Manage на проєкт таблиці — 403.
        var noGrant = await writer.PostAsJsonAsync(Bindings, Body(stand, stand.Months));
        Assert.Equal(HttpStatusCode.Forbidden, noGrant.StatusCode);

        // Відмови: кожна — свій статус і ключ, жодна нічого не пише.
        await ExpectAsync(manager, Body(stand, [stand.Months[0], stand.Formula]), 409, "err.ECR-INT-0409.bindingTargetIsFormula");
        await ExpectAsync(manager, Body(stand, [stand.Plain]), 422, "err.ECR-INT-0422.bindingNotMonthColumn");
        await ExpectAsync(manager, Body(stand, [stand.Months[0]], rowKey: stand.LegacyRow), 409, "err.ECR-INT-0409.bindingTargetHasLegacyMap");
        await ExpectAsync(manager, Body(stand, [stand.Months[0]], window: new { kind = "Custom", startMonthOffset = 0, startDay = 26, startHour = 0, endMonthOffset = 0, endDay = 26, endHour = 0 }), 422, "err.ECR-INT-0422.cellWindow.lengthOutOfRange");
        await ExpectAsync(manager, Body(stand, [999_999_999]), 404, "err.ECR-INT-0405.column");
        await ExpectAsync(manager, Body(stand, [stand.Months[0]], entityId: 999_999_999), 404, "err.ECR-INT-0404.sourceEntity");
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));

        // ✎ Хвіст A: пробний запуск не зупиняється на першій відмові про колонку — 200 і підсумок КОЖНОЇ колонки.
        var dryAll = await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0], stand.Formula, stand.Plain], dryRun: true));
        Assert.True(dryAll.StatusCode == HttpStatusCode.OK, $"{dryAll.StatusCode}: {app.ErrorsText}");
        var dryAllBody = await JsonAsync(dryAll);
        var checks = dryAllBody.GetProperty("columns").EnumerateArray().ToList();
        Assert.Equal(
            new (int, bool, string)[] { (stand.Months[0], true, ""), (stand.Formula, false, "err.ECR-INT-0409.bindingTargetIsFormula"), (stand.Plain, false, "err.ECR-INT-0422.bindingNotMonthColumn") },
            checks.Select(c => (
                c.GetProperty("columnDefId").GetInt32(),
                c.GetProperty("ok").GetBoolean(),
                c.GetProperty("messageKey").ValueKind == JsonValueKind.String ? c.GetProperty("messageKey").GetString()! : "")));
        Assert.Equal("ECR-INT-0409", checks[1].GetProperty("errorCode").GetString());
        Assert.False(string.IsNullOrEmpty(checks[1].GetProperty("params").GetProperty("column").GetString()));
        Assert.Equal(1, dryAllBody.GetProperty("bindings").GetArrayLength());
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));

        // Пробний запуск: 200, 12 прив'язок без Id, межі року, у базі нічого.
        var dry = await manager.PostAsJsonAsync(Bindings, Body(stand, stand.Months, dryRun: true));
        Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {app.ErrorsText}");
        var dryBody = await JsonAsync(dry);
        Assert.Equal((true, 12, 12), (
            dryBody.GetProperty("dryRun").GetBoolean(),
            dryBody.GetProperty("bindings").GetArrayLength(),
            dryBody.GetProperty("windowPreview").GetProperty("months").GetArrayLength()));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId} AND SourceField = N'{stand.Field}'"));

        // Головний сценарій: один тег — M1..M12 рядка, «сирий» мапінг заводиться разом.
        var created = await manager.PostAsJsonAsync(Bindings, Body(stand, stand.Months));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var body = await JsonAsync(created);
        Assert.True(body.GetProperty("fieldMap").GetProperty("created").GetBoolean());
        var bindings = body.GetProperty("bindings");
        Assert.Equal(12, bindings.GetArrayLength());
        Assert.Equal(
            Enumerable.Range(1, 12),
            bindings.EnumerateArray().Select(b => b.GetProperty("monthNumber").GetInt32()));
        Assert.Equal(12, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId} AND IsActive = 1"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId} AND SourceField = N'{stand.Field}' AND TargetRowKey IS NULL"));
        Assert.Equal(12, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'ext.CellSourceBinding' AND Operation = N'CreateCellSourceBinding' AND EntityId IN (SELECT Id FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId})"));

        // Друга прив'язка тієї самої комірки — 409; той самий тег на інший рядок — наявний мапінг, не другий.
        await ExpectAsync(manager, Body(stand, [stand.Months[4]]), 409, "err.ECR-INT-0409.bindingCellTaken");
        var other = await JsonAsync(await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0]], rowKey: "R_OTHER")));
        Assert.False(other.GetProperty("fieldMap").GetProperty("created").GetBoolean());

        // Перелік таблиці — 13 чинних.
        var listed = await JsonAsync(await manager.GetAsync(new Uri($"/api/v1/tables/{stand.TableDefId}/cell-bindings", UriKind.Relative)));
        Assert.Equal(13, listed.GetArrayLength());

        // Зміна: застарілий rowVersion — 409; чинний — нове вікно.
        var first = bindings[0];
        var id = first.GetProperty("id").GetInt32();
        var one = new Uri($"/api/v1/cell-bindings/{id}", UriKind.Relative);
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PutAsJsonAsync(one, Change(rowVersion: "00000000DEADBEEF"))).StatusCode);
        var changed = await manager.PutAsJsonAsync(one, Change(rowVersion: first.GetProperty("rowVersion").GetString()));
        Assert.True(changed.StatusCode == HttpStatusCode.OK, $"{changed.StatusCode}: {app.ErrorsText}");
        var after = await JsonAsync(changed);
        Assert.Equal(("Sum", "CalendarMonth", false), (
            after.GetProperty("aggregation").GetString(),
            after.GetProperty("window").GetProperty("kind").GetString(),
            after.GetProperty("allowManualOverride").GetBoolean()));

        // Зняття: 204, рядок лишається з IsActive = 0, далі — 404; комірку можна прив'язати знову.
        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync(one)).StatusCode);
        Assert.Equal(0, await ScalarAsync($"SELECT CAST(IsActive AS int) FROM ext.CellSourceBinding WHERE Id = {id}"));
        Assert.Equal(HttpStatusCode.NotFound, (await manager.DeleteAsync(one)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.PutAsJsonAsync(one, Change())).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0]]))).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Межі_вікна_на_рік_у_поясі_проєкту_таблиці()
    {
        await using var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var viewer = await SignedInAsync(app, ["Integration.View"], null, null);

        var response = await viewer.PostAsJsonAsync(Preview, new
        {
            year = 2026,
            tableDefId = stand.TableDefId,
            window = new { kind = "Custom", startMonthOffset = -1, startDay = 26, startHour = 0, endMonthOffset = 0, endDay = 26, endHour = 0 },
        });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");
        var body = await JsonAsync(response);
        Assert.Equal("Asia/Atyrau", body.GetProperty("timeZoneId").GetString());
        var january = body.GetProperty("months")[0];
        Assert.Equal(("2025-12-26T00:00", "2026-01-26T00:00"), (
            january.GetProperty("localFrom").GetString(), january.GetProperty("localTo").GetString()));
        Assert.Equal(new DateTime(2025, 12, 25, 19, 0, 0, DateTimeKind.Utc), january.GetProperty("fromUtc").GetDateTime().ToUniversalTime());

        // D-603: «за 3 дні до кінця місяця» (день −2) з обох боків — лютий 2028 (високосний): 29.01 → 27.02.
        var daysBeforeEnd = await viewer.PostAsJsonAsync(Preview, new
        {
            year = 2028,
            tableDefId = stand.TableDefId,
            window = new { kind = "Custom", startMonthOffset = -1, startDay = -2, startHour = 0, endMonthOffset = 0, endDay = -2, endHour = 0 },
        });
        Assert.True(daysBeforeEnd.StatusCode == HttpStatusCode.OK, $"{daysBeforeEnd.StatusCode}: {app.ErrorsText}");
        var february = (await JsonAsync(daysBeforeEnd)).GetProperty("months")[1];
        Assert.Equal(("2028-01-29T00:00", "2028-02-27T00:00"), (
            february.GetProperty("localFrom").GetString(), february.GetProperty("localTo").GetString()));

        // День −28 (N = 29) — поза межами.
        var tooFar = await viewer.PostAsJsonAsync(Preview, new
        {
            year = 2028,
            window = new { kind = "Custom", startMonthOffset = -1, startDay = -28, startHour = 0, endMonthOffset = 0, endDay = 0, endHour = 0 },
        });
        Assert.Equal(422, (int)tooFar.StatusCode);
        Assert.Equal("err.ECR-INT-0422.cellWindow.daysBeforeEndOutOfRange", (await JsonAsync(tooFar)).GetProperty("messageKey").GetString());

        var badYear = await viewer.PostAsJsonAsync(Preview, new { year = 1900 });
        Assert.Equal(422, (int)badYear.StatusCode);
        Assert.Equal("err.ECR-REQ-0422.cellWindowPreviewYear", (await JsonAsync(badYear)).GetProperty("messageKey").GetString());
    }

    /// <summary>
    /// A row that a person added in one document cannot be bound: the binding is of the template, so the collection would add the row to every
    /// other document as well.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Row_added_in_one_document_does_not_come_to_the_others_by_a_binding()
    {
        await using var stand = await ArrangeAsync();
        const string added = "ADDED_HERE";
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.OpenPeriodAsync(stand.Doc);
        var other = await SecondDocumentAsync(stand.Doc);
        await AddRowAsync(stand.Doc, added);
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);
        var body = new
        {
            rowKey = added,
            columnDefIds = new[] { stand.Months[0] },
            sourceEntityId = stand.EntityId,
            sourceField = stand.Field,
            aggregation = "Sum",
            isStep = false,
            window = (object?)null,
            dryRun = false,
        };

        var answer = await manager.PostAsJsonAsync(Bindings, body);
        var january = new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);
        await PointsAsync(stand, january.AddDays(3));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
                new MaterializeTask(
                    stand.EntityId, stand.ProjectId, stand.Doc.DocumentId, stand.Doc.TableInstanceId, stand.Doc.PeriodKey.Value,
                    january, january.AddDays(31)),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
        }

        Assert.True(
            await ScalarAsync($"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = {stand.Doc.PeriodKey.Value} AND TableInstanceId = {other}") == 0,
            "The collection has added the row of one document to the other document.");
        var refusal = await JsonAsync(answer);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.StatusCode);
        Assert.Equal("err.ECR-INT-0422.bindingDocumentRow", refusal.GetProperty("messageKey").GetString());
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));
    }

    /// <summary>One more document of the project with an empty instance of the table; returns the instance.</summary>
    private async Task<long> SecondDocumentAsync(TestDocument doc)
    {
        var at = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        await using var db = NewDb();
        var document = new Document(doc.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, at);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(doc.PeriodKey, id, document.Id, doc.TableDefId, at));
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>A row as a person adds it: it has a key of its own and is not in the template.</summary>
    private async Task AddRowAsync(TestDocument doc, string rowKey)
    {
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await using var db = NewDb();
        db.TableRows.Add(new TableRow(
            doc.PeriodKey, id, doc.TableInstanceId, RowKey.Create(rowKey), 1, new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync();
    }

    /// <summary>Ten collected points of the tag, one per hour.</summary>
    private async Task PointsAsync(Stand stand, DateTime fromUtc)
    {
        await using var db = NewDb();
        var store = new CollectionStore(db, new TestClock(fromUtc.AddDays(40)));
        var run = await store.StartRunAsync(stand.EntityId, fromUtc, fromUtc.AddHours(10), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(
            run,
            stand.EntityId,
            [.. Enumerable.Range(0, 10).Select(h => new SourceDataPoint(stand.Field, fromUtc.AddHours(h), 2m, null, null, "Good"))],
            CancellationToken.None);
    }

    // ── запити ────────────────────────────────────────────────────────────────

    private static object Body(
        Stand stand, int[] columns, string? rowKey = null, int? entityId = null, object? window = null, bool dryRun = false)
        => new
        {
            rowKey = rowKey ?? stand.Row,
            columnDefIds = columns,
            sourceEntityId = entityId ?? stand.EntityId,
            sourceField = stand.Field,
            aggregation = "TimeWeightedAvg",
            isStep = false,
            window = window ?? new { kind = "Custom", startMonthOffset = -1, startDay = 26, startHour = 0, endMonthOffset = 0, endDay = 26, endHour = 0 },
            dryRun,
        };

    private static object Change(string? rowVersion = null)
        => new { aggregation = "Sum", isStep = false, window = (object?)null, allowManualOverride = false, rowVersion };

    private static async Task ExpectAsync(HttpClient client, object body, int status, string messageKey)
    {
        var response = await client.PostAsJsonAsync(Bindings, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{messageKey}: очікувався {status}, прийшло {(int)response.StatusCode}: {text}");
        Assert.Equal(messageKey, JsonDocument.Parse(text).RootElement.GetProperty("messageKey").GetString());
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;

    // ── стенд ────────────────────────────────────────────────────────────────

    /// <summary>
    /// A table with its units on the rows: the tag of a cell gets the unit of the row, so the first collection compares and converts it, as it
    /// does for a unit on the column.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F82")]
    public async Task A_tag_of_a_cell_with_the_unit_on_its_row_gets_that_unit()
    {
        await using var stand = await ArrangeAsync();
        var unitId = await ScalarAsync("SELECT Id FROM uom.Unit WHERE Code = N'pct_vol'");
        Assert.Equal(1, await ScalarAsync(
            $"UPDATE cfg.RowDef SET UnitId = {unitId} WHERE TableDefId = {stand.TableDefId} AND RowKey = N'{stand.Row}'; SELECT 1"));
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);

        var created = await manager.PostAsJsonAsync(Bindings, Body(stand, stand.Months));

        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId} AND SourceField = N'{stand.Field}'"
            + $" AND SourceUnitId = {unitId} AND TargetUnitId = {unitId}"));
    }

    private sealed record Stand(
        TestDocument Doc,
        int ProjectId,
        int TableDefId,
        int[] Months,
        int Formula,
        int Plain,
        int EntityId,
        string Field,
        string Row,
        string LegacyRow,
        Func<ValueTask> Cleanup) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Cleanup();
    }

    private async Task<Stand> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Mixed, monthColumns: 12, ct: CancellationToken.None);

        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var formula = new ColumnDef(doc.TableDefId, EcrCode.Create($"CBF_{tag}"), Name("Formula"), 40, CellDataType.Formula);
        formula.SetMonth(true, 1);
        db.ColumnDefs.Add(formula);

        var source = new DataSource(
            EcrCode.Create($"CBSRC{tag}"), Name("D-603"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync(CancellationToken.None);

        var entity = new SourceEntity(source.Id, $"CbTag{tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync(CancellationToken.None);

        // Комірка, яку вже наповнює мапінг поля (legacy): M1 рядка LEGACY.
        var legacyRow = $"LEGACY_{tag}";
        var legacy = EntityFieldMap.ToColumn(entity.Id, $"Legacy_{tag}", doc.MonthColumnDefIds[0]);
        legacy.SetMaterialization(legacyRow, AggregationKind.Sum);
        db.EntityFieldMaps.Add(legacy);
        await db.SaveChangesAsync(CancellationToken.None);

        // The rows that are bound here are rows of the template.
        string[] templateRows = [$"ROW_{tag}", legacyRow, "R_OTHER"];
        db.RowDefs.AddRange(templateRows.Select((key, i) => new RowDef(doc.TableDefId, RowKey.Create(key), i + 1, Name(key), RowKind.Item)));
        await db.SaveChangesAsync(CancellationToken.None);

        return new Stand(
            doc,
            doc.ProjectId,
            doc.TableDefId,
            [.. doc.MonthColumnDefIds],
            formula.Id,
            doc.ColumnDefIds[1],
            entity.Id,
            $"Flare_{tag}.Volume",
            $"ROW_{tag}",
            legacyRow,
            async () =>
            {
                // База спільна: прибрати прив'язки й мапінги стенда, сутність і джерело вимкнути.
                await ExecuteAsync(
                    "DELETE v FROM ext.CellSourceValue AS v JOIN ext.CellSourceBinding AS b ON b.Id = v.BindingId "
                    + $"WHERE b.TableDefId = {doc.TableDefId}");
                await ExecuteAsync($"DELETE FROM ext.CellSourceBinding WHERE TableDefId = {doc.TableDefId}");
                await ExecuteAsync($"DELETE FROM ext.EntityFieldMap WHERE SourceEntityId = {entity.Id}");
                await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 0 WHERE Id = {entity.Id}");
                await ExecuteAsync($"UPDATE ext.DataSource SET IsActive = 0 WHERE Id = {source.Id}");
            });
    }

    /// <summary>Користувач із заданими функціональними правами і, якщо задано, грантом на проєкт.</summary>
    private async Task<HttpClient> SignedInAsync(
        EcrApiFactory app, string[] permissions, int? projectId, GrantLevel? level, HttpClient? client = null)
    {
        client ??= app.CreateClient();
        var name = $"csb_{Guid.NewGuid():N}"[..20];

        await using (var db = NewDb())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Name("D-603 cell binding test"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            if (projectId is { } project && level is { } grant)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, project, grant));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password })
            .ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }

    private async Task<int> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;

        return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private EcrDbContext NewDb()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
