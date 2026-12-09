// tests/Ecr.Api.Tests/OwnerFlowApiTests.cs
using System.Globalization;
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

/// <summary>
/// integ-owner-flow: сценарій власника в режимі власника справжнім HTTP — власник передає аркуш місяця виконавцю → виконавець
/// бачить передачу в «моїх» і ставить «Заповнено» → власник бачить її в «очікує моєї валідації» → валідує чи повертає.
/// Документ — ОСНОВНОГО шаблону проєкту і ДРУГОГО (B74, приєднаного).
/// </summary>
/// <remarks>
/// ⛔ Мутації («build OK» у виводі кожної): див. розділ «Звіт» картки integ-owner-flow.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerFlowApiTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Password = "Api-Owner-Flow-2026!";
    private const int Period = 202601;

    private int maxProjectIdBefore;

    /// <summary>Режим власника — ознака всієї спільної бази; знімок, щоб прибрати за собою.</summary>
    public async Task InitializeAsync()
        => maxProjectIdBefore = await OwnerModeTestCleanup.CaptureAsync(sql.ConnectionString).ConfigureAwait(false);

    /// <summary>Повертає в <c>Legacy</c> усі проєкти, які цей тест перевів у режим власника.</summary>
    public async Task DisposeAsync()
        => await OwnerModeTestCleanup.ResetSinceAsync(sql.ConnectionString, maxProjectIdBefore).ConfigureAwait(false);

    /// <summary>
    /// AC-0/AC-1: виконавець бачить передачу в «Мені на заповнення» і ставить «Заповнено», власник бачить її в «очікує валідації»
    /// — для документа обох шаблонів, зі строком місяця в зрізі й без, з роллю виконавця на проєкт і без.
    /// </summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-owner-flow")]
    public async Task Виконавець_бачить_передачу_заповнює_а_власник_бачить_її_в_очікуванні(
        bool secondTemplate, bool periodInSlice, bool recipientHasProjectWrite)
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app, recipientHasProjectWrite).ConfigureAwait(true);
        var doc = secondTemplate ? w.DocB : w.DocA;
        var sheet = secondTemplate ? w.B : w.A;
        using var owner = await SignedInAsync(app, w.Owner).ConfigureAwait(true);
        using var recipient = await SignedInAsync(app, w.Recipient).ConfigureAwait(true);

        var created = await JsonAsync(
            await owner.PostAsJsonAsync(
                Assignments(doc),
                new
                {
                    slice = new { sheetCode = sheet.SheetCode, periodKey = periodInSlice ? Period : (int?)null },
                    recipientUserIds = new[] { w.Recipient.Id },
                    isExclusive = false,
                }).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();

        // Перелік передач документа (вид власника): виконавець бачить документ — позначка «Visible», не «NotVisible».
        var list = await JsonAsync(await owner.GetAsync(Assignments(doc)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var item = Assert.Single(list.GetProperty("assignments").EnumerateArray(), a => a.GetProperty("id").GetInt64() == id);
        Assert.Equal(
            "Visible",
            Assert.Single(item.GetProperty("recipients").EnumerateArray()).GetProperty("visibility").GetString());

        // Виконавець: документ у переліку, передача в «Мені на заповнення».
        var mine = await MineAsync(app, recipient).ConfigureAwait(true);
        Assert.Contains(
            mine.GetProperty("assignedToMe").EnumerateArray(),
            a => a.GetProperty("assignmentId").GetInt64() == id && a.GetProperty("documentId").GetInt64() == doc);

        var filled = await JsonAsync(
            await recipient.PostAsync(Action(doc, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Filled", filled.GetProperty("status").GetString());

        // Після «Заповнено»: у виконавця — «надіслано», у власника — «очікує моєї валідації».
        mine = await MineAsync(app, recipient).ConfigureAwait(true);
        Assert.DoesNotContain(mine.GetProperty("assignedToMe").EnumerateArray(), a => a.GetProperty("assignmentId").GetInt64() == id);
        Assert.Contains(mine.GetProperty("sentByMe").EnumerateArray(), a => a.GetProperty("assignmentId").GetInt64() == id);
        var ownerView = await MineAsync(app, owner).ConfigureAwait(true);
        Assert.Contains(ownerView.GetProperty("awaitingMyValidation").EnumerateArray(), a => a.GetProperty("assignmentId").GetInt64() == id);

        // AC-2: подія edit.filled записана в чергу листів (власник з адресою).
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var key = await db.Documents.Where(d => d.Id == doc).Select(d => d.BusinessKey).SingleAsync().ConfigureAwait(true);
            Assert.Equal(
                1,
                await db.NotificationOutbox.AsNoTracking()
                    .CountAsync(n => n.EventCode == "edit.filled" && n.Subject.Contains(key)).ConfigureAwait(true));
        }
    }

    /// <summary>
    /// AC-3: власник повертає заповнене з причиною — виконавець знову має задачу з причиною, заповнює, власник валідує; після
    /// валідації ні в кого нічого не висить. Документ обох шаблонів.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-owner-flow")]
    public async Task Власник_повертає_з_причиною_виконавець_перезаповнює_власник_валідує(bool secondTemplate)
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app, recipientHasProjectWrite: true).ConfigureAwait(true);
        var doc = secondTemplate ? w.DocB : w.DocA;
        var sheet = secondTemplate ? w.B : w.A;
        using var owner = await SignedInAsync(app, w.Owner).ConfigureAwait(true);
        using var recipient = await SignedInAsync(app, w.Recipient).ConfigureAwait(true);

        var created = await JsonAsync(
            await owner.PostAsJsonAsync(
                Assignments(doc),
                new { slice = new { sheetCode = sheet.SheetCode, periodKey = Period }, recipientUserIds = new[] { w.Recipient.Id }, isExclusive = false })
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();

        var filled = await JsonAsync(
            await recipient.PostAsync(Action(doc, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        var returned = await JsonAsync(
            await owner.PostAsJsonAsync(
                Action(doc, id, "return"),
                new { userIds = (int[]?)null, reason = "перевірте цифри", baseVersion = filled.GetProperty("version").GetString() })
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Returned", Assert.Single(returned.GetProperty("recipients").EnumerateArray()).GetProperty("status").GetString());

        var mine = await MineAsync(app, recipient).ConfigureAwait(true);
        var task = Assert.Single(mine.GetProperty("assignedToMe").EnumerateArray(), a => a.GetProperty("assignmentId").GetInt64() == id);
        Assert.Equal("Returned", task.GetProperty("status").GetString());
        Assert.Equal("перевірте цифри", task.GetProperty("returnReason").GetString());
        Assert.DoesNotContain(
            (await MineAsync(app, owner).ConfigureAwait(true)).GetProperty("awaitingMyValidation").EnumerateArray(),
            a => a.GetProperty("assignmentId").GetInt64() == id);

        filled = await JsonAsync(
            await recipient.PostAsync(Action(doc, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var validated = await JsonAsync(
            await owner.PostAsJsonAsync(Action(doc, id, "validate"), new { baseVersion = filled.GetProperty("version").GetString() })
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Validated", validated.GetProperty("status").GetString());

        foreach (var client in new[] { owner, recipient })
        {
            var view = await MineAsync(app, client).ConfigureAwait(true);
            foreach (var list in new[] { "assignedToMe", "awaitingMyValidation", "sentByMe" })
            {
                Assert.DoesNotContain(view.GetProperty(list).EnumerateArray(), a => a.GetProperty("assignmentId").GetInt64() == id);
            }
        }
    }

    /// <summary>
    /// Читач, якому аркуш закрито (<c>Deny</c> ролі), не бачить і не заповнює передачу місяця — так само, як і передачу без
    /// періоду (виконавець із забороною не відкриває її наданням).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-owner-flow")]
    public async Task Виконавець_із_забороною_на_аркуш_не_бачить_передачу_з_періодом_і_без(bool periodInSlice)
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app, recipientHasProjectWrite: true).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var roleId = await db.RoleAssignments.Where(r => r.UserId == w.Recipient.Id).Select(r => r.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Sheet, w.B.SheetDefId, GrantLevel.None, isDeny: true));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var owner = await SignedInAsync(app, w.Owner).ConfigureAwait(true);
        using var recipient = await SignedInAsync(app, w.Recipient).ConfigureAwait(true);
        var created = await JsonAsync(
            await owner.PostAsJsonAsync(
                Assignments(w.DocB),
                new
                {
                    slice = new { sheetCode = w.B.SheetCode, periodKey = periodInSlice ? Period : (int?)null },
                    recipientUserIds = new[] { w.Recipient.Id },
                    isExclusive = false,
                }).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();

        Assert.DoesNotContain(
            (await MineAsync(app, recipient).ConfigureAwait(true)).GetProperty("assignedToMe").EnumerateArray(),
            a => a.GetProperty("assignmentId").GetInt64() == id);
        Assert.Equal(
            HttpStatusCode.NotFound, (await recipient.PostAsync(Action(w.DocB, id, "fill"), null).ConfigureAwait(true)).StatusCode);
    }

    /// <summary>
    /// AC-4: заміна власника — роль <c>DocumentDeputy</c> з <c>ValidTo</c> (виданий справжнім <c>PUT /users/{id}/roles</c>) у режимі
    /// власника на документі ДРУГОГО шаблону: у строк бачить картку й таблицю, править, погоджує подане власником; після
    /// <c>ValidTo</c> — не бачить і не погоджує.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-owner-flow")]
    public async Task Заступник_із_ValidTo_бачить_править_і_погоджує_документ_власника_лише_в_строк()
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app, recipientHasProjectWrite: false).ConfigureAwait(true);
        using var admin = await SignedInAsync(app, w.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, w.Owner).ConfigureAwait(true);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Atyrau")));
        await JsonAsync(
            await admin.PutAsJsonAsync(
                new Uri($"/api/v1/users/{Num(w.Recipient.Id)}/roles", UriKind.Relative),
                new
                {
                    roleCodes = new List<string> { "DocumentDeputy" },
                    validity = new Dictionary<string, object> { ["DocumentDeputy"] = new { validFrom = today, validTo = today } },
                    scopes = new Dictionary<string, object> { ["DocumentDeputy"] = new { projects = new[] { w.A.ProjectId } } },
                }).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        int assignmentId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            assignmentId = await db.RoleAssignments
                .Where(r => r.UserId == w.Recipient.Id && r.ValidTo == today).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
        }

        using var deputy = await SignedInAsync(app, w.Recipient).ConfigureAwait(true);
        var card = new Uri($"/api/v1/documents/{Num(w.DocB)}", UriKind.Relative);

        // У строк: картка, таблиця, правка комірки, погодження поданого власником.
        var cardJson = await JsonAsync(await deputy.GetAsync(card).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(cardJson.GetProperty("actsAsDeputy").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, await EditCellAsync(deputy, w, "21").ConfigureAwait(true));
        await StepAsync(owner, w, "submit", new { sheetDefId = w.B.SheetDefId, periodKey = Period }, app).ConfigureAwait(true);
        await StepAsync(
            deputy, w, "approve", new { sheetDefId = w.B.SheetDefId, periodKey = Period, approved = true, reason = (string?)null }, app)
            .ConfigureAwait(true);

        // Після ValidTo (той самий сеанс): документа немає, правка й погодження — відмова.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var assignment = await db.RoleAssignments.SingleAsync(r => r.Id == assignmentId).ConfigureAwait(true);
            assignment.SetValidity(null, today.AddDays(-1));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        Assert.Contains(
            (await deputy.GetAsync(card).ConfigureAwait(true)).StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Contains(await EditCellAsync(deputy, w, "22").ConfigureAwait(true), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        using var reopen = await deputy.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(w.DocB)}/reopen", UriKind.Relative),
            new { sheetDefId = w.B.SheetDefId, periodKey = Period, reason = "після строку" }).ConfigureAwait(true);
        Assert.Contains(reopen.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
    }

    private async Task<HttpStatusCode> EditCellAsync(HttpClient client, World w, string value)
    {
        using var tables = await client.GetAsync(
            new Uri($"/api/v1/documents/{Num(w.DocB)}/tables?periodKey={Num(Period)}", UriKind.Relative)).ConfigureAwait(false);
        if (!tables.IsSuccessStatusCode)
        {
            return tables.StatusCode;
        }

        var table = JsonDocument.Parse(await tables.Content.ReadAsStringAsync().ConfigureAwait(false))
            .RootElement.EnumerateArray().First();
        var instance = table.GetProperty("tableInstanceId").GetInt64();
        var tableDefId = table.GetProperty("tableDefId").GetInt32();
        string column;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            column = (await db.ColumnDefs
                .Where(c => c.TableDefId == tableDefId).OrderBy(c => c.Ordinal).Select(c => c.Code).FirstAsync().ConfigureAwait(false)).ToString();
        }

        using var rows = await client.GetAsync(
            new Uri($"/api/v1/documents/{Num(w.DocB)}/tables/{Num(instance)}", UriKind.Relative)).ConfigureAwait(false);
        Assert.True(rows.IsSuccessStatusCode, $"таблиця: {rows.StatusCode}");
        var row = JsonDocument.Parse(await rows.Content.ReadAsStringAsync().ConfigureAwait(false))
            .RootElement.GetProperty("rows").EnumerateArray().First();
        var (rowKey, baseVersion) = (row.GetProperty("rowKey").GetString()!, row.GetProperty("rowVersion").GetString()!);

        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(w.DocB)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = instance,
                periodKey = Period,
                origin = "UserEdit",
                rows = new[] { new { rowKey, baseVersion, cells = new object[] { new { columnCode = column, value = (object)value } } } },
            }).ConfigureAwait(false);
        return response.StatusCode;
    }

    /// <remarks>
    /// ✎ Подання/затвердження — лише коли власний перерахунок документа після попередньої правки завершився
    /// (<see cref="DocumentRecalculationWait"/>): інакше гонитва з воротами <c>ownRecalculationPending</c> (422, CI 09.12).
    /// </remarks>
    private static async Task StepAsync(HttpClient client, World w, string step, object body, EcrApiFactory app)
    {
        await DocumentRecalculationWait.UntilSettledAsync(app, w.DocB, Period).ConfigureAwait(false);
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(w.DocB)}/{step}", UriKind.Relative), body).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.NoContent,
            $"{step}: {response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    // ── спільне ─────────────────────────────────────────────────────────────────────

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static Uri Assignments(long documentId) => new($"/api/v1/documents/{Num(documentId)}/edit-assignments", UriKind.Relative);

    private static Uri Action(long documentId, long id, string action)
        => new($"/api/v1/documents/{Num(documentId)}/edit-assignments/{Num(id)}/{action}", UriKind.Relative);

    private static async Task<JsonElement> MineAsync(EcrApiFactory app, HttpClient client)
        => await JsonAsync(
            await client.GetAsync(new Uri("/api/v1/me/edit-assignments", UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK, app).ConfigureAwait(false);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(
            response.StatusCode == status, $"{response.RequestMessage?.RequestUri}: {response.StatusCode}: {body}\n{app.ErrorsText}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, Person person)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = person.UserName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {person.UserName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<Role> NewRoleAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, params string[] permissions)
    {
        var role = new Role(EcrCode.Create($"OF_{Guid.NewGuid():N}"), Text("Owner flow test"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
        return role;
    }

    /// <summary>Проєкт A (основний шаблон A) з приєднаним шаблоном B; власник створює документи обох через API.</summary>
    private async Task<World> ArrangeAsync(EcrApiFactory app, bool recipientHasProjectWrite)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(Period, columnCount: 2, rowCount: 1).ConfigureAwait(false);
        var b = await builder.BuildAsync(Period, columnCount: 2, rowCount: 1).ConfigureAwait(false);
        await builder.OpenPeriodAsync(a).ConfigureAwait(false);
        await using var db = builder.CreateContext();

        async Task<Person> NewUserAsync(string prefix, Role? role, GrantLevel? level = null, string? email = null)
        {
            var userName = $"{prefix}_{Guid.NewGuid():N}"[..20];
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            if (email is not null)
            {
                user.SetEmail(email);
            }

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
            if (role is not null)
            {
                db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
                if (level is { } l)
                {
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, a.ProjectId, l));
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            return new Person(user.Id, userName);
        }

        var owner = await NewUserAsync(
            "ofo", await NewRoleAsync(db, "Document.View", "Document.Create", "Document.Submit").ConfigureAwait(false), GrantLevel.Submit,
            email: $"{Guid.NewGuid():N}@example.test").ConfigureAwait(false);
        var admin = await NewUserAsync(
            "ofx",
            await NewRoleAsync(
                db, "Document.View", "Project.Manage", "Security.ManageRoles", "Security.ManageUsers", "Document.ViewAll",
                "Document.AdministerAll").ConfigureAwait(false),
            GrantLevel.Manage).ConfigureAwait(false);
        var recipient = await NewUserAsync(
            "ofr",
            recipientHasProjectWrite ? await NewRoleAsync(db, "Document.View").ConfigureAwait(false) : null,
            recipientHasProjectWrite ? GrantLevel.Write : null).ConfigureAwait(false);

        using var asAdmin = await SignedInAsync(app, admin).ConfigureAwait(false);
        await JsonAsync(
            await asAdmin.PutAsJsonAsync(
                new Uri($"/api/v1/projects/{Num(a.ProjectId)}/document-access-mode", UriKind.Relative), new { mode = "OwnerScoped" })
                .ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
        foreach (var version in new[] { a.TemplateVersionId, b.TemplateVersionId })
        {
            using var attach = await asAdmin.PostAsJsonAsync(
                new Uri($"/api/v1/projects/{Num(a.ProjectId)}/templates", UriKind.Relative), new { templateVersionId = version })
                .ConfigureAwait(false);
            Assert.True(
                attach.IsSuccessStatusCode || (version == a.TemplateVersionId && attach.StatusCode == HttpStatusCode.Conflict),
                $"{attach.StatusCode}: {await attach.Content.ReadAsStringAsync().ConfigureAwait(false)}");
        }

        using var asOwner = await SignedInAsync(app, owner).ConfigureAwait(false);
        async Task<long> CreateAsync(TestDocument template)
            => (await JsonAsync(
                await asOwner.PostAsJsonAsync(
                    new Uri("/api/v1/documents", UriKind.Relative),
                    new { projectId = a.ProjectId, templateId = template.TemplateId, sheetDefIds = new[] { template.SheetDefId } })
                    .ConfigureAwait(false), HttpStatusCode.Created, app).ConfigureAwait(false)).GetProperty("documentId").GetInt64();

        var docA = await CreateAsync(a).ConfigureAwait(false);
        var docB = await CreateAsync(b).ConfigureAwait(false);

        // Документ будівника (ланцюг A) до тесту не належить.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM doc.TableRow WHERE TableInstanceId = {a.TableInstanceId}; DELETE FROM doc.TableInstance WHERE Id = {a.TableInstanceId}; DELETE FROM doc.Document WHERE Id = {a.DocumentId};")
            .ConfigureAwait(false);

        return new World(a, b, docA, docB, owner, admin, recipient);
    }

    private sealed record Person(int Id, string UserName);

    private sealed record World(TestDocument A, TestDocument B, long DocA, long DocB, Person Owner, Person Admin, Person Recipient);
}
