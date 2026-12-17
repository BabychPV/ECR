// tests/Ecr.Api.Tests/OwnerModeApiTests.HumanCase.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class OwnerModeApiTests
{
    /// <summary>
    /// integ-access-gaps AC-0 (випадок людини, P-1129-ACCESS-A) справжнім HTTP, без жодного коду шаблону чи ролі в продукті:
    /// U1 (роль «створення») створює документ і стає власником; передачею дає U2 таблицю T за місяць M → U2 бачить у переліку
    /// лише документ U1, а в ньому — лише T×M (друга таблиця й другий місяць закриті й на читання, й на запис), вносить і
    /// надсилає → погоджує U1 без ролі Approver; Approver з грантом на проєкт — ні; U3 (інший автор) документа U1 не бачить
    /// (404 і порожній перелік); адмін і окрема роль «бачити всі документи» (лише Document.ViewAll) бачать обидва документи.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ (кожна «build OK», червоно, 17.12): M1 <c>AccessProfile.SeesDocument</c> без <c>owner == UserId</c>;
    /// M2 <c>SeesDocumentsOf</c> у режимі власника без <c>Document.ViewAll</c>; M3 <c>DocumentParticipation.LevelAtColumn</c>
    /// без умови таблиці передачі; M4 <c>DocumentParticipation.PeriodMatches</c> завжди <c>true</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task AC0_власник_дає_виконавцю_таблицю_за_місяць_і_погоджує_решта_бачать_за_роллю()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var built = s.Built!;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var february = await builder.AddPeriodInstanceAsync(built, new PeriodKey(s.PeriodKey + 1)).ConfigureAwait(true);
        var second = await builder.AddTableAsync(built, TableLayoutKind.PerPeriodInstance, monthColumns: 0).ConfigureAwait(true);
        string tableCode;
        Person approver, viewAll;
        await using (var db = builder.CreateContext())
        {
            // Обидва місяці відкриті: відмова за іншим місяцем — від області передачі, не від стану періоду.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {s.ProjectId} AND PeriodKey IN ({s.PeriodKey}, {february.PeriodKey.Value})")
                .ConfigureAwait(true);
            tableCode = (await db.TableDefs.Where(t => t.Id == built.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(true)).ToString();
            approver = await PersonAsync(db, s.ProjectId, "omp", GrantLevel.Approve, "Document.View", "Document.Submit").ConfigureAwait(true);
            viewAll = await PersonAsync(db, s.ProjectId, "omv", null, "Document.View", "Document.ViewAll").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var u1 = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var u2 = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var u3 = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        using var appr = await SignedInAsync(app, approver).ConfigureAwait(true);
        using var all = await SignedInAsync(app, viewAll).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        // U1 створює документ — власник (у тому ж проєкті є й документ сценарію, теж U1).
        var createdDoc = await JsonAsync(
            await u1.PostAsJsonAsync(
                new Uri("/api/v1/documents", UriKind.Relative),
                new { projectId = s.ProjectId, sheetDefIds = new[] { s.SheetDefId } }).ConfigureAwait(true),
            HttpStatusCode.Created, app).ConfigureAwait(true);
        var newDoc = createdDoc.GetProperty("documentId").GetInt64();
        var newCard = await JsonAsync(await u1.GetAsync(DocUri(newDoc, string.Empty)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Owner", newCard.GetProperty("myAccess").GetString());

        // U1 передає U2 таблицю T за місяць M.
        var assignment = await JsonAsync(
            await u1.PostAsJsonAsync(
                Assignments(s),
                new
                {
                    slice = new { sheetCode = s.SheetCode, tableCode, periodKey = s.PeriodKey },
                    recipientUserIds = new[] { s.Executor.Id },
                    isExclusive = true,
                }).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = assignment.GetProperty("id").GetInt64();

        // U2: у переліку — лише документ сценарію; новий документ U1 — 404.
        Assert.Equal([s.DocumentId], await ListedAsync(u2, s, app).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NotFound, (await u2.GetAsync(DocUri(newDoc, string.Empty)).ConfigureAwait(true)).StatusCode);

        // U2: T×M читається й пишеться; T за інший місяць і друга таблиця — ні.
        Assert.Equal(HttpStatusCode.OK, (await u2.GetAsync(TableUri(s, built.TableInstanceId)).ConfigureAwait(true)).StatusCode);
        Assert.False((await u2.GetAsync(TableUri(s, february.TableInstanceId)).ConfigureAwait(true)).IsSuccessStatusCode, "T × інший місяць");
        Assert.False((await u2.GetAsync(TableUri(s, second.TableInstanceId)).ConfigureAwait(true)).IsSuccessStatusCode, "друга таблиця");
        var (patched, patchBody) = await PatchAsync(u2, s, built.TableInstanceId, s.PeriodKey, u1).ConfigureAwait(true);
        Assert.True(patched == HttpStatusCode.OK, $"запис T×M: {patched}: {patchBody}\n{app.ErrorsText}");
        Assert.False((await PatchAsync(u2, s, february.TableInstanceId, february.PeriodKey.Value, u1).ConfigureAwait(true)).Status == HttpStatusCode.OK, "запис T × інший місяць");
        Assert.False((await PatchAsync(u2, s, second.TableInstanceId, s.PeriodKey, u1).ConfigureAwait(true)).Status == HttpStatusCode.OK, "запис другої таблиці");

        // U2 надсилає; Approver з грантом на проєкт — документа не бачить і не погоджує; U1 (без ролі Approver) погоджує.
        var filled = await JsonAsync(await u2.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var version = filled.GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await appr.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await appr.PostAsJsonAsync(Action(s, id, "validate"), new { baseVersion = version }).ConfigureAwait(true)).StatusCode);
        Assert.Empty(await ListedAsync(appr, s, app).ConfigureAwait(true));
        var validated = await JsonAsync(
            await u1.PostAsJsonAsync(Action(s, id, "validate"), new { baseVersion = version }).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Validated", validated.GetProperty("status").GetString());

        // U3 (інший автор із тією самою роллю): документів U1 немає.
        Assert.Equal(HttpStatusCode.NotFound, (await u3.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await u3.GetAsync(DocUri(newDoc, string.Empty)).ConfigureAwait(true)).StatusCode);
        Assert.Empty(await ListedAsync(u3, s, app).ConfigureAwait(true));

        // Адмін і роль «бачити всі документи» (без гранта на проєкт): обидва документи й обидві таблиці.
        foreach (var reader in new[] { admin, all })
        {
            Assert.Equal([s.DocumentId, newDoc], await ListedAsync(reader, s, app).ConfigureAwait(true));
            var card = await JsonAsync(await reader.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
            Assert.Equal("ViewAll", card.GetProperty("myAccess").GetString());
            Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(TableUri(s, second.TableInstanceId)).ConfigureAwait(true)).StatusCode);
        }

        // «Бачити всі» — лише бачити: без ApproveAny не погоджує і передач не видає.
        Assert.Equal(HttpStatusCode.Forbidden, (await all.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true)).StatusCode);
    }

    private static Uri DocUri(long documentId, string tail)
        => new($"/api/v1/documents/{Num(documentId)}{tail}", UriKind.Relative);

    private static Uri TableUri(Scenario s, long instance) => DocUri(s.DocumentId, $"/tables/{Num(instance)}");

    private static async Task<List<long>> ListedAsync(HttpClient client, Scenario s, EcrApiFactory app)
    {
        var list = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/documents?projectId={Num(s.ProjectId)}&limit=200", UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK, app).ConfigureAwait(false);
        return [.. list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).Order()];
    }

    /// <summary>Правка першої текстової комірки першого рядка екземпляра; рядок і версію читає власник <paramref name="reader"/>.</summary>
    private async Task<(HttpStatusCode Status, string Body)> PatchAsync(HttpClient client, Scenario s, long instance, int periodKey, HttpClient reader)
    {
        string column;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            column = (await db.ColumnDefs
                .Where(c => db.TableInstances.Any(t => t.Id == instance && t.TableDefId == c.TableDefId))
                .OrderBy(c => c.Ordinal).Select(c => c.Code).FirstAsync().ConfigureAwait(false)).ToString();
        }

        using var table = await reader.GetAsync(TableUri(s, instance)).ConfigureAwait(false);
        Assert.True(table.IsSuccessStatusCode, $"власник читає {instance}: {table.StatusCode}");
        var row = JsonDocument.Parse(await table.Content.ReadAsStringAsync().ConfigureAwait(false))
            .RootElement.GetProperty("rows").EnumerateArray().First();
        using var response = await client.PatchAsJsonAsync(
            DocUri(s.DocumentId, "/cells"),
            new
            {
                tableInstanceId = instance,
                periodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = row.GetProperty("rowKey").GetString(),
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new object[] { new { columnCode = column, value = (object)"AC-0" } },
                    },
                },
            }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<Person> PersonAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, int projectId, string prefix, GrantLevel? level, params string[] permissions)
    {
        var userName = $"{prefix}_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"OM_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Owner mode AC-0" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        if (level is { } l)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, l));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Person(user.Id, userName);
    }
}
