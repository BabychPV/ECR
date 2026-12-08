// tests/Ecr.Api.Tests/MethodologyRenameApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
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
/// <c>PUT /api/v1/methodologies/{id}/name</c> (ms-rename) на справжньому SQL: одна назва для en/ru/kz, порожня —
/// повернення до коду, понад 200 символів — 422, право <c>Calculation.EditFormula</c>, запис у журнал структурних змін.
/// </summary>
/// <remarks>
/// ⛔ Мутації: писати назву лише в <c>en</c> у <c>Methodology.Rename</c> — червоний перший тест (ru/kz лишаються
/// старими); прибрати повернення до коду — червоний тест порожньої назви; межу 200 → 2000 — червоний тест довжини;
/// право → <c>Calculation.View</c> — червоний 403; прибрати запис аудиту — червоний тест журналу.
/// </remarks>
[Collection("SqlServer")]
public sealed class MethodologyRenameApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Meth-Rename-2026!";

    private static readonly string[] EditorPermissions = ["Calculation.View", "Calculation.EditFormula"];
    private static readonly string[] Languages = ["en", "ru", "kz"];
    private static readonly string[] ViewerPermissions = ["Calculation.View", "Calculation.Publish"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task PUT_пише_одну_обрізану_назву_для_кожної_мови_і_перелік_її_показує()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, EditorPermissions).ConfigureAwait(true);
        var (id, code) = await MethodologyAsync().ConfigureAwait(true);

        var body = await ReadAsync(
            await client.PutAsJsonAsync(Url(id), new { name = "  Газ на факел  " }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);

        Assert.Equal(id, body.GetProperty("methodologyId").GetInt32());
        Assert.Equal(code, body.GetProperty("code").GetString());
        var values = body.GetProperty("nameL10n").GetProperty("values");
        foreach (var language in Languages)
        {
            Assert.Equal("Газ на факел", values.GetProperty(language).GetString());
        }

        var stored = await StoredAsync(id).ConfigureAwait(true);
        Assert.Equal(3, stored.Count);
        Assert.All(Languages, language => Assert.Equal("Газ на факел", stored[language]));
        Assert.Equal(code, await StoredCodeAsync(id).ConfigureAwait(true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Порожня_назва_повертає_назвою_код(string? name)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, EditorPermissions).ConfigureAwait(true);
        var (id, code) = await MethodologyAsync().ConfigureAwait(true);

        await ReadAsync(
            await client.PutAsJsonAsync(Url(id), new { name = "Тимчасова" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        await ReadAsync(
            await client.PutAsJsonAsync(Url(id), new { name }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);

        var stored = await StoredAsync(id).ConfigureAwait(true);
        Assert.Equal(3, stored.Count);
        Assert.All(stored.Values, value => Assert.Equal(code, value));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Назва_довша_за_200_дає_422_з_ключем_а_рівно_200_проходить()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, EditorPermissions).ConfigureAwait(true);
        var (id, _) = await MethodologyAsync().ConfigureAwait(true);

        var tooLong = await client.PutAsJsonAsync(Url(id), new { name = new string('N', 201) }).ConfigureAwait(true);
        var problem = await ReadAsync(tooLong, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);
        Assert.Equal("ECR-CALC-0422", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-CALC-0422.methodologyNameTooLong", problem.GetProperty("messageKey").GetString());
        Assert.Equal("Initial", (await StoredAsync(id).ConfigureAwait(true))["en"]);

        await ReadAsync(
            await client.PutAsJsonAsync(Url(id), new { name = new string('N', 200) }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        Assert.Equal(200, (await StoredAsync(id).ConfigureAwait(true))["kz"].Length);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_права_EditFormula_403_а_невідома_методологія_404()
    {
        using var app = new EcrApiFactory(sql);
        using var viewer = await SignedInAsync(app, ViewerPermissions).ConfigureAwait(true);
        using var editor = await SignedInAsync(app, EditorPermissions).ConfigureAwait(true);
        var (id, _) = await MethodologyAsync().ConfigureAwait(true);

        var denied = await viewer.PutAsJsonAsync(Url(id), new { name = "Чужа" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Initial", (await StoredAsync(id).ConfigureAwait(true))["en"]);

        var missing = await editor.PutAsJsonAsync(Url(id + 1_000_000), new { name = "X" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Зміна_назви_пише_журнал_хто_стара_нова_а_повтор_без_запису()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, EditorPermissions).ConfigureAwait(true);
        var (id, code) = await MethodologyAsync().ConfigureAwait(true);

        await ReadAsync(
            await client.PutAsJsonAsync(Url(id), new { name = "Факел" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        await ReadAsync(
            await client.PutAsJsonAsync(Url(id), new { name = "Факел" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);

        var rows = await AuditAsync(id).ConfigureAwait(true);
        var row = Assert.Single(rows);
        Assert.Equal(LastUserId, row.UserId);

        using var oldJson = JsonDocument.Parse(row.OldJson);
        Assert.Equal("Initial", oldJson.RootElement.GetProperty("nameL10n").GetProperty("en").GetString());

        using var newJson = JsonDocument.Parse(row.NewJson);
        Assert.Equal(code, newJson.RootElement.GetProperty("code").GetString());
        Assert.Equal("Факел", newJson.RootElement.GetProperty("nameL10n").GetProperty("ru").GetString());
    }

    private int LastUserId { get; set; }

    private static Uri Url(int methodologyId)
        => new($"/api/v1/methodologies/{methodologyId}/name", UriKind.Relative);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<IReadOnlyDictionary<string, string>> StoredAsync(int id)
    {
        await using var db = new EcrDbContext(Options());
        var name = await db.Methodologies.AsNoTracking().Where(m => m.Id == id)
            .Select(m => m.NameL10n).SingleAsync().ConfigureAwait(false);

        return name.Values;
    }

    private async Task<string> StoredCodeAsync(int id)
    {
        await using var db = new EcrDbContext(Options());
        return await db.Methodologies.AsNoTracking().Where(m => m.Id == id)
            .Select(m => m.Code).SingleAsync().ConfigureAwait(false);
    }

    private async Task<List<(int UserId, string OldJson, string NewJson)>> AuditAsync(int id)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ChangedByUserId, OldJson, NewJson FROM aud.StructureChange
             WHERE EntityType = N'calc.Methodology' AND Operation = N'Rename' AND EntityId = @id AND TemplateVersionId = 0
             ORDER BY Id;
            """;
        command.Parameters.AddWithValue("@id", id);

        var rows = new List<(int, string, string)>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    private async Task<(int Id, string Code)> MethodologyAsync()
    {
        await using var db = new EcrDbContext(Options());
        var methodology = new Methodology(
            EcrCode.Create($"RN{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Initial" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return (methodology.Id, methodology.Code);
    }

    private DbContextOptions<EcrDbContext> Options()
        => new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .Options;

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, string[] permissions)
    {
        var name = $"mren_{Guid.NewGuid():N}"[..20];

        await using (var db = new EcrDbContext(Options()))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
            LastUserId = user.Id;

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Rename test" }));

            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }
}
