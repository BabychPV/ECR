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
using Microsoft.AspNetCore.TestHost;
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

    private static readonly string[] Creator =
        [.. All, "Registry.EditDefinition", "Registry.Publish", "Registry.EditData"];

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

    /// <summary>
    /// Головний сценарій: експорт → імпорт під НОВИМ кодом → повторний експорт дає той самий пакет (з точністю до коду й
    /// моменту експорту); рівно один шаблон і одна чернетка, залежності не чіпались, подія в журналі; повтор — <c>unchanged</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Експорт_імпорт_під_новим_кодом_і_повторний_експорт_тотожні()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        var newCode = seeded.TemplateCode + "C";
        package["template"]!["code"] = newCode;
        var before = await CountsAsync().ConfigureAwait(true);

        var created = await ApplyAsync(client, package).ConfigureAwait(true);

        Assert.Equal("created", created.GetProperty("outcome").GetString());
        Assert.True(created.GetProperty("applied").GetBoolean());
        var versionId = created.GetProperty("templateVersionId").GetInt32();
        var after = await CountsAsync().ConfigureAwait(true);
        Assert.Equal(before.Templates + 1, after.Templates);
        Assert.Equal(before.Versions + 1, after.Versions);
        Assert.Equal((before.Registries, before.Entries), (after.Registries, after.Entries));

        await using (var db = Context())
        {
            var version = await db.TemplateVersions.AsNoTracking().SingleAsync(v => v.Id == versionId).ConfigureAwait(true);
            Assert.Equal(TemplateVersionStatus.Draft, version.Status);
        }

        var again = await ExportAsync(client, versionId).ConfigureAwait(true);
        Assert.Equal(Normalize(package), Normalize(again));
        Assert.Equal(1, await EventCountAsync("TemplatePackageImported", newCode).ConfigureAwait(true));

        var repeat = await ApplyAsync(client, package).ConfigureAwait(true);
        Assert.Equal("unchanged", repeat.GetProperty("outcome").GetString());
        Assert.Equal(after, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>Нова версія поруч з ОПУБЛІКОВАНОЮ: номер зайнятий → наступний вільний; опублікована й документи незмінні.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Нова_версія_поруч_з_опублікованою_не_чіпає_опубліковану_й_документи()
    {
        var seeded = await SeedAsync(publish: true).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        var publishedBefore = await PublishedChecksumAsync(seeded.VersionId).ConfigureAwait(true);

        var created = await ApplyAsync(client, package).ConfigureAwait(true);

        Assert.Equal("newVersionOfExisting", created.GetProperty("template").GetProperty("mode").GetString());
        Assert.Equal("1.0.0.1", created.GetProperty("template").GetProperty("version").GetString());
        Assert.Equal(publishedBefore, await PublishedChecksumAsync(seeded.VersionId).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відмова_від_обовязкової_залежності_422_і_нічого_не_записано()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "R";
        RenameRegistry(package, seeded.RegistryCode, seeded.RegistryCode + "X");
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, planHash: plan.GetProperty("planHash").GetString()).ConfigureAwait(true),
                HttpStatusCode.UnprocessableEntity)
            .ConfigureAwait(true);

        Assert.Equal("err.ECR-TMPL-0422.templateImportBlocked", problem.GetProperty("messageKey").GetString());
        Assert.Contains(
            problem.GetProperty("report").GetProperty("blockers").EnumerateArray(),
            b => b.GetProperty("kind").GetString() == "dependencyNotAccepted");
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// Згода на створення довідника: план називає права, яких бракує; той, хто їх має, створює довідник із записами, і
    /// колонка-список нової чернетки посилається на нього.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Згода_на_створення_довідника_створює_його_і_план_називає_бракуючі_права()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "D";
        var missingCode = seeded.RegistryCode + "X";
        RenameRegistry(package, seeded.RegistryCode, missingCode);
        var accept = new JsonObject
        {
            ["createRegistries"] = new JsonArray(missingCode),
            ["extendRegistries"] = null,
            ["createPermitTypes"] = null,
            ["extendPermitTypes"] = null,
        };
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal(
            "Registry.EditData,Registry.EditDefinition,Registry.Publish",
            string.Join(",", plan.GetProperty("missingPermissions").EnumerateArray().Select(p => p.GetString())));

        using var admin = await SignedInAsync(app, Creator).ConfigureAwait(true);
        var adminPlan = await JsonAsync(await PostAsync(admin, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal(0, adminPlan.GetProperty("missingPermissions").GetArrayLength());
        var created = await JsonAsync(
                await PostAsync(admin, package, dryRun: false, adminPlan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal("created", created.GetProperty("outcome").GetString());
        Assert.True(created.GetProperty("publishBlockersPartial").GetBoolean());

        // Довідник створено з записом, колонка-список нової чернетки посилається саме на нього.
        await using var db = Context();
        var registry = await db.RegistryDefs.AsNoTracking().SingleAsync(r => r.Code == missingCode).ConfigureAwait(true);
        Assert.Equal(["ACT"], await db.RegistryEntries.Where(e => e.RegistryDefId == registry.Id).Select(e => e.Code).ToListAsync().ConfigureAwait(true));
        var versionId = created.GetProperty("templateVersionId").GetInt32();
        var lookup = await (
                from c in db.ColumnDefs
                join t in db.TableDefs on c.TableDefId equals t.Id
                join s in db.SheetDefs on t.SheetDefId equals s.Id
                where s.TemplateVersionId == versionId && c.Code == "STATUS"
                select c.LookupRegistryDefId)
            .SingleAsync().ConfigureAwait(true);
        Assert.Equal(registry.Id, lookup);
        Assert.Equal(["R1"], await db.RegistryRuleDefs.Where(r => r.RegistryDefId == registry.Id).Select(r => r.Code).ToListAsync().ConfigureAwait(true));
        Assert.Equal(before.Registries + 1, (await CountsAsync().ConfigureAwait(true)).Registries);
    }

    /// <summary>
    /// Доповнення лише ДОДАЄ: відсутній запис з'являється, наявний запис з іншою назвою в пакеті лишається як був.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Доповнення_додає_лише_відсутнє_і_не_чіпає_наявного()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Creator).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "E";
        var registryNode = package["dependencies"]!["registries"]!.AsArray().Single(r => r!["code"]!.GetValue<string>() == seeded.RegistryCode)!;
        var entries = registryNode["entries"]!.AsArray();
        var act = entries.Single()!;
        act["displayL10n"]!["values"]!["en"] = "Changed in package";
        var idle = act.DeepClone();
        idle["code"] = "IDLE";
        idle["displayL10n"]!["values"]!["en"] = "Idle";
        entries.Add(idle);
        var accept = new JsonObject
        {
            ["createRegistries"] = null,
            ["extendRegistries"] = new JsonArray(seeded.RegistryCode),
            ["createPermitTypes"] = null,
            ["extendPermitTypes"] = null,
        };

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var registryPlan = plan.GetProperty("registries").EnumerateArray().Single(r => r.GetProperty("code").GetString() == seeded.RegistryCode);
        Assert.Equal("differs", registryPlan.GetProperty("status").GetString());
        await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);

        await using var db = Context();
        var stored = await db.RegistryEntries.AsNoTracking()
            .Where(e => e.RegistryDefId == db.RegistryDefs.Single(r => r.Code == seeded.RegistryCode).Id)
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(["ACT", "IDLE"], stored.Select(e => e.Code).Order(StringComparer.Ordinal));
        Assert.Equal("Active", stored.Single(e => e.Code == "ACT").DisplayL10n.Values["en"]);
    }

    /// <summary>Створення довідника без кожного з прав ручного шляху — 403 з кодом САМЕ того права, нічого не записано.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("Registry.EditDefinition")]
    [InlineData("Registry.Publish")]
    [InlineData("Registry.EditData")]
    public async Task Без_права_на_залежність_403_з_кодом_права(string withheld)
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. Creator.Where(p => p != withheld)]).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "W";
        var missingCode = seeded.RegistryCode + "W";
        RenameRegistry(package, seeded.RegistryCode, missingCode);
        var accept = new JsonObject
        {
            ["createRegistries"] = new JsonArray(missingCode),
            ["extendRegistries"] = null,
            ["createPermitTypes"] = null,
            ["extendPermitTypes"] = null,
        };
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Contains(withheld, plan.GetProperty("missingPermissions").EnumerateArray().Select(p => p.GetString()));
        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.Forbidden)
            .ConfigureAwait(true);

        Assert.Equal(withheld, problem.GetProperty("permission").GetString());
        Assert.DoesNotContain(missingCode, problem.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>Доповнення довідника під забороною (Deny) — 403 з кодом права, без назви довідника.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Заборона_на_довідник_при_доповненні_403()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var exporter = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(exporter, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "Y";
        var entries = package["dependencies"]!["registries"]!.AsArray()
            .Single(r => r!["code"]!.GetValue<string>() == seeded.RegistryCode)!["entries"]!.AsArray();
        var idle = entries.Single()!.DeepClone();
        idle["code"] = "IDLE";
        entries.Add(idle);
        var accept = new JsonObject
        {
            ["createRegistries"] = null,
            ["extendRegistries"] = new JsonArray(seeded.RegistryCode),
            ["createPermitTypes"] = null,
            ["extendPermitTypes"] = null,
        };
        using var client = await SignedInAsync(app, app, Creator, denyRegistryCode: seeded.RegistryCode).ConfigureAwait(true);
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.Forbidden)
            .ConfigureAwait(true);

        Assert.Equal("Registry.EditData", problem.GetProperty("permission").GetString());
        Assert.DoesNotContain(seeded.RegistryCode, problem.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>⛔ Атомарність: відмова ПІЗНО (після запису структури, до формул) — ні шаблону, ні версії, ні події.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Пізня_відмова_відкочує_все()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(
            s => s.AddSingleton<Ecr.Infrastructure.Persistence.ITemplateImportFaultProbe, FailingProbe>()));
        using var client = await SignedInAsync(baseApp, app, Creator).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        var newCode = seeded.TemplateCode + "F";
        package["template"]!["code"] = newCode;

        // Разом із чернеткою створюється й довідник — відкат мусить забрати і його.
        var missingCode = seeded.RegistryCode + "F";
        RenameRegistry(package, seeded.RegistryCode, missingCode);
        var accept = new JsonObject
        {
            ["createRegistries"] = new JsonArray(missingCode),
            ["extendRegistries"] = null,
            ["createPermitTypes"] = null,
            ["extendPermitTypes"] = null,
        };
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var response = await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept)
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
        Assert.Equal(0, await EventCountAsync("TemplatePackageImported", newCode).ConfigureAwait(true));
    }

    /// <summary>Два однакові записи одночасно: рівно одна чернетка; другий — 409, ніколи 500 і ніколи дві чернетки.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Два_одночасні_записи_одна_чернетка()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var first = await SignedInAsync(app, All).ConfigureAwait(true);
        using var second = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(first, seeded.VersionId).ConfigureAwait(true);
        var newCode = seeded.TemplateCode + "P";
        package["template"]!["code"] = newCode;
        var plan = await JsonAsync(await PostAsync(first, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var hash = plan.GetProperty("planHash").GetString();

        var responses = await Task.WhenAll(
            PostAsync(first, package, dryRun: false, planHash: hash),
            PostAsync(second, package, dryRun: false, planHash: hash)).ConfigureAwait(true);

        var codes = string.Join(",", responses.Select(r => (int)r.StatusCode).Order());
        Assert.True(codes == "200,409", codes + " " + string.Join(" | ", app.ServerErrors));
        await using var db = Context();
        Assert.Equal(
            1,
            await db.TemplateVersions.CountAsync(v => db.Templates.Any(t => t.Id == v.TemplateId && t.Code == newCode)).ConfigureAwait(true));
    }

    /// <summary>
    /// Типи дозволів імпортом ще не пишуться (пакет не несе правил і переліків типу — див. звіт координатору): згода на
    /// створення типу — 422 <c>templateImportDependencyWriteUnavailable</c> з кодом, нічого не записано.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Згода_на_створення_типу_дозволу_422_і_нічого_не_записано()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. Creator, "Permit.EditType", "Permit.PublishType"]).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "T";
        var permitCode = "PTX" + seeded.TemplateCode;
        package["dependencies"]!["permitTypes"] = new JsonArray(new JsonObject
        {
            ["code"] = permitCode,
            ["nameL10n"] = new JsonObject { ["values"] = new JsonObject { ["en"] = "Permit" } },
            ["category"] = "Air",
            ["headerRegistry"] = seeded.RegistryCode,
            ["version"] = 1,
            ["status"] = "Published",
            ["tables"] = new JsonArray(),
            ["fields"] = new JsonArray(),
        });
        var accept = new JsonObject
        {
            ["createRegistries"] = null,
            ["extendRegistries"] = null,
            ["createPermitTypes"] = new JsonArray(permitCode),
            ["extendPermitTypes"] = null,
        };
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.UnprocessableEntity)
            .ConfigureAwait(true);

        Assert.Equal("err.ECR-TMPL-0422.templateImportDependencyWriteUnavailable", problem.GetProperty("messageKey").GetString());
        Assert.Equal(permitCode, problem.GetProperty("codes").GetString());
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    private sealed record Seeded(int VersionId, string TemplateCode, string RegistryCode);

    private static Uri Import(bool dryRun)
        => new($"/api/v1/templates/import?dryRun={(dryRun ? "true" : "false")}", UriKind.Relative);

    private static Task<HttpResponseMessage> PostAsync(
        HttpClient client, JsonNode package, bool dryRun, string? planHash = null, JsonNode? accept = null)
        => client.PostAsJsonAsync(Import(dryRun), new JsonObject
        {
            ["package"] = package.DeepClone(),
            ["accept"] = accept?.DeepClone(),
            ["planHash"] = planHash,
        });

    private static async Task<JsonElement> ApplyAsync(HttpClient client, JsonNode package)
    {
        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(false), HttpStatusCode.OK)
            .ConfigureAwait(false);
        return await JsonAsync(
                await PostAsync(client, package, dryRun: false, planHash: plan.GetProperty("planHash").GetString()).ConfigureAwait(false),
                HttpStatusCode.OK)
            .ConfigureAwait(false);
    }

    private static string Normalize(JsonNode package)
    {
        var copy = package.DeepClone();
        copy["exportedAt"] = null;
        copy["template"]!["code"] = null;
        return copy.ToJsonString();
    }

    private static void RenameRegistry(JsonNode package, string from, string to)
    {
        foreach (var registry in package["dependencies"]!["registries"]!.AsArray())
        {
            if (registry!["code"]!.GetValue<string>() == from)
            {
                registry["code"] = to;
            }
        }

        foreach (var table in package["templateVersion"]!["sheets"]!.AsArray().SelectMany(s => s!["tables"]!.AsArray()))
        {
            foreach (var column in table!["columns"]!.AsArray().Where(c => c!["lookupRegistry"]?.GetValue<string>() == from))
            {
                column!["lookupRegistry"] = to;
            }

            foreach (var entry in table["rowExclusion"]?["countedEntries"]?.AsArray() ?? [])
            {
                entry!["registry"] = to;
            }
        }
    }

    private async Task<int> EventCountAsync(string eventType, string templateCode)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = @type AND DetailsJson LIKE @code;";
        command.Parameters.AddWithValue("@type", eventType);
        command.Parameters.AddWithValue("@code", "%\"" + templateCode + "\"%");
        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>Відбиток рядків cfg опублікованої версії (аркуші, таблиці, колонки, стан) і кількість прив'язок документів (проєкт+шаблон) до неї.</summary>
    private async Task<string> PublishedChecksumAsync(int versionId)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT CONCAT("
            + "(SELECT CHECKSUM_AGG(CHECKSUM(Id, Code, Ordinal, IsDeleted)) FROM cfg.SheetDef WHERE TemplateVersionId = @v), '|', "
            + "(SELECT CHECKSUM_AGG(CHECKSUM(t.Id, t.Code, t.SheetDefId, t.RowExclusionJson)) FROM cfg.TableDef t JOIN cfg.SheetDef s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = @v), '|', "
            + "(SELECT CHECKSUM_AGG(CHECKSUM(c.Id, c.Code, c.DataType, c.LookupRegistryDefId)) FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id = c.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = @v), '|', "
            + "(SELECT CONCAT(Status, ':', Version) FROM cfg.TemplateVersion WHERE Id = @v), '|', "
            + "(SELECT COUNT(*) FROM doc.ProjectTemplateVersion WHERE TemplateVersionId = @v));";
        command.Parameters.AddWithValue("@v", versionId);
        return (string)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private sealed class FailingProbe : Ecr.Infrastructure.Persistence.ITemplateImportFaultProbe
    {
        public void AfterStructure() => throw new InvalidOperationException("Тест: пізня відмова імпорту.");
    }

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

    private async Task<Seeded> SeedAsync(bool publish = false)
    {
        var tag = $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        await using var db = Context();

        var registry = new RegistryDef(EcrCode.Create($"TPIR{tag}"), Name("Statuses"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // Опис, який пройшов би й ручне збереження: ключове поле зі значенням у записі, одне правило.
        var note = new RegistryFieldDef(registry.Id, EcrCode.Create("NOTE"), Name("Note"), CellDataType.String, 1);
        note.MarkKey(true);
        db.RegistryFieldDefs.Add(note);
        db.RegistryRuleDefs.Add(new RegistryRuleDef(
            registry.Id, EcrCode.Create("R1"), RegistryRuleKind.Expression, "1 = 1", ValidationSeverity.Warning, Name("Always")));
        await db.SaveChangesAsync().ConfigureAwait(false);

        var entry = new RegistryEntry(registry.Id, EcrCode.Create("ACT"), Name("Active"), createdByUserId: 1, Now);
        db.RegistryEntries.Add(entry);
        var noteValue = new RegistryValue(entry, note.Id);
        noteValue.Set(CellDataType.String, "active", null);
        db.RegistryValues.Add(noteValue);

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

        if (publish)
        {
            version.Publish(1, Now);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return new Seeded(version.Id, template.Code, registry.Code);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private Task<HttpClient> SignedInAsync(EcrApiFactory app, IReadOnlyList<string> permissions)
        => SignedInAsync(app, app, permissions);

    private async Task<HttpClient> SignedInAsync(
        EcrApiFactory errors,
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app,
        IReadOnlyList<string> permissions,
        string? denyRegistryCode = null)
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

            if (denyRegistryCode is not null)
            {
                var registryId = await db.RegistryDefs.Where(r => r.Code == denyRegistryCode).Select(r => r.Id).SingleAsync().ConfigureAwait(false);
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, registryId, GrantLevel.Read, isDeny: true));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {errors.ErrorsText}");

        return client;
    }
}
