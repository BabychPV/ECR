// tests/Ecr.Api.Tests/ProjectArchiveSettingsApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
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
/// ✎ project-window (етап 7, порція 2, P1): системні перемикачі архіву <c>GET/PUT /api/v1/settings/project-archive</c> —
/// наскрізно: справжній SQL, вхід, HTTP. Типові без рядків (автопозначка вимкнена, перенесення увімкнене — П2), запис
/// лише зміненого ключа, журнал безпеки, 403 без глобального <c>Project.Manage</c>; перемикання не ставить жодного
/// завдання й не змінює відбитка архіву (<see cref="ArchiveFingerprint"/>).
/// </summary>
/// <remarks>
/// Мутації (локально): <c>ProjectArchiveSettings.ParseTransferEnabled</c> → «лише 1 вмикає» — червоний (типові);
/// прибрати перевірку права з <c>ProjectArchiveSettingsHandlers.SaveAsync</c> — червоний (403); писати в
/// <c>SaveAsync</c> ще й рядок <c>arc.*</c> — червоний (відбиток).
/// <para>
/// ⚠ Ключі <c>Projects.Archive.*</c> — одні на всю тестову базу: тест зберігає сирі значення до й повертає їх після.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectArchiveSettingsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Archive-2026!";

    private static readonly Uri SettingsUrl = new("/api/v1/settings/project-archive", UriKind.Relative);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Перемикачі_архіву_типові_запис_журнал_право_й_незмінний_відбиток_архіву()
    {
        // Проєкт із періодами: відбиток гарячих doc.Project/doc.Period не порожній (база тестів створюється з нуля).
        _ = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var manager = await ArrangeUserAsync("Project.Manage", "Document.View");
        var plain = await ArrangeUserAsync("Security.ManageUsers", "Document.View");
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton(jobs);

            // The dispatcher takes whatever intents the tests before have left in the database: its calls are not those of this request.
            services.Remove(services.Single(d =>
                d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && d.ImplementationType == typeof(RecalcOutboxService)));
        }));
        var client = await SignInAsync(app, baseApp, manager.UserName);
        var other = await SignInAsync(app, baseApp, plain.UserName);

        // Старт хоста реєструє повторювані задачі — це не дія тесту.
        jobs.ClearReceivedCalls();

        var autoMarkBefore = await RawSettingAsync(ProjectArchiveSettings.AutoMarkKey);
        var transferBefore = await RawSettingAsync(ProjectArchiveSettings.TransferEnabledKey);
        await ExecuteAsync("DELETE FROM sys_ecr.SystemSetting WHERE [Key] IN (N'Projects.Archive.AutoMark', N'Projects.Archive.Transfer.Enabled')");
        var fingerprint = await FingerprintAsync();
        Assert.NotEmpty(fingerprint.Tables);
        Assert.Contains(fingerprint.Buckets, b => b.Table == "doc.Project" && b.Count > 0);
        try
        {
            // Рядків немає: обидва УВІМКНЕНІ (рішення власника 15.12: П2 і автопозначка).
            var defaults = await JsonAsync(baseApp, await client.GetAsync(SettingsUrl));
            Assert.True(defaults.GetProperty("autoMark").GetBoolean());
            Assert.True(defaults.GetProperty("transferEnabled").GetBoolean());

            // Без глобального Project.Manage — 403 і на читання, і на запис; нічого не записано.
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(SettingsUrl)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(SettingsUrl, new { autoMark = true, transferEnabled = false })).StatusCode);
            Assert.Null(await RawSettingAsync(ProjectArchiveSettings.AutoMarkKey));
            Assert.Null(await RawSettingAsync(ProjectArchiveSettings.TransferEnabledKey));

            // Вимкнути автопозначку: пишеться лише її ключ; рядка перенесення не з'являється (лишається «увімкнено»).
            var marked = await JsonAsync(baseApp, await client.PutAsJsonAsync(SettingsUrl, new { autoMark = false }));
            Assert.False(marked.GetProperty("autoMark").GetBoolean());
            Assert.True(marked.GetProperty("transferEnabled").GetBoolean());
            Assert.Equal("0", await RawSettingAsync(ProjectArchiveSettings.AutoMarkKey));
            Assert.Null(await RawSettingAsync(ProjectArchiveSettings.TransferEnabledKey));

            // Вимкнути перенесення; автопозначка (null) не змінюється.
            var off = await JsonAsync(baseApp, await client.PutAsJsonAsync(SettingsUrl, new { autoMark = (bool?)null, transferEnabled = false }));
            Assert.False(off.GetProperty("autoMark").GetBoolean());
            Assert.False(off.GetProperty("transferEnabled").GetBoolean());
            Assert.Equal("0", await RawSettingAsync(ProjectArchiveSettings.TransferEnabledKey));
            var read = await JsonAsync(baseApp, await client.GetAsync(SettingsUrl));
            Assert.Equal((false, false), (read.GetProperty("autoMark").GetBoolean(), read.GetProperty("transferEnabled").GetBoolean()));

            // Те саме ще раз — нічого не пишеться і журналу немає.
            await JsonAsync(baseApp, await client.PutAsJsonAsync(SettingsUrl, new { autoMark = false, transferEnabled = false }));
            Assert.Equal(2L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'{ProjectArchiveSettingsHandlers.UpdatedEventType}' AND ChangedByUserId = {manager.UserId}"));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'{ProjectArchiveSettingsHandlers.UpdatedEventType}' AND ChangedByUserId = {manager.UserId} AND JSON_VALUE(DetailsJson, '$.transferEnabled') = N'false' AND JSON_VALUE(DetailsJson, '$.previousTransferEnabled') = N'true'"));

            // Назад: обидва увімкнути — значення зберігаються, як надіслано.
            var back = await JsonAsync(baseApp, await client.PutAsJsonAsync(SettingsUrl, new { autoMark = true, transferEnabled = true }));
            Assert.Equal((true, true), (back.GetProperty("autoMark").GetBoolean(), back.GetProperty("transferEnabled").GetBoolean()));
            Assert.Equal("1", await RawSettingAsync(ProjectArchiveSettings.AutoMarkKey));
            Assert.Equal("1", await RawSettingAsync(ProjectArchiveSettings.TransferEnabledKey));

            // ⛔ Лише налаштування: жодного завдання не поставлено, архів (і проєкти, періоди) — побайтно ті самі.
            Assert.Empty(jobs.ReceivedCalls().Select(c => c.GetMethodInfo().Name));
            ArchiveFingerprint.AssertUnchanged(fingerprint, await FingerprintAsync());
        }
        finally
        {
            await RestoreSettingAsync(ProjectArchiveSettings.AutoMarkKey, autoMarkBefore);
            await RestoreSettingAsync(ProjectArchiveSettings.TransferEnabledKey, transferBefore);
        }
    }

    /// <summary>
    /// ✎ archive-tails: <c>GET /api/v1/settings/project-archive/transfer-preview</c> — лише роки-кандидати (усі проєкти року
    /// заархівовані й готові) з усіма їхніми проєктами; рік, де є активний проєкт, не показується; 403 без глобального
    /// <c>Project.Manage</c>. Нічого не змінює.
    /// </summary>
    /// <remarks>
    /// Сховище фактів — справжнє, але бачить лише проєкти тесту (спільна база), межі партицій «є» (заглушка: SPLIT тут не
    /// предмет). Мутації (локально): маршрут без <c>WouldTransfer</c> (усі роки плану) — червоний (блокований рік у списку);
    /// без перевірки права в обробнику — червоний (403).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Попередній_перегляд_перенесення_лише_кандидати_з_проєктами_й_право()
    {
        var ready = await ReadyProjectAsync(2084, archived: true);
        var readyHidden = await ReadyProjectAsync(2084, archived: true);
        var blockedArchived = await ReadyProjectAsync(2083, archived: true);
        var blockedActive = await ReadyProjectAsync(2083, archived: false);
        int[] ids = [ready.Id, readyHidden.Id, blockedArchived.Id, blockedActive.Id];
        var manager = await ArrangeUserAsync("Project.Manage", "Document.View");
        await GrantReadAsync(manager.UserId, ready.Id);
        var plain = await ArrangeUserAsync("Security.ManageUsers", "Document.View");
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddScoped<IArchiveTransferStore>(sp => new OnlyProjects(new ArchiveTransferStore(sp.GetRequiredService<EcrDbContext>()), ids))));
        var client = await SignInAsync(app, baseApp, manager.UserName);
        var other = await SignInAsync(app, baseApp, plain.UserName);
        var previewUrl = new Uri("/api/v1/settings/project-archive/transfer-preview", UriKind.Relative);

        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(previewUrl)).StatusCode);

        var preview = await JsonAsync(baseApp, await client.GetAsync(previewUrl));
        Assert.True(preview.GetProperty("transferEnabled").ValueKind is JsonValueKind.True or JsonValueKind.False);
        var year = Assert.Single(preview.GetProperty("years").EnumerateArray());
        Assert.Equal(2084, year.GetProperty("year").GetInt32());
        // ⛔ S-1 (аудит 17.12): проєкт без гранта — лише лічильником «+1» (id 0), без ідентифікатора й коду.
        var projects = year.GetProperty("projects").EnumerateArray().ToList();
        Assert.Equal([ready.Id, 0], projects.Select(p => p.GetProperty("projectId").GetInt32()));
        Assert.Equal([ready.Code, "+1"], projects.Select(p => p.GetProperty("code").GetString()));
        Assert.DoesNotContain(readyHidden.Code, year.GetRawText(), StringComparison.Ordinal);
        // ✎ restore-tails: роки з чекаючим поверненням — окремий список (тут таких немає).
        Assert.Empty(preview.GetProperty("blocked").EnumerateArray());

        // Лише читання: проєкти в тому самому стані.
        Assert.Equal((long)ProjectStatus.Archived, await ScalarAsync($"SELECT Status FROM doc.Project WHERE Id = {ready.Id}"));
        Assert.Equal((long)ProjectStatus.Active, await ScalarAsync($"SELECT Status FROM doc.Project WHERE Id = {blockedActive.Id}"));
    }

    /// <summary>Річний проєкт року <paramref name="year"/> із закритими періодами; заархівований або активний.</summary>
    private async Task<(int Id, string Code)> ReadyProjectAsync(int year, bool archived)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: (year * 100) + 1, rowCount: 1);
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = {(int)(archived ? ProjectStatus.Archived : ProjectStatus.Active)},
                   PeriodKind = {(int)PeriodKind.Yearly}, ClosedAt = {(archived ? "SYSUTCDATETIME()" : "NULL")} WHERE Id = {doc.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {doc.ProjectId};
            """);
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var code = await db.Projects.AsNoTracking().Where(p => p.Id == doc.ProjectId).Select(p => p.Code).SingleAsync();
        return (doc.ProjectId, code);
    }

    /// <summary>Справжнє сховище, але бачить лише проєкти тесту; межі партицій — усі потрібні.</summary>
    private sealed class OnlyProjects(IArchiveTransferStore inner, IReadOnlyCollection<int> ids) : IArchiveTransferStore
    {
        public async Task<IReadOnlyList<Ecr.Domain.Entities.Documents.Project>> ListProjectsWithPeriodsAsync(CancellationToken ct)
            => [.. (await inner.ListProjectsWithPeriodsAsync(ct)).Where(p => ids.Contains(p.Id))];

        public Task<IReadOnlyList<int>> PartitionBoundsAsync(int fromKey, int toKey, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<int>>([.. Enumerable.Range(fromKey, toKey - fromKey + 1)]);
    }

    private Task<ArchiveFingerprintSnapshot> FingerprintAsync()
        => ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None, ["doc.Project", "doc.Period"]);

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignInAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app, EcrApiFactory baseApp, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {baseApp.ErrorsText}");
        return client;
    }

    /// <summary>Грант <c>Read</c> на проєкт ролі користувача (проєкт видимий).</summary>
    private async Task GrantReadAsync(int userId, int projectId)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var roleId = await db.RoleAssignments.Where(a => a.UserId == userId).Select(a => a.RoleId).FirstAsync();
        db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Project, projectId, GrantLevel.Read));
        await db.SaveChangesAsync();
    }

    /// <summary>Користувач із роллю без області й переліченими правами (проєкт не потрібен — налаштування системне).</summary>
    private async Task<(string UserName, int UserId)> ArrangeUserAsync(params string[] permissions)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var userName = $"pa_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"PA_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Project archive settings" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync();
        return (userName, user.Id);
    }

    private async Task<string?> RawSettingAsync(string key)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = @key";
        command.Parameters.AddWithValue("@key", key);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task RestoreSettingAsync(string key, string? value)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = value is null
            ? "DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @key"
            : """
              UPDATE sys_ecr.SystemSetting SET Value = @value WHERE [Key] = @key;
              IF @@ROWCOUNT = 0
                  INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                  VALUES (@key, @value, N'restored by test', SYSUTCDATETIME(), NULL);
              """;
        command.Parameters.AddWithValue("@key", key);
        if (value is not null)
        {
            command.Parameters.AddWithValue("@value", value);
        }

        await command.ExecuteNonQueryAsync();
    }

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
}
