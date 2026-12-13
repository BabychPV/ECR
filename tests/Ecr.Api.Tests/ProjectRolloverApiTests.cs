// tests/Ecr.Api.Tests/ProjectRolloverApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.2–8.4, §8.6): проєкт наступного року — наскрізно: справжній SQL, вхід, HTTP.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>ProjectRolloverStore.CopyGrantsAsync</c> не переносити <c>IsDeny</c> — червоний перший тест
/// (заборона стала дозволом); у <c>ExtendRoleScopesAsync</c> нічого не додавати — червоний перший тест (область ролі);
/// у <c>ProjectSuccessorFactory</c> прибрати <c>LockPredecessorAsync</c> — червоний тест гонки; у
/// <c>ProjectStore.DeleteAsync</c> прибрати оновлення <c>doc.ProjectRollover</c> — червоний тест видаленої чернетки.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectRolloverApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Rollover-2026!";

    private static readonly string[] Manager = ["Project.Manage", "Document.View"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Чернетка_наступного_року_переносить_налаштування_доступи_маршрути_й_потоки_але_не_дані()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var before = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.True(before.GetProperty("eligible").GetBoolean());
        Assert.True(before.GetProperty("canCreate").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("status").ValueKind);
        Assert.Equal(2027, before.GetProperty("targetYear").GetInt32());
        Assert.Equal(s.NextCode, before.GetProperty("suggestedCode").GetString());

        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }));
        Assert.Equal("Created", created.GetProperty("status").GetString());
        Assert.False(created.GetProperty("createdAutomatically").GetBoolean());
        Assert.False(created.GetProperty("canCreate").GetBoolean());
        var successorId = created.GetProperty("successor").GetProperty("projectId").GetInt32();
        Assert.Equal(s.NextCode, created.GetProperty("successor").GetProperty("code").GetString());
        Assert.Equal("Draft", created.GetProperty("successor").GetProperty("status").GetString());

        // Проєкт: дати +1 рік, чернетка, попередник, «як у системі» лишилось «як у системі», режим доступу, власник, правила.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.Project n JOIN doc.Project o ON o.Id = {s.ProjectId}
             WHERE n.Id = {successorId} AND n.PredecessorProjectId = o.Id AND n.Status = {(byte)ProjectStatus.Draft}
               AND n.PeriodStart = '2027-01-01' AND n.PeriodEnd = '2027-12-31'
               AND n.WindowOffsetDays IS NULL AND n.DocumentAccessMode = o.DocumentAccessMode AND n.OwnerUserId = {s.UserId}
               AND n.StreamEnforcement = o.StreamEnforcement AND n.PeriodPolicyId = o.PeriodPolicyId AND n.TimeZoneId = o.TimeZoneId
               AND n.PeriodKind = o.PeriodKind AND n.TemplateVersionId = o.TemplateVersionId
               AND n.RolloverEnabled = 0 AND n.RolloverLeadDays = 45 AND n.CurrentPeriodId IS NULL
               AND JSON_VALUE(n.NameL10n, '$.en') = N'{s.NextName}'
            """));

        // Шаблони: та сама версія й правило.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.ProjectTemplate n
              JOIN doc.ProjectTemplate o ON o.ProjectId = {s.ProjectId} AND o.TemplateId = n.TemplateId
             WHERE n.ProjectId = {successorId} AND n.CurrentTemplateVersionId = o.CurrentTemplateVersionId
               AND n.RuleKind = o.RuleKind AND n.RuleKind = 3 AND n.WindowOffsetDays = 10
            """));

        // ⛔ Не переноситься: документи, періоди, часова шкала версій, журнал вікна.
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Document WHERE ProjectId = {successorId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Period WHERE ProjectId = {successorId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectTemplateVersion WHERE ProjectId = {successorId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {successorId}"));

        // Маршрути: область проєкту отримала код області наступника, іменований — суфікс року; кроки ті самі.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalRoute r
             WHERE r.ProjectId = {successorId} AND r.Code = N'PRJ_{successorId}' AND r.TemplateId IS NULL
               AND (SELECT COUNT(*) FROM wf.ApprovalStep st WHERE st.ApprovalRouteId = r.Id AND st.RoleId = {s.RoleId}) = 2
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalRoute r
             WHERE r.ProjectId = {successorId} AND r.Code = N'{s.NamedRouteCode}_2027' AND r.TemplateId = {s.TemplateId}
               AND r.TemplateVersionId = {s.TemplateVersionId}
               AND (SELECT COUNT(*) FROM wf.ApprovalStep st WHERE st.ApprovalRouteId = r.Id AND st.IsOptional = 1) = 1
            """));

        // Доступи: наданий і ЗАБОРОНЕНИЙ — тим самим ролям, з тим самим рівнем.
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM sec.ResourceGrant WHERE ResourceKind = {(int)ResourceKind.Project} AND ResourceId = {successorId} AND RoleId = {s.RoleId} AND Level = {(int)GrantLevel.Manage} AND IsDeny = 0"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM sec.ResourceGrant WHERE ResourceKind = {(int)ResourceKind.Project} AND ResourceId = {successorId} AND RoleId = {s.DeniedRoleId} AND IsDeny = 1"));
        Assert.Equal(2L, await ScalarAsync(
            $"SELECT COUNT(*) FROM sec.ResourceGrant WHERE ResourceKind = {(int)ResourceKind.Project} AND ResourceId = {successorId}"));

        // Область дії ролі: наступник додано, аркуші й межі періодів не змінено; чужа область не зачеплена.
        await using (var db = Context())
        {
            var scoped = RoleAssignmentScope.TryParse((await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ScopedAssignmentId)).ScopeJson!);
            Assert.NotNull(scoped);
            Assert.Equal([s.ProjectId, successorId], scoped.ProjectIds);
            Assert.Equal(["S1"], scoped.SheetCodes);
            Assert.Equal(202601, scoped.PeriodFrom!.Value.Value);

            var foreign = RoleAssignmentScope.TryParse((await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ForeignAssignmentId)).ScopeJson!);
            Assert.Equal([s.OtherProjectId], foreign!.ProjectIds);
        }

        // Потоки: прив'язка зі зміщеннями; проєкт-джерело на 2027 — наступник; торішній запис на місці.
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {s.SubjectId} AND ProjectId = {successorId} AND OffsetBeforeDays = 3 AND OffsetAfterDays = 5"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {s.SubjectId} AND [Year] = 2027 AND ProjectId = {successorId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {s.SubjectId} AND [Year] = 2026 AND ProjectId = {s.ProjectId}"));

        // Рядок переходу й журнали.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.ProjectRollover
             WHERE PredecessorProjectId = {s.ProjectId} AND SuccessorProjectId = {successorId} AND Status = {(byte)ProjectRolloverStatus.Created}
               AND TargetYear = 2027 AND CreatedByUserId = {s.UserId} AND ActivatedAt IS NULL AND Message IS NULL
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.StructureChange
             WHERE EntityType = N'Project' AND EntityId = {successorId} AND Operation = N'Rollover' AND ChangedByUserId = {s.UserId}
               AND ChangeReason LIKE N'%audit.reason.projectRolledOver%'
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType = N'{ProjectSuccessorFactory.AccessCopiedEventType}' AND ChangedByUserId = {s.UserId}
               AND JSON_VALUE(DetailsJson, '$.projectId') = N'{successorId}' AND JSON_VALUE(DetailsJson, '$.grants') = N'2'
               AND JSON_VALUE(DetailsJson, '$.roleScopes') = N'1'
            """));

        // Наступник бачить попередника; удруге наступник не створюється.
        var next = await JsonAsync(app, await client.GetAsync(Url($"{successorId}/rollover")));
        Assert.Equal(s.ProjectId, next.GetProperty("predecessor").GetProperty("projectId").GetInt32());
        Assert.True(next.GetProperty("canCreate").GetBoolean());

        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.rolloverSuccessorExists");
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Зайнятий_код_багаторічний_проєкт_і_брак_гранта_відхиляються_без_слідів()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        // Код наступника зайнятий іншим проєктом.
        await ExecuteAsync($"UPDATE doc.Project SET Code = N'{s.NextCode}' WHERE Id = {s.OtherProjectId}");
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.rolloverCodeTaken");

        // Код не за правилом.
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { code = "2027 next" }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.rolloverCodeInvalid");

        // Багаторічний проєкт.
        await ExecuteAsync($"UPDATE doc.Project SET PeriodEnd = '2027-06-30' WHERE Id = {s.ProjectId}");
        var view = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.False(view.GetProperty("eligible").GetBoolean());
        Assert.False(view.GetProperty("canCreate").GetBoolean());
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { code = "NEXT_" + s.ProjectCode }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.rolloverNotSingleYear");
        await ExecuteAsync($"UPDATE doc.Project SET PeriodEnd = '2026-12-31' WHERE Id = {s.ProjectId}");

        // Грант нижчий за Manage.
        var weak = await ArrangeAsync(Manager, GrantLevel.Write);
        var other = await SignInAsync(app, weak.UserName);
        await AssertErrorAsync(
            await other.GetAsync(Url($"{weak.ProjectId}/rollover")),
            HttpStatusCode.Forbidden, "ECR-AUTH-0403", "err.ECR-AUTH-0403.noProjectManageGrant");
        await AssertErrorAsync(
            await other.PostAsJsonAsync(Url($"{weak.ProjectId}/rollover"), new { }),
            HttpStatusCode.Forbidden, "ECR-AUTH-0403", "err.ECR-AUTH-0403.noProjectManageGrant");

        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId IN ({s.ProjectId}, {weak.ProjectId})"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId IN ({s.ProjectId}, {weak.ProjectId})"));

        // З явним кодом — створюється.
        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { code = "NEXT_" + s.ProjectCode }));
        Assert.Equal("NEXT_" + s.ProjectCode, created.GetProperty("successor").GetProperty("code").GetString());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Видалена_чернетка_лишає_слід_і_відновлюється_лише_дією_а_активація_лягає_в_рядок_переходу()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }));
        var firstId = created.GetProperty("successor").GetProperty("projectId").GetInt32();

        // Видалення чернетки: разом із прив'язками потоків і записом джерела на рік; у рядку переходу — DeletedByUser.
        var deleted = await client.DeleteAsync(Url($"{firstId}"));
        Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {firstId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE ProjectId = {firstId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE ProjectId = {firstId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND SuccessorProjectId IS NULL AND Status = {(byte)ProjectRolloverStatus.DeletedByUser}"));

        var view = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.Equal("DeletedByUser", view.GetProperty("status").GetString());
        Assert.True(view.GetProperty("canCreate").GetBoolean());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("successor").ValueKind);

        // Дія «створити» відновлює; тепер від імені системи (як зробить завдання) — це видно у відповіді й журналі.
        ProjectSuccessorResult result;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, "rollover-test"), CancellationToken.None);
        }

        Assert.Equal(ProjectSuccessorOutcome.Created, result.Outcome);
        var secondId = result.SuccessorProjectId!.Value;
        var again = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.Equal("Created", again.GetProperty("status").GetString());
        Assert.True(again.GetProperty("createdAutomatically").GetBoolean());
        Assert.Equal(secondId, again.GetProperty("successor").GetProperty("projectId").GetInt32());
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {secondId} AND Operation = N'Rollover' AND ChangedByUserId = 0 AND CorrelationId = N'rollover-test'"));

        // Активація наступника — момент у рядку переходу попередника.
        var activated = await client.PostAsync(Url($"{secondId}/activate"), null);
        Assert.True(activated.IsSuccessStatusCode, $"{activated.StatusCode}: {await activated.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND SuccessorProjectId = {secondId} AND ActivatedAt IS NOT NULL"));
    }

    /// <summary>
    /// §8.6 «гонка двох екземплярів»: дві одночасні спроби для одного попередника — рівно один наступник, друга спроба
    /// каже «уже є» (замок на рядок попередника, а не відмова унікального індексу).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Дві_одночасні_спроби_створюють_рівно_одного_наступника()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        _ = app.Services;

        async Task<ProjectSuccessorResult> AttemptAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, null), CancellationToken.None);
        }

        var results = await Task.WhenAll(Task.Run(AttemptAsync), Task.Run(AttemptAsync));

        Assert.Single(results, r => r.Outcome == ProjectSuccessorOutcome.Created);
        Assert.Single(results, r => r.Outcome == ProjectSuccessorOutcome.SuccessorExists);
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {s.SubjectId} AND ProjectId <> {s.ProjectId}"));
    }

    private static Uri Url(string tail) => new($"/api/v1/projects/{tail}", UriKind.Relative);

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

    /// <summary>
    /// Проєкт будівника (2026) з усім, що має перейти: власник, налаштування переходу, правило шаблону, два маршрути
    /// (область проєкту й іменований на версію), наданий і заборонений доступи, область дії ролі, прив'язка потоку й
    /// проєкт-джерело; поруч — чужий проєкт із власною областю ролі.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(IEnumerable<string> permissions, GrantLevel level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var otherDoc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = Context();
        var userName = $"ro_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"RO_{tag}"), Name("Rollover"));
        var denied = new Role(EcrCode.Create($"ROD_{tag}"), Name("Rollover denied"));
        db.Roles.AddRange(role, denied);
        var methodology = new Ecr.Domain.Entities.Calculations.Methodology(EcrCode.Create("RO_" + tag), Name("rollover"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("ROSRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        db.ResourceGrants.Add(new ResourceGrant(denied.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read, isDeny: true));

        // Область дії ролі з попередником (аркуш і межа періоду) та чужа — лише з іншим проєктом.
        var scoped = new RoleAssignment(denied.Id, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
        scoped.SetScope(RoleAssignmentScope.Create([doc.ProjectId], ["S1"], new PeriodKey(202601)));
        var foreign = new RoleAssignment(denied.Id, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
        foreign.SetScope(RoleAssignmentScope.Create([otherDoc.ProjectId]));
        db.RoleAssignments.AddRange(scoped, foreign);

        if (!await db.ProjectTemplates.AnyAsync(pt => pt.ProjectId == doc.ProjectId))
        {
            db.ProjectTemplates.Add(new Ecr.Domain.Entities.Documents.ProjectTemplate(doc.ProjectId, doc.TemplateId, doc.TemplateVersionId));
        }

        var scopeRoute = new ApprovalRoute(
            EcrCode.Create(ApprovalRoute.ScopeCode(doc.ProjectId, null)), Name(ApprovalRoute.ScopeCode(doc.ProjectId, null)), doc.ProjectId);
        var namedCode = $"RT_{tag}";
        var namedRoute = new ApprovalRoute(EcrCode.Create(namedCode), Name("Named"), doc.ProjectId, doc.TemplateVersionId, doc.TemplateId);
        db.ApprovalRoutes.AddRange(scopeRoute, namedRoute);
        scopeRoute.AddStep(role.Id);
        scopeRoute.AddStep(role.Id);
        namedRoute.AddStep(denied.Id, isOptional: true);

        var subject = new CalcSubject(
            "RO_STREAM_" + tag, "Rollover " + tag, source.Id,
            "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();

        db.CalcSubjectProjects.Add(new CalcSubjectProject(subject.Id, doc.ProjectId, 3, 5));
        db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subject.Id, 2026, doc.ProjectId));
        await db.SaveChangesAsync();

        await ExecuteAsync($"""
            UPDATE doc.Project SET OwnerUserId = {user.Id}, RolloverEnabled = 0, RolloverLeadDays = 45 WHERE Id = {doc.ProjectId};
            UPDATE doc.ProjectTemplate SET RuleKind = 3, WindowOffsetDays = 10 WHERE ProjectId = {doc.ProjectId};
            """);

        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == doc.ProjectId);
        return new Scenario(
            doc.ProjectId, project.Code, ProjectRolloverNaming.NextYearText(project.Code, 2026),
            ProjectRolloverNaming.NextYearText(project.NameL10n.Get("en")!, 2026), otherDoc.ProjectId, doc.TemplateId, doc.TemplateVersionId, userName, user.Id, role.Id, denied.Id,
            scoped.Id, foreign.Id, namedCode, subject.Id);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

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
        int ProjectId, string ProjectCode, string NextCode, string NextName, int OtherProjectId, int TemplateId, int TemplateVersionId, string UserName, int UserId,
        int RoleId, int DeniedRoleId, int ScopedAssignmentId, int ForeignAssignmentId, string NamedRouteCode, int SubjectId);
}
