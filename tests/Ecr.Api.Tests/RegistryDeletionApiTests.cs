using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): <c>GET …/deletion-preview</c>, <c>POST …/archive</c>, <c>…/restore</c>, <c>…/purge</c>,
/// <c>GET /api/v1/registries/archived</c> — безпечне видалення довідника у два кроки, лише <c>Registry.Delete</c>.
/// </summary>
/// <remarks>
/// <para>
/// Наскрізно, справжнім HTTP: 403/404/409/422 дає <c>ExceptionHandlingMiddleware</c>, модульний тест їх не бачить.
/// Сусідній довідник має лишитися побайтно тим самим (JSON усіх його рядків, з історією темпоральних таблиць).
/// </para>
/// <para>
/// Мутаційні докази (локально, не в коміті): (1) <c>cfg.ColumnDef.LookupRegistryDefId</c> у <c>RegistryDeletionStore.Owned</c>
/// як «свій» — червоніє <see cref="Колонка_в_ЧЕРНЕТЦІ_шаблону_блокує_архів"/>; (2) скрипт не перевіряти
/// (<c>Names</c> → <c>null</c> для скриптів) — червоніє <see cref="Скрипт_методології_за_компільованим_кодом_блокує_а_HCL15_подібний_ні"/>;
/// (3) не додавати блокер <c>sourceKind</c> — червоніє <see cref="Синхронізований_ззовні_довідник_системний_409"/>;
/// (4) у <c>PurgeBlockerKey</c> прибрати «спершу архів» — червоніє <see cref="Повний_цикл_архів_повернення_архів_видалення_сусід_цілий"/>;
/// (5) у <c>PurgeAsync</c> не перевіряти блокери в транзакції (покладатися на архів) — червоніє
/// <see cref="Прив_язка_після_архіву_повторна_перевірка_в_транзакції_409"/>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class RegistryDeletionApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Reg-Delete-2026!";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Повний_цикл_архів_повернення_архів_видалення_сусід_цілий()
    {
        var target = await AddRegistryAsync("RD", entries: 2).ConfigureAwait(true);
        var other = await AddRegistryAsync("RO", entries: 2).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission, "Registry.View", "Registry.EditData").ConfigureAwait(true);
        var otherBefore = await SnapshotAsync(other.Id).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        // Перегляд: кількості з бази, блокерів немає; видалити — лише після архіву.
        var preview = await PreviewAsync(client, target.Code, app).ConfigureAwait(true);
        Assert.False(preview.GetProperty("isArchived").GetBoolean());
        var counts = preview.GetProperty("counts");
        Assert.Equal(2, counts.GetProperty("entries").GetInt64());
        Assert.Equal(2, counts.GetProperty("values").GetInt64());
        Assert.Equal(1, counts.GetProperty("fields").GetInt64());
        Assert.Empty(preview.GetProperty("blockers").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("archiveBlocker").ValueKind);
        Assert.Equal(RegistryDeletionHandler.NotArchivedKey, preview.GetProperty("purgeBlocker").GetString());

        // ⛔ Крок 2 без кроку 1 — 409, нічого не видалено.
        await AssertProblemAsync(
            await PurgeAsync(client, target.Code, target.Code, "cleanup").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.NotArchivedKey, app).ConfigureAwait(true);

        // Архів: зникає з переліку (пікери), але опис, записи й історія читаються; ручна правка записів — 409.
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "archive", "test registry").ConfigureAwait(true)).StatusCode);
        Assert.DoesNotContain(target.Code, await ListCodesAsync(client).ConfigureAwait(true));
        Assert.Contains(target.Code, await ArchivedCodesAsync(client).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri($"/api/v1/registries/{target.Code}/definition", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri($"/api/v1/registries/{target.Code}/history", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        var entries = await client.GetAsync(new Uri($"/api/v1/registries/{target.Code}/entries?asOf=2026-01-15", UriKind.Relative)).ConfigureAwait(true);
        var entriesBody = await entries.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(entries.StatusCode == HttpStatusCode.OK, $"{entries.StatusCode}: {entriesBody}");
        Assert.Equal(2, JsonDocument.Parse(entriesBody).RootElement.GetArrayLength());
        await AssertProblemAsync(
            await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{target.Code}/entries", UriKind.Relative),
                new { id = (long?)null, registryDefId = target.Id, code = "NEW1", display = new Dictionary<string, string> { ["en"] = "new" }, parentEntryId = (long?)null, values = new Dictionary<string, object?>() }).ConfigureAwait(true),
            HttpStatusCode.Conflict, "err.ECR-REG-0409.registryArchived", app).ConfigureAwait(true);

        // Повторний архів — 409; повернення — назад у перелік; знову архів.
        await AssertProblemAsync(
            await ActAsync(client, target.Code, "archive", "again").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.AlreadyArchivedKey, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "restore", "changed my mind").ConfigureAwait(true)).StatusCode);
        Assert.Contains(target.Code, await ListCodesAsync(client).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "archive", "test registry").ConfigureAwait(true)).StatusCode);

        // 422: код у іншому регістрі, порожня причина. Довідник цілий.
        await AssertProblemAsync(
            await PurgeAsync(client, target.Code, target.Code.ToLowerInvariant(), "cleanup").ConfigureAwait(true),
            HttpStatusCode.UnprocessableEntity, RegistryDeletionHandler.CodeMismatchKey, app).ConfigureAwait(true);
        await AssertProblemAsync(
            await PurgeAsync(client, target.Code, target.Code, "   ").ConfigureAwait(true),
            HttpStatusCode.UnprocessableEntity, RegistryDeletionHandler.ReasonRequiredKey, app).ConfigureAwait(true);

        var purge = await PurgeAsync(client, target.Code, target.Code, "test cl1 cleanup").ConfigureAwait(true);
        Assert.True(purge.StatusCode == HttpStatusCode.NoContent, $"{purge.StatusCode}: {await purge.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        await using var db = Context();
        Assert.False(await db.RegistryDefs.AnyAsync(d => d.Id == target.Id).ConfigureAwait(true));
        Assert.False(await db.RegistryEntries.AnyAsync(e => e.RegistryDefId == target.Id).ConfigureAwait(true));
        Assert.False(await db.RegistryFieldDefs.AnyAsync(f => f.RegistryDefId == target.Id).ConfigureAwait(true));
        Assert.False(await db.RegistryValues.AnyAsync(v => target.EntryIds.Contains(v.RegistryEntryId)).ConfigureAwait(true));
        Assert.Equal(otherBefore, await SnapshotAsync(other.Id).ConfigureAwait(true));

        var events = await db.Database
            .SqlQuery<string>($"SELECT EventType + N'|' + ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE ChangedByUserId = {user.Id} AND EventType LIKE N'Registry%' ORDER BY Id")
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(
            [RegistryDeletionHandler.ArchivedEventType, RegistryDeletionHandler.RestoredEventType, RegistryDeletionHandler.ArchivedEventType, RegistryDeletionHandler.DeletedEventType],
            events.Select(e => e[..e.IndexOf('|', StringComparison.Ordinal)]));
        var deleted = JsonDocument.Parse(events[^1][(events[^1].IndexOf('|', StringComparison.Ordinal) + 1)..]).RootElement;
        Assert.Equal(target.Code, deleted.GetProperty("code").GetString());
        Assert.Equal("test cl1 cleanup", deleted.GetProperty("reason").GetString());
        Assert.Equal(2, deleted.GetProperty("counts").GetProperty("Entries").GetInt64());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Колонка_в_ЧЕРНЕТЦІ_шаблону_блокує_архів()
    {
        var target = await AddRegistryAsync("RC", entries: 1).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1).ConfigureAwait(true);
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.ColumnDef SET DataType = 5, LookupRegistryDefId = {target.Id} WHERE Id = {document.ColumnDefIds[0]};
                UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {document.TemplateVersionId};
                """).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        var preview = await PreviewAsync(client, target.Code, app).ConfigureAwait(true);
        var blocker = Assert.Single(preview.GetProperty("blockers").EnumerateArray());
        Assert.Equal("templateColumn", blocker.GetProperty("kind").GetString());
        Assert.Equal("cfg.ColumnDef.LookupRegistryDefId", blocker.GetProperty("location").GetString());
        Assert.Equal(RegistryDeletionHandler.InUseKey, preview.GetProperty("archiveBlocker").GetString());

        await AssertProblemAsync(
            await ActAsync(client, target.Code, "archive", "unused?").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app).ConfigureAwait(true);
        await using var check = Context();
        Assert.True(await check.RegistryDefs.AnyAsync(d => d.Id == target.Id && d.IsActive).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Скрипт_методології_за_компільованим_кодом_блокує_а_HCL15_подібний_ні()
    {
        var used = await AddRegistryAsync("RS", entries: 1).ConfigureAwait(true);
        var lookalike = await AddRegistryAsync("RL", entries: 1).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);

        // ⚠ Чернетка (Draft) — ребер cfg.RegistryUse у неї немає: блокер дає лише компілятор. Другий скрипт називає
        // довідник, код якого МІСТИТЬ код lookalike (як HCL15 містить cl1), — це не посилання.
        await AddScriptAsync($"rows from T1;\nvar x = REGFIND(\"{used.Code}\", \"k\", row.A);").ConfigureAwait(true);
        await AddScriptAsync($"rows from T1;\nvar y = REGFIND(\"H{lookalike.Code}5\", \"k\", row.A);").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        var preview = await PreviewAsync(client, used.Code, app).ConfigureAwait(true);
        var blocker = Assert.Single(preview.GetProperty("blockers").EnumerateArray());
        Assert.Equal(RegistryDeletionHandler.ScriptKind, blocker.GetProperty("kind").GetString());
        await AssertProblemAsync(
            await ActAsync(client, used.Code, "archive", "x").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app).ConfigureAwait(true);

        Assert.Empty((await PreviewAsync(client, lookalike.Code, app).ConfigureAwait(true)).GetProperty("blockers").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, lookalike.Code, "archive", "x").ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Синхронізований_ззовні_довідник_системний_409()
    {
        var target = await AddRegistryAsync("RX", entries: 1, sourceKind: RegistrySourceKind.External).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        var preview = await PreviewAsync(client, target.Code, app).ConfigureAwait(true);
        Assert.Equal(RegistryDeletionHandler.SystemKey, preview.GetProperty("archiveBlocker").GetString());
        Assert.Equal(RegistryDeletionHandler.SystemKey, preview.GetProperty("purgeBlocker").GetString());
        await AssertProblemAsync(
            await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.SystemKey, app).ConfigureAwait(true);
    }

    /// <summary>
    /// ✎ no-hardcode-templates PR6: захист — ДАНІ довідника (системна роль або політика Protected), не перелік кодів у коді.
    /// </summary>
    /// <remarks>Мутація: сховище не читає <c>SystemRole</c>/<c>DeletionPolicy</c> — обидва випадки червоні.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Довідник_із_системною_роллю_чи_політикою_Protected_системний_409(bool byRole)
    {
        var target = await AddRegistryAsync(byRole ? "RR" : "RP", entries: 1).ConfigureAwait(true);
        var role = "test.role." + target.Id.ToString(CultureInfo.InvariantCulture);
        await using (var db = Context())
        {
            await (byRole
                ? db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET SystemRole = {role} WHERE Id = {target.Id}")
                : db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DeletionPolicy = 1 WHERE Id = {target.Id}")).ConfigureAwait(true);
        }

        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        var preview = await PreviewAsync(client, target.Code, app).ConfigureAwait(true);
        Assert.Equal(RegistryDeletionHandler.SystemKey, preview.GetProperty("archiveBlocker").GetString());
        await AssertProblemAsync(
            await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.SystemKey, app).ConfigureAwait(true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прив_язка_після_архіву_повторна_перевірка_в_транзакції_409()
    {
        var target = await AddRegistryAsync("RT", entries: 1).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true)).StatusCode);

        // Прив'язка, що проскочила між архівом і видаленням (одночасний запис колонки шаблону).
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1).ConfigureAwait(true);
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET DataType = 5, LookupRegistryDefId = {target.Id} WHERE Id = {document.ColumnDefIds[0]}").ConfigureAwait(true);
        }

        await AssertProblemAsync(
            await PurgeAsync(client, target.Code, target.Code, "x").ConfigureAwait(true),
            HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app).ConfigureAwait(true);
        await using var check = Context();
        Assert.True(await check.RegistryDefs.AnyAsync(d => d.Id == target.Id).ConfigureAwait(true));
        Assert.True(await check.RegistryEntries.AnyAsync(e => e.RegistryDefId == target.Id).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_права_Registry_Delete_403_навіть_з_EditDefinition()
    {
        var target = await AddRegistryAsync("RN", entries: 1).ConfigureAwait(true);
        var user = await AddUserAsync("Registry.EditDefinition", "Registry.View").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri($"/api/v1/registries/{target.Code}/deletion-preview", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PurgeAsync(client, target.Code, target.Code, "x").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/api/v1/registries/archived", UriKind.Relative)).ConfigureAwait(true)).StatusCode);

        await using var check = Context();
        Assert.True(await check.RegistryDefs.AnyAsync(d => d.Id == target.Id && d.IsActive).ConfigureAwait(true));
    }

    /// <summary>
    /// ✎ 29.11 (P-1129-REGDEL, «без боргів»): прив'язка Lookup-колонки, що прочитала довідник активним, але пише під час
    /// його видалення, не лишає колонки на видаленому довіднику.
    /// </summary>
    /// <remarks>
    /// Детерміновано, без пауз: тест сам грає транзакцію видалення — тримає той самий замок застосунку (<c>Exclusive</c>),
    /// чекає, доки запит прив'язки СТАНЕ в чергу на цей замок (<c>sys.dm_tran_locks</c>, <c>WAIT</c>), видаляє довідник і
    /// комітить. Прив'язка перечитує довідник під замком → 422, висячого <c>LookupRegistryDefId</c> немає.
    /// Мутація: прибрати <c>EnterBindAsync</c> (замок і повторну перевірку) — прив'язка проходить, поки «видалення» тримає
    /// замок (200), і після коміту лишається колонка на неіснуючий довідник — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прив_язка_колонки_під_час_видалення_довідника_чекає_замка_і_дає_422()
    {
        var target = await AddRegistryAsync("RB", entries: 0).ConfigureAwait(true);
        var user = await AddUserAsync("Template.Edit", "Template.View", "Registry.View").ConfigureAwait(true);
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1).ConfigureAwait(true);
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {document.TemplateVersionId}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

        await using var purge = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await purge.OpenAsync().ConfigureAwait(true);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await purge.BeginTransactionAsync().ConfigureAwait(true);
        await ExecAsync(purge, tx, """
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource = N'ecr.registry-deletion', @LockMode = N'Exclusive', @LockOwner = N'Transaction';
            IF @r < 0 THROW 51000, N'lock', 1;
            """).ConfigureAwait(true);

        var bind = client.PutAsJsonAsync(
            new Uri($"/api/v1/template-versions/{document.TemplateVersionId}/tables/{document.TableDefId}/columns/LKP_RB", UriKind.Relative),
            new
            {
                headerL10n = new Dictionary<string, string> { ["en"] = "Lookup" },
                dataType = "Lookup",
                isRequired = false,
                isReadOnly = false,
                isHidden = false,
                lookupRegistryDefId = target.Id,
            });

        // ⚠ Подія, а не пауза: або прив'язка вже стала в чергу на замок, або (без замка) вже завершилась.
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!bind.IsCompleted && await WaitingOnLockAsync().ConfigureAwait(true) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, $"прив'язка не дійшла до замка: {app.ErrorsText}");
            await Task.WhenAny(bind, Task.Delay(50)).ConfigureAwait(true);
        }

        await ExecAsync(purge, tx, $"""
            DELETE FROM cfg.RegistryFieldDef WHERE RegistryDefId = {target.Id.ToString(CultureInfo.InvariantCulture)};
            DELETE FROM cfg.RegistryDef WHERE Id = {target.Id.ToString(CultureInfo.InvariantCulture)};
            """).ConfigureAwait(true);
        await tx.CommitAsync().ConfigureAwait(true);

        var response = await bind.ConfigureAwait(true);
        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "err.ECR-TMPL-0422.lookupRegistryUnknown", app).ConfigureAwait(true);

        await using var check = Context();
        Assert.False(await check.RegistryDefs.AnyAsync(d => d.Id == target.Id).ConfigureAwait(true));
        Assert.False(
            await check.ColumnDefs.AnyAsync(c => c.LookupRegistryDefId == target.Id).ConfigureAwait(true),
            "висяча колонка на видалений довідник");

        async Task<int> WaitingOnLockAsync()
        {
            await using var probe = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
            await probe.OpenAsync().ConfigureAwait(false);
            await using var command = probe.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*) FROM sys.dm_tran_locks
                 WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT'
                   AND resource_database_id = DB_ID() AND resource_description LIKE N'%ecr.registry%'
                """;
            return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
        }
    }

    /// <summary>
    /// ✎ 29.11 (AC-4, P-1129-REGDEL-ROLE): вбудована роль <c>RegistryDeleter</c> — рівно <c>Registry.Delete</c> і
    /// <c>Registry.View</c>; її носій (без SystemAdministrator) архівує й видаляє, носій <c>TemplateAdministrator</c> — 403.
    /// </summary>
    /// <remarks>
    /// ⚠ Пари прав ролі спершу знімаються й сід проганяється заново: MERGE … WHEN NOT MATCHED не прибирає пару, яку сід
    /// перестав видавати, тож без цього тест перевіряв би стару базу, а не сід. Мутації (локально): у
    /// <c>00-prelude.sql</c>, секція <c>REG:delete-role</c>, (a) лишити лише <c>Registry.View</c>; (b) додати
    /// <c>Registry.EditDefinition</c> — червоніє цей тест.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Вбудована_роль_RegistryDeleter_архівує_й_видаляє_а_TemplateAdministrator_403()
    {
        var target = await AddRegistryAsync("RR", entries: 1).ConfigureAwait(true);
        var deleter = await AddUserWithBuiltInRoleAsync("RegistryDeleter").ConfigureAwait(true);
        var templateAdmin = await AddUserWithBuiltInRoleAsync("TemplateAdministrator").ConfigureAwait(true);

        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE rp FROM sec.RolePermission AS rp
                  JOIN sec.Role AS r ON r.Id = rp.RoleId AND r.IsBuiltIn = 1
                 WHERE r.Code = N'RegistryDeleter'
                """).ConfigureAwait(true);
            db.Database.SetCommandTimeout(300);
            await new SeedRunner(db).RunAsync(CancellationToken.None).ConfigureAwait(true);

            var rights = await db.Database.SqlQuery<string>($"""
                SELECT rp.PermissionCode AS Value FROM sec.RolePermission AS rp
                  JOIN sec.Role AS r ON r.Id = rp.RoleId AND r.IsBuiltIn = 1
                 WHERE r.Code = N'RegistryDeleter' ORDER BY rp.PermissionCode
                """).ToListAsync().ConfigureAwait(true);
            Assert.Equal(["Registry.Delete", "Registry.View"], rights);
        }

        using var app = new EcrApiFactory(sql);
        using (var other = await SignedInAsync(app, templateAdmin).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(new Uri($"/api/v1/registries/{target.Code}/deletion-preview", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await ActAsync(other, target.Code, "archive", "x").ConfigureAwait(true)).StatusCode);
        }

        using var client = await SignedInAsync(app, deleter).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri($"/api/v1/registries/{target.Code}/deletion-preview", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "archive", "role test").ConfigureAwait(true)).StatusCode);
        var purge = await PurgeAsync(client, target.Code, target.Code, "role test").ConfigureAwait(true);
        Assert.True(purge.StatusCode == HttpStatusCode.NoContent, $"{purge.StatusCode}: {await purge.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        await using var check = Context();
        Assert.False(await check.RegistryDefs.AnyAsync(d => d.Id == target.Id).ConfigureAwait(true));
    }

    private async Task<string> AddUserWithBuiltInRoleAsync(string roleCode)
    {
        await using var db = Context();
        var userName = $"regrole_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var roleId = await db.Roles.Where(r => r.Code == roleCode && r.IsBuiltIn).Select(r => r.Id).SingleAsync().ConfigureAwait(false);
        db.RoleAssignments.Add(new RoleAssignment(roleId, user.Id, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    /// <summary>
    /// ✎ 29.11 (R3 №1): поле-посилання ІНШОГО довідника (<c>RefRegistryDefId</c>, без зовнішнього ключа) — публікація
    /// опису, що прочитала ціль активною, але пише під час її видалення, не лишає висячого посилання.
    /// </summary>
    /// <remarks>
    /// Детерміновано, як <see cref="Прив_язка_колонки_під_час_видалення_довідника_чекає_замка_і_дає_422"/>.
    /// Мутація: у <c>SaveRegistryDefinitionHandler</c> не брати <c>IRegistryBindingLock</c> — публікація проходить (200),
    /// а після коміту «видалення» лишається поле на неіснуючий довідник — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Поле_посилання_довідника_під_час_видалення_цілі_чекає_замка_і_дає_422()
    {
        var target = await AddRegistryAsync("RF", entries: 0).ConfigureAwait(true);
        var (owner, keyFieldId) = await AddKeyedOwnerAsync("RW").ConfigureAwait(true);
        var user = await AddUserAsync("Registry.View", "Registry.EditDefinition", "Registry.Publish").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);
        var url = new Uri($"/api/v1/registries/{owner.Code}/definition", UriKind.Relative);
        var version = await RegistryDefinitionHttpExtensions.ReadVersionAsync(client, url).ConfigureAwait(true);

        await using var purge = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await purge.OpenAsync().ConfigureAwait(true);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await purge.BeginTransactionAsync().ConfigureAwait(true);
        await ExecAsync(purge, tx, """
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource = N'ecr.registry-deletion', @LockMode = N'Exclusive', @LockOwner = N'Transaction';
            IF @r < 0 THROW 51000, N'lock', 1;
            """).ConfigureAwait(true);

        var publish = client.PutDefinitionAsync(url, WithReference(keyFieldId, target.Id, "race test"), version);

        // ⚠ Подія, а не пауза: або публікація стала в чергу на замок, або (без замка) вже завершилась.
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!publish.IsCompleted && await WaitingOnDeletionLockAsync().ConfigureAwait(true) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, $"публікація не дійшла до замка: {app.ErrorsText}");
            await Task.WhenAny(publish, Task.Delay(50)).ConfigureAwait(true);
        }

        await ExecAsync(purge, tx, $"""
            DELETE FROM cfg.RegistryFieldDef WHERE RegistryDefId = {target.Id.ToString(CultureInfo.InvariantCulture)};
            DELETE FROM cfg.RegistryDef WHERE Id = {target.Id.ToString(CultureInfo.InvariantCulture)};
            """).ConfigureAwait(true);
        await tx.CommitAsync().ConfigureAwait(true);

        await AssertProblemAsync(await publish.ConfigureAwait(true), HttpStatusCode.UnprocessableEntity, "err.ECR-REG-0422.lookupTargetUnknown", app).ConfigureAwait(true);

        await using var check = Context();
        Assert.False(
            await check.RegistryFieldDefs.AnyAsync(f => f.RefRegistryDefId == target.Id).ConfigureAwait(true),
            "висяче поле-посилання на видалений довідник");
    }

    /// <summary>R3 №1: нове поле-посилання на АРХІВОВАНИЙ довідник — 422 (нова прив'язка до архіву відмовляє).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Поле_посилання_на_архівований_довідник_422()
    {
        var target = await AddRegistryAsync("RA", entries: 0).ConfigureAwait(true);
        var (owner, keyFieldId) = await AddKeyedOwnerAsync("RV").ConfigureAwait(true);
        var user = await AddUserAsync("Registry.View", "Registry.EditDefinition", "Registry.Publish").ConfigureAwait(true);
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET IsActive = 0 WHERE Id = {target.Id}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);
        var response = await client.PutDefinitionAsync(
            new Uri($"/api/v1/registries/{owner.Code}/definition", UriKind.Relative),
            WithReference(keyFieldId, target.Id, "archived target")).ConfigureAwait(true);

        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "err.ECR-REG-0422.lookupTargetUnknown", app).ConfigureAwait(true);
    }

    /// <summary>
    /// ✎ 29.11 (R3 №2): сторож каталогу — кожен стовпець, що посилається на довідник (FK або ім'я <c>*RegistryDefId</c> /
    /// <c>*EntryId</c>), відомий і класифікований. Новий стовпець червонить тест: перевір, чи він «свій»
    /// (<c>RegistryDeletionStore.Owned</c>), який у нього вид блокера (<c>KindOf</c>), і додай його сюди.
    /// </summary>
    /// <remarks>Мутація: повернути шаблон імені <c>%RegistryEntryId</c> замість <c>%EntryId</c> — зникають
    /// <c>SubstanceEntryId</c> розрахунків і архіву, тест червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Каталог_стовпців_посилань_збігається_з_переліком()
    {
        string[] expected =
        [
            "arc.CalculationResult.SubstanceEntryId", "arc.CalculationStep.SubstanceEntryId", "arc.CellPermitPart.RegistryEntryId", "arc.CellPermitPart.SubstanceEntryId",
            "arc.CellValue.ValueRegistryEntryId", "calc.CalculationResult.SubstanceEntryId", "calc.CalculationStep.SubstanceEntryId",
            "calc.MethodologyConstant.SubstanceEntryId", "calc.MethodologySubstance.SubstanceEntryId", "cfg.ColumnDef.LookupRegistryDefId",
            // ✎ NH03 (14.12): реєстр R, з якого DOCVALUE бере таблицю джерела; не «свій» — блокер (foreignKey), як і текст методології
            "cfg.FormulaDependency.SourceRegistryDefId",
            "cfg.HeaderFieldDef.LookupRegistryDefId", "cfg.PermitFieldMeta.ListRegistryDefId",
            "cfg.PermitFieldMeta.RegistryFieldDefId", "cfg.PermitGroup.RegistryDefId", "cfg.PermitTypeDef.HeaderRegistryDefId",
            "cfg.PermitTypeTable.RegistryDefId", "cfg.RegistryDefinitionDraft.RegistryDefId", "cfg.RegistryFieldDef.LevelId",
            "cfg.RegistryFieldDef.RefRegistryDefId", "cfg.RegistryFieldDef.RegistryDefId", "cfg.RegistryImportProfile.RegistryDefId",
            "cfg.RegistryKeyDef.RegistryDefId", "cfg.RegistryKeyField.RegistryFieldDefId", "cfg.RegistryKeyField.RegistryKeyDefId",
            "cfg.RegistryLevelDef.RegistryDefId", "cfg.RegistryRuleDef.RegistryDefId", "cfg.RegistryUse.RegistryDefId",
            "dic.RegistryEntry.LevelId", "dic.RegistryEntry.ParentEntryId", "dic.RegistryEntry.RegistryDefId",
            "dic.RegistryEntryKey.RegistryEntryId", "dic.RegistryEntryKey.RegistryKeyDefId", "dic.RegistryEntryLink.LeftEntryId",
            "dic.RegistryEntryLink.RightEntryId", "dic.RegistryExternalKey.RegistryEntryId", "dic.RegistryValue.RegistryEntryId",
            "dic.RegistryValue.RegistryFieldDefId", "dic.RegistryValue.ValueRefEntryId", "doc.CellPermitPart.RegistryEntryId", "doc.CellPermitPart.SubstanceEntryId",
            "doc.CellValue.ValueRegistryEntryId", "doc.DocumentHeaderValue.ValueRegistryEntryId", "doc.PermitSegment.RegistryEntryId",
            "ext.EntityFieldMap.TargetRegistryFieldDefId", "ext.SourceEntity.RegistryDefId", "ext.SourceEventValueMap.RegistryEntryId",
            "gas.CompositionValue.ComponentEntryId", // E05: not its own, so it blocks
        ];

        await using var db = Context();
#pragma warning disable EF1002 // ⚠ Константа сховища, без вводу.
        var actual = await db.Database
            .SqlQueryRaw<string>($"SELECT DISTINCT q.[Schema] + N'.' + q.[Table] + N'.' + q.[Column] AS Value FROM ({RegistryDeletionStore.ReferenceColumnsSql}) AS q")
            .ToListAsync().ConfigureAwait(true);
#pragma warning restore EF1002

        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// ✎ 29.11 (R3 №3): код довідника в налаштуванні системи чи зовнішніх налаштуваннях проєкту — блокер
    /// (<c>expression</c>), архів 409.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Код_у_налаштуванні_системи_й_проєкту_блокує_архів()
    {
        var target = await AddRegistryAsync("RZ", entries: 0).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1).ConfigureAwait(true);
        var key = $"RegDelTest.{target.Code}";
        var settings = $$"""{"regionRegistry":"{{target.Code}}"}""";
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO sys_ecr.SystemSetting ([Key], [Value], ModifiedAt) VALUES ({key}, {target.Code}, SYSUTCDATETIME());
                UPDATE doc.Project SET ExternalSettingsJson = {settings} WHERE Id = {document.ProjectId};
                """).ConfigureAwait(true);
        }

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);

            var blockers = (await PreviewAsync(client, target.Code, app).ConfigureAwait(true)).GetProperty("blockers")
                .EnumerateArray().Select(b => b.GetProperty("kind").GetString() + "|" + b.GetProperty("location").GetString()).ToList();
            Assert.Contains($"expression|sys_ecr.SystemSetting {key}", blockers);
            Assert.Contains(blockers, b => b.StartsWith("expression|project ", StringComparison.Ordinal) && b.EndsWith(" external settings", StringComparison.Ordinal));
            await AssertProblemAsync(
                await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true),
                HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app).ConfigureAwait(true);
        }
        finally
        {
            await using var db = Context();
            await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {key}").ConfigureAwait(true);
        }
    }

    /// <summary>Позитивний контроль для двох тестів вище: те саме тіло на АКТИВНУ ціль без гонки — 200 і поле збережено.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Поле_посилання_на_активний_довідник_200()
    {
        var target = await AddRegistryAsync("RP", entries: 0).ConfigureAwait(true);
        var (owner, keyFieldId) = await AddKeyedOwnerAsync("RQ").ConfigureAwait(true);
        var user = await AddUserAsync("Registry.View", "Registry.EditDefinition", "Registry.Publish").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);
        var response = await client.PutDefinitionAsync(
            new Uri($"/api/v1/registries/{owner.Code}/definition", UriKind.Relative),
            WithReference(keyFieldId, target.Id, "active target")).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");

        await using var check = Context();
        Assert.True(await check.RegistryFieldDefs.AnyAsync(f => f.RegistryDefId == owner.Id && f.RefRegistryDefId == target.Id).ConfigureAwait(true));
    }

    /// <summary>
    /// ✎ R3 AC-6: остаточне видалення НЕ тримає жодного замка на таблицях <c>calc.*</c>/<c>arc.*</c> (раніше — HOLDLOCK на
    /// скані <c>SubstanceEntryId</c> без індексу: на live ескалація до табличного S-замка й зупинка запису розрахунків).
    /// </summary>
    /// <remarks>
    /// Детерміновано: тест тримає X-замок рядка гранту на довідник (<c>sec.ResourceGrant</c>), який видалення прибирає
    /// ПІСЛЯ всіх сканів; поки видалення чекає на цей рядок, його сесія показує в <c>sys.dm_tran_locks</c> усі взяті
    /// замки. Мутація: повернути <c>"calc"</c> у перелік схем під HOLDLOCK — на calc.* з'являються замки, червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Видалення_не_тримає_замків_на_таблицях_розрахунків()
    {
        var target = await AddRegistryAsync("RK", entries: 1).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);
        long grantId;
        await using (var db = Context())
        {
            var roleId = await db.RoleAssignments.Where(a => a.UserId == user.Id).Select(a => a.RoleId).FirstAsync().ConfigureAwait(true);
            grantId = (await db.Database.SqlQuery<long>($"""
                INSERT INTO sec.ResourceGrant (RoleId, ResourceKind, ResourceId, [Level], IsDeny)
                OUTPUT CAST(INSERTED.Id AS bigint) AS Value
                VALUES ({roleId}, 4, {target.Id}, 1, 0)
                """).ToListAsync().ConfigureAwait(true)).Single();
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true)).StatusCode);

        await using var holder = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await holder.OpenAsync().ConfigureAwait(true);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await holder.BeginTransactionAsync().ConfigureAwait(true);
        await ExecAsync(holder, tx, $"UPDATE sec.ResourceGrant SET [Level] = [Level] WHERE Id = {grantId.ToString(CultureInfo.InvariantCulture)}").ConfigureAwait(true);

        var purge = PurgeAsync(client, target.Code, target.Code, "lock test");

        int? purgeSession = null;
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (purgeSession is null)
        {
            Assert.False(purge.IsCompleted, "видалення завершилось, не дійшовши до рядка гранту");
            Assert.True(DateTime.UtcNow < deadline, $"видалення не дійшло до рядка гранту: {app.ErrorsText}");
            purgeSession = await WaitingSessionAsync().ConfigureAwait(true);
            if (purgeSession is null)
            {
                await Task.WhenAny(purge, Task.Delay(50)).ConfigureAwait(true);
            }
        }

        var calcLocks = await CalcLocksAsync(purgeSession.Value).ConfigureAwait(true);
        await tx.RollbackAsync().ConfigureAwait(true);

        var response = await purge.ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.True(calcLocks.Count == 0, "замки видалення на calc/arc: " + string.Join("; ", calcLocks));

        async Task<int?> WaitingSessionAsync()
        {
            await using var probe = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
            await probe.OpenAsync().ConfigureAwait(false);
            await using var command = probe.CreateCommand();
            command.CommandText = """
                SELECT TOP (1) l.request_session_id FROM sys.dm_tran_locks AS l
                  JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id
                 WHERE l.resource_database_id = DB_ID() AND l.request_status = N'WAIT'
                   AND p.object_id = OBJECT_ID(N'sec.ResourceGrant')
                """;
            var value = await command.ExecuteScalarAsync().ConfigureAwait(false);
            return value is null or DBNull ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        async Task<List<string>> CalcLocksAsync(int session)
        {
            await using var probe = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
            await probe.OpenAsync().ConfigureAwait(false);
            await using var command = probe.CreateCommand();
            command.CommandText = $"""
                SELECT l.resource_type + N' ' + l.request_mode + N' ' + OBJECT_SCHEMA_NAME(o.object_id) + N'.' + OBJECT_NAME(o.object_id)
                  FROM sys.dm_tran_locks AS l
                  CROSS APPLY (SELECT CASE WHEN l.resource_type = N'OBJECT' THEN CAST(l.resource_associated_entity_id AS int)
                                           ELSE (SELECT TOP (1) p.object_id FROM sys.partitions AS p WHERE p.hobt_id = l.resource_associated_entity_id) END AS object_id) AS o
                 WHERE l.resource_database_id = DB_ID() AND l.request_session_id = {session.ToString(CultureInfo.InvariantCulture)}
                   AND l.resource_type IN (N'OBJECT', N'KEY', N'PAGE', N'RID', N'HOBT') AND l.resource_subtype = N''
                   AND OBJECT_SCHEMA_NAME(o.object_id) IN (N'calc', N'arc')
                """;
            var result = new List<string>();
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                result.Add(reader.GetString(0));
            }

            return result;
        }
    }

    /// <summary>
    /// ✎ R3 AC-7: зовнішній ключ ВЛАСНОГО запису (лишок синку після перемикання на Local) — не блокер, видаляється разом
    /// із записом.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Зовнішній_ключ_власного_запису_видаляється_разом_із_довідником()
    {
        var target = await AddRegistryAsync("RE", entries: 1).ConfigureAwait(true);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission).ConfigureAwait(true);
        var sourceCode = $"RDS{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        var sourceName = """{"en":"t"}""";
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO ext.DataSource (Code, NameL10n, Transport, Endpoint, SecretName) VALUES ({sourceCode}, {sourceName}, 0, N'x', N'x');
                INSERT INTO dic.RegistryExternalKey (RegistryEntryId, DataSourceId, ExternalId)
                SELECT {target.EntryIds[0]}, d.Id, N'EXT-1' FROM ext.DataSource AS d WHERE d.Code = {sourceCode};
                """).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name).ConfigureAwait(true);
        Assert.Empty((await PreviewAsync(client, target.Code, app).ConfigureAwait(true)).GetProperty("blockers").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, target.Code, "archive", "x").ConfigureAwait(true)).StatusCode);
        var purge = await PurgeAsync(client, target.Code, target.Code, "x").ConfigureAwait(true);
        Assert.True(purge.StatusCode == HttpStatusCode.NoContent, $"{purge.StatusCode}: {await purge.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        await using var check = Context();
        Assert.Equal(0, (await check.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM dic.RegistryExternalKey WHERE RegistryEntryId = {target.EntryIds[0]}").ToListAsync().ConfigureAwait(true)).Single());
        Assert.False(await check.RegistryDefs.AnyAsync(d => d.Id == target.Id).ConfigureAwait(true));
        await check.Database.ExecuteSqlAsync($"DELETE FROM ext.DataSource WHERE Code = {sourceCode}").ConfigureAwait(true);
    }

    /// <summary>Довідник-власник з одним ключовим полем <c>VAL</c> (без ключа опис не зберігається).</summary>
    private async Task<(TestRegistry Registry, int KeyFieldId)> AddKeyedOwnerAsync(string prefix)
    {
        var owner = await AddRegistryAsync(prefix, entries: 0).ConfigureAwait(false);
        await using var db = Context();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryFieldDef SET IsKey = 1 WHERE RegistryDefId = {owner.Id}").ConfigureAwait(false);
        var keyFieldId = await db.RegistryFieldDefs.Where(f => f.RegistryDefId == owner.Id).Select(f => f.Id).SingleAsync().ConfigureAwait(false);
        return (owner, keyFieldId);
    }

    /// <summary>Повний опис: наявне ключове поле + нове поле Lookup на <paramref name="targetId"/>.</summary>
    private static object WithReference(int keyFieldId, int targetId, string reason) => new
    {
        fields = new object[]
        {
            new { id = (int?)keyFieldId, code = "VAL", nameL10n = new Dictionary<string, string> { ["en"] = "VAL" }, dataType = "String", ordinal = 1, isRequired = false, isKey = true, lookupRegistryDefId = (int?)null, unitId = (int?)null },
            new { id = (int?)null, code = "REF", nameL10n = new Dictionary<string, string> { ["en"] = "REF" }, dataType = "Lookup", ordinal = 2, isRequired = false, isKey = false, lookupRegistryDefId = (int?)targetId, unitId = (int?)null },
        },
        rules = Array.Empty<object>(),
        reason,
    };

    private async Task<int> WaitingOnDeletionLockAsync()
    {
        await using var probe = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await probe.OpenAsync().ConfigureAwait(false);
        await using var command = probe.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sys.dm_tran_locks
             WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT'
               AND resource_database_id = DB_ID() AND resource_description LIKE N'%ecr.registry%'
            """;
        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private static async Task ExecAsync(Microsoft.Data.SqlClient.SqlConnection connection, Microsoft.Data.SqlClient.SqlTransaction tx, string sqlText)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sqlText;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    private static Task<HttpResponseMessage> ActAsync(HttpClient client, string code, string action, string reason)
        => client.PostAsJsonAsync(new Uri($"/api/v1/registries/{code}/{action}", UriKind.Relative), new { reason });

    private static Task<HttpResponseMessage> PurgeAsync(HttpClient client, string code, string typed, string reason)
        => client.PostAsJsonAsync(new Uri($"/api/v1/registries/{code}/purge", UriKind.Relative), new { code = typed, reason });

    private static async Task<JsonElement> PreviewAsync(HttpClient client, string code, EcrApiFactory app)
    {
        var response = await client.GetAsync(new Uri($"/api/v1/registries/{code}/deletion-preview", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string messageKey, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal(messageKey, JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
    }

    private static async Task<List<string>> ListCodesAsync(HttpClient client)
    {
        var list = JsonDocument.Parse(await client.GetStringAsync(new Uri("/api/v1/registries", UriKind.Relative)).ConfigureAwait(false)).RootElement;
        return [.. list.EnumerateArray().Select(r => r.GetProperty("code").GetString()!)];
    }

    private static async Task<List<string>> ArchivedCodesAsync(HttpClient client)
    {
        var list = JsonDocument.Parse(await client.GetStringAsync(new Uri("/api/v1/registries/archived", UriKind.Relative)).ConfigureAwait(false)).RootElement;
        return [.. list.EnumerateArray().Select(r => r.GetProperty("code").GetString()!)];
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Довідник з одним полем і <paramref name="entries"/> записами зі значенням.</summary>
    private async Task<TestRegistry> AddRegistryAsync(string prefix, int entries, RegistrySourceKind sourceKind = RegistrySourceKind.Local)
    {
        await using var db = Context();
        var code = $"{prefix}{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        var registry = new RegistryDef(EcrCode.Create(code), Text(code), isTemporal: false);
        registry.SwitchSource(sourceKind);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var field = new RegistryFieldDef(registry.Id, EcrCode.Create("VAL"), Text("VAL"), CellDataType.String, 1);
        db.RegistryFieldDefs.Add(field);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var ids = new List<long>();
        for (var i = 0; i < entries; i++)
        {
            var entry = new RegistryEntry(registry.Id, EcrCode.Create($"E{i}"), Text($"E{i}"), 1, DateTime.UtcNow);
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var value = new RegistryValue(entry.Id, field.Id);
            value.Set(CellDataType.String, $"v{i}", null);
            db.RegistryValues.Add(value);
            await db.SaveChangesAsync().ConfigureAwait(false);
            ids.Add(entry.Id);
        }

        return new TestRegistry(registry.Id, code, ids);
    }

    /// <summary>Чернетка версії методології з текстом скрипта.</summary>
    private async Task AddScriptAsync(string script)
    {
        await using var db = Context();
        var methodology = new Methodology(EcrCode.Create($"RDM_{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"), Text("script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, DateTime.UtcNow);
        version.SetScript(script, new byte[32]);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<(string Name, int Id)> AddUserAsync(params string[] permissions)
    {
        await using var db = Context();
        var userName = $"regdel_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"REGDEL_{Guid.NewGuid():N}"), Text("Registry delete"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (userName, user.Id);
    }

    /// <summary>Усі рядки довідника (з історією темпоральних таблиць) як один JSON — «побайтно той самий».</summary>
    private async Task<string> SnapshotAsync(int registryDefId)
    {
        await using var db = Context();
        return (await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(
                (SELECT * FROM cfg.RegistryDef WHERE Id = {registryDefId} FOR JSON PATH, INCLUDE_NULL_VALUES),
                (SELECT * FROM cfg.RegistryFieldDef WHERE RegistryDefId = {registryDefId} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
                (SELECT * FROM dic.RegistryEntry FOR SYSTEM_TIME ALL WHERE RegistryDefId = {registryDefId} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
                (SELECT v.* FROM dic.RegistryValue FOR SYSTEM_TIME ALL AS v
                  WHERE v.RegistryEntryId IN (SELECT e.Id FROM dic.RegistryEntry AS e WHERE e.RegistryDefId = {registryDefId})
                  ORDER BY v.RegistryEntryId, v.RegistryFieldDefId FOR JSON PATH, INCLUDE_NULL_VALUES)) AS Value
            """).ToListAsync().ConfigureAwait(false)).Single();
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record TestRegistry(int Id, string Code, IReadOnlyList<long> EntryIds);
}
