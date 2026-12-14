using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// project-window (рішення власника 14.12): видалення проєкту З ДАНИМИ (<c>POST /projects/{id}/purge</c>) прибирає його
/// з областей дії ролей — і однією транзакцією, і порціями (остання транзакція з рядком проєкту). Наскрізно: справжній
/// SQL, вхід, HTTP.
/// </summary>
/// <remarks>
/// Мутація (локально): у <c>PurgeProjectHandler</c> прибрати обидва виклики <c>ProjectRoleScopeCleanup.RunAsync</c> —
/// червоні обидва випадки першого тесту (номер видаленого проєкту лишився в областях, призначення не видалено, події
/// немає).
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectPurgeRoleScopeApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Purge-Scope-2026!";
    private static readonly DateTime At = new(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Видалення_з_даними_прибирає_проєкт_з_областей_ролей_а_призначення_лише_на_нього_видаляє(bool portioned)
    {
        var s = await ArrangeAsync(portioned);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var response = await client.PostAsJsonAsync(PurgeUrl(s.ProjectId), new { code = s.ProjectCode, reason = "тест очищення областей ролей" });
        Assert.True(
            response.StatusCode == HttpStatusCode.NoContent,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId}"));

        // Шлях справді той, що заявлено: подія порції є лише при видаленні порціями.
        Assert.Equal(portioned, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType = N'{PurgeProjectHandler.PortionEventType}' AND JSON_VALUE(DetailsJson, '$.projectId') = N'{s.ProjectId}'
            """) > 0);

        await using (var db = Context())
        {
            // Область із двома проєктами: лишився другий зі спільними межами; власні межі видаленого прибрано.
            Assert.Equal(
                $"{{\"projects\":[{s.OtherProjectId}],\"periods\":{{\"from\":202601,\"to\":202612}}}}",
                (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.SharedAssignmentId)).ScopeJson);

            // ⛔ Область лише на цей проєкт: призначення видалено — рядка з `ScopeJson = NULL` («усі проєкти») немає.
            Assert.False(await db.RoleAssignments.AnyAsync(a => a.Id == s.SoloAssignmentId));
            Assert.False(await db.RoleAssignments.AnyAsync(a => a.PrincipalSid == s.SoloSid));

            // Призначення без області (того, хто видаляє) не зачеплене.
            Assert.True(await db.RoleAssignments.AnyAsync(a => a.UserId == s.UserId && a.ScopeJson == null));
        }

        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType = N'{ProjectRoleScopeCleanup.EventType}'
               AND JSON_VALUE(DetailsJson, '$.projectId') = N'{s.ProjectId}' AND ChangedByUserId = {s.UserId}
               AND EXISTS (SELECT 1 FROM OPENJSON(DetailsJson, '$.assignments') WITH (assignmentId int, assignmentRemoved bit) c
                            WHERE c.assignmentId = {s.SharedAssignmentId} AND c.assignmentRemoved = 0)
               AND EXISTS (SELECT 1 FROM OPENJSON(DetailsJson, '$.assignments') WITH (assignmentId int, assignmentRemoved bit) c
                            WHERE c.assignmentId = {s.SoloAssignmentId} AND c.assignmentRemoved = 1)
            """));
    }

    /// <summary>
    /// Одна транзакція: збій запису в журнал безпеки про області відкочує і видалення проєкту, і зміну областей —
    /// проєкт без очищених областей (чи області без видаленого проєкту) не лишається.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Збій_під_час_очищення_областей_відкочує_і_видалення_проєкту_і_області()
    {
        var s = await ArrangeAsync(portioned: false);
        string sharedBefore, soloBefore;
        await using (var db = Context())
        {
            sharedBefore = (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.SharedAssignmentId)).ScopeJson!;
            soloBefore = (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.SoloAssignmentId)).ScopeJson!;
        }

        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddScoped(sp => FailingAudit.Wrap(new AuditWriter(sp.GetRequiredService<EcrDbContext>())))));
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.UserName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}");

        var response = await client.PostAsJsonAsync(PurgeUrl(s.ProjectId), new { code = s.ProjectCode, reason = "тест відкату" });
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Document WHERE Id = {s.DocumentId}"));
        await using (var db = Context())
        {
            Assert.Equal(sharedBefore, (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.SharedAssignmentId)).ScopeJson);
            Assert.Equal(soloBefore, (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.SoloAssignmentId)).ScopeJson);
        }

        Assert.Equal(0L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType IN (N'{ProjectRoleScopeCleanup.EventType}', N'{PurgeProjectHandler.DeletedEventType}')
               AND JSON_VALUE(DetailsJson, '$.projectId') = N'{s.ProjectId}'
            """));
    }

    /// <summary>Журнал, який падає саме на події про області ролей; решту передає справжньому.</summary>
    public class FailingAudit : DispatchProxy
    {
        private IAuditWriter inner = null!;

        /// <summary>Обгортає справжній журнал.</summary>
        /// <param name="inner">Справжній журнал.</param>
        public static IAuditWriter Wrap(IAuditWriter inner)
        {
            var proxy = Create<IAuditWriter, FailingAudit>();
            ((FailingAudit)(object)proxy).inner = inner;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is [SecurityEventRecord { EventType: ProjectRoleScopeCleanup.EventType }, ..])
            {
                throw new InvalidOperationException("тестовий збій журналу областей ролей");
            }

            return targetMethod!.Invoke(inner, args);
        }
    }

    private static Uri PurgeUrl(int projectId) => new($"/api/v1/projects/{projectId}/purge", UriKind.Relative);

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>
    /// Проєкт із документом (а для порцій — ще з документами понад межу однієї порції), користувач із правом видалення
    /// з даними, і два групові призначення: область «інший проєкт + цей із власними межами» та область лише на цей.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(bool portioned)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = Context();
        if (portioned)
        {
            for (var i = 0; i < PurgeProjectHandler.PortionMaxDocuments + 1; i++)
            {
                db.Documents.Add(new Document(doc.ProjectId, $"PG{tag}{i:D2}", 1, At));
            }
        }

        var userName = $"pgs_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"PGS_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Purge scope" }));
        var viewer = new Role(EcrCode.Create($"PGV_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Purge scope viewer" }));
        db.Roles.AddRange(role, viewer);
        await db.SaveChangesAsync();

        db.RolePermissions.Add(new RolePermission(role.Id, "Project.DeleteWithData"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Manage));

        // Стан після переходу року: інший проєкт зі спільними межами, цей — із власними.
        var shared = new RoleAssignment(viewer.Id, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
        shared.SetScope(RoleAssignmentScope
            .Create([other.ProjectId], null, new PeriodKey(202601), new PeriodKey(202612))
            .WithSuccessor(other.ProjectId, doc.ProjectId));
        var soloSid = $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}-77";
        var solo = new RoleAssignment(viewer.Id, null, soloSid);
        solo.SetScope(RoleAssignmentScope.Create([doc.ProjectId], null, new PeriodKey(202601), new PeriodKey(202612)));
        db.RoleAssignments.AddRange(shared, solo);
        await db.SaveChangesAsync();

        Assert.Contains($"\"projectPeriods\":{{\"{doc.ProjectId}\"", shared.ScopeJson!, StringComparison.Ordinal);
        var code = await db.Projects.Where(p => p.Id == doc.ProjectId).Select(p => p.Code).SingleAsync();
        return new Scenario(doc.ProjectId, code, other.ProjectId, doc.DocumentId, userName, user.Id, shared.Id, solo.Id, soloSid);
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

    private sealed record Scenario(
        int ProjectId, string ProjectCode, int OtherProjectId, long DocumentId, string UserName, int UserId,
        int SharedAssignmentId, int SoloAssignmentId, string SoloSid);
}
