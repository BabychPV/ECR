// tests/Ecr.Api.Tests/TemplatePackageImportApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Domain.Entities.Calculations;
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
public sealed partial class TemplatePackageImportApiTests(SqlServerFixture sql)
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
    /// Стеля тіла 32 МБ (D-588; було 8 МБ) оголошена на ендпоінті (ті самі метадані, які читає Kestrel). ⚠ TestServer стелі НЕ виконує
    /// (прецедент <c>PermitTypesHttpTests</c>), тож перевіряється оголошення, а не робота обмежувача.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public void Імпорт_оголошує_стелю_тіла_32_МБ()
    {
        using var app = new EcrApiFactory(sql);

        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        var endpoint = Assert.Single(endpoints, e =>
            e.Metadata.GetMetadata<ControllerActionDescriptor>() is { ControllerName: "TemplateImport", ActionName: "Import" });
        Assert.Equal(32L * 1024 * 1024, endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
    }

    /// <summary>
    /// D-588: експорт → імпорт НОВОЮ версією того самого шаблону переносить прив'язки розрахунку дослівно (колонка, методологія,
    /// вихід, <c>isActive</c>, предикат із ключами на колонки НОВОЇ чернетки); прив'язки вихідної версії не чіпаються; повторний
    /// експорт дорівнює вихідному пакету; подія журналу несе кількість прив'язок.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Експорт_імпорт_новою_версією_переносить_привязки_дослівно()
    {
        // Колонку CALC додаємо в чернетку (у опубліковану версію структуру не дописати — ECR-TMPL-0409), публікуємо після.
        var seeded = await SeedAsync().ConfigureAwait(true);
        var stand = await AddBindingsAsync(seeded.VersionId).ConfigureAwait(true);
        await using (var publishDb = Context())
        {
            var draft = await publishDb.TemplateVersions.SingleAsync(v => v.Id == seeded.VersionId).ConfigureAwait(true);
            draft.Publish(1, Now);
            await publishDb.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. All, "Calculation.View", "Calculation.EditRule"]).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);

        var bindings = package["templateVersion"]!["calculationBindings"]!.AsArray();
        Assert.Equal(2, bindings.Count);
        var active = bindings.Single(b => b!["output"]!.GetValue<string>() == "OUT1")!;
        Assert.True(active["isActive"]!.GetValue<bool>());
        Assert.Equal(stand.MethodologyCode, active["methodology"]!.GetValue<string>());
        Assert.Equal("CALC", active["column"]!["column"]!.GetValue<string>());
        Assert.Equal("{\"" + stand.StatusPath + "\":\"ACT\",\"note\":\"x\"}", active["match"]!.GetValue<string>());
        Assert.False(bindings.Single(b => b!["output"]!.GetValue<string>() == "OUT2")!["isActive"]!.GetValue<bool>());
        var sourceBefore = await BindingsOfAsync(seeded.VersionId).ConfigureAwait(true);

        var created = await ApplyAsync(client, package).ConfigureAwait(true);

        Assert.Equal("created", created.GetProperty("outcome").GetString());
        Assert.Equal(2, created.GetProperty("template").GetProperty("calculationBindings").GetInt32());
        var versionId = created.GetProperty("templateVersionId").GetInt32();
        Assert.NotEqual(seeded.VersionId, versionId);

        await using (var db = Context())
        {
            var columns = await (from c in db.ColumnDefs
                                 join t in db.TableDefs on c.TableDefId equals t.Id
                                 join s in db.SheetDefs on t.SheetDefId equals s.Id
                                 where s.TemplateVersionId == versionId
                                 select new { c.Id, c.Code, c.TableDefId }).ToListAsync().ConfigureAwait(true);
            var calc = columns.Single(c => c.Code == "CALC");
            var status = columns.Single(c => c.Code == "STATUS");
            var written = await db.CalculationBindings.AsNoTracking().Where(b => b.ColumnDefId == calc.Id)
                .OrderBy(b => b.OutputCode).ToListAsync().ConfigureAwait(true);
            Assert.Equal(2, written.Count);
            Assert.All(written, b => Assert.Equal((calc.TableDefId, stand.MethodologyId), (b.TableDefId, b.MethodologyId)));
            Assert.Equal(
                ("OUT1", true, "{\"" + status.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\":\"ACT\",\"note\":\"x\"}"),
                (written[0].OutputCode, written[0].IsActive, written[0].MatchJson));
            Assert.Equal(("OUT2", false, "{}"), (written[1].OutputCode, written[1].IsActive, written[1].MatchJson));
        }

        Assert.Equal(sourceBefore, await BindingsOfAsync(seeded.VersionId).ConfigureAwait(true));

        var again = await ExportAsync(client, versionId).ConfigureAwait(true);
        var expected = package.DeepClone();
        expected["templateVersion"]!["version"] = created.GetProperty("template").GetProperty("version").GetString();
        Assert.Equal(Normalize(expected), Normalize(again));

        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(true);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP (1) DetailsJson FROM aud.SecurityEvent WHERE EventType = 'TemplatePackageImported' AND DetailsJson LIKE @v ORDER BY Id DESC;";
        command.Parameters.AddWithValue("@v", "%\"templateVersionId\":" + versionId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",%");
        var details = JsonDocument.Parse((string)(await command.ExecuteScalarAsync().ConfigureAwait(true))!).RootElement;
        Assert.Equal(2, details.GetProperty("calculationBindings").GetInt32());
        Assert.Equal(1, details.GetProperty("calculationBindingsInactive").GetInt32());
    }

    /// <summary>
    /// D-588: версія з прив'язками розрахунку без <c>Calculation.View</c> не вивантажується — 403 із назвою права, а не
    /// пакет без прив'язок.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Експорт_версії_з_привязками_без_Calculation_View_403()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddBindingsAsync(seeded.VersionId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);

        var response = await client.GetAsync(new Uri($"/api/v1/template-versions/{seeded.VersionId}/export", UriKind.Relative))
            .ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
        Assert.Contains("Calculation.View", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// D-588: без права ручного запису прив'язки (<c>Calculation.EditRule</c>) сухий прогін називає його в
    /// <c>missingPermissions</c>, а запис — 403 і нічого не записано (жодної чернетки без прив'язок).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Пакет_з_привязками_без_права_Calculation_EditRule_відмова_без_запису()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddBindingsAsync(seeded.VersionId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. All, "Calculation.View"]).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "B";
        var before = await CountsAsync().ConfigureAwait(true);
        var bindingsBefore = await BindingCountAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Contains("Calculation.EditRule", plan.GetProperty("missingPermissions").EnumerateArray().Select(p => p.GetString()));

        var denied = await PostAsync(client, package, dryRun: false, planHash: plan.GetProperty("planHash").GetString())
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
        Assert.Equal(bindingsBefore, await BindingCountAsync().ConfigureAwait(true));
    }

    /// <summary>D-588: прив'язки — частина плану: змінили прив'язку між сухим прогоном і записом — 409, нічого не записано.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Зміна_привязки_після_сухого_прогону_409()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddBindingsAsync(seeded.VersionId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. All, "Calculation.View", "Calculation.EditRule"]).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "H";
        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var before = await CountsAsync().ConfigureAwait(true);

        package["templateVersion"]!["calculationBindings"]![1]!["isActive"] = true;
        var stale = await PostAsync(client, package, dryRun: false, planHash: plan.GetProperty("planHash").GetString())
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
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

    /// <summary>Доповнення довідника під забороною (Deny): план — inaccessible, запис — 422 (раніше 403 з кодом права).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Заборона_на_довідник_при_доповненні_план_inaccessible_запис_422()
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
        // ⚠ Заборона читання виграє вже в плані: довідник — `inaccessible` (блокер), запис — 422, а не 403 «бракує права».
        Assert.Equal(
            "inaccessible",
            plan.GetProperty("registries").EnumerateArray()
                .Single(r => r.GetProperty("code").GetString() == seeded.RegistryCode).GetProperty("status").GetString());
        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.UnprocessableEntity)
            .ConfigureAwait(true);

        Assert.Contains("templateImportBlocked", problem.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// ⛔ План порівнює пакет з наявними довідниками: без <c>Registry.View</c> — 403 з назвою права (і сухий прогін, і запис),
    /// а не звіт <c>same/differs</c> про довідник, якого викликач не бачить.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task План_з_залежністю_без_Registry_View_403(bool dryRun)
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var exporter = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(exporter, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "V";
        using var client = await SignedInAsync(app, ["Template.View", "Template.Import"]).ConfigureAwait(true);
        var before = await CountsAsync().ConfigureAwait(true);

        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun, planHash: dryRun ? null : "x").ConfigureAwait(true),
                HttpStatusCode.Forbidden)
            .ConfigureAwait(true);

        Assert.Equal("Registry.View", problem.GetProperty("permission").GetString());
        Assert.DoesNotContain(seeded.RegistryCode, problem.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// ⛔ Наявний довідник під забороною (Deny): план не розкриває його вміст — один статус <c>inaccessible</c> із блокером
    /// <c>dependencyInaccessible</c>, без переліків полів, записів і розбіжностей; запис відмовляє 422.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Заборонений_наявний_довідник_у_плані_inaccessible_без_вмісту()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var exporter = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(exporter, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "I";
        var entries = package["dependencies"]!["registries"]!.AsArray()
            .Single(r => r!["code"]!.GetValue<string>() == seeded.RegistryCode)!["entries"]!.AsArray();
        var extra = entries.Single()!.DeepClone();
        extra["code"] = "SECRETDIFF";
        entries.Add(extra);
        using var client = await SignedInAsync(app, app, Creator, denyRegistryCode: seeded.RegistryCode).ConfigureAwait(true);
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);

        var dependency = plan.GetProperty("registries").EnumerateArray()
            .Single(r => r.GetProperty("code").GetString() == seeded.RegistryCode);
        Assert.Equal("inaccessible", dependency.GetProperty("status").GetString());
        Assert.Equal(0, dependency.GetProperty("existingDifferencesTotal").GetInt32());
        Assert.Equal(0, dependency.GetProperty("existingDifferences").GetArrayLength());
        Assert.Equal(0, dependency.GetProperty("requiredAdditions").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, dependency.GetProperty("additions").ValueKind);
        Assert.Contains(
            plan.GetProperty("blockers").EnumerateArray(),
            b => b.GetProperty("kind").GetString() == "dependencyInaccessible" && b.GetProperty("location").GetString() == seeded.RegistryCode);
        Assert.DoesNotContain("SECRETDIFF", plan.GetProperty("registries").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETDIFF", plan.GetProperty("warnings").ToString(), StringComparison.Ordinal);

        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString()).ConfigureAwait(true),
                HttpStatusCode.UnprocessableEntity)
            .ConfigureAwait(true);
        Assert.Contains("templateImportBlocked", problem.ToString(), StringComparison.Ordinal);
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
    /// Створення ТИПУ дозволу за згодою (тип перейменовано в пакеті — у базі його немає): тип і всі його реєстри (шапка, таблиця,
    /// прихований список) створено й опубліковано ручним шляхом, колонка-список нової чернетки посилається на нову шапку;
    /// повторний експорт тотожний пакету — разом зі складом, перевірками й значеннями списку «лише для типу».
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Згода_на_створення_типу_дозволу_створює_опублікований_тип_і_повторний_експорт_тотожний()
    {
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, PermitAdmin).ConfigureAwait(true);
        var tag = Tag();
        await PublishPermitTypeAsync(admin, "PT" + tag).ConfigureAwait(true);
        var seeded = await SeedAsync(lookups: [("PERMIT_COL", "PRM_PT" + tag)]).ConfigureAwait(true);
        var newType = "PN" + tag;
        var package = Rename(await ExportAsync(admin, seeded.VersionId).ConfigureAwait(true), ("PT" + tag, newType));
        package["template"]!["code"] = seeded.TemplateCode + "K";
        var accept = Accept(createPermitTypes: [newType]);

        var plan = await JsonAsync(await PostAsync(admin, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var typePlan = plan.GetProperty("permitTypes").EnumerateArray().Single();
        Assert.Equal("missing", typePlan.GetProperty("status").GetString());
        Assert.Contains(
            "choice:ROWS.KIND=Flare", typePlan.GetProperty("additions").GetProperty("items").EnumerateArray().Select(i => i.GetString()));
        Assert.All(
            plan.GetProperty("registries").EnumerateArray().Where(r => r.GetProperty("code").GetString()!.StartsWith("PRM_" + newType, StringComparison.Ordinal)),
            r => Assert.Equal("permitType " + newType, r.GetProperty("ownedBy").GetString()));
        Assert.Equal(0, plan.GetProperty("missingPermissions").GetArrayLength());

        var created = await JsonAsync(
                await PostAsync(admin, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal("created", created.GetProperty("outcome").GetString());

        var versionId = created.GetProperty("templateVersionId").GetInt32();
        await using (var db = Context())
        {
            var type = await db.PermitTypeDefs.AsNoTracking().SingleAsync(t => t.Code == newType).ConfigureAwait(true);
            Assert.Equal(PermitTypeStatus.Published, type.Status);
            Assert.Null(type.DraftJson);
            var codes = await db.RegistryDefs.Where(r => r.Code.StartsWith("PRM_" + newType)).Select(r => r.Code).ToListAsync().ConfigureAwait(true);
            Assert.Equal(
                ["PRM_" + newType, $"PRM_{newType}_ROWS", $"PRM_{newType}_ROWS_KIND"],
                codes.Order(StringComparer.Ordinal));
            Assert.Equal(type.HeaderRegistryDefId, await LookupOfAsync(db, versionId, "PERMIT_COL").ConfigureAwait(true));
        }

        var again = await ExportAsync(admin, versionId).ConfigureAwait(true);
        Assert.Equal(Normalize(package), Normalize(again));
        Assert.Equal(1, await EventCountAsync("TemplatePackageImported", newType).ConfigureAwait(true));
    }

    /// <summary>
    /// Створення ГРУПИ дозволів (і типу її складу) за згодою: група з тим самим складом і прихованим реєстром; колонка-список
    /// посилається на реєстр групи; повторний експорт тотожний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Згода_на_створення_групи_дозволів_створює_групу_зі_складом_і_повторний_експорт_тотожний()
    {
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, PermitAdmin).ConfigureAwait(true);
        var tag = Tag();
        await PublishPermitTypeAsync(admin, "PT" + tag).ConfigureAwait(true);
        await CreatePermitGroupAsync(admin, "GRP" + tag, "PT" + tag).ConfigureAwait(true);
        var seeded = await SeedAsync(lookups: [("GROUP_COL", "PRMG_GRP" + tag)]).ConfigureAwait(true);
        var (newType, newGroup) = ("PN" + tag, "GRN" + tag);
        var package = Rename(await ExportAsync(admin, seeded.VersionId).ConfigureAwait(true), ("PT" + tag, newType), ("GRP" + tag, newGroup));
        package["template"]!["code"] = seeded.TemplateCode + "G";
        var accept = Accept(createPermitTypes: [newType, newGroup]);

        var plan = await JsonAsync(await PostAsync(admin, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal("missing", plan.GetProperty("permitGroups").EnumerateArray().Single().GetProperty("status").GetString());
        var created = await JsonAsync(
                await PostAsync(admin, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);

        var versionId = created.GetProperty("templateVersionId").GetInt32();
        await using (var db = Context())
        {
            var group = await db.PermitGroups.AsNoTracking().Include(g => g.Members).SingleAsync(g => g.Code == newGroup).ConfigureAwait(true);
            var typeId = await db.PermitTypeDefs.Where(t => t.Code == newType).Select(t => t.Id).SingleAsync().ConfigureAwait(true);
            Assert.Equal([typeId], group.Members.Select(m => m.PermitTypeDefId));
            Assert.Equal(group.RegistryDefId, await LookupOfAsync(db, versionId, "GROUP_COL").ConfigureAwait(true));
        }

        Assert.Equal(Normalize(package), Normalize(await ExportAsync(admin, versionId).ConfigureAwait(true)));
    }

    /// <summary>
    /// Доповнення наявного ТИПУ лише ДОДАЄ: відсутній стовпець і значення списку з'являються новою версією; наявний стовпець з
    /// іншим підписом у пакеті лишається як був (розбіжність у звіті), наявні значення списку не змінюють кодів.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Доповнення_типу_дозволу_додає_лише_відсутнє_і_не_чіпає_наявного()
    {
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, PermitAdmin).ConfigureAwait(true);
        var type = "PT" + Tag();
        await PublishPermitTypeAsync(admin, type).ConfigureAwait(true);
        var seeded = await SeedAsync(lookups: [("PERMIT_COL", "PRM_" + type)]).ConfigureAwait(true);
        var package = await ExportAsync(admin, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "X";
        var fields = RegistryNode(package, $"PRM_{type}_ROWS")["fields"]!.AsArray();
        var num = fields.Single(f => f!["code"]!.GetValue<string>() == "NUM")!;
        num["nameL10n"]!["values"]!["en"] = "Changed in package";
        var note = num.DeepClone();
        note["code"] = "NOTE";
        note["isKey"] = false;
        note["isRequired"] = false;
        note["ordinal"] = 4;
        fields.Add(note);
        var choices = RegistryNode(package, $"PRM_{type}_ROWS_KIND")["entries"]!.AsArray();
        var vent = choices[0]!.DeepClone();
        vent["code"] = "V003";
        vent["ordinal"] = 3;
        vent["displayL10n"]!["values"]!["en"] = "Vent";
        choices.Add(vent);
        var accept = Accept(extendPermitTypes: [type]);

        var plan = await JsonAsync(await PostAsync(admin, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var typePlan = plan.GetProperty("permitTypes").EnumerateArray().Single();
        Assert.Equal("differs", typePlan.GetProperty("status").GetString());
        Assert.Equal(
            ["choice:ROWS.KIND=Vent", "column:ROWS.NOTE"],
            typePlan.GetProperty("additions").GetProperty("items").EnumerateArray().Select(i => i.GetString()));
        Assert.Equal(["column:ROWS.NUM"], typePlan.GetProperty("existingDifferences").EnumerateArray().Select(i => i.GetString()));
        await JsonAsync(
                await PostAsync(admin, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);

        await using var db = Context();
        var stored = await db.PermitTypeDefs.AsNoTracking().SingleAsync(t => t.Code == type).ConfigureAwait(true);
        Assert.Equal((2, PermitTypeStatus.Published), (stored.Version, stored.Status));
        var table = await db.RegistryDefs.AsNoTracking().SingleAsync(r => r.Code == $"PRM_{type}_ROWS").ConfigureAwait(true);
        var tableFields = await db.RegistryFieldDefs.AsNoTracking().Where(f => f.RegistryDefId == table.Id).ToListAsync().ConfigureAwait(true);
        Assert.Contains(tableFields, f => f.Code == "NOTE");
        Assert.Equal("NUM", tableFields.Single(f => f.Code == "NUM").NameL10n.Values["en"]);
        var list = await db.RegistryDefs.AsNoTracking().SingleAsync(r => r.Code == $"PRM_{type}_ROWS_KIND").ConfigureAwait(true);
        var entries = await db.RegistryEntries.AsNoTracking().Where(e => e.RegistryDefId == list.Id).ToListAsync().ConfigureAwait(true);
        Assert.Equal(
            ["V001:Stack", "V002:Flare", "V003:Vent"],
            entries.Where(e => e.IsActive).OrderBy(e => e.Code, StringComparer.Ordinal).Select(e => $"{e.Code}:{e.DisplayL10n.Values["en"]}"));
    }

    /// <summary>Доповнення наявної ГРУПИ лише додає новий тип у кінець складу; назва наявної групи з пакета не переписується.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Доповнення_групи_дозволів_додає_лише_новий_тип_у_кінець_складу()
    {
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, PermitAdmin).ConfigureAwait(true);
        var tag = Tag();
        var (first, second, group) = ("PA" + tag, "PB" + tag, "GRP" + tag);
        await PublishPermitTypeAsync(admin, first).ConfigureAwait(true);
        await PublishPermitTypeAsync(admin, second).ConfigureAwait(true);
        await CreatePermitGroupAsync(admin, group, first).ConfigureAwait(true);
        var seeded = await SeedAsync(lookups: [("GROUP_COL", "PRMG_" + group), ("B_COL", "PRM_" + second)]).ConfigureAwait(true);
        var package = await ExportAsync(admin, seeded.VersionId).ConfigureAwait(true);
        package["template"]!["code"] = seeded.TemplateCode + "M";
        var groupNode = package["dependencies"]!["permitGroups"]!.AsArray().Single()!;
        groupNode["nameL10n"]!["values"]!["en"] = "Renamed in package";
        groupNode["members"]!.AsArray().Add(new JsonObject { ["permitType"] = second, ["ordinal"] = 2 });
        var accept = Accept(extendPermitTypes: [group]);

        var plan = await JsonAsync(await PostAsync(admin, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var groupPlan = plan.GetProperty("permitGroups").EnumerateArray().Single();
        Assert.Equal("differs", groupPlan.GetProperty("status").GetString());
        Assert.Equal(["member:" + second], groupPlan.GetProperty("additions").GetProperty("items").EnumerateArray().Select(i => i.GetString()));
        await JsonAsync(
                await PostAsync(admin, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);

        await using var db = Context();
        var stored = await db.PermitGroups.AsNoTracking().Include(g => g.Members).SingleAsync(g => g.Code == group).ConfigureAwait(true);
        var ids = await db.PermitTypeDefs.Where(t => t.Code == first || t.Code == second).ToDictionaryAsync(t => t.Code, t => t.Id).ConfigureAwait(true);
        Assert.Equal([ids[first], ids[second]], stored.Members.OrderBy(m => m.Ordinal).Select(m => m.PermitTypeDefId));
        Assert.Equal(group, stored.NameL10n.Values["en"]);
    }

    /// <summary>
    /// Створення типу без кожного з прав ручного шляху (<c>Permit.EditType</c>, <c>Permit.PublishType</c>) — 403 з кодом САМЕ
    /// того права (без коду типу), сухий прогін його називає, нічого не записано.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("Permit.EditType")]
    [InlineData("Permit.PublishType")]
    public async Task Без_права_на_тип_дозволу_403_з_кодом_права(string withheld)
    {
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, PermitAdmin).ConfigureAwait(true);
        using var client = await SignedInAsync(app, [.. PermitAdmin.Where(p => p != withheld)]).ConfigureAwait(true);
        var tag = Tag();
        await PublishPermitTypeAsync(admin, "PT" + tag).ConfigureAwait(true);
        var seeded = await SeedAsync(lookups: [("PERMIT_COL", "PRM_PT" + tag)]).ConfigureAwait(true);
        var newType = "PN" + tag;
        var package = Rename(await ExportAsync(admin, seeded.VersionId).ConfigureAwait(true), ("PT" + tag, newType));
        package["template"]!["code"] = seeded.TemplateCode + "W";
        var accept = Accept(createPermitTypes: [newType]);
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal([withheld], plan.GetProperty("missingPermissions").EnumerateArray().Select(p => p.GetString()));
        var problem = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.Forbidden)
            .ConfigureAwait(true);

        Assert.Equal(withheld, problem.GetProperty("permission").GetString());
        Assert.DoesNotContain(newType, problem.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// ⛔ Атомарність разом із ТИПОМ і ГРУПОЮ дозволів: відмова пізно (після запису структури чернетки) — ні типу, ні його
    /// реєстрів і полів, ні групи, ні шаблону, ні журналів, ні події.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Пізня_відмова_відкочує_і_створені_тип_та_групу_дозволів()
    {
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(
            s => s.AddSingleton<Ecr.Infrastructure.Persistence.ITemplateImportFaultProbe, FailingProbe>()));
        using var admin = await SignedInAsync(baseApp, app, PermitAdmin).ConfigureAwait(true);
        var tag = Tag();
        await PublishPermitTypeAsync(admin, "PT" + tag).ConfigureAwait(true);
        await CreatePermitGroupAsync(admin, "GRP" + tag, "PT" + tag).ConfigureAwait(true);
        var seeded = await SeedAsync(lookups: [("PERMIT_COL", "PRM_PT" + tag), ("GROUP_COL", "PRMG_GRP" + tag)]).ConfigureAwait(true);
        var (newType, newGroup) = ("PN" + tag, "GRN" + tag);
        var package = Rename(await ExportAsync(admin, seeded.VersionId).ConfigureAwait(true), ("PT" + tag, newType), ("GRP" + tag, newGroup));
        var newCode = seeded.TemplateCode + "R";
        package["template"]!["code"] = newCode;
        var accept = Accept(createPermitTypes: [newType, newGroup]);
        var before = await CountsAsync().ConfigureAwait(true);

        var plan = await JsonAsync(await PostAsync(admin, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        Assert.Equal("planned", plan.GetProperty("outcome").GetString());
        var response = await PostAsync(admin, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(before, await CountsAsync().ConfigureAwait(true));
        Assert.Equal(0, await EventCountAsync("TemplatePackageImported", newCode).ConfigureAwait(true));
        await using var db = Context();
        Assert.False(await db.PermitTypeDefs.AnyAsync(t => t.Code == newType).ConfigureAwait(true));
        Assert.False(await db.RegistryDefs.AnyAsync(r => r.Code.StartsWith("PRM_" + newType) || r.Code == "PRMG_" + newGroup).ConfigureAwait(true));
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    private static readonly string[] PermitAdmin = [.. Creator, "Permit.EditType", "Permit.PublishType"];

    private static string Tag() => $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();

    private static JsonObject Accept(
        string[]? createRegistries = null, string[]? extendRegistries = null, string[]? createPermitTypes = null, string[]? extendPermitTypes = null)
    {
        static JsonArray? Array(string[]? codes) => codes is null ? null : new JsonArray([.. codes.Select(c => (JsonNode?)JsonValue.Create(c))]);
        return new JsonObject
        {
            ["createRegistries"] = Array(createRegistries),
            ["extendRegistries"] = Array(extendRegistries),
            ["createPermitTypes"] = Array(createPermitTypes),
            ["extendPermitTypes"] = Array(extendPermitTypes),
        };
    }

    /// <summary>Перейменування кодів у ВСЬОМУ пакеті (тип і його реєстри <c>PRM_…</c>, група і <c>PRMG_…</c>, склад, колонки).</summary>
    private static JsonNode Rename(JsonNode package, params (string From, string To)[] renames)
    {
        var text = package.ToJsonString();
        foreach (var (from, to) in renames)
        {
            text = text.Replace(from, to, StringComparison.Ordinal);
        }

        return JsonNode.Parse(text)!;
    }

    private static JsonNode RegistryNode(JsonNode package, string code)
        => package["dependencies"]!["registries"]!.AsArray().Single(r => r!["code"]!.GetValue<string>() == code)!;

    private static async Task<int?> LookupOfAsync(EcrDbContext db, int versionId, string columnCode)
        => await (
                from c in db.ColumnDefs
                join t in db.TableDefs on c.TableDefId equals t.Id
                join s in db.SheetDefs on t.SheetDefId equals s.Id
                where s.TemplateVersionId == versionId && c.Code == columnCode
                select c.LookupRegistryDefId)
            .SingleAsync().ConfigureAwait(false);

    private static JsonObject PermitColumn(
        string code, string dataType, int order, bool key = false, string? listScope = null, string[]? choices = null,
        string? group = null, int? precision = null, int? scale = null)
        => new()
        {
            ["code"] = code,
            ["nameL10n"] = new JsonObject { ["en"] = code },
            ["dataType"] = dataType,
            ["unitId"] = null,
            ["required"] = key,
            ["key"] = key,
            ["group"] = group,
            ["precision"] = precision,
            ["scale"] = scale,
            ["listScope"] = listScope,
            ["listRegistryCode"] = null,
            ["siblingTableCode"] = null,
            ["choices"] = choices is null ? null : new JsonArray([.. choices.Select(c => (JsonNode?)JsonValue.Create(c))]),
            ["order"] = order,
        };

    /// <summary>
    /// Тип дозволу ручним шляхом (заведення → чернетка → публікація): таблиця ROWS — ключ NUM, список «лише для типу» KIND
    /// (Stack, Flare), число LIMIT у групі LIMITS з точністю, перевірка таблиці NONNEG.
    /// </summary>
    private static async Task PublishPermitTypeAsync(HttpClient admin, string code)
    {
        var created = await JsonAsync(
                await admin.PostAsJsonAsync(
                    new Uri("/api/v1/permit-types", UriKind.Relative), new { code, nameL10n = new { en = code }, category = "Air" }).ConfigureAwait(false),
                HttpStatusCode.Created)
            .ConfigureAwait(false);
        var draft = new JsonObject
        {
            ["rowVersion"] = created.GetProperty("rowVersion").GetString(),
            ["nameL10n"] = new JsonObject { ["en"] = code },
            ["category"] = "Air",
            ["tables"] = new JsonArray(new JsonObject
            {
                ["code"] = "ROWS",
                ["nameL10n"] = new JsonObject { ["en"] = "Rows" },
                ["order"] = 1,
                ["columns"] = new JsonArray(
                    PermitColumn("NUM", "String", 1, key: true),
                    PermitColumn("KIND", "Lookup", 2, listScope: "TypeOnly", choices: ["Stack", "Flare"]),
                    PermitColumn("LIMIT", "Decimal", 3, group: "LIMITS", precision: 18, scale: 2)),
                ["rules"] = new JsonArray(new JsonObject
                {
                    ["code"] = "NONNEG",
                    ["nameL10n"] = new JsonObject { ["en"] = "Not negative" },
                    ["expression"] = "ROW.LIMIT >= 0",
                    ["severity"] = "Block",
                }),
            }),
            ["rules"] = new JsonArray(),
        };
        var replaced = await JsonAsync(
                await admin.PutAsJsonAsync(new Uri($"/api/v1/permit-types/{code}", UriKind.Relative), draft).ConfigureAwait(false),
                HttpStatusCode.OK)
            .ConfigureAwait(false);
        await JsonAsync(
                await admin.PostAsJsonAsync(
                    new Uri($"/api/v1/permit-types/{code}/publish", UriKind.Relative),
                    new { reason = "тип дозволу для тесту імпорту", rowVersion = replaced.GetProperty("rowVersion").GetString() }).ConfigureAwait(false),
                HttpStatusCode.OK)
            .ConfigureAwait(false);
    }

    private static async Task CreatePermitGroupAsync(HttpClient admin, string code, params string[] typeCodes)
        => await JsonAsync(
                await admin.PostAsJsonAsync(
                    new Uri("/api/v1/permit-groups", UriKind.Relative),
                    new { code, nameL10n = new { en = code }, descriptionL10n = new { en = "Group of " + code }, typeCodes }).ConfigureAwait(false),
                HttpStatusCode.Created)
            .ConfigureAwait(false);


    private sealed record Seeded(int VersionId, string TemplateCode, string RegistryCode);

    private sealed record BindingStand(int MethodologyId, string MethodologyCode, string StatusPath);

    /// <summary>
    /// До версії (таблиця з колонкою STATUS) — обчислювана колонка CALC і методологія з виходами OUT1/OUT2: активна прив'язка
    /// CALC ← OUT1 з предикатом на STATUS (ключ — Id колонки) і вимкнена CALC ← OUT2.
    /// </summary>
    private async Task<BindingStand> AddBindingsAsync(int versionId)
    {
        await using var db = Context();
        var status = await (from c in db.ColumnDefs
                            join t in db.TableDefs on c.TableDefId equals t.Id
                            join s in db.SheetDefs on t.SheetDefId equals s.Id
                            where s.TemplateVersionId == versionId && c.Code == "STATUS"
                            select new { c.Id, c.TableDefId, Table = t.Code, Sheet = s.Code }).SingleAsync().ConfigureAwait(false);

        var calc = new ColumnDef(status.TableDefId, EcrCode.Create("CALC"), Name("Calc"), 50, CellDataType.Calculated);
        db.ColumnDefs.Add(calc);

        var methodology = new Methodology(EcrCode.Create($"MB{Tag()}"), Name("M"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var methodologyVersion = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        db.MethodologyVersions.Add(methodologyVersion);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var unitId = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        db.MethodologyOutputs.Add(new MethodologyOutput(methodologyVersion.Id, EcrCode.Create("OUT1"), unitId));
        db.MethodologyOutputs.Add(new MethodologyOutput(methodologyVersion.Id, EcrCode.Create("OUT2"), unitId));

        var statusKey = status.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        db.CalculationBindings.Add(new CalculationBinding(
            status.TableDefId, calc.Id, methodology.Id, "OUT1", "{\"" + statusKey + "\":\"ACT\",\"note\":\"x\"}"));
        var inactive = new CalculationBinding(status.TableDefId, calc.Id, methodology.Id, "OUT2", "{}");
        inactive.Update("{}", isActive: false);
        db.CalculationBindings.Add(inactive);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new BindingStand(methodology.Id, methodology.Code, $"{status.Sheet}/{status.Table}/STATUS");
    }

    /// <summary>Відбиток прив'язок версії (адреса, стан, предикат).</summary>
    private async Task<string> BindingsOfAsync(int versionId)
    {
        await using var db = Context();
        var rows = await (from b in db.CalculationBindings
                          join c in db.ColumnDefs on b.ColumnDefId equals c.Id
                          join t in db.TableDefs on c.TableDefId equals t.Id
                          join s in db.SheetDefs on t.SheetDefId equals s.Id
                          where s.TemplateVersionId == versionId
                          orderby b.Id
                          select new { b.Id, b.ColumnDefId, b.TableDefId, b.MethodologyId, b.OutputCode, b.MatchJson, b.IsActive })
            .ToListAsync().ConfigureAwait(false);
        return JsonSerializer.Serialize(rows);
    }

    private async Task<int> BindingCountAsync()
    {
        await using var db = Context();
        return await db.CalculationBindings.CountAsync().ConfigureAwait(false);
    }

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

    /// <summary>Рядки всіх таблиць, які може зачепити імпорт (шаблон, довідники, типи й групи дозволів, журнали).</summary>
    private sealed record Counts(
        int Templates,
        int Versions,
        int Registries,
        int Entries,
        int RegistryFields,
        int RegistryRules,
        int RegistryKeys,
        int PermitTypes,
        int PermitTables,
        int PermitFields,
        int PermitGroups,
        int PermitGroupMembers,
        int StructureChanges,
        int SecurityEvents);

    private async Task<Counts> CountsAsync()
    {
        await using var db = Context();
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM aud.StructureChange), (SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = 'TemplatePackageImported');";
        int structure, events;
        await using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
        {
            await reader.ReadAsync().ConfigureAwait(false);
            (structure, events) = (reader.GetInt32(0), reader.GetInt32(1));
        }

        return new Counts(
            await db.Templates.CountAsync().ConfigureAwait(false),
            await db.TemplateVersions.CountAsync().ConfigureAwait(false),
            await db.RegistryDefs.CountAsync().ConfigureAwait(false),
            await db.RegistryEntries.CountAsync().ConfigureAwait(false),
            await db.RegistryFieldDefs.CountAsync().ConfigureAwait(false),
            await db.RegistryRuleDefs.CountAsync().ConfigureAwait(false),
            await db.RegistryKeyDefs.CountAsync().ConfigureAwait(false),
            await db.PermitTypeDefs.CountAsync().ConfigureAwait(false),
            await db.PermitTypeTables.CountAsync().ConfigureAwait(false),
            await db.PermitFieldMetas.CountAsync().ConfigureAwait(false),
            await db.PermitGroups.CountAsync().ConfigureAwait(false),
            await db.PermitGroupMembers.CountAsync().ConfigureAwait(false),
            structure,
            events);
    }

    private async Task<Seeded> SeedAsync(bool publish = false, (string Code, string Registry)[]? lookups = null)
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

        // Колонки-списки на реєстри типів і груп дозволів (шапка PRM_…, група PRMG_…).
        var ordinal = 2;
        foreach (var (code, registryCode) in lookups ?? [])
        {
            var target = await db.RegistryDefs.Where(r => r.Code == registryCode).Select(r => r.Id).SingleAsync().ConfigureAwait(false);
            var lookup = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), ordinal++, CellDataType.Lookup);
            lookup.SetLookup(target);
            db.ColumnDefs.Add(lookup);
        }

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
