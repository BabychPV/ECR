// tests/Ecr.Api.Tests/CalcSubjectSourceYearsApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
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
/// ✎ project-window (екран «рік → проєкт-джерело»): записи <c>calc.CalcSubjectSourceProject</c> з екрана — перелік,
/// додавання чи заміна проєкту на рік, видалення; права, перевірки проєкту й року, журнал. Наскрізно: справжній SQL, вхід,
/// HTTP. Проєкт будівника — 2026 рік (01.01–31.12).
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>CalcSubjectService.RemoveSourceYearAsync</c> не відмовляти на погоджених місяцях — червоний
/// <see cref="Рік_із_погодженими_місяцями_не_видаляється_й_не_заміняється"/>; у <c>SetSourceYearAsync</c> не перевіряти
/// <c>Covers</c> — червоний <see cref="Проєкт_мусить_існувати_бути_видимим_не_в_архіві_й_відповідати_рокові"/>; писати
/// журнал і для того самого проєкту — червоний <see cref="Додавання_заміна_й_видалення_пишуть_журнал_а_повтор_нічого_не_змінює"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectSourceYearsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Source-Years-2026!";

    private const string ApprovedKey = "err.ECR-CALC-0409.calcSubjectSourceYearApproved";

    private static readonly string[] Viewer = ["Calculation.View"];

    private static readonly string[] Manager = ["Calculation.View", "Integration.Manage", "Calculation.ManageSourceBinding"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Перелік_відкриває_право_перегляду_а_зміну_лише_обидва_права_потоку()
    {
        var viewer = await ArrangeAsync(Viewer, GrantLevel.Read);
        var stream = await StreamAsync(viewer.Tag, "P");
        await ExecuteAsync($"INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2026, {viewer.ProjectId})");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, viewer.UserName);

        var list = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        Assert.False(list.GetProperty("canManage").GetBoolean());
        var row = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(2026, row.GetProperty("year").GetInt32());
        Assert.Equal(viewer.ProjectId, row.GetProperty("projectId").GetInt32());

        // Лише перегляд, і лише одне з двох прав потоку — змінювати не можна.
        var half = await ArrangeAsync(["Calculation.View", "Integration.Manage"], GrantLevel.Read);
        foreach (var (who, projectId) in new[] { (client, viewer.ProjectId), (await SignInAsync(app, half.UserName), half.ProjectId) })
        {
            foreach (var response in new[]
                     {
                         await who.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId }),
                         await who.DeleteAsync(Year(stream.Id, 2026)),
                         await who.GetAsync(Candidates(stream.Id, 2026)),
                     })
            {
                var body = await response.Content.ReadAsStringAsync();
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
                Assert.Equal("ECR-AUTH-0403", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());
            }
        }

        Assert.Equal(viewer.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Парний «дозволено»: обидва права — той самий запит проходить.
        var manager = await ArrangeAsync(Manager, GrantLevel.Read);
        var allowed = await JsonAsync(
            app, await (await SignInAsync(app, manager.UserName)).PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = manager.ProjectId }));
        Assert.True(allowed.GetProperty("canManage").GetBoolean());
        Assert.Equal(manager.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Додавання_заміна_й_видалення_пишуть_журнал_а_повтор_нічого_не_змінює()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "W");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var empty = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        Assert.True(empty.GetProperty("canManage").GetBoolean());

        // Додавання.
        var added = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId }));
        var row = Assert.Single(added.GetProperty("items").EnumerateArray());
        Assert.Equal((2026, s.ProjectId, false, 0), (
            row.GetProperty("year").GetInt32(), row.GetProperty("projectId").GetInt32(),
            row.GetProperty("projectArchived").GetBoolean(), row.GetProperty("approvedMonths").GetInt32()));
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Set")));

        // Той самий проєкт ще раз — без змін і без запису в журнал.
        var same = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId }));
        Assert.Single(same.GetProperty("items").EnumerateArray());
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}"));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id)));

        // Заміна проєкту: рядок той самий, проєкт інший; у журналі — що було й що стало.
        var replaced = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other }));
        Assert.Equal(other, Assert.Single(replaced.GetProperty("items").EnumerateArray()).GetProperty("projectId").GetInt32());
        Assert.Equal(other, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(1L, await ScalarAsync(
            AuditCount(stream.Id, "Set") + $" AND OldJson LIKE N'%\"projectId\":{s.ProjectId},%' AND NewJson LIKE N'%\"projectId\":{other},%' AND ChangedByUserId = {s.UserId}"));
        Assert.Equal(2L, await ScalarAsync(AuditCount(stream.Id)));

        // Видалення, і повторне видалення вже відсутнього запису.
        var removed = await JsonAsync(app, await client.DeleteAsync(Year(stream.Id, 2026)));
        Assert.Empty(removed.GetProperty("items").EnumerateArray());
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}"));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Remove") + $" AND OldJson LIKE N'%\"projectId\":{other},%' AND NewJson IS NULL"));

        _ = await JsonAsync(app, await client.DeleteAsync(Year(stream.Id, 2026)));
        Assert.Equal(3L, await ScalarAsync(AuditCount(stream.Id)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Проєкт_мусить_існувати_бути_видимим_не_в_архіві_й_відповідати_рокові()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var hidden = await OtherProjectAsync(s, level: null);
        var archived = await OtherProjectAsync(s, GrantLevel.Read);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {archived}");
        var stream = await StreamAsync(s.Tag, "V");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        const string Unknown = "err.ECR-CALC-0422.calcSubjectSourceYearProjectUnknown";
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = int.MaxValue }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", Unknown);
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", Unknown);

        // Невидимий проєкт — та сама відмова, що й неіснуючий: відповідь не каже, чи він є.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = hidden }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", Unknown);

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = archived }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", "err.ECR-CALC-0409.calcSubjectSourceYearProjectArchived");

        // Проєкт 2026 року на 2027 рік — ні; і рік поза межами — ні.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2027), new { projectId = s.ProjectId }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearMismatch");
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 1800), new { projectId = s.ProjectId }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearInvalid");
        await AssertErrorAsync(
            await client.DeleteAsync(Year(stream.Id, 1800)),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearInvalid");

        var missing = await client.PutAsJsonAsync(Year(int.MaxValue, 2026), new { projectId = s.ProjectId });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}"));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Перелік для вибору — рівно те, що сервер прийме: свій проєкт 2026 є, невидимого й архівного немає; на 2027 — нічого свого.
        var candidates = (await JsonAsync(app, await client.GetAsync(Candidates(stream.Id, 2026))))
            .EnumerateArray().Select(c => c.GetProperty("projectId").GetInt32()).ToList();
        Assert.Contains(s.ProjectId, candidates);
        Assert.DoesNotContain(hidden, candidates);
        Assert.DoesNotContain(archived, candidates);
        var next = (await JsonAsync(app, await client.GetAsync(Candidates(stream.Id, 2027))))
            .EnumerateArray().Select(c => c.GetProperty("projectId").GetInt32()).ToList();
        Assert.DoesNotContain(s.ProjectId, next);

        // Парний «дозволено»: рік проєкту — підпис 2027 при датах 2026 — запис на 2027 проходить (правило міграції 4f).
        await ExecuteAsync($"UPDATE doc.Project SET [Year] = 2027 WHERE Id = {s.ProjectId}");
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2027), new { projectId = s.ProjectId }));
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId }));
        Assert.Equal(2L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id} AND ProjectId = {s.ProjectId}"));

        // Запис на невидимий проєкт у переліку — без Id і коду.
        await ExecuteAsync($"INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2025, {hidden})");
        var list = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        var foreign = list.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("year").GetInt32() == 2025);
        Assert.Equal(JsonValueKind.Null, foreign.GetProperty("projectId").ValueKind);
        Assert.Equal(JsonValueKind.Null, foreign.GetProperty("projectCode").ValueKind);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Рік_із_погодженими_місяцями_не_видаляється_й_не_заміняється()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "A");
        await ExecuteAsync(
            $"""
            INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2026, {s.ProjectId});
            INSERT calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows, ApprovedAt, ApprovedByUserId)
            VALUES ({stream.Id}, 202603, {(byte)CalcSubjectPeriodStatus.Approved}, 0, 0, SYSUTCDATETIME(), NULL),
                   ({stream.Id}, 202604, {(byte)CalcSubjectPeriodStatus.Open}, 0, 0, NULL, NULL),
                   ({stream.Id}, 202703, {(byte)CalcSubjectPeriodStatus.Approved}, 0, 0, SYSUTCDATETIME(), NULL)
            """);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var list = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        Assert.Equal(1, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("approvedMonths").GetInt32());

        var refused = await client.DeleteAsync(Year(stream.Id, 2026));
        var body = await refused.Content.ReadAsStringAsync();
        await AssertErrorAsync(refused, HttpStatusCode.Conflict, "ECR-CALC-0409", ApprovedKey);
        var details = JsonDocument.Parse(body).RootElement;
        Assert.Equal(("2026", "1", "202603"), (
            details.GetProperty("year").GetString(), details.GetProperty("count").GetString(), details.GetProperty("periods").GetString()));

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", ApprovedKey);
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Той самий проєкт — не зміна: повтор проходить і на погодженому році.
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId }));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Парний «дозволено»: місяць повернуто в роботу — той самий запис видаляється (погоджений 2027 рік не заважає).
        await ExecuteAsync(
            $"UPDATE calc.CalcSubjectPeriod SET Status = {(byte)CalcSubjectPeriodStatus.Open}, ApprovedAt = NULL WHERE CalcSubjectId = {stream.Id} AND PeriodKey = 202603");
        var removed = await JsonAsync(app, await client.DeleteAsync(Year(stream.Id, 2026)));
        Assert.Empty(removed.GetProperty("items").EnumerateArray());
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Remove")));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private static Uri Years(int subjectId) => new($"/api/v1/calc-subjects/{subjectId}/source-projects", UriKind.Relative);

    private static Uri Year(int subjectId, int year) => new($"/api/v1/calc-subjects/{subjectId}/source-projects/{year}", UriKind.Relative);

    private static Uri Candidates(int subjectId, int year)
        => new($"/api/v1/calc-subjects/{subjectId}/source-projects/{year}/candidates", UriKind.Relative);

    private static string ProjectOf(int subjectId, int year)
        => $"SELECT ProjectId FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {subjectId} AND [Year] = {year}";

    private static string AuditCount(int subjectId, string? operation = null)
        => $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'CalcSubjectSourceProject' AND EntityId = {subjectId}"
           + (operation is null ? string.Empty : $" AND Operation = N'{operation}'");

    /// <summary>Потік із методологією, без прив'язок до проєктів.</summary>
    private async Task<(int Id, string Code)> StreamAsync(string tag, string prefix)
    {
        int dataSourceId, entityId, methodologyId;
        await using (var db = Context())
        {
            var source = new DataSource(
                EcrCode.Create($"SY{prefix}_{tag}"), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            var m = new Methodology(EcrCode.Create($"SYM{prefix}_{tag}"), Name("stream"));
            db.Methodologies.Add(m);
            await db.SaveChangesAsync();
            var entity = new SourceEntity(source.Id, $"VIEW_{prefix}_{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            (dataSourceId, entityId, methodologyId) = (source.Id, entity.Id, m.Id);
        }

        var code = $"SY{prefix}_{tag}";
        var id = (int)await ScalarAsync(
            $"""
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'{code}', N'{code}', {dataSourceId}, N'', N'EFID', {methodologyId}, 1, NULL, {entityId}, N'EFID');
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """);
        return (id, code);
    }

    /// <summary>Другий проєкт будівника (той самий 2026 рік); <paramref name="level"/> — грант ролі сценарію, <c>null</c> — жодного.</summary>
    private async Task<int> OtherProjectAsync(Scenario s, GrantLevel? level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        if (level is { } granted)
        {
            await using var db = Context();
            db.ResourceGrants.Add(new ResourceGrant(s.RoleId, ResourceKind.Project, doc.ProjectId, granted));
            await db.SaveChangesAsync();
        }

        return doc.ProjectId;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string messageKey)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode} (очікувано {status}): {body}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, root.GetProperty("errorCode").GetString());
        Assert.Equal(messageKey, root.GetProperty("messageKey").GetString());
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Проєкт будівника; користувач із правами (роль без області) і грантом на проєкт.</summary>
    private async Task<Scenario> ArrangeAsync(IEnumerable<string> permissions, GrantLevel level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();

        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"sy_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"SY_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Source years" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        await db.SaveChangesAsync();

        return new Scenario(doc.ProjectId, userName, user.Id, role.Id, tag);
    }

    private async Task<long> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Scenario(int ProjectId, string UserName, int UserId, int RoleId, string Tag);
}
