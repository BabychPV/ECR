// tests/Ecr.Api.Tests/OwnerModeApiTests.IssuerReanchor.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class OwnerModeApiTests
{
    /// <summary>
    /// integ-access-gaps AC-19 (документ): видавець передачі вимкнений → за R7 передача не діє (виконавець 403/404), але не
    /// зникає мовчки: панель позначає <c>issuerActive = false</c>, «Стан системи» рахує її; власник однією дією переприв'язує
    /// її до себе (подія аудиту) — виконавець знову бачить документ; повтор — 409 <c>IssuerActive</c>; виконавець і сторонній
    /// переприв'язати не можуть.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ («build OK», червоно, 17.12): N1 без <c>RequireManager</c> у переприв'язці; N2 без перевірки «видавець
    /// активний»; N3 новий видавець — викликач і в режимі власника; N4 масова дія без <c>Document.AdministerAll</c>; N5 сховище
    /// без умови «видавець вимкнений»; N6 <c>IssuerActive</c> у DTO завжди <c>true</c>; N7 масова дія без пропуску вимкненого власника.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task AC19_передача_вимкненого_видавця_видна_і_власник_переприв_язує_її()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        Person health;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            health = await PersonAsync(db, s.ProjectId, "omh", null, "System.ViewHealth").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var other = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        using var viewer = await SignedInAsync(app, health).ConfigureAwait(true);
        using var supervisor = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var id = (await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true)).GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await executor.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.True(Issuer(await ListAssignmentAsync(owner, s, id, app).ConfigureAwait(true)));
        Assert.DoesNotContain(id, await OrphanIdsAsync(viewer, app).ConfigureAwait(true));

        // Видавцем стає людина, яку потім вимкнули (як живі передачі #3–#5 від вимкненого u27).
        await DisabledIssuerAsync(id, s.Admin.Id).ConfigureAwait(true);

        Assert.False((await executor.GetAsync(Card(s)).ConfigureAwait(true)).IsSuccessStatusCode, "R7: передача вимкненого видавця не діє");
        Assert.False(Issuer(await ListAssignmentAsync(owner, s, id, app).ConfigureAwait(true)));
        Assert.Contains(id, await OrphanIdsAsync(viewer, app).ConfigureAwait(true));

        // Не той, хто видає передачі, — ні.
        Assert.False((await executor.PostAsync(Reassign(s, id), null).ConfigureAwait(true)).IsSuccessStatusCode, "виконавець");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(Reassign(s, id), null).ConfigureAwait(true)).StatusCode);
        // Суперкористувач бачить документ і погоджує, але передач не видає (R5) — переприв'язати не може.
        Assert.Equal(HttpStatusCode.OK, (await supervisor.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.PostAsync(Reassign(s, id), null).ConfigureAwait(true)).StatusCode);

        // Власник переприв'язує — до себе (режим власника), з подією аудиту.
        var reassigned = await JsonAsync(await owner.PostAsync(Reassign(s, id), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(reassigned.GetProperty("issuerActive").GetBoolean());
        Assert.Equal(s.Owner.Id, reassigned.GetProperty("delegatedByUserId").GetInt32());
        Assert.Single(await EventsAsync("EditAssignmentIssuerReassigned", s).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.OK, (await executor.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.DoesNotContain(id, await OrphanIdsAsync(viewer, app).ConfigureAwait(true));

        // Повтор: видавець активний — 409 IssuerActive.
        var again = await JsonAsync(await owner.PostAsync(Reassign(s, id), null).ConfigureAwait(true), HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("IssuerActive", again.GetProperty("state").GetString());

        // Масова дія — лише з Document.AdministerAll.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(OrphansUri("/reassign"), null).ConfigureAwait(true)).StatusCode);
    }

    /// <summary>
    /// integ-access-gaps AC-19 (AC-U, ІНШИЙ шаблон і проєкт): адміністратор з <c>Document.AdministerAll</c> масово переприв'язує
    /// передачі вимкнених видавців до власників документів; документ, чий власник теж вимкнений, пропускається з причиною й
    /// лишається в переліку (спершу передача власності — 409 <c>OwnerInactive</c> і для дії над документом).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task AC19_адміністратор_масово_переприв_язує_до_власників_на_іншому_шаблоні()
    {
        var a = await ArrangeAsync().ConfigureAwait(true);
        var b = await ArrangeAsync().ConfigureAwait(true);
        Assert.NotEqual(a.TemplateVersionId, b.TemplateVersionId);
        Person root;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            root = await PersonAsync(db, a.ProjectId, "omr", null, "Document.View", "Document.AdministerAll", "System.ViewHealth")
                .ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        long idA, idB;
        using (var adminA = await SignedInAsync(app, a.Admin).ConfigureAwait(true))
        using (var adminB = await SignedInAsync(app, b.Admin).ConfigureAwait(true))
        using (var ownerA = await SignedInAsync(app, a.Owner).ConfigureAwait(true))
        using (var ownerB = await SignedInAsync(app, b.Owner).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(adminA, a, "OwnerScoped").ConfigureAwait(true)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(adminB, b, "OwnerScoped").ConfigureAwait(true)).StatusCode);
            idA = (await JsonAsync(await ownerA.PostAsJsonAsync(Assignments(a), Body(a, a.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app)
                .ConfigureAwait(true)).GetProperty("id").GetInt64();
            idB = (await JsonAsync(await ownerB.PostAsJsonAsync(Assignments(b), Body(b, b.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app)
                .ConfigureAwait(true)).GetProperty("id").GetInt64();
        }

        await DisabledIssuerAsync(idA, a.Admin.Id).ConfigureAwait(true);
        await DisabledIssuerAsync(idB, b.Admin.Id).ConfigureAwait(true);
        await SetActiveAsync(b.Owner.Id, active: false).ConfigureAwait(true);
        try
        {
            using var rootClient = await SignedInAsync(app, root).ConfigureAwait(true);

            // Дія над документом із вимкненим власником — 409 OwnerInactive (адміністратор переприв'язує до власника, не до себе).
            var blocked = await JsonAsync(await rootClient.PostAsync(Reassign(b, idB), null).ConfigureAwait(true), HttpStatusCode.Conflict, app)
                .ConfigureAwait(true);
            Assert.Equal("OwnerInactive", blocked.GetProperty("state").GetString());

            var result = await JsonAsync(await rootClient.PostAsync(OrphansUri("/reassign"), null).ConfigureAwait(true), HttpStatusCode.OK, app)
                .ConfigureAwait(true);
            Assert.True(result.GetProperty("reassigned").GetInt32() >= 1);
            Assert.True(result.GetProperty("skippedOwnerInactive").GetInt32() >= 1);

            var left = await OrphanIdsAsync(rootClient, app).ConfigureAwait(true);
            Assert.DoesNotContain(idA, left);
            Assert.Contains(idB, left);
            Assert.Equal(a.Owner.Id, await IssuerOfAsync(idA).ConfigureAwait(true));
            var events = await EventsAsync("EditAssignmentIssuerReassigned", a).ConfigureAwait(true);
            Assert.Contains(events, e => e.Contains("\"via\":\"admin\"", StringComparison.Ordinal));
            using var executorA = await SignedInAsync(app, a.Executor).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, (await executorA.GetAsync(Card(a)).ConfigureAwait(true)).StatusCode);
        }
        finally
        {
            // Спільна база: сирота з вимкненим власником не лишається для наступних прогонів.
            await SetActiveAsync(b.Owner.Id, active: true).ConfigureAwait(true);
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.EditAssignment SET DelegatedByUserId = {b.Owner.Id} WHERE Id = {idB}").ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Огляд L (PR #1307), LOW-2: у Legacy масова дія переприв'язує до САМОГО адміністратора (як і дія над документом), а
    /// не до автора документа — тож вимкнений автор не блокує її. LOW-1: перелік — лише кандидати; передача, чий видавець
    /// між переліком і блокуванням знову активний, пропускається з причиною <c>skippedChanged</c> і не чіпається.
    /// </summary>
    /// <remarks>⛔ МУТАЦІЇ: L1 масова дія без повторної перевірки видавця під блоком; L2 Legacy — до автора документа.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task AC19_масова_дія_у_Legacy_до_адміністратора_і_застарілий_перелік_пропускається()
    {
        var legacy = await ArrangeAsync().ConfigureAwait(true);
        var stale = await ArrangeAsync().ConfigureAwait(true);
        Person root;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            root = await PersonAsync(db, legacy.ProjectId, "oml", null, "Document.View", "Document.AdministerAll", "System.ViewHealth")
                .ConfigureAwait(true);
        }

        long idL, idS;
        using (var app = new EcrApiFactory(sql))
        {
            using (var adminL = await SignedInAsync(app, legacy.Admin).ConfigureAwait(true))
            using (var adminS = await SignedInAsync(app, stale.Admin).ConfigureAwait(true))
            using (var ownerL = await SignedInAsync(app, legacy.Owner).ConfigureAwait(true))
            using (var ownerS = await SignedInAsync(app, stale.Owner).ConfigureAwait(true))
            {
                Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(adminL, legacy, "OwnerScoped").ConfigureAwait(true)).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(adminS, stale, "OwnerScoped").ConfigureAwait(true)).StatusCode);
                idL = (await JsonAsync(await ownerL.PostAsJsonAsync(Assignments(legacy), Body(legacy, legacy.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app)
                    .ConfigureAwait(true)).GetProperty("id").GetInt64();
                idS = (await JsonAsync(await ownerS.PostAsJsonAsync(Assignments(stale), Body(stale, stale.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app)
                    .ConfigureAwait(true)).GetProperty("id").GetInt64();
                Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(adminL, legacy, "Legacy").ConfigureAwait(true)).StatusCode);
            }
        }

        await DisabledIssuerAsync(idL, legacy.Admin.Id).ConfigureAwait(true);
        await SetActiveAsync(legacy.Owner.Id, active: false).ConfigureAwait(true);
        try
        {
            // LOW-1: перелік застарів — передача idS у ньому як «видавець вимкнений», а насправді видавець (власник) активний.
            var staleRow = new OrphanedEditAssignment(idS, stale.DocumentId, stale.ProjectId, stale.Owner.Id, stale.Owner.Id, OwnerActive: true);
            using (var staleApp = new EcrApiFactory(sql) { ExtraServices = services => services.AddScoped<IOrphanedEditAssignmentStore>(_ => new StaleOrphans(staleRow)) })
            using (var rootStale = await SignedInAsync(staleApp, root).ConfigureAwait(true))
            {
                var result = await JsonAsync(await rootStale.PostAsync(OrphansUri("/reassign"), null).ConfigureAwait(true), HttpStatusCode.OK, staleApp)
                    .ConfigureAwait(true);
                Assert.Equal(0, result.GetProperty("reassigned").GetInt32());
                Assert.Equal(1, result.GetProperty("skippedChanged").GetInt32());
                Assert.Equal(stale.Owner.Id, await IssuerOfAsync(idS).ConfigureAwait(true));
            }

            // LOW-2: Legacy — до адміністратора, вимкнений автор документа не заважає.
            using var app = new EcrApiFactory(sql);
            using var rootClient = await SignedInAsync(app, root).ConfigureAwait(true);
            var bulk = await JsonAsync(await rootClient.PostAsync(OrphansUri("/reassign"), null).ConfigureAwait(true), HttpStatusCode.OK, app)
                .ConfigureAwait(true);
            Assert.True(bulk.GetProperty("reassigned").GetInt32() >= 1);
            Assert.Equal(root.Id, await IssuerOfAsync(idL).ConfigureAwait(true));
            Assert.DoesNotContain(idL, await OrphanIdsAsync(rootClient, app).ConfigureAwait(true));
        }
        finally
        {
            await SetActiveAsync(legacy.Owner.Id, active: true).ConfigureAwait(true);
        }
    }

    /// <summary>Перелік, що застарів: віддає наперед заданий рядок незалежно від стану бази.</summary>
    private sealed class StaleOrphans(OrphanedEditAssignment row) : IOrphanedEditAssignmentStore
    {
        public Task<int> CountAsync(DateTime utcNow, CancellationToken ct) => Task.FromResult(1);

        public Task<IReadOnlyList<OrphanedEditAssignment>> ListAsync(DateTime utcNow, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<OrphanedEditAssignment>>([row]);
    }

    private static Uri Reassign(Scenario s, long id) => Action(s, id, "reassign-issuer");

    private static Uri OrphansUri(string tail) => new($"/api/v1/health/orphaned-edit-assignments{tail}", UriKind.Relative);

    private static bool Issuer(JsonElement assignment) => assignment.GetProperty("issuerActive").GetBoolean();

    private static async Task<JsonElement> ListAssignmentAsync(HttpClient client, Scenario s, long id, EcrApiFactory app)
    {
        var list = await JsonAsync(await client.GetAsync(Assignments(s)).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
        return Assert.Single(list.GetProperty("assignments").EnumerateArray(), x => x.GetProperty("id").GetInt64() == id);
    }

    private static async Task<List<long>> OrphanIdsAsync(HttpClient client, EcrApiFactory app)
    {
        var body = await JsonAsync(await client.GetAsync(OrphansUri(string.Empty)).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
        Assert.True(body.GetProperty("count").GetInt32() >= body.GetProperty("items").GetArrayLength());
        return [.. body.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("assignmentId").GetInt64())];
    }

    /// <summary>Видавець передачі — <paramref name="issuerUserId"/>, після чого його вимкнено.</summary>
    private async Task DisabledIssuerAsync(long assignmentId, int issuerUserId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.EditAssignment SET DelegatedByUserId = {issuerUserId} WHERE Id = {assignmentId}").ConfigureAwait(false);
        await SetActiveAsync(issuerUserId, active: false).ConfigureAwait(false);
    }

    private async Task SetActiveAsync(int userId, bool active)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE sec.[User] SET IsActive = {active} WHERE Id = {userId}").ConfigureAwait(false);
    }

    private async Task<int> IssuerOfAsync(long assignmentId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.EditAssignments.AsNoTracking().Where(x => x.Id == assignmentId).Select(x => x.DelegatedByUserId)
            .SingleAsync().ConfigureAwait(false);
    }
}
