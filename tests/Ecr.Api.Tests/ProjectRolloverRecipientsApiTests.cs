// tests/Ecr.Api.Tests/ProjectRolloverRecipientsApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// ✎ project-window (етап 6, §9 п.1, п.7): отримувачі сповіщень переходу року і пошук користувачів — наскрізно: вхід,
/// HTTP, справжній SQL (таблиця поза моделлю EF).
/// </summary>
/// <remarks>Права: перелік проєкту — <c>Project.Manage</c> і грант Manage (грант Read — 403); системні типові — глобальне
/// <c>Project.Manage</c>; пошук — <c>Security.ManageUsers</c> або (✎ 15.12) <c>Project.Manage</c> без адрес пошти.</remarks>
[Collection("SqlServer")]
public sealed class ProjectRolloverRecipientsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Rollover-Recipients-2026!";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Перелік_проєкту_зберігається_замінюється_і_показує_хто_отримає_зараз()
    {
        var s = await ArrangeAsync(["Project.Manage", "Document.View"], GrantLevel.Manage);
        // ⛔ S-4 (аудит 17.12): чинні отримувачі — лише ті, хто проєкт бачить; отримувач переліку тут бачить (грант Read).
        await GrantReadAsync(s.OtherUserId, s.ProjectId);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        // Переліку немає → «як у системі» (системних теж немає для цього проєкту — їх не задаємо) → власник.
        await ExecuteAsync($"UPDATE doc.Project SET OwnerUserId = {s.UserId} WHERE Id = {s.ProjectId}");
        var empty = await JsonAsync(app, await client.GetAsync(Url(s.ProjectId)));
        Assert.Empty(empty.GetProperty("recipients").EnumerateArray());
        Assert.False(empty.GetProperty("mailConfigured").GetBoolean());
        if (await ScalarAsync("SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId IS NULL") == 0)
        {
            Assert.Equal("Owner", empty.GetProperty("effectiveSource").GetString());
            Assert.Equal(s.UserId, empty.GetProperty("effective")[0].GetProperty("userId").GetInt32());
        }

        // Користувач (двічі — зводиться, канали «або») і роль.
        var saved = await JsonAsync(app, await client.PutAsJsonAsync(Url(s.ProjectId), new
        {
            recipients = new object[]
            {
                new { userId = s.OtherUserId, email = true, myTasks = false },
                new { userId = s.OtherUserId, email = false, myTasks = true },
                new { roleId = s.RoleId, email = false, myTasks = true },
            },
        }));
        var rows = saved.GetProperty("recipients").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(s.OtherUserId, rows[0].GetProperty("userId").GetInt32());
        Assert.True(rows[0].GetProperty("email").GetBoolean() && rows[0].GetProperty("myTasks").GetBoolean());
        Assert.True(rows[0].GetProperty("hasEmail").GetBoolean());
        Assert.Equal(s.RoleId, rows[1].GetProperty("roleId").GetInt32());
        Assert.Equal("Project", saved.GetProperty("effectiveSource").GetString());

        // Носій ролі — сам користувач сесії: у чинних отримувачах обидва.
        var effective = saved.GetProperty("effective").EnumerateArray().Select(e => e.GetProperty("userId").GetInt32()).Order().ToList();
        Assert.Equal(new[] { s.UserId, s.OtherUserId }.Order().ToList(), effective);
        Assert.Equal(2L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {s.ProjectId} AND Operation = N'ChangeRolloverRecipients'"));

        // Порожній перелік — знову «як у системі»; рядків проєкту немає.
        await JsonAsync(app, await client.PutAsJsonAsync(Url(s.ProjectId), new { recipients = Array.Empty<object>() }));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId = {s.ProjectId}"));
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [InlineData("both", "err.ECR-REQ-0422.rolloverRecipientInvalid")]
    [InlineData("none", "err.ECR-REQ-0422.rolloverRecipientInvalid")]
    [InlineData("noChannel", "err.ECR-REQ-0422.rolloverRecipientNoChannel")]
    [InlineData("unknown", "err.ECR-REQ-0422.rolloverRecipientUnknown")]
    public async Task Неправильний_рядок_переліку_422_і_нічого_не_пише(string kind, string messageKey)
    {
        var s = await ArrangeAsync(["Project.Manage", "Document.View"], GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        object row = kind switch
        {
            "both" => new { userId = s.UserId, roleId = s.RoleId, email = true, myTasks = true },
            "none" => new { email = true, myTasks = true },
            "noChannel" => new { userId = s.UserId, email = false, myTasks = false },
            _ => new { userId = int.MaxValue, email = true, myTasks = true },
        };

        var response = await client.PutAsJsonAsync(Url(s.ProjectId), new { recipients = new[] { row } });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}");
        Assert.Equal(messageKey, JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId = {s.ProjectId}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Права_перелік_проєкту_вимагає_гранта_Manage_системні_Project_Manage_пошук_Security_ManageUsers()
    {
        // Право є, але грант на проєкт лише Read — перелік проєкту закритий.
        var reader = await ArrangeAsync(["Project.Manage", "Document.View"], GrantLevel.Read);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, reader.UserName);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(reader.ProjectId))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync(Url(reader.ProjectId), new { recipients = Array.Empty<object>() })).StatusCode);

        // ✎ 15.12: глобальне Project.Manage (редактор системних типових) — пошук є, але без адрес пошти і без пошуку за адресою.
        var managerFound = await JsonAsync(app, await client.GetAsync(Search(reader.Tag)));
        var managerRow = Assert.Single(managerFound.EnumerateArray(), u => u.GetProperty("id").GetInt32() == reader.OtherUserId);
        Assert.Equal($"rrt_{reader.Tag}", managerRow.GetProperty("userName").GetString());
        Assert.Equal("Recipient " + reader.Tag, managerRow.GetProperty("displayName").GetString());
        Assert.Equal(JsonValueKind.Null, managerRow.GetProperty("email").ValueKind);
        Assert.DoesNotContain("@example.test", managerFound.GetRawText(), StringComparison.Ordinal);
        Assert.Empty((await JsonAsync(app, await client.GetAsync(Search($"{reader.Tag}@example")))).EnumerateArray());

        // Без Project.Manage і без Security.ManageUsers — системні типові і пошук закриті.
        var viewer = await ArrangeAsync(["Document.View"], GrantLevel.Manage);
        var viewerClient = await SignInAsync(app, viewer.UserName);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync(Defaults)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewerClient.PutAsJsonAsync(Defaults, new { recipients = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync(Search(viewer.Tag))).StatusCode);

        // Керування користувачами — пошук знаходить за тегом логіна і за адресою, з адресою; без хеша пароля.
        var admin = await ArrangeAsync(["Security.ManageUsers"], GrantLevel.Read);
        var adminClient = await SignInAsync(app, admin.UserName);
        var response = await adminClient.GetAsync(Search(admin.Tag));
        var found = await JsonAsync(app, response);
        var adminRow = Assert.Single(found.EnumerateArray(), u => u.GetProperty("id").GetInt32() == admin.OtherUserId);
        Assert.Equal($"rrt_{admin.Tag}@example.test", adminRow.GetProperty("email").GetString());
        Assert.DoesNotContain("password", found.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            (await JsonAsync(app, await adminClient.GetAsync(Search($"{admin.Tag}@example")))).EnumerateArray(),
            u => u.GetProperty("id").GetInt32() == admin.OtherUserId);
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await adminClient.GetAsync(new Uri($"/api/v1/users/search?q=x&limit=51", UriKind.Relative))).StatusCode);
    }

    /// <summary>
    /// ✎ 15.12: роль з ОБЛАСТЮ (лише проєкт сценарію) з <c>Project.Manage</c> — пошук є, коли на цей проєкт грант Manage
    /// (такий менеджер відкриває редактор отримувачів проєкту), і 403, коли грант лише Read.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [InlineData(GrantLevel.Manage, HttpStatusCode.OK)]
    [InlineData(GrantLevel.Read, HttpStatusCode.Forbidden)]
    public async Task Пошук_для_менеджера_проєкту_з_областю_вимагає_гранта_Manage_і_ховає_адреси(
        GrantLevel level, HttpStatusCode expected)
    {
        var s = await ArrangeAsync(["Project.Manage", "Document.View"], level, scoped: true);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var response = await client.GetAsync(Search(s.Tag));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        if (expected == HttpStatusCode.OK)
        {
            var row = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray(), u => u.GetProperty("id").GetInt32() == s.OtherUserId);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("email").ValueKind);
            Assert.DoesNotContain("@example.test", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Системні_типові_зберігаються_окремо_від_проєктів_і_пишуть_журнал_безпеки()
    {
        var s = await ArrangeAsync(["Project.Manage", "Document.View"], GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);
        var before = await JsonAsync(app, await client.GetAsync(Defaults));
        var previous = before.GetProperty("recipients").EnumerateArray()
            .Select(r => new
            {
                userId = r.GetProperty("userId").ValueKind == JsonValueKind.Null ? (int?)null : r.GetProperty("userId").GetInt32(),
                roleId = r.GetProperty("roleId").ValueKind == JsonValueKind.Null ? (int?)null : r.GetProperty("roleId").GetInt32(),
                email = r.GetProperty("email").GetBoolean(),
                myTasks = r.GetProperty("myTasks").GetBoolean(),
            })
            .ToList();

        try
        {
            var saved = await JsonAsync(app, await client.PutAsJsonAsync(Defaults, new
            {
                recipients = new object[] { new { roleId = s.RoleId, email = true, myTasks = true } },
            }));
            Assert.Equal(JsonValueKind.Null, saved.GetProperty("projectId").ValueKind);
            Assert.Equal(JsonValueKind.Null, saved.GetProperty("effectiveSource").ValueKind);
            Assert.Equal(s.RoleId, saved.GetProperty("recipients")[0].GetProperty("roleId").GetInt32());
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId IS NULL AND RoleId = {s.RoleId}"));
            Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient WHERE ProjectId = {s.ProjectId}"));
            Assert.True(await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'ProjectRolloverRecipientsUpdated' AND ChangedByUserId = {s.UserId}") >= 1);

            // Проєкт без власного переліку бере системні: носій ролі — сам користувач сесії.
            var project = await JsonAsync(app, await client.GetAsync(Url(s.ProjectId)));
            Assert.Equal("System", project.GetProperty("effectiveSource").GetString());
            Assert.Contains(project.GetProperty("effective").EnumerateArray(), e => e.GetProperty("userId").GetInt32() == s.UserId);
        }
        finally
        {
            // ⚠ Системні типові — спільні для бази: повертаємо як було, щоб не впливати на інші тести.
            await JsonAsync(app, await client.PutAsJsonAsync(Defaults, new { recipients = previous }));
        }
    }

    private static readonly Uri Defaults = new("/api/v1/settings/project-rollover/recipients", UriKind.Relative);

    private static Uri Url(int projectId) => new($"/api/v1/projects/{projectId}/rollover/recipients", UriKind.Relative);

    private static Uri Search(string text) => new($"/api/v1/users/search?q={Uri.EscapeDataString(text)}", UriKind.Relative);

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>
    /// Проєкт будівника; користувач сесії з роллю (права <paramref name="permissions"/>, грант <paramref name="level"/> на
    /// проєкт); другий користувач із поштою (логін містить тег); чужий проєкт. <paramref name="scoped"/> — роль з
    /// областю «лише проєкт сценарію».
    /// </summary>
    private async Task<Scenario> ArrangeAsync(IEnumerable<string> permissions, GrantLevel level, bool scoped = false)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];

        await using var db = Context();
        var userName = $"rr_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        user.SetEmail($"{userName}@example.test");
        var otherName = $"rrt_{tag}";
        var otherUser = new User(otherName, "Recipient " + tag, AuthProvider.Local);
        otherUser.SetPassword(new PasswordHasher().Hash(Password));
        otherUser.SetEmail($"{otherName}@example.test");
        db.Users.AddRange(user, otherUser);
        var role = new Role(EcrCode.Create($"RR_{tag}".ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Recipients" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        var assignment = new RoleAssignment(role.Id, user.Id, null);
        if (scoped)
        {
            assignment.SetScope(RoleAssignmentScope.Create([doc.ProjectId]));
        }

        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        await db.SaveChangesAsync();

        return new Scenario(doc.ProjectId, other.ProjectId, user.Id, userName, otherUser.Id, role.Id, tag);
    }

    /// <summary>Окрема роль із грантом <c>Read</c> на проєкт — користувач проєкт бачить.</summary>
    private async Task GrantReadAsync(int userId, int projectId)
    {
        await using var db = Context();
        var role = new Role(
            EcrCode.Create($"RRR_{Guid.NewGuid():N}"[..20].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Recipients reader" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Read));
        await db.SaveChangesAsync();
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<long> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Scenario(
        int ProjectId, int OtherProjectId, int UserId, string UserName, int OtherUserId, int RoleId, string Tag);
}
