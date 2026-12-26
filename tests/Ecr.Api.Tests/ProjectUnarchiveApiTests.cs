// tests/Ecr.Api.Tests/ProjectUnarchiveApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8b, §10.5): <c>POST/GET /api/v1/projects/{id}/unarchive</c> наскрізно — справжній
/// SQL, вхід, HTTP. Рік не переносився — проєкт одразу <c>Active</c> з новим вікном (200); перенесено — запит нічного
/// повернення (200 <c>PendingRestore</c>), стан видно в <c>GET</c>, повтор — 409; без причини — 422; без
/// <c>Project.Unarchive</c> — 403 (стан читати можна); без гранта на проєкт — 404 і на читання.
/// </summary>
/// <remarks>
/// ⚠ Чи рік «перенесено» — підмінений <see cref="IArchivedYearCheck"/> (справжнє перенесення року — у
/// <c>ArchiveRestoreTransferTests</c> P8a); черга — справжня таблиця <c>itg.ArchiveTransferRequest</c>, рядок тесту
/// видаляється в <c>finally</c>, щоб диригент інших тестів його не взяв.
/// <para>
/// Мутації (локально): маршрут <c>POST</c> без <c>HandleAsync</c> (одразу 200) — червоний (403/422/409); <c>GetStateAsync</c>
/// без <c>FindPendingAsync</c> (завжди <c>pending = null</c>) — червоний (стан).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class ProjectUnarchiveApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Unarchive-2026!";

    /// <summary>Кінець 2026 + 2000 днів — далеко за сьогодні + 7 (рік тестового проєкту — 2026).</summary>
    private const int LongOffset = 2000;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Повернення_з_архіву_одразу_або_вночі_стан_повтор_причина_й_права()
    {
        var immediate = await ArchivedProjectAsync();
        var transferred = await ArchivedProjectAsync();
        var unarchiver = await ArrangeUserAsync([immediate, transferred], "Project.Unarchive", "Project.Manage", "Document.View");
        var manager = await ArrangeUserAsync([transferred], "Project.Manage", "Document.View");
        var outsider = await ArrangeUserAsync([], "Project.Manage", "Document.View");

        // Перенесено — лише рік проєкту `transferred` (обидва — 2026; перемикач на час запиту).
        var yearTransferred = false;
        var archived = Substitute.For<IArchivedYearCheck>();
        archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<int>>(yearTransferred ? [202601, 202602] : []));

        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddScoped(_ => archived)));
        var client = await SignInAsync(app, baseApp, unarchiver);
        var plain = await SignInAsync(app, baseApp, manager);
        var stranger = await SignInAsync(app, baseApp, outsider);

        try
        {
            // 1. Рік не переносився — одразу в роботі, нове вікно, черга порожня.
            var active = await JsonAsync(baseApp, await client.PostAsJsonAsync(Url(immediate), new { reason = "Виправлення звіту", windowOffsetDays = LongOffset }));
            Assert.Equal("Active", active.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, active.GetProperty("restoreRequestId").ValueKind);
            Assert.Equal(("Active", (int?)LongOffset), await ProjectAsync(immediate));
            Assert.Equal(0L, await PendingCountAsync(immediate));

            // 2. Без причини — 422 з ключем; нічого не поставлено.
            yearTransferred = true;
            await AssertProblemAsync(
                baseApp, client.PostAsJsonAsync(Url(transferred), new { reason = "  ", windowOffsetDays = LongOffset }),
                HttpStatusCode.UnprocessableEntity, "err.ECR-REQ-0422.unarchiveReasonRequired");

            // 3. Без Project.Unarchive — 403; стан читати можна (керівник проєкту), він порожній.
            await AssertProblemAsync(
                baseApp, plain.PostAsJsonAsync(Url(transferred), new { reason = "Без права", windowOffsetDays = LongOffset }),
                HttpStatusCode.Forbidden, null);
            Assert.Equal(0L, await PendingCountAsync(transferred));
            var empty = await JsonAsync(baseApp, await plain.GetAsync(Url(transferred)));
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("pending").ValueKind);

            // 4. Рік перенесено — нічне повернення: 200 PendingRestore, проєкт поки в архіві, стан видно в GET.
            var pending = await JsonAsync(baseApp, await client.PostAsJsonAsync(Url(transferred), new { reason = "Звірка з держорганом", windowOffsetDays = LongOffset }));
            Assert.Equal("PendingRestore", pending.GetProperty("state").GetString());
            Assert.Equal(2026, pending.GetProperty("year").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, pending.GetProperty("restoreRequestId").ValueKind);
            Assert.Equal(("Archived", (int?)null), await ProjectAsync(transferred));
            Assert.Equal(1L, await PendingCountAsync(transferred));

            var state = await JsonAsync(baseApp, await plain.GetAsync(Url(transferred)));
            var shown = state.GetProperty("pending");
            Assert.Equal(2026, shown.GetProperty("year").GetInt32());
            Assert.Equal(LongOffset, shown.GetProperty("windowOffsetDays").GetInt32());
            Assert.Equal(pending.GetProperty("restoreRequestId").GetRawText(), shown.GetProperty("requestId").GetRawText());
            Assert.Equal(0, shown.GetProperty("attempts").GetInt32()); // ✎ restore-retry: ще не пробували.

            // 5. Повтор — 409, другого рядка черги немає.
            await AssertProblemAsync(
                baseApp, client.PostAsJsonAsync(Url(transferred), new { reason = "Ще раз", windowOffsetDays = LongOffset }),
                HttpStatusCode.Conflict, "err.ECR-PRD-0409.unarchivePending");
            Assert.Equal(1L, await PendingCountAsync(transferred));

            // 6. Без гранта на проєкт — стан не читається: проєкт для нього невидимий (404, як скрізь — без оракула існування).
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(Url(transferred))).StatusCode);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId IN ({immediate}, {transferred})");
        }
    }

    /// <summary>
    /// ✎ archive-tails: <c>DELETE /api/v1/projects/{id}/unarchive</c> — скасувати поставлене нічне повернення: без
    /// <c>Project.Unarchive</c> — 403, без гранта — 404, успіх — 204 (запит <c>Cancelled</c>, журнал, проєкт в архіві, стан
    /// порожній), повтор — 409 <c>unarchiveNotPending</c>; після скасування повернення можна поставити знову.
    /// </summary>
    /// <remarks>Мутація (локально): маршрут <c>DELETE</c> без виклику обробника (одразу 204) — червоний (403/409/Cancelled).</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Скасування_поставленого_повернення_права_204_повтор_409()
    {
        var transferred = await ArchivedProjectAsync();
        var unarchiver = await ArrangeUserAsync([transferred], "Project.Unarchive", "Project.Manage", "Document.View");
        var manager = await ArrangeUserAsync([transferred], "Project.Manage", "Document.View");
        var outsider = await ArrangeUserAsync([], "Project.Unarchive", "Project.Manage", "Document.View");
        var archived = Substitute.For<IArchivedYearCheck>();
        archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([202601]));

        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddScoped(_ => archived)));
        var client = await SignInAsync(app, baseApp, unarchiver);
        var plain = await SignInAsync(app, baseApp, manager);
        var stranger = await SignInAsync(app, baseApp, outsider);

        try
        {
            // Нічого не поставлено — 409.
            await AssertProblemAsync(baseApp, client.DeleteAsync(Url(transferred)), HttpStatusCode.Conflict, "err.ECR-PRD-0409.unarchiveNotPending");

            var pending = await JsonAsync(baseApp, await client.PostAsJsonAsync(Url(transferred), new { reason = "Звірка", windowOffsetDays = LongOffset }));
            var requestId = pending.GetProperty("restoreRequestId").GetRawText().Trim('"');
            Assert.Equal(1L, await PendingCountAsync(transferred));

            // Без Project.Unarchive — 403; без гранта на проєкт — 404; запит чекає далі.
            await AssertProblemAsync(baseApp, plain.DeleteAsync(Url(transferred)), HttpStatusCode.Forbidden, null);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync(Url(transferred))).StatusCode);
            Assert.Equal(1L, await PendingCountAsync(transferred));

            // Скасування: 204, рядок Cancelled, журнал, проєкт в архіві, стан порожній.
            using (var cancelled = await client.DeleteAsync(Url(transferred)))
            {
                Assert.True(cancelled.StatusCode == HttpStatusCode.NoContent, $"{(int)cancelled.StatusCode}: {await cancelled.Content.ReadAsStringAsync()}\n{baseApp.ErrorsText}");
            }

            Assert.Equal(0L, await PendingCountAsync(transferred));
            Assert.Equal("Cancelled", await StatusOfAsync(long.Parse(requestId, System.Globalization.CultureInfo.InvariantCulture)));
            Assert.Equal(1L, await CountAsync(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {transferred} AND Operation = N'UnarchiveCancelled'"));
            Assert.Equal(("Archived", (int?)null), await ProjectAsync(transferred));
            var state = await JsonAsync(baseApp, await plain.GetAsync(Url(transferred)));
            Assert.Equal(JsonValueKind.Null, state.GetProperty("pending").ValueKind);

            // Повтор — 409; повернення можна поставити знову.
            await AssertProblemAsync(baseApp, client.DeleteAsync(Url(transferred)), HttpStatusCode.Conflict, "err.ECR-PRD-0409.unarchiveNotPending");
            var again = await JsonAsync(baseApp, await client.PostAsJsonAsync(Url(transferred), new { reason = "Ще раз", windowOffsetDays = LongOffset }));
            Assert.Equal("PendingRestore", again.GetProperty("state").GetString());
            Assert.Equal(1L, await PendingCountAsync(transferred));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId = {transferred}");
        }
    }

    private async Task<string?> StatusOfAsync(long requestId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = @id";
        command.Parameters.AddWithValue("@id", requestId);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<long> CountAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Uri Url(int projectId) => new($"/api/v1/projects/{projectId}/unarchive", UriKind.Relative);

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task AssertProblemAsync(
        EcrApiFactory app, Task<HttpResponseMessage> call, HttpStatusCode expected, string? messageKey)
    {
        using var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"очікували {(int)expected}, отримали {(int)response.StatusCode}\n{body}\n{app.ErrorsText}");
        if (messageKey is not null)
        {
            Assert.Equal(messageKey, JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        }
    }

    private static async Task<HttpClient> SignInAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app, EcrApiFactory baseApp, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {baseApp.ErrorsText}");
        return client;
    }

    /// <summary>
    /// Проєкт 2026 року, що пройшов Draft → Active → періоди закриті → Archived (прямо в базі — як у
    /// <c>ArchivedProjectRulesTests</c>: інакше <c>PeriodStateJob</c> старту застосунку міг би чіпати активний проєкт).
    /// </summary>
    private async Task<int> ArchivedProjectAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var project = await db.Projects.Include(p => p.Periods).FirstAsync(p => p.Id == document.ProjectId);
        var now = DateTime.UtcNow;
        project.Activate(now);
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(PeriodState.Closed, now);
        }

        project.Archive(now);
        await db.SaveChangesAsync();
        return project.Id;
    }

    /// <summary>Користувач із роллю без області, переліченими правами й грантом Manage на проєкти.</summary>
    private async Task<string> ArrangeUserAsync(int[] managedProjects, params string[] permissions)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var userName = $"ua_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"UA_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Project unarchive" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        foreach (var projectId in managedProjects)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync();
        return userName;
    }

    private async Task<(string Status, int? WindowOffsetDays)> ProjectAsync(int projectId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId);
        return (project.Status.ToString(), project.WindowOffsetDays);
    }

    private async Task<long> PendingCountAsync(int projectId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM itg.ArchiveTransferRequest WHERE ProjectId = @id AND Direction = N'Restore' AND Status = N'Pending'";
        command.Parameters.AddWithValue("@id", projectId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }
}
