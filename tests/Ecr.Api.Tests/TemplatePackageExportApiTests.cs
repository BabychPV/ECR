// tests/Ecr.Api.Tests/TemplatePackageExportApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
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
/// <c>GET /api/v1/template-versions/{id}/export</c> через справжній конвеєр і справжню базу: без <c>Template.View</c> —
/// 403 і жодного байта пакета; без читання довідника-залежності (право чи Deny) — теж 403; з правами — файл <c>.ecr-template.json</c> без Id бази й подія журналу безпеки з
/// SHA-256 саме тих байтів.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): прибрати <c>PermissionCheck.RequireAsync</c> в <c>ExportTemplatePackageHandler</c> →
/// червоний <see cref="Без_права_Template_View_403"/>; хешувати інший текст (напр. без відступів) → червоний
/// <see cref="З_правом_файл_пакета_й_подія_журналу_з_його_SHA256"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class TemplatePackageExportApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Template-Export-2026!";

    private static readonly DateTime Now = new(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_права_Template_View_403()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);

        var response = await client.GetAsync(Export(seeded.VersionId)).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await EventCountAsync(seeded.TemplateCode).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task З_правом_файл_пакета_й_подія_журналу_з_його_SHA256()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["Template.View", "Registry.View"]).ConfigureAwait(true);

        var response = await client.GetAsync(Export(seeded.VersionId)).ConfigureAwait(true);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {System.Text.Encoding.UTF8.GetString(bytes)}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var disposition = response.Content.Headers.ContentDisposition;
        Assert.NotNull(disposition);
        Assert.Equal($"{seeded.TemplateCode}-1.0.0.0.ecr-template.json", disposition.FileNameStar);

        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Assert.Equal("ecr-template-package", root.GetProperty("format").GetString());
        Assert.Equal(seeded.TemplateCode, root.GetProperty("template").GetProperty("code").GetString());

        var table = root.GetProperty("templateVersion").GetProperty("sheets")[0].GetProperty("tables")[0];
        var column = table.GetProperty("columns")[0];
        Assert.Equal(seeded.RegistryCode, column.GetProperty("lookupRegistry").GetString());
        var counted = table.GetProperty("rowExclusion").GetProperty("countedEntries")[0];
        Assert.Equal(seeded.RegistryCode, counted.GetProperty("registry").GetString());
        Assert.Equal("ACT", counted.GetProperty("entry").GetString());

        var registry = root.GetProperty("dependencies").GetProperty("registries").EnumerateArray()
            .Single(r => r.GetProperty("code").GetString() == seeded.RegistryCode);
        Assert.Equal("ACT", registry.GetProperty("entries")[0].GetProperty("code").GetString());

        // ⛔ Жодного Id бази: ні Id версії, ні Id запису довідника в тексті пакета.
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain($"\"{seeded.EntryId.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain($": {seeded.EntryId.ToString(System.Globalization.CultureInfo.InvariantCulture)}", text, StringComparison.Ordinal);

        var details = await EventDetailsAsync(seeded.TemplateCode).ConfigureAwait(true);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), details.GetProperty("sha256").GetString());
        Assert.Equal("1.0.0.0", details.GetProperty("version").GetString());
    }

    /// <summary>
    /// ⛔ Пакет несе всі записи довідників-залежностей: без <c>Registry.View</c> — 403 із ключем, що НЕ називає
    /// довідника, і жодної події експорту.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_права_читати_довідники_403_без_назви_довідника()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["Template.View"]).ConfigureAwait(true);

        var response = await client.GetAsync(Export(seeded.VersionId)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
        Assert.Contains("err.ECR-AUTH-0403.templateExportRegistries", body, StringComparison.Ordinal);
        Assert.DoesNotContain(seeded.RegistryCode, body, StringComparison.Ordinal);
        Assert.Equal(0, await EventCountAsync(seeded.TemplateCode).ConfigureAwait(true));
    }

    /// <summary>Заборона (Deny) на довідник, на який посилається шаблон, перекриває <c>Registry.View</c>: 403, а не частковий пакет.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Заборона_на_довідник_залежність_403()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["Template.View", "Registry.View"], denyRegistryId: seeded.RegistryId)
            .ConfigureAwait(true);

        var response = await client.GetAsync(Export(seeded.VersionId)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
        Assert.Contains("err.ECR-AUTH-0403.templateExportRegistries", body, StringComparison.Ordinal);
        Assert.DoesNotContain(seeded.RegistryCode, body, StringComparison.Ordinal);
        Assert.Equal(0, await EventCountAsync(seeded.TemplateCode).ConfigureAwait(true));
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    private sealed record Seeded(int VersionId, string TemplateCode, string RegistryCode, int RegistryId, long EntryId);

    private static Uri Export(int versionId)
        => new($"/api/v1/template-versions/{versionId.ToString(System.Globalization.CultureInfo.InvariantCulture)}/export", UriKind.Relative);

    private async Task<Seeded> SeedAsync()
    {
        var tag = $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        await using var db = Context();

        var registry = new RegistryDef(EcrCode.Create($"TPKR{tag}"), Name("Statuses"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var entry = new RegistryEntry(registry.Id, EcrCode.Create("ACT"), Name("Active"), createdByUserId: 1, Now);
        db.RegistryEntries.Add(entry);

        var template = new Template(EcrCode.Create($"TPK{tag}"), Name($"Package {tag}"), createdByUserId: 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new TemplateVersion(template.Id, "1.0.0.0", createdByUserId: 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var sheet = new SheetDef(version.Id, EcrCode.Create($"SH{tag}"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var table = new TableDef(
            sheet.Id, EcrCode.Create($"TB{tag}"), Name("Table"), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var column = new ColumnDef(table.Id, EcrCode.Create("STATUS"), Name("Status"), 1, CellDataType.Lookup);
        column.SetLookup(registry.Id);
        db.ColumnDefs.Add(column);
        table.SetRowExclusion(new TableRowExclusion("STATUS", [entry.Id]));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Seeded(version.Id, template.Code, registry.Code, registry.Id, entry.Id);
    }

    private async Task<int> EventCountAsync(string templateCode)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'TemplatePackageExported' AND DetailsJson LIKE @code;";
        command.Parameters.AddWithValue("@code", $"%\"{templateCode}\"%");

        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task<JsonElement> EventDetailsAsync(string templateCode)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT TOP (1) DetailsJson FROM aud.SecurityEvent "
            + "WHERE EventType = N'TemplatePackageExported' AND DetailsJson LIKE @code ORDER BY ChangedAt DESC;";
        command.Parameters.AddWithValue("@code", $"%\"{templateCode}\"%");

        var json = (string?)await command.ExecuteScalarAsync().ConfigureAwait(false);
        Assert.NotNull(json);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<HttpClient> SignedInAsync(
        EcrApiFactory app, IReadOnlyList<string> permissions, int? denyRegistryId = null)
    {
        var name = $"tpk_{Guid.NewGuid():N}"[..20];

        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Template export test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            if (denyRegistryId is { } denied)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, denied, GrantLevel.Read, isDeny: true));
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
