// tests/Ecr.Api.Tests/TemplatePackageImportApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// <c>POST /api/v1/templates/import</c> (план імпорту пакета шаблону) через справжній конвеєр і базу: право до тіла, сухий
/// прогін нічого не пише, повтор тотожної чернетки — <c>unchanged</c>, застарілий хеш — 409, межі й зайві поля — відмова.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): прибрати <c>[RequirePermissionsBeforeBody]</c> → червоний
/// <see cref="Без_права_Template_Import_403_до_розбору_тіла"/> (400 замість 403); прибрати звірку <c>planHash</c> →
/// червоний <see cref="Застарілий_хеш_плану_409_і_нічого_не_записано"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class TemplatePackageImportApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Template-Import-2026!";

    private static readonly DateTime Now = new(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);

    private static readonly string[] All = ["Template.View", "Registry.View", "Template.Import"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_права_Template_Import_403_до_розбору_тіла()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["Template.View", "Registry.View"]).ConfigureAwait(true);

        using var body = new StringContent("{ це не JSON", Encoding.UTF8, "application/json");
        var response = await client.PostAsync(Import(dryRun: true), body).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Сухий_прогін_під_новим_кодом_планує_і_нічого_не_пише()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        var newCode = seeded.TemplateCode + "N";
        package["template"]!["code"] = newCode;
        var before = await CountsAsync().ConfigureAwait(true);

        var report = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);

        Assert.Equal("planned", report.GetProperty("outcome").GetString());
        Assert.Equal("new", report.GetProperty("template").GetProperty("mode").GetString());
        var registry = report.GetProperty("registries").EnumerateArray()
            .Single(r => r.GetProperty("code").GetString() == seeded.RegistryCode);
        Assert.Equal("same", registry.GetProperty("status").GetString());
        Assert.Equal(64, report.GetProperty("planHash").GetString()!.Length);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Тотожна_чернетка_того_самого_номера_unchanged()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);

        var report = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);

        Assert.Equal("unchanged", report.GetProperty("outcome").GetString());
        Assert.Equal("newVersionOfExisting", report.GetProperty("template").GetProperty("mode").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Застарілий_хеш_плану_409_і_нічого_не_записано()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "S";
        var before = await CountsAsync().ConfigureAwait(true);

        var stale = await JsonAsync(
                await PostAsync(client, package, dryRun: false, planHash: new string('0', 64)).ConfigureAwait(true),
                HttpStatusCode.Conflict)
            .ConfigureAwait(true);
        Assert.Equal("err.ECR-TMPL-0409.templateImportPlanStale", stale.GetProperty("messageKey").GetString());
        Assert.Equal(64, stale.GetProperty("report").GetProperty("planHash").GetString()!.Length);

        // Свіжий хеш: план чистий, але запис у цій збірці ще не виконується — 422 і теж нічого не записано.
        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var apply = await JsonAsync(
                await PostAsync(client, package, dryRun: false, planHash: plan.GetProperty("planHash").GetString())
                    .ConfigureAwait(true),
                HttpStatusCode.UnprocessableEntity)
            .ConfigureAwait(true);
        Assert.Equal("err.ECR-TMPL-0422.templateImportApplyUnavailable", apply.GetProperty("messageKey").GetString());

        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Невідома_властивість_і_невідомий_формат_відхиляються()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);

        // ⛔ Mass assignment: зайве поле глибоко в пакеті — відмова, а не мовчазне ігнорування.
        var extra = package.DeepClone();
        extra["template"]!["isActive"] = false;
        var unknown = await PostAsync(client, extra, dryRun: true).ConfigureAwait(true);
        Assert.True(
            unknown.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity,
            $"{unknown.StatusCode}: {await unknown.Content.ReadAsStringAsync().ConfigureAwait(true)}");

        var wrongFormat = package.DeepClone();
        wrongFormat["version"] = 2;
        var format = await JsonAsync(await PostAsync(client, wrongFormat, dryRun: true).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity)
            .ConfigureAwait(true);
        Assert.Equal("err.ECR-REQ-0422.templatePackageFormat", format.GetProperty("messageKey").GetString());
    }

    /// <summary>
    /// Стеля тіла 8 МБ оголошена на ендпоінті (ті самі метадані, які читає Kestrel). ⚠ TestServer стелі НЕ виконує
    /// (прецедент <c>PermitTypesHttpTests</c>), тож перевіряється оголошення, а не робота обмежувача.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public void Імпорт_оголошує_стелю_тіла_8_МБ()
    {
        using var app = new EcrApiFactory(sql);

        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        var endpoint = Assert.Single(endpoints, e =>
            e.Metadata.GetMetadata<ControllerActionDescriptor>() is { ControllerName: "TemplateImport", ActionName: "Import" });
        Assert.Equal(8L * 1024 * 1024, endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    private sealed record Seeded(int VersionId, string TemplateCode, string RegistryCode);

    private static Uri Import(bool dryRun)
        => new($"/api/v1/templates/import?dryRun={(dryRun ? "true" : "false")}", UriKind.Relative);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, JsonNode package, bool dryRun, string? planHash = null)
        => client.PostAsJsonAsync(Import(dryRun), new JsonObject
        {
            ["package"] = package.DeepClone(),
            ["accept"] = null,
            ["planHash"] = planHash,
        });

    private static async Task<JsonNode> ExportAsync(HttpClient client, int versionId)
    {
        var response = await client.GetAsync(new Uri(
                $"/api/v1/template-versions/{versionId.ToString(System.Globalization.CultureInfo.InvariantCulture)}/export",
                UriKind.Relative))
            .ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<(int Templates, int Versions, int Registries, int Entries)> CountsAsync()
    {
        await using var db = Context();
        return (
            await db.Templates.CountAsync().ConfigureAwait(false),
            await db.TemplateVersions.CountAsync().ConfigureAwait(false),
            await db.RegistryDefs.CountAsync().ConfigureAwait(false),
            await db.RegistryEntries.CountAsync().ConfigureAwait(false));
    }

    private async Task<Seeded> SeedAsync()
    {
        var tag = $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        await using var db = Context();

        var registry = new RegistryDef(EcrCode.Create($"TPIR{tag}"), Name("Statuses"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var entry = new RegistryEntry(registry.Id, EcrCode.Create("ACT"), Name("Active"), createdByUserId: 1, Now);
        db.RegistryEntries.Add(entry);

        var template = new Template(EcrCode.Create($"TPI{tag}"), Name($"Import {tag}"), createdByUserId: 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new TemplateVersion(template.Id, "1.0.0.0", createdByUserId: 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var sheet = new SheetDef(version.Id, EcrCode.Create($"SH{tag}"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var table = new TableDef(
            sheet.Id, EcrCode.Create($"TB{tag}"), Name("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var column = new ColumnDef(table.Id, EcrCode.Create("STATUS"), Name("Status"), 1, CellDataType.Lookup);
        column.SetLookup(registry.Id);
        db.ColumnDefs.Add(column);
        table.SetRowExclusion(new TableRowExclusion("STATUS", [entry.Id]));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Seeded(version.Id, template.Code, registry.Code);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, IReadOnlyList<string> permissions)
    {
        var name = $"tpi_{Guid.NewGuid():N}"[..20];

        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Template import test" }));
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
