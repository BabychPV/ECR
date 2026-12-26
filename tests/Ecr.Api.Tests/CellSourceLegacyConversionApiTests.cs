// tests/Ecr.Api.Tests/CellSourceLegacyConversionApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ D-603 крок 10: <c>POST /api/v1/cell-bindings/convert-legacy</c> на РЕАЛЬНОМУ HTTP і SQL Server — права (403 без
/// <c>Integration.Manage</c>, відмова рядка без гранта <c>Manage</c>), межі (422/404), пробний запуск з підсумком кожного
/// мапінгу (і нічого не пише), застосування (адресат мапінгу знято, прив'язки календарним місяцем, людське значення —
/// позначка PI, значення комірок і журнал комірок не змінено), повтор — нічого не пише.
/// </summary>
/// <remarks>
/// Мутаційні докази: у <c>FieldMapConversionStore.HumanCellsSql</c> прибрати умову походження — червоніє
/// «manualCells = 0 для комірки інтеграції»; у <c>ConvertLegacyMapsHandler</c> не ловити відмову гранта — червоніє
/// «writer: 200 з відмовами рядків».
/// </remarks>
[Collection("SqlServer")]
public sealed class CellSourceLegacyConversionApiTests(SqlServerFixture sql)
{
    private const string Password = "Legacy-To-Binding-2026!";
    private static readonly Uri Convert = new("/api/v1/cell-bindings/convert-legacy", UriKind.Relative);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    [Trait("Requirement", "ФВ-12.10")]
    public async Task Пробний_запуск_застосування_повтор_і_права()
    {
        await using var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var none = await SignedInAsync(app, ["System.ViewHealth"], null, null);
        using var viewer = await SignedInAsync(app, ["Integration.View"], stand.ProjectId, GrantLevel.Manage);
        using var writer = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Write);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);
        var cellAudit = await ScalarAsync($"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {stand.DocumentId}");

        // ── Без права — 403 (і пробний запуск теж) ──
        Assert.Equal(HttpStatusCode.Forbidden, (await none.PostAsJsonAsync(Convert, Entity(stand, dryRun: true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Convert, Entity(stand, dryRun: true))).StatusCode);

        // ── Межі: рівно одні (422), відсутні — 404 ──
        await ExpectAsync(manager, new { sourceEntityId = stand.EntityId, tableDefId = stand.TableDefId, dryRun = true }, 422, "err.ECR-REQ-0422.legacyConversionScope");
        await ExpectAsync(manager, new { dryRun = true }, 422, "err.ECR-REQ-0422.legacyConversionScope");
        await ExpectAsync(manager, new { tableDefId = 999_999_999, dryRun = true }, 404, "err.ECR-INT-0405.table");
        await ExpectAsync(manager, new { templateVersionId = 999_999_999, dryRun = true }, 404, "err.ECR-INT-0405.templateVersion");
        await ExpectAsync(manager, new { sourceEntityId = 999_999_999, dryRun = true }, 404, "err.ECR-INT-0404.sourceEntity");

        // ── Пробний запуск: підсумок кожного мапінгу; людське значення R2:M2 — 1 ручна комірка, значення інтеграції R1:M1 — 0 ──
        var dry = await OkAsync(app, manager, Entity(stand, dryRun: true));
        Assert.True(dry.GetProperty("dryRun").GetBoolean());
        var rows = Rows(dry);
        Assert.Equal(
            new (int, bool, string, int)[]
            {
                (stand.MapM1, true, "", 0),
                (stand.MapM2, true, "", 1),
                (stand.MapPlain, false, "err.ECR-INT-0422.bindingNotMonthColumn", 0),
            }.OrderBy(r => r.Item1),
            rows.Select(r => (r.Id, r.Ok, r.Key, r.Manual)).OrderBy(r => r.Id));
        Assert.Equal(2, dry.GetProperty("convertible").GetInt32());
        Assert.Equal(1, dry.GetProperty("manualCellsKept").GetInt32());
        await AssertUntouchedAsync(stand, cellAudit, bindings: 0);

        // ── Без гранта Manage на проєкт таблиці — 200, але кожен рядок відмовлено, нічого не записано ──
        var denied = await OkAsync(app, writer, Entity(stand, dryRun: false));
        Assert.Equal(0, denied.GetProperty("converted").GetInt32());
        Assert.All(Rows(denied), r => Assert.Equal("err.ECR-AUTH-0403.noProjectManageGrant", r.Key));
        await AssertUntouchedAsync(stand, cellAudit, bindings: 0);

        // ── Застосування ──
        var applied = await OkAsync(app, manager, Entity(stand, dryRun: false));
        Assert.False(applied.GetProperty("dryRun").GetBoolean());
        Assert.Equal(2, applied.GetProperty("converted").GetInt32());
        Assert.Equal(1, applied.GetProperty("manualCellsKept").GetInt32());

        // Адресат знято (мапінг лишився якорем збору), прив'язки — календарний місяць, та сама згортка, той самий якір.
        Assert.Equal(0, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id IN ({stand.MapM1}, {stand.MapM2}) AND (TargetRowKey IS NOT NULL OR TransformCode IS NOT NULL)"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {stand.MapPlain} AND TargetRowKey IS NOT NULL"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {stand.MapM1} AND ColumnDefId = {stand.M1} AND RowKey = N'{stand.Row1}' AND Aggregation = {(int)AggregationKind.Sum} AND WindowKind = 0 AND IsActive = 1 AND AllowManualOverride = 1"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {stand.MapM2} AND ColumnDefId = {stand.M2} AND RowKey = N'{stand.Row2}' AND Aggregation = {(int)AggregationKind.Avg} AND IsStep = 1 AND WindowKind = 0"));

        // Людське значення — позначка PI своєї прив'язки; значення комірок і журнал комірок не змінено.
        var m2Binding = Rows(applied).Single(r => r.Id == stand.MapM2).BindingId;
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.CellFormulaOverride WHERE TableRowId = {stand.Row2Id} AND ColumnDefId = {stand.M2} AND SourceKind = 1 AND BindingId = {m2Binding}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM doc.CellFormulaOverride WHERE TableRowId = {stand.Row1Id}"));
        Assert.Equal(744m, await DecimalAsync(stand.Row1Id, stand.M1));
        Assert.Equal(5m, await DecimalAsync(stand.Row2Id, stand.M2));
        Assert.Equal(cellAudit, await ScalarAsync($"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {stand.DocumentId}"));
        Assert.Equal(2, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'ext.EntityFieldMap' AND Operation = N'ConvertFieldMapToCellBinding' AND EntityId IN ({stand.MapM1}, {stand.MapM2})"));

        // ── Повтор: переведене не повертається, відмовлене — лишається відмовленим; нічого не записано ──
        var again = await OkAsync(app, manager, Entity(stand, dryRun: false));
        Assert.Equal(0, again.GetProperty("converted").GetInt32());
        Assert.Equal(stand.MapPlain, Assert.Single(Rows(again)).Id);
        Assert.Equal(2, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM doc.CellFormulaOverride WHERE TableRowId IN ({stand.Row1Id}, {stand.Row2Id})"));

        // Межі таблиці й версії бачать той самий залишок — відмовлений мапінг.
        var byTable = await OkAsync(app, manager, new { tableDefId = stand.TableDefId, dryRun = true });
        Assert.Equal(stand.MapPlain, Assert.Single(Rows(byTable)).Id);
        var byVersion = await OkAsync(app, manager, new { templateVersionId = stand.TemplateVersionId, dryRun = true });
        Assert.Equal(stand.MapPlain, Assert.Single(Rows(byVersion)).Id);
    }

    /// <summary>
    /// A cell filled by a mapping that has already brought numbers: the mapping can be neither bound over nor deleted, and a pause does not free
    /// the cell. The refusal names the way that works, and that way is walked here to its end.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    [Trait("Requirement", "ФВ-12.10")]
    public async Task The_refusal_to_bind_a_cell_of_a_mapping_with_data_names_the_way_that_works()
    {
        await using var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);
        await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 1 WHERE Id = {stand.EntityId}");
        try
        {
            await CollectedPointAsync(stand);
            var body = new
            {
                rowKey = stand.Row1,
                columnDefIds = new[] { stand.M1 },
                sourceEntityId = stand.EntityId,
                sourceField = $"Another_{Guid.NewGuid():N}",
                aggregation = "Sum",
                isStep = false,
                window = (object?)null,
                dryRun = false,
            };
            var bindings = new Uri("/api/v1/cell-bindings", UriKind.Relative);
            var map = new Uri($"/api/v1/entity-field-maps/{stand.MapM1}", UriKind.Relative);
            var pause = new Uri($"/api/v1/entity-field-maps/{stand.MapM1}/pause", UriKind.Relative);

            // Neither deleting nor pausing the mapping leads to the binding.
            using var deleted = await manager.DeleteAsync(map);
            Assert.Equal("err.ECR-INT-0409.mappingHasCollectedData", await KeyOfAsync(deleted));
            using var paused = await manager.PostAsync(pause, content: null);
            Assert.True(paused.IsSuccessStatusCode, $"{paused.StatusCode}: {app.ErrorsText}");
            using var refused = await manager.PostAsJsonAsync(bindings, body);
            var key = await KeyOfAsync(refused);
            Assert.Equal("err.ECR-INT-0409.bindingTargetHasLegacyMap", key);

            // The person reads what does: convert the mapping, then remove the binding made of it.
            Assert.Contains("convert it to a binding and remove the binding", await TextAsync(key, "en"), StringComparison.Ordinal);
            Assert.Contains("переведите его на привязку и удалите привязку", await TextAsync(key, "ru"), StringComparison.Ordinal);
            Assert.Contains("байланысқа ауыстырып, байланысты жойыңыз", await TextAsync(key, "kz"), StringComparison.Ordinal);

            // And that way ends with the cell bound to the other field.
            var converted = await OkAsync(
                app, manager, new { sourceEntityId = stand.EntityId, dryRun = false, fieldMapIds = new[] { stand.MapM1 } });
            var binding = Assert.Single(Rows(converted)).BindingId;
            Assert.NotNull(binding);
            using var removed = await manager.DeleteAsync(new Uri($"/api/v1/cell-bindings/{binding}", UriKind.Relative));
            Assert.True(removed.IsSuccessStatusCode, $"{removed.StatusCode}: {app.ErrorsText}");
            using var bound = await manager.PostAsJsonAsync(bindings, body);
            Assert.True(bound.IsSuccessStatusCode, $"{bound.StatusCode}: {await bound.Content.ReadAsStringAsync()}");
        }
        finally
        {
            await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 0 WHERE Id = {stand.EntityId}");
        }
    }

    // ── запити ────────────────────────────────────────────────────────────────

    private static object Entity(Stand stand, bool dryRun) => new { sourceEntityId = stand.EntityId, dryRun };

    private static List<(int Id, bool Ok, string Key, int Manual, int? BindingId)> Rows(JsonElement result)
        => [.. result.GetProperty("rows").EnumerateArray().Select(r => (
            r.GetProperty("fieldMapId").GetInt32(),
            r.GetProperty("ok").GetBoolean(),
            r.GetProperty("messageKey").ValueKind == JsonValueKind.String ? r.GetProperty("messageKey").GetString()! : "",
            r.GetProperty("manualCells").GetInt32(),
            r.GetProperty("bindingId").ValueKind == JsonValueKind.Number ? r.GetProperty("bindingId").GetInt32() : (int?)null))];

    private static async Task<string> KeyOfAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("messageKey").GetString()!;
    }

    /// <summary>One collected point of the field that the mapping of the cell R1:M1 reads.</summary>
    private async Task CollectedPointAsync(Stand stand)
    {
        var at = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        await using var db = NewDb();
        var run = new Ecr.Domain.Entities.Integration.CollectionRun(
            stand.EntityId, at, at.AddDays(1), isCatchUp: false, triggeredByUserId: null, at);
        db.CollectionRuns.Add(run);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ext.RawDataPoint (SourceEntityId, SourcePath, [Timestamp], ValueNumeric, ValueString, UnitId, Quality, RetrievedAt, CollectionRunId)
            SELECT SourceEntityId, SourceField, '2026-01-15', 650, NULL, NULL, N'Good', '2026-01-15', {run.Id}
              FROM ext.EntityFieldMap WHERE Id = {stand.MapM1};
            """);
    }

    private async Task<string> TextAsync(string key, string language)
    {
        await using var db = NewDb();
        return await db.Database
            .SqlQuery<string>($"SELECT Value FROM sys_ecr.UiString WHERE [Key] = {key} AND LanguageCode = {language}")
            .SingleAsync();
    }

    private static async Task<JsonElement> OkAsync(EcrApiFactory app, HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync(Convert, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task ExpectAsync(HttpClient client, object body, int status, string messageKey)
    {
        var response = await client.PostAsJsonAsync(Convert, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{messageKey}: очікувався {status}, прийшло {(int)response.StatusCode}: {text}");
        Assert.Equal(messageKey, JsonDocument.Parse(text).RootElement.GetProperty("messageKey").GetString());
    }

    private async Task AssertUntouchedAsync(Stand stand, int cellAudit, int bindings)
    {
        Assert.Equal(bindings, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));
        Assert.Equal(3, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId} AND TargetRowKey IS NOT NULL"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM doc.CellFormulaOverride WHERE TableRowId IN ({stand.Row1Id}, {stand.Row2Id})"));
        Assert.Equal(cellAudit, await ScalarAsync($"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {stand.DocumentId}"));
    }

    // ── стенд ────────────────────────────────────────────────────────────────

    private sealed record Stand(
        int ProjectId,
        int TemplateVersionId,
        int TableDefId,
        long DocumentId,
        int EntityId,
        int M1,
        int M2,
        string Row1,
        string Row2,
        long Row1Id,
        long Row2Id,
        int MapM1,
        int MapM2,
        int MapPlain,
        Func<ValueTask> Cleanup) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Cleanup();
    }

    /// <summary>
    /// Таблиця з M1..M12 і двома рядками; три legacy-мапінги однієї сутності: R1:M1 (Sum), R2:M2 (Avg, Step),
    /// R1:C2 (не місячна — відмова). Згортку поза переліком база не приймає (<c>CK_EFM_Transform</c>) — її відмову
    /// перевіряє <c>ConvertLegacyMapsHandlerTests</c>. Комірки: R1:M1 = 744 від інтеграції, R2:M2 = 5 від людини.
    /// </summary>
    private async Task<Stand> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: 2, monthColumns: 12);

        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.TableInstanceId == doc.TableInstanceId)
            .OrderBy(r => r.Ordinal)
            .Select(r => new { r.Id, r.RowKeyValue })
            .ToListAsync();

        var source = new DataSource(
            EcrCode.Create($"LGSRC{tag}"), Name("D-603 step 10"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"LgTag{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        EntityFieldMap Legacy(string field, int column, string rowKey, AggregationKind aggregation, bool step = false)
        {
            var map = EntityFieldMap.ToColumn(entity.Id, $"{field}_{tag}", column);
            map.SetMaterialization(rowKey, aggregation);
            map.SetStep(step);

            db.EntityFieldMaps.Add(map);
            return map;
        }

        var (m1, m2) = (doc.MonthColumnDefIds[0], doc.MonthColumnDefIds[1]);
        var mapM1 = Legacy("Jan", m1, rows[0].RowKeyValue, AggregationKind.Sum);
        var mapM2 = Legacy("Feb", m2, rows[1].RowKeyValue, AggregationKind.Avg, step: true);
        var mapPlain = Legacy("Plain", doc.ColumnDefIds[1], rows[0].RowKeyValue, AggregationKind.Sum);
        await db.SaveChangesAsync();

        var userId = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({doc.PeriodKey.Value}, {rows[0].Id}, {m1}, {doc.TableDefId}, 744, 0, 0),
                   ({doc.PeriodKey.Value}, {rows[1].Id}, {m2}, {doc.TableDefId}, 5, 0, 0);
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES (SYSUTCDATETIME(), {doc.PeriodKey.Value}, {doc.DocumentId}, {rows[0].Id}, {rows[0].RowKeyValue}, {m1}, NULL, N'744', {userId}, {CellChangeOrigins.Integration}, 0),
                   (DATEADD(SECOND, -10, SYSUTCDATETIME()), {doc.PeriodKey.Value}, {doc.DocumentId}, {rows[1].Id}, {rows[1].RowKeyValue}, {m2}, NULL, N'7', {userId}, {CellChangeOrigins.Integration}, 0),
                   (SYSUTCDATETIME(), {doc.PeriodKey.Value}, {doc.DocumentId}, {rows[1].Id}, {rows[1].RowKeyValue}, {m2}, N'7', N'5', {userId}, {CellChangeOrigins.UserEdit}, 0);
            """);

        return new Stand(
            doc.ProjectId,
            doc.TemplateVersionId,
            doc.TableDefId,
            doc.DocumentId,
            entity.Id,
            m1,
            m2,
            rows[0].RowKeyValue,
            rows[1].RowKeyValue,
            rows[0].Id,
            rows[1].Id,
            mapM1.Id,
            mapM2.Id,
            mapPlain.Id,
            async () =>
            {
                // База спільна: позначки, прив'язки й мапінги стенда прибрати, сутність і джерело — вимкнені.
                await ExecuteAsync($"DELETE FROM doc.CellFormulaOverride WHERE TableRowId IN ({rows[0].Id}, {rows[1].Id})");
                await ExecuteAsync($"DELETE FROM ext.CellSourceBinding WHERE TableDefId = {doc.TableDefId}");
                await ExecuteAsync($"DELETE FROM ext.EntityFieldMap WHERE SourceEntityId = {entity.Id}");
                await ExecuteAsync($"UPDATE ext.DataSource SET IsActive = 0 WHERE Id = {source.Id}");
            });
    }

    /// <summary>Користувач із заданими функціональними правами і, якщо задано, грантом на проєкт.</summary>
    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, string[] permissions, int? projectId, GrantLevel? level)
    {
        var client = app.CreateClient();
        var name = $"lgc_{Guid.NewGuid():N}"[..20];

        await using (var db = NewDb())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Name("D-603 legacy conversion test"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync();

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            if (projectId is { } project && level is { } grant)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, project, grant));
            }

            await db.SaveChangesAsync();
        }

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }

    private async Task<decimal?> DecimalAsync(long rowId, int columnDefId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ValueNumeric FROM doc.CellValue WHERE TableRowId = {rowId} AND ColumnDefId = {columnDefId}";
        return await command.ExecuteScalarAsync() is decimal d ? d : null;
    }

    private async Task<int> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;

        return System.Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private EcrDbContext NewDb()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
