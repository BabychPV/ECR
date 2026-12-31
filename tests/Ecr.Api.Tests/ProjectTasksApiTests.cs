// tests/Ecr.Api.Tests/ProjectTasksApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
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
/// ✎ project-window (етап 6, §9 п.5): «Завдання проєктів» (<c>GET /api/v1/me/project-tasks</c>) справжнім HTTP на справжній
/// базі — вхід, форма відповіді, курсор; «активувати проєкт» і «джерело на рік» через справжні сховища (проєкти, власник
/// попередника, прив'язки потоку й записи років): показано, зникає, щойно умову виконано, і не показано без права.
/// </summary>
[Collection("SqlServer")]
public sealed class ProjectTasksApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Tasks-2026!";
    private const string Route = "/api/v1/me/project-tasks";

    /// <summary>Вкладка «Lifecycle» і її кнопки: маршрут, керування (Document.View — завжди).</summary>
    private static readonly string[] LifecycleRights = ["Project.Manage", "Period.Configure"];

    /// <summary>Сторінка «Зовнішні розрахунки» і запис проєкту-джерела на рік.</summary>
    private static readonly string[] SourceRights = ["Calculation.View", "Integration.Manage", "Calculation.ManageSourceBinding"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Без_входу_401_зіпсований_курсор_422()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync().ConfigureAwait(true);
        var user = await NewUserAsync(doc.ProjectId, GrantLevel.Manage).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var anonymous = app.CreateClient();
        var response = await anonymous.GetAsync(new Uri(Route, UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        using var client = await SignedInAsync(app, user.UserName).ConfigureAwait(true);
        var bad = await JsonAsync(
                await client.GetAsync(new Uri(Route + "?cursor=x", UriKind.Relative)).ConfigureAwait(true),
                HttpStatusCode.UnprocessableEntity, app)
            .ConfigureAwait(true);
        Assert.Contains("projectTasksCursorInvalid", bad.GetRawText(), StringComparison.Ordinal);

        var page = await PageAsync(app, client).ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Array, page.GetProperty("items").ValueKind);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Активувати_чернетку_власнику_попередника_і_зникає_після_активації()
    {
        var predecessor = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync().ConfigureAwait(true);
        var draft = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync().ConfigureAwait(true);
        var owner = await NewUserAsync(draft.ProjectId, GrantLevel.Manage, LifecycleRights).ConfigureAwait(true);
        var stranger = await NewUserAsync(predecessor.ProjectId, GrantLevel.Manage, LifecycleRights).ConfigureAwait(true);

        // ⛔ Власник попередника теж, але без права маршруту вкладок проєкту (Period.Configure): посилання дало б 403.
        var noRoute = await NewUserAsync(draft.ProjectId, GrantLevel.Manage, ["Project.Manage"]).ConfigureAwait(true);

        // Власник попередника — запасний отримувач переходу року (переліку немає) з каналом «Мої завдання».
        await ExecuteAsync(predecessor.ProjectId, draft.ProjectId, owner.Id, """
            UPDATE doc.Project SET OwnerUserId = @owner WHERE Id = @predecessor;
            UPDATE doc.Project SET Status = 0, PredecessorProjectId = @predecessor WHERE Id = @draft;
            """).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var ownerClient = await SignedInAsync(app, owner.UserName).ConfigureAwait(true);
        using var strangerClient = await SignedInAsync(app, stranger.UserName).ConfigureAwait(true);
        using var noRouteClient = await SignedInAsync(app, noRoute.UserName).ConfigureAwait(true);

        var item = Assert.Single(
            await ItemsAsync(app, ownerClient).ConfigureAwait(true), i => i.GetProperty("kind").GetString() == "ActivateProject");
        Assert.Equal(draft.ProjectId, item.GetProperty("projectId").GetInt32());
        Assert.Equal(2026, item.GetProperty("year").GetInt32());
        Assert.False(string.IsNullOrEmpty(item.GetProperty("projectCode").GetString()));
        Assert.Equal(0, item.GetProperty("streams").GetInt32());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("calcSubjectId").ValueKind);

        // ⛔ Чернетку не бачить — завдання немає, хоч він і керує попередником.
        Assert.DoesNotContain(
            await ItemsAsync(app, strangerClient).ConfigureAwait(true), i => i.GetProperty("kind").GetString() == "ActivateProject");

        // Власником попередника стає користувач без права маршруту — завдання для нього немає.
        await ExecuteAsync(predecessor.ProjectId, draft.ProjectId, noRoute.Id, "UPDATE doc.Project SET OwnerUserId = @owner WHERE Id = @predecessor;")
            .ConfigureAwait(true);
        Assert.Empty(await ItemsAsync(app, noRouteClient).ConfigureAwait(true));
        await ExecuteAsync(predecessor.ProjectId, draft.ProjectId, owner.Id, "UPDATE doc.Project SET OwnerUserId = @owner WHERE Id = @predecessor;")
            .ConfigureAwait(true);

        await ExecuteAsync(predecessor.ProjectId, draft.ProjectId, owner.Id, "UPDATE doc.Project SET Status = 1 WHERE Id = @draft;")
            .ConfigureAwait(true);
        Assert.DoesNotContain(
            await ItemsAsync(app, ownerClient).ConfigureAwait(true), i => i.GetProperty("kind").GetString() == "ActivateProject");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Джерело_на_рік_керівнику_і_зникає_після_запису_року()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync().ConfigureAwait(true);
        var manager = await NewUserAsync(doc.ProjectId, GrantLevel.Read, SourceRights).ConfigureAwait(true);

        // ⛔ Керівник проєкту з усіма правами вкладок, але без прав запису року: призначити джерело не зможе.
        var reader = await NewUserAsync(doc.ProjectId, GrantLevel.Manage, LifecycleRights).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        int subjectId;
        await using (var db = Context())
        {
            var source = new DataSource(EcrCode.Create("MTSRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            var methodology = new Methodology(EcrCode.Create("MT_" + tag), Name("my tasks"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var subject = new CalcSubject(
                "MT_" + tag, "My tasks " + tag, source.Id,
                "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
                "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
            db.CalcSubjects.Add(subject);
            await db.SaveChangesAsync().ConfigureAwait(true);

            // Торік джерело було задане (потік читає документи), на 2026 — ні.
            db.CalcSubjectProjects.Add(new CalcSubjectProject(subject.Id, doc.ProjectId, 0, 0));
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subject.Id, 2025, doc.ProjectId));
            await db.SaveChangesAsync().ConfigureAwait(true);
            subjectId = subject.Id;
        }

        using var app = new EcrApiFactory(sql);
        using var managerClient = await SignedInAsync(app, manager.UserName).ConfigureAwait(true);
        using var readerClient = await SignedInAsync(app, reader.UserName).ConfigureAwait(true);

        var item = Assert.Single(
            await ItemsAsync(app, managerClient).ConfigureAwait(true), i => i.GetProperty("kind").GetString() == "AssignYearSource");
        Assert.Equal(doc.ProjectId, item.GetProperty("projectId").GetInt32());
        Assert.Equal(2026, item.GetProperty("year").GetInt32());
        Assert.Equal(1, item.GetProperty("streams").GetInt32());
        Assert.Equal(subjectId, item.GetProperty("calcSubjectId").GetInt32());
        Assert.Equal("MT_" + tag, item.GetProperty("calcSubjectCode").GetString());

        // ⛔ Без прав запису року — завдання немає.
        Assert.Empty(await ItemsAsync(app, readerClient).ConfigureAwait(true));

        await using (var db = Context())
        {
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subjectId, 2026, doc.ProjectId));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        Assert.DoesNotContain(
            await ItemsAsync(app, managerClient).ConfigureAwait(true), i => i.GetProperty("kind").GetString() == "AssignYearSource");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Проєкт_джерело_без_наступника_після_переходу_року_і_зникає_після_запису_нового_року()
    {
        // ✎ §7.7: потік НЕ прив'язаний до проєкту нового року; останній рік із джерелом — поточний (від годинника, щоб
        // тест не старів), проєкт-джерело наступника не має.
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync().ConfigureAwait(true);
        var admin = await NewUserAsync(doc.ProjectId, GrantLevel.Read, SourceRights).ConfigureAwait(true);
        var reader = await NewUserAsync(doc.ProjectId, GrantLevel.Manage, LifecycleRights).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var lastYear = (short)DateTime.UtcNow.Year;
        var newYear = (short)(lastYear + 1);

        int subjectId;
        await using (var db = Context())
        {
            var source = new DataSource(EcrCode.Create("MTNS_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            var methodology = new Methodology(EcrCode.Create("MTN_" + tag), Name("my tasks"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var subject = new CalcSubject(
                "MTN_" + tag, "No successor " + tag, source.Id,
                "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
                "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
            db.CalcSubjects.Add(subject);
            await db.SaveChangesAsync().ConfigureAwait(true);

            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subject.Id, lastYear, doc.ProjectId));
            await db.SaveChangesAsync().ConfigureAwait(true);
            subjectId = subject.Id;

            // The new year begins at the site: with the zone of the site the last year of UTC would be over five hours earlier.
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET TimeZoneId = N'UTC' WHERE Id = {doc.ProjectId}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var adminClient = await SignedInAsync(app, admin.UserName).ConfigureAwait(true);
        using var readerClient = await SignedInAsync(app, reader.UserName).ConfigureAwait(true);

        // Новий рік не почався, переходу року ще не було — наступник ще може з'явитися сам.
        Assert.DoesNotContain(
            await ItemsAsync(app, adminClient).ConfigureAwait(true), i => IsNoSuccessor(i, doc.ProjectId));

        // Перехід року відбувся без наступника (рядок doc.ProjectRollover, «пропущено»).
        await using (var db = Context())
        {
            db.ProjectRollovers.Add(new ProjectRollover(doc.ProjectId, newYear, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var item = Assert.Single(await ItemsAsync(app, adminClient).ConfigureAwait(true), i => IsNoSuccessor(i, doc.ProjectId));
        Assert.Equal((int)newYear, item.GetProperty("year").GetInt32());
        Assert.Equal(1, item.GetProperty("streams").GetInt32());
        Assert.Equal(subjectId, item.GetProperty("calcSubjectId").GetInt32());
        Assert.Equal("MTN_" + tag, item.GetProperty("calcSubjectCode").GetString());
        Assert.False(string.IsNullOrEmpty(item.GetProperty("projectCode").GetString()));

        // ⛔ Без прав запису року — завдання немає.
        Assert.DoesNotContain(
            await ItemsAsync(app, readerClient).ConfigureAwait(true), i => IsNoSuccessor(i, doc.ProjectId));

        await using (var db = Context())
        {
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subjectId, newYear, doc.ProjectId));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        Assert.DoesNotContain(
            await ItemsAsync(app, adminClient).ConfigureAwait(true), i => IsNoSuccessor(i, doc.ProjectId));
    }

    private static bool IsNoSuccessor(JsonElement item, int projectId)
        => item.GetProperty("kind").GetString() == "SourceProjectNoSuccessor"
           && item.GetProperty("projectId").GetInt32() == projectId;

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    private async Task ExecuteAsync(int predecessor, int draft, int owner, string sqlText)
    {
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync(
                sqlText,
                new Microsoft.Data.SqlClient.SqlParameter("@predecessor", predecessor),
                new Microsoft.Data.SqlClient.SqlParameter("@draft", draft),
                new Microsoft.Data.SqlClient.SqlParameter("@owner", owner))
            .ConfigureAwait(false);
    }

    private static async Task<List<JsonElement>> ItemsAsync(EcrApiFactory app, HttpClient client)
    {
        var page = await PageAsync(app, client).ConfigureAwait(false);
        return [.. page.GetProperty("items").EnumerateArray().Select(e => e.Clone())];
    }

    private static async Task<JsonElement> PageAsync(EcrApiFactory app, HttpClient client)
        => await JsonAsync(
                await client.GetAsync(new Uri(Route, UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app)
            .ConfigureAwait(false);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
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

    private async Task<(int Id, string UserName)> NewUserAsync(int projectId, GrantLevel level, string[]? permissions = null)
    {
        await using var db = Context();
        var userName = $"mt_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"MT_{Guid.NewGuid():N}"), Name("Project tasks test"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        foreach (var permission in permissions ?? [])
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, level));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (user.Id, userName);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
