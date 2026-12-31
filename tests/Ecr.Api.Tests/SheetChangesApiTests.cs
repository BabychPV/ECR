// tests/Ecr.Api.Tests/SheetChangesApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Маркер змін аркуша (живе оновлення сітки, LIVE-REFRESH B1) наскрізно через HTTP: семантика маркера на справжньому
/// <c>PATCH …/cells</c> (своє не будить, чуже будить з автором і таблицею) і доступ (схована таблиця, схований аркуш,
/// чужий документ).
/// </summary>
/// <remarks>
/// Мутаційний доказ доступу: у <c>DocumentReadScope.VisibleTablesOfSheet</c> замінити <c>tables.Where(CanReadTable)</c>
/// на <c>tables</c> → <c>Схована_таблиця_не_потрапляє_в_зміни_а_схований_аркуш_404</c> червоніє (Denied бачить зміну
/// схованої таблиці).
/// </remarks>
[Collection("SqlServer")]
public sealed partial class SheetChangesApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-SheetChanges-2026!";

    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Своя_правка_лише_пересуває_маркер_а_чужа_будить_з_автором_і_таблицею()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var alice = await SignedInAsync(app, s.Alice.UserName).ConfigureAwait(true);
        using var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(true);

        // Перше опитування: лише маркер.
        var first = await ChangesAsync(bob, s, since: null).ConfigureAwait(true);
        Assert.False(first.GetProperty("changed").GetBoolean());
        Assert.Empty(first.GetProperty("changedTables").EnumerateArray());
        var m0 = first.GetProperty("marker").GetString()!;

        // Нічого не змінилося — changed = false, маркер не відходить назад.
        var idle = await ChangesAsync(bob, s, m0).ConfigureAwait(true);
        Assert.False(idle.GetProperty("changed").GetBoolean(), idle.ToString());
        Assert.Empty(idle.GetProperty("changedTables").EnumerateArray());

        // Alice записує комірку справжнім PATCH.
        var (column, versions) = await OpenSliceAsync(alice, s, app).ConfigureAwait(true);
        var rowKey = versions.Keys.Order(StringComparer.Ordinal).First();
        await PatchAsync(alice, s, rowKey, versions[rowKey], column, "41.5", app).ConfigureAwait(true);

        // Для самої Alice — своє: банера немає, маркер пересунувся.
        var own = await ChangesAsync(alice, s, m0).ConfigureAwait(true);
        Assert.False(own.GetProperty("changed").GetBoolean(), own.ToString());
        Assert.NotEqual(m0, own.GetProperty("marker").GetString());
        Assert.False((await ChangesAsync(alice, s, own.GetProperty("marker").GetString()).ConfigureAwait(true)).GetProperty("changed").GetBoolean());

        // Для Боба — чуже: автор, час і таблиця з екземпляром.
        var foreign = await ChangesAsync(bob, s, m0).ConfigureAwait(true);
        Assert.True(foreign.GetProperty("changed").GetBoolean(), foreign.ToString());
        Assert.Equal(s.Alice.Id, foreign.GetProperty("lastChangedByUserId").GetInt32());
        Assert.Equal(s.Alice.UserName, foreign.GetProperty("lastChangedBy").GetString());
        Assert.Equal(JsonValueKind.String, foreign.GetProperty("lastChangedAt").ValueKind);
        var table = Assert.Single(foreign.GetProperty("changedTables").EnumerateArray());
        Assert.Equal(s.Table1Code, table.GetProperty("tableCode").GetString());
        Assert.Equal(s.Table1InstanceId, table.GetProperty("tableInstanceId").GetInt64());

        // Боб підхопив новий маркер — далі тиша.
        var m1 = foreign.GetProperty("marker").GetString()!;
        Assert.False((await ChangesAsync(bob, s, m1).ConfigureAwait(true)).GetProperty("changed").GetBoolean());

        // Тепер пише Боб: для нього — своє, для Alice (з маркером до його правки) — чуже від Боба.
        var aliceMarker = (await ChangesAsync(alice, s, null).ConfigureAwait(true)).GetProperty("marker").GetString();
        var (_, fresh) = await OpenSliceAsync(bob, s, app).ConfigureAwait(true);
        await PatchAsync(bob, s, rowKey, fresh[rowKey], column, "42", app).ConfigureAwait(true);

        Assert.False((await ChangesAsync(bob, s, m1).ConfigureAwait(true)).GetProperty("changed").GetBoolean());
        var byBob = await ChangesAsync(alice, s, aliceMarker).ConfigureAwait(true);
        Assert.True(byBob.GetProperty("changed").GetBoolean());
        Assert.Equal(s.Bob.Id, byBob.GetProperty("lastChangedByUserId").GetInt32());
    }

    /// <summary>
    /// ✎ B27-UX (stale-banner-audit AC-2): PATCH, що нічого не змінив (очищення вже порожньої комірки, те саме значення), не лишає запису в журналі
    /// значень (U-22), а раніше піднімав версію рядка — і автор бачив «This sheet was updated by another user» без
    /// автора й часу. Тепер рядок без зміни значень не «торкається»: ні автор, ні інший користувач банера не отримують;
    /// справжня чужа правка (перший тест) і далі будить банер з автором і часом.
    /// </summary>
    /// <remarks>
    /// Мутація (локально, не комітити): у <c>PatchCellsHandler.WithoutNoOpRows</c> повернути <c>changes</c> без відсіву —
    /// тест червоніє на «changed = true» для автора.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B27-UX")]
    public async Task Очищення_порожньої_комірки_не_будить_банер_без_автора_ні_автору_ні_іншому()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var alice = await SignedInAsync(app, s.Alice.UserName).ConfigureAwait(true);
        using var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(true);

        // Рядок, якого ніхто не правив: у журналі значень його немає (в межах вікна авторства — тим паче).
        var (column, versions) = await OpenSliceAsync(alice, s, app).ConfigureAwait(true);
        var rowKey = versions.Keys.Order(StringComparer.Ordinal).First();

        var aliceMarker = (await ChangesAsync(alice, s, null).ConfigureAwait(true)).GetProperty("marker").GetString()!;
        var bobMarker = (await ChangesAsync(bob, s, null).ConfigureAwait(true)).GetProperty("marker").GetString()!;

        // Очищення вже порожньої комірки: значення не змінилося (U-22/RC16-2: рядка журналу немає), а версія рядка піднімалась.
        await PatchAsync(alice, s, rowKey, versions[rowKey], column, null, app).ConfigureAwait(true);
        var own = await ChangesAsync(alice, s, aliceMarker).ConfigureAwait(true);
        Assert.False(own.GetProperty("changed").GetBoolean(), own.ToString());
        var other = await ChangesAsync(bob, s, bobMarker).ConfigureAwait(true);
        Assert.False(other.GetProperty("changed").GetBoolean(), other.ToString());

        // Контроль: справжня зміна значення того самого рядка будить Боба з автором і часом.
        var (_, again) = await OpenSliceAsync(alice, s, app).ConfigureAwait(true);
        await PatchAsync(alice, s, rowKey, again[rowKey], column, "42", app).ConfigureAwait(true);
        var real = await ChangesAsync(bob, s, bobMarker).ConfigureAwait(true);
        Assert.True(real.GetProperty("changed").GetBoolean(), real.ToString());
        Assert.Equal(s.Alice.UserName, real.GetProperty("lastChangedBy").GetString());
        Assert.Equal(JsonValueKind.String, real.GetProperty("lastChangedAt").ValueKind);
    }

    /// <summary>
    /// ✎ D-577 (L5-1/L5-2, BUG-7 UX-огляду): власні «Add row» і «Delete row» не будять банер самого автора; для іншого
    /// користувача — банер з автором (журнал рядків <c>aud.RowChange</c>).
    /// </summary>
    /// <remarks>
    /// Мутація (локально, не комітити): прибрати гілку <c>UNION ALL … aud.RowChange</c> з <c>SheetChangeStore.AttributeSql</c> —
    /// тест червоніє на першому ж опитуванні Alice після додавання рядка (<c>changed = true</c> без автора).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-577")]
    public async Task L5_власні_додавання_й_видалення_рядка_не_будять_банер_а_для_іншого_будять_з_автором()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var alice = await SignedInAsync(app, s.Alice.UserName).ConfigureAwait(true);
        using var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(true);

        var aliceMarker = (await ChangesAsync(alice, s, null).ConfigureAwait(true)).GetProperty("marker").GetString()!;
        var bobMarker = (await ChangesAsync(bob, s, null).ConfigureAwait(true)).GetProperty("marker").GetString()!;

        var rowKey = $"X{Guid.NewGuid():N}"[..12];
        var created = await alice.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(s.DocumentId)}/rows", UriKind.Relative),
            new { tableInstanceId = s.Table1InstanceId, rowKey }).ConfigureAwait(true);
        Assert.True(created.IsSuccessStatusCode, $"{created.StatusCode}: {await created.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");

        var ownAdd = await ChangesAsync(alice, s, aliceMarker).ConfigureAwait(true);
        Assert.False(ownAdd.GetProperty("changed").GetBoolean(), ownAdd.ToString());

        var foreignAdd = await ChangesAsync(bob, s, bobMarker).ConfigureAwait(true);
        Assert.True(foreignAdd.GetProperty("changed").GetBoolean(), foreignAdd.ToString());
        Assert.Equal(s.Alice.Id, foreignAdd.GetProperty("lastChangedByUserId").GetInt32());
        Assert.Equal(JsonValueKind.String, foreignAdd.GetProperty("lastChangedAt").ValueKind);

        aliceMarker = ownAdd.GetProperty("marker").GetString()!;
        bobMarker = foreignAdd.GetProperty("marker").GetString()!;
        var deleted = await alice.DeleteAsync(new Uri(
            $"/api/v1/documents/{Num(s.DocumentId)}/tables/{Num(s.Table1InstanceId)}/rows/{rowKey}", UriKind.Relative)).ConfigureAwait(true);
        Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync().ConfigureAwait(true)}");

        var ownDelete = await ChangesAsync(alice, s, aliceMarker).ConfigureAwait(true);
        Assert.False(ownDelete.GetProperty("changed").GetBoolean(), ownDelete.ToString());
        var foreignDelete = await ChangesAsync(bob, s, bobMarker).ConfigureAwait(true);
        Assert.True(foreignDelete.GetProperty("changed").GetBoolean(), foreignDelete.ToString());
        Assert.Equal(s.Alice.Id, foreignDelete.GetProperty("lastChangedByUserId").GetInt32());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Схована_таблиця_не_потрапляє_в_зміни_а_схований_аркуш_404()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(true);
        using var denied = await SignedInAsync(app, s.TableDenied.UserName).ConfigureAwait(true);
        using var sheetDenied = await SignedInAsync(app, s.SheetDenied.UserName).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, s.Stranger.UserName).ConfigureAwait(true);

        var bobMarker = (await ChangesAsync(bob, s, null).ConfigureAwait(true)).GetProperty("marker").GetString();
        var deniedMarker = (await ChangesAsync(denied, s, null).ConfigureAwait(true)).GetProperty("marker").GetString();

        // Alice змінює рядок СХОВАНОЇ від Denied таблиці (дотик рядка + запис журналу — те саме, що робить PATCH).
        await ForeignEditAsync(s, s.Table2RowId, s.Table2ColumnId, s.Alice.Id).ConfigureAwait(true);

        var forDenied = await ChangesAsync(denied, s, deniedMarker).ConfigureAwait(true);
        Assert.False(forDenied.GetProperty("changed").GetBoolean(), forDenied.ToString());
        Assert.Empty(forDenied.GetProperty("changedTables").EnumerateArray());
        Assert.DoesNotContain(s.Table2Code, forDenied.ToString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, forDenied.GetProperty("lastChangedByUserId").ValueKind);

        var forBob = await ChangesAsync(bob, s, bobMarker).ConfigureAwait(true);
        Assert.True(forBob.GetProperty("changed").GetBoolean());
        Assert.Equal(s.Table2Code, Assert.Single(forBob.GetProperty("changedTables").EnumerateArray()).GetProperty("tableCode").GetString());

        // Рядок змінено без журналу значень (наприклад, видалення рядка) — чуже з невідомим автором.
        var quiet = (await ChangesAsync(bob, s, null).ConfigureAwait(true)).GetProperty("marker").GetString();
        await TouchRowAsync(s, s.Table1RowId).ConfigureAwait(true);
        var unknown = await ChangesAsync(bob, s, quiet).ConfigureAwait(true);
        Assert.True(unknown.GetProperty("changed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("lastChangedByUserId").ValueKind);
        Assert.Equal(s.Table1Code, Assert.Single(unknown.GetProperty("changedTables").EnumerateArray()).GetProperty("tableCode").GetString());

        // Схований аркуш і чужий документ — та сама 404, що й неіснуючий документ.
        var hidden = await sheetDenied.GetAsync(Uri(s, s.DocumentId, s.SheetDefId, null)).ConfigureAwait(true);
        var missing = await bob.GetAsync(Uri(s, s.DocumentId + 100_000, s.SheetDefId, null)).ConfigureAwait(true);
        var unknownSheet = await bob.GetAsync(Uri(s, s.DocumentId, s.SheetDefId + 100_000, null)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownSheet.StatusCode);
        Assert.Equal(await KeyAsync(missing).ConfigureAwait(true), await KeyAsync(hidden).ConfigureAwait(true));
        Assert.False((await stranger.GetAsync(Uri(s, s.DocumentId, s.SheetDefId, null)).ConfigureAwait(true)).IsSuccessStatusCode);

        // Зіпсований маркер — як перше опитування; недійсний період — 422.
        var broken = await ChangesAsync(bob, s, "not-a-marker").ConfigureAwait(true);
        Assert.False(broken.GetProperty("changed").GetBoolean());
        var badPeriod = await bob.GetAsync(new Uri(
            $"/api/v1/documents/{Num(s.DocumentId)}/sheets/{Num(s.SheetDefId)}/changes?periodKey=0", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badPeriod.StatusCode);
    }

    /// <summary>
    /// ✎ LIVE-STATUS: КОЖЕН перехід погодження (подання, крок маршруту без зміни стану, відхилення, повторне подання,
    /// затвердження, повернення в роботу, відкликання) змінює маркер, ревізію і <c>ETag</c> і несе новий стан —
    /// для ІНШОГО користувача з відкритою сторінкою; без змін — той самий <c>ETag</c> і <c>304</c>.
    /// </summary>
    /// <remarks>
    /// Мутаційний доказ: у <c>SheetChangeStore.SheetStatusSql</c> віддати замість <c>RowVersion</c> сам стан
    /// (<c>CAST(a.Status AS binary(8))</c>) → крок маршруту (стан лишається <c>Submitted</c>) не міняє ні ревізії, ні
    /// <c>ETag</c> — тест червоний на кроці «ApproveStep».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кожен_перехід_погодження_міняє_маркер_ревізію_й_ETag_а_без_змін_304()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(true);

        var (code, first, etag) = await PollAsync(bob, s, since: null, ifNoneMatch: null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("Draft", first!.Value.GetProperty("sheetStatus").GetString());
        Assert.False(first.Value.GetProperty("statusChanged").GetBoolean());
        var marker = first.Value.GetProperty("marker").GetString()!;
        var revision = first.Value.GetProperty("statusRevision").GetString()!;

        // Нічого не змінилося — той самий ETag, 304 без тіла.
        var (idle, _, idleTag) = await PollAsync(bob, s, marker, etag).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotModified, idle);
        Assert.Equal(etag, idleTag);

        var now = DateTime.UtcNow;
        (string Name, Action<ApprovalState> Act, string Expected)[] transitions =
        [
            ("Submit", a => a.Submit(s.Alice.Id, now, firstStepId: 1), "Submitted"),
            ("ApproveStep", a => a.ApproveStep(s.Alice.Id, now, nextStepId: 2), "Submitted"),
            ("Reject", a => a.Reject(s.Alice.Id, "fix it", now), "Rejected"),
            ("Resubmit", a => a.Submit(s.Alice.Id, now), "Submitted"),
            ("Approve", a => a.Approve(s.Alice.Id, now), "Approved"),
            ("Reopen", a => a.Reopen(s.Alice.Id, "late correction", now), "Draft"),
            ("Submit again", a => a.Submit(s.Alice.Id, now), "Submitted"),
            ("Recall", a => a.Recall("withdrawn", firstStepId: null), "Draft"),
        ];

        foreach (var (name, act, expected) in transitions)
        {
            await TransitionAsync(s, act).ConfigureAwait(true);

            var (changedCode, after, afterTag) = await PollAsync(bob, s, marker, etag).ConfigureAwait(true);
            Assert.True(changedCode == HttpStatusCode.OK, $"{name}: {changedCode} — перехід не змінив ETag");
            Assert.Equal(expected, after!.Value.GetProperty("sheetStatus").GetString());
            Assert.True(after.Value.GetProperty("statusChanged").GetBoolean(), $"{name}: statusChanged");
            Assert.False(after.Value.GetProperty("changed").GetBoolean(), $"{name}: дані комірок не змінювались");
            Assert.NotEqual(revision, after.Value.GetProperty("statusRevision").GetString());
            Assert.NotEqual(marker, after.Value.GetProperty("marker").GetString());
            Assert.NotEqual(etag, afterTag);

            (marker, revision, etag) = (after.Value.GetProperty("marker").GetString()!, after.Value.GetProperty("statusRevision").GetString()!, afterTag);

            // Підхопив новий маркер — далі тиша: statusChanged = false, а з тим самим ETag — 304.
            var (calm, calmBody, calmTag) = await PollAsync(bob, s, marker, ifNoneMatch: null).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, calm);
            Assert.False(calmBody!.Value.GetProperty("statusChanged").GetBoolean(), $"{name}: повторне опитування");
            Assert.Equal(HttpStatusCode.NotModified, (await PollAsync(bob, s, marker, calmTag).ConfigureAwait(true)).Code);
            (marker, etag) = (calmBody.Value.GetProperty("marker").GetString()!, calmTag);
        }
    }

    /// <summary>
    /// ✎ LIVE-STATUS-304: <c>304</c> — лише на явний <c>If-None-Match</c> зі збігом і лише після перевірки доступу.
    /// Схований аркуш із «правильним» <c>ETag</c> (чужим, видимого читача) — <c>404</c>, ніколи <c>304</c>; без
    /// заголовка — завжди <c>200</c>; зміна СХОВАНОЇ таблиці не міняє <c>ETag</c> читача, якому вона не видна, — його
    /// опитування відповідає <c>304</c> (саме це бачив e2e «a user who does not see the changed table»).
    /// </summary>
    /// <remarks>
    /// Мутаційний доказ: у <c>SheetChangesController.Changes</c> перевірити <c>If-None-Match</c> до виклику обробника
    /// (304 на збіг із ETag, що прийшов у запиті) → червоне на «схований аркуш із ETag — 404».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Схований_аркуш_з_If_None_Match_404_без_заголовка_200_зі_збігом_304()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(true);
        using var denied = await SignedInAsync(app, s.TableDenied.UserName).ConfigureAwait(true);
        using var sheetDenied = await SignedInAsync(app, s.SheetDenied.UserName).ConfigureAwait(true);

        var (_, bobFirst, bobTag) = await PollAsync(bob, s, since: null, ifNoneMatch: null).ConfigureAwait(true);
        var bobMarker = bobFirst!.Value.GetProperty("marker").GetString();

        // Схований аркуш: ні ETag видимого читача, ні «*» не дають 304 — та сама 404, що й без заголовка.
        foreach (var tag in new[] { bobTag!, "*", $"W/{bobTag}" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Uri(s, s.DocumentId, s.SheetDefId, bobMarker));
            request.Headers.TryAddWithoutValidation("If-None-Match", tag);
            using var hidden = await sheetDenied.SendAsync(request).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.Null(hidden.Headers.ETag);
        }

        // Без If-None-Match — 200 з тілом навіть тоді, коли нічого не змінилося; зі збігом — 304, теж no-store.
        var (plain, _, plainTag) = await PollAsync(bob, s, bobMarker, ifNoneMatch: null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, plain);
        Assert.Equal(bobTag, plainTag);
        using (var conditional = new HttpRequestMessage(HttpMethod.Get, Uri(s, s.DocumentId, s.SheetDefId, bobMarker)))
        {
            conditional.Headers.TryAddWithoutValidation("If-None-Match", bobTag);
            using var notModified = await bob.SendAsync(conditional).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
            Assert.Equal("no-store", notModified.Headers.CacheControl?.ToString());
        }

        // Зміна схованої від Denied таблиці: для Denied ETag той самий (304), для Боба — новий (200, changed).
        var (_, deniedFirst, deniedTag) = await PollAsync(denied, s, since: null, ifNoneMatch: null).ConfigureAwait(true);
        var deniedMarker = deniedFirst!.Value.GetProperty("marker").GetString();
        await ForeignEditAsync(s, s.Table2RowId, s.Table2ColumnId, s.Alice.Id).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotModified, (await PollAsync(denied, s, deniedMarker, deniedTag).ConfigureAwait(true)).Code);
        var (bobAfter, bobBody, _) = await PollAsync(bob, s, bobMarker, bobTag).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, bobAfter);
        Assert.True(bobBody!.Value.GetProperty("changed").GetBoolean());
    }

    // ── помічники ───────────────────────────────────────────────────────────────────

    private static async Task<(HttpStatusCode Code, JsonElement? Body, string? ETag)> PollAsync(
        HttpClient client, Scenario s, string? since, string? ifNoneMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Uri(s, s.DocumentId, s.SheetDefId, since));
        if (ifNoneMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        }

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var tag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return (response.StatusCode, null, tag);
        }

        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        Assert.False(string.IsNullOrEmpty(tag), "відповідь без ETag");
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), tag);
    }

    /// <summary>Перехід погодження аркуша тим самим методом домену, що й обробники workflow, і збереження через EF.</summary>
    private async Task TransitionAsync(Scenario s, Action<ApprovalState> act)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = await db.ApprovalStates
            .FirstOrDefaultAsync(a => a.DocumentId == s.DocumentId && a.SheetDefId == s.SheetDefId && a.PeriodKey == s.Period)
            .ConfigureAwait(false);
        if (state is null)
        {
            state = new ApprovalState(s.DocumentId, s.SheetDefId, s.Period);
            db.ApprovalStates.Add(state);
        }

        act(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static Uri Uri(Scenario s, long documentId, int sheetDefId, string? since)
        => new(
            $"/api/v1/documents/{Num(documentId)}/sheets/{Num(sheetDefId)}/changes?periodKey={Num(s.Period)}"
            + (since is null ? string.Empty : "&since=" + System.Uri.EscapeDataString(since)),
            UriKind.Relative);

    private static async Task<JsonElement> ChangesAsync(HttpClient client, Scenario s, string? since)
    {
        var response = await client.GetAsync(Uri(s, s.DocumentId, s.SheetDefId, since)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string?> KeyAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement.GetProperty("messageKey").GetString();

    private static async Task<(string Column, Dictionary<string, string> Versions)> OpenSliceAsync(
        HttpClient client, Scenario s, EcrApiFactory app)
    {
        var opened = await client.GetAsync(new Uri(
            $"/api/v1/documents/{Num(s.DocumentId)}/tables/{Num(s.Table1InstanceId)}", UriKind.Relative)).ConfigureAwait(false);
        var body = await opened.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(opened.IsSuccessStatusCode, $"GET зрізу: {opened.StatusCode}\n{body}\n{app.ErrorsText}");

        var root = JsonDocument.Parse(body).RootElement;
        var column = root.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("code").GetString()!).Last();
        var versions = root.GetProperty("rows").EnumerateArray().ToDictionary(
            r => r.GetProperty("rowKey").GetString()!, r => r.GetProperty("rowVersion").GetString()!, StringComparer.Ordinal);
        return (column, versions);
    }

    private static async Task PatchAsync(
        HttpClient client, Scenario s, string rowKey, string baseVersion, string columnCode, string? value, EcrApiFactory app)
    {
        var response = await client.PatchAsJsonAsync(new Uri($"/api/v1/documents/{Num(s.DocumentId)}/cells", UriKind.Relative), new
        {
            tableInstanceId = s.Table1InstanceId,
            periodKey = s.Period,
            origin = "UserEdit",
            rows = new[] { new { rowKey, baseVersion, cells = new[] { new { columnCode, value = (object?)value } } } },
        }).ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"PATCH: {response.StatusCode}\n{body}\n{app.ErrorsText}");
    }

    /// <summary>Чужа правка без HTTP: «дотик» рядка (нова rowversion) і запис журналу значень від <paramref name="userId"/>.</summary>
    private async Task ForeignEditAsync(Scenario s, long rowId, int columnId, int userId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {s.Period} AND Id = {rowId};
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit)
            VALUES (SYSUTCDATETIME(), {s.Period}, {s.DocumentId}, {rowId}, N'R', {columnId}, NULL, N'7', {userId}, N'UserEdit', 0);
            """).ConfigureAwait(false);
    }

    private async Task TouchRowAsync(Scenario s, long rowId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {s.Period} AND Id = {rowId};").ConfigureAwait(false);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>
    /// Документ поточного періоду (відкритий), аркуш із двома таблицями: перша — для справжнього PATCH, друга — та,
    /// яку ховає заборона на таблицю. Користувачі: двоє з <c>Write</c>, заборона на таблицю, заборона на аркуш, без гранта.
    /// </summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone));
        var periodKey = (siteToday.Year * 100) + siteToday.Month;

        var document = await builder.BuildAsync(periodKey, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Mixed).ConfigureAwait(false);
        var second = await builder.AddTableAsync(document, TableLayoutKind.PerPeriodInstance, monthColumns: 0).ConfigureAwait(false);

        await using var db = builder.CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey).ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var codes = await db.TableDefs
            .Where(t => t.Id == document.TableDefId || t.Id == second.TableDefId)
            .ToDictionaryAsync(t => t.Id, t => t.Code).ConfigureAwait(false);

        async Task<Person> NewUserAsync(string prefix, string[] permissions, ResourceKind? deny = null, int denyId = 0, bool grant = true)
        {
            var userName = $"{prefix}_{Guid.NewGuid():N}"[..20];
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            var role = new Role(
                EcrCode.Create($"SC_{Guid.NewGuid():N}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet changes test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            if (grant)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
            }

            if (deny is { } kind)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, kind, denyId, GrantLevel.None, isDeny: true));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            return new Person(user.Id, userName);
        }

        string[] view = ["Document.View"];
        return new Scenario(
            document.DocumentId, periodKey, document.SheetDefId,
            codes[document.TableDefId], document.TableInstanceId, document.RowIds[0],
            codes[second.TableDefId], second.RowIds[0], second.ColumnDefIds[^1],
            Alice: await NewUserAsync("sca", view).ConfigureAwait(false),
            Bob: await NewUserAsync("scb", view).ConfigureAwait(false),
            TableDenied: await NewUserAsync("sct", view, ResourceKind.Table, second.TableDefId).ConfigureAwait(false),
            SheetDenied: await NewUserAsync("scs", view, ResourceKind.Sheet, document.SheetDefId).ConfigureAwait(false),
            Stranger: await NewUserAsync("scx", [], grant: false).ConfigureAwait(false));
    }

    private sealed record Person(int Id, string UserName);

    private sealed record Scenario(
        long DocumentId, int Period, int SheetDefId,
        string Table1Code, long Table1InstanceId, long Table1RowId,
        string Table2Code, long Table2RowId, int Table2ColumnId,
        Person Alice, Person Bob, Person TableDenied, Person SheetDenied, Person Stranger);
}


