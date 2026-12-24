using System.Net;
using System.Net.Http.Json;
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
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Пакет скриптових методологій <c>ecr-methodology-package</c> v2 через HTTP: експорт кількох версій одним файлом
/// (бібліотека додається сама), імпорт із планом, вибором методологій і хешем плану, заміна зайнятого номера версії,
/// блокери й права.
/// </summary>
[Collection("SqlServer")]
public sealed class MethodologyScriptPackageApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Mpkg-Tests-2026!";

    private const string Export = "/api/v1/methodologies/package/export";

    private const string Import = "/api/v1/methodologies/package/import";

    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Editor = ["Calculation.View", "Calculation.EditFormula"];

    private sealed record Created(int MethodologyId, int VersionId, string Code);

    private sealed record Stand(string TableCode, string NumberColumn);

    // ---------- стенд ----------

    private async Task<Stand> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 209901, columnCount: 3).ConfigureAwait(false);

        await using var db = builder.CreateContext();
        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId).ConfigureAwait(false);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).OrderBy(c => c.Ordinal).ToListAsync().ConfigureAwait(false);
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
        version.Publish(1, Now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Stand(table.Code, columns[1].Code);
    }

    private async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> app, string[] permissions)
    {
        var name = $"mpk_{Guid.NewGuid():N}"[..20];

        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            if (permissions.Length > 0)
            {
                var role = new Role(
                    EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Package tests" }));
                db.Roles.Add(role);
                await db.SaveChangesAsync().ConfigureAwait(false);
                foreach (var permission in permissions)
                {
                    db.RolePermissions.Add(new RolePermission(role.Id, permission));
                }

                db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}");
        return client;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    /// <summary>Наявна формульна версія-чернетка (формульний авторинг виведено 17.12 — повз API).</summary>
    private async Task<Created> SeedFormulaVersionAsync()
    {
        var code = $"MF{Guid.NewGuid():N}"[..12];
        await using var db = Context();
        var methodology = new Methodology(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = "Formula methodology" }));
        var draft = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1,
            new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));
        methodology.AddVersion(draft);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Created(methodology.Id, draft.Id, code);
    }

    // ---------- HTTP-помічники ----------

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
        => client.PostAsJsonAsync(new Uri(url, UriKind.Relative), body);

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string url, object body)
        => client.PutAsJsonAsync(new Uri(url, UriKind.Relative), body);

    private static Task<HttpResponseMessage> ImportAsync(
        HttpClient client, JsonNode package, bool dryRun, string? planHash = null, string[]? select = null)
        => client.PostAsync(
            new Uri($"{Import}?dryRun={(dryRun ? "true" : "false")}", UriKind.Relative),
            JsonContent.Create(new JsonObject
            {
                ["package"] = package.DeepClone(),
                ["select"] = select is null ? null : new JsonArray([.. select.Select(s => JsonValue.Create(s))]),
                ["planHash"] = planHash,
            }));

    private static async Task<Created> CreateAsync(HttpClient client, string text, int kind = 0, string? engine = "Script")
    {
        var code = $"MP{Guid.NewGuid():N}"[..12];
        using var methodology = await JsonAsync(
            await PostAsync(client, "/api/v1/methodologies", new
            {
                code,
                nameL10n = new Dictionary<string, string> { ["en"] = $"Package {code}", ["ru"] = $"Пакет {code}" },
                kind,
                group = "PKG",
            }).ConfigureAwait(false),
            HttpStatusCode.Created).ConfigureAwait(false);
        var methodologyId = methodology.RootElement.GetProperty("id").GetInt32();

        using var version = await JsonAsync(
            await PostAsync(client, $"/api/v1/methodologies/{methodologyId}/versions", new
            {
                versionNumber = "1.0",
                copyFromVersionId = (int?)null,
                level = "Configuration",
                engine,
            }).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        var versionId = version.RootElement.GetProperty("id").GetInt32();

        if (engine == "Script")
        {
            using var saved = await JsonAsync(
                await PutAsync(client, $"/api/v1/methodologies/{methodologyId}/versions/{versionId}/script", new { text }).ConfigureAwait(false),
                HttpStatusCode.OK).ConfigureAwait(false);
        }

        return new Created(methodologyId, versionId, code);
    }

    private static async Task<JsonNode> ExportAsync(HttpClient client, params int[] versionIds)
    {
        using var response = await PostAsync(client, Export, new { versionIds, includeLibraries = true }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private static JsonNode ItemOf(JsonNode package, string code)
        => package["methodologies"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == code)!;

    private static JsonElement ReportItem(JsonElement report, string code)
        => report.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == code);

    private static void SetScript(JsonNode item, string text)
    {
        item["content"]!["scriptText"] = text;
        item["content"]!["scriptHash"] = Convert.ToHexStringLower(ScriptCompiler.Hash(text));
    }

    private static string NewCode() => $"MQ{Guid.NewGuid():N}"[..12];

    // ---------- тести ----------

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "MPKG")]
    public async Task Експорт_кількох_версій_з_бібліотекою_і_імпорт_вибраної_під_новим_кодом()
    {
        var stand = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);
        var publisher = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);

        var library = await CreateAsync(editor, "const k = 5; function twice(a) = a * 2;", kind: 2).ConfigureAwait(true);
        using (await JsonAsync(
                   await PostAsync(
                       publisher, $"/api/v1/methodologies/{library.MethodologyId}/versions/{library.VersionId}/publish",
                       new { changeReason = "MPKG", effectiveFrom = "2020-01-01" }).ConfigureAwait(true),
                   HttpStatusCode.OK).ConfigureAwait(true))
        {
        }

        var firstText =
            $"import {library.Code};\nrows from {stand.TableCode};\n// коментар кирилицею\nvar amount = row.{stand.NumberColumn};\noutput OUT_A : t = {library.Code}.twice(amount);";
        var first = await CreateAsync(editor, firstText).ConfigureAwait(true);
        using (await JsonAsync(
                   await PutAsync(editor, $"/api/v1/methodologies/{first.MethodologyId}/versions/{first.VersionId}/tests/case1", new
                   {
                       inputJson = """{"periodKey":{"value":209901},"arguments":[]}""",
                       expectedJson = """{"OUT_A":5}""",
                       tolerance = 0.5m,
                   }).ConfigureAwait(true),
                   HttpStatusCode.OK).ConfigureAwait(true))
        {
        }

        var second = await CreateAsync(editor, $"rows from {stand.TableCode};\nvar amount = row.{stand.NumberColumn};\noutput OUT_B : t = amount;").ConfigureAwait(true);

        // Експорт двох вибраних: бібліотека додалась сама й стоїть першою; жодного ідентифікатора бази.
        using var exported = await PostAsync(editor, Export, new { versionIds = new[] { first.VersionId, second.VersionId } }).ConfigureAwait(true);
        var body = await exported.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(exported.StatusCode == HttpStatusCode.OK, body);
        Assert.StartsWith("methodologies-", exported.Content.Headers.ContentDisposition!.FileName!.Trim('"'), StringComparison.Ordinal);
        Assert.EndsWith(".ecr-methodology.json", exported.Content.Headers.ContentDisposition!.FileName!.Trim('"'), StringComparison.Ordinal);
        Assert.Contains("коментар кирилицею", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("methodologyId", body, StringComparison.OrdinalIgnoreCase);

        var package = JsonNode.Parse(body)!;
        Assert.Equal("ecr-methodology-package", package["format"]!.GetValue<string>());
        Assert.Equal(2, package["version"]!.GetValue<int>());
        var codes = package["methodologies"]!.AsArray().Select(m => m!["code"]!.GetValue<string>()).ToList();
        Assert.Equal(3, codes.Count);
        Assert.Equal(library.Code, codes[0]);
        Assert.True(ItemOf(package, library.Code)["includedAsLibrary"]!.GetValue<bool>());
        Assert.False(ItemOf(package, first.Code)["includedAsLibrary"]!.GetValue<bool>());
        Assert.Equal("Published", ItemOf(package, library.Code)["content"]!["status"]!.GetValue<string>());
        Assert.Equal(64, ItemOf(package, first.Code)["content"]!["scriptHash"]!.GetValue<string>().Length);
        Assert.Equal(library.Code, ItemOf(package, first.Code)["content"]!["imports"]!.AsArray().Single()!.GetValue<string>());
        Assert.Equal("case1", ItemOf(package, first.Code)["content"]!["tests"]!.AsArray().Single()!["code"]!.GetValue<string>());
        Assert.Equal("PKG", ItemOf(package, first.Code)["group"]!.GetValue<string>());

        Assert.Equal(1, await CountEventsAsync("MethodologyPackageExported", first.Code).ConfigureAwait(true));

        // Той самий пакет у тій самій базі: усе вже є - без змін.
        using (var same = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            Assert.Equal("unchanged", same.RootElement.GetProperty("outcome").GetString());
            Assert.All(same.RootElement.GetProperty("items").EnumerateArray(), i => Assert.Equal("unchanged", i.GetProperty("action").GetString()));
            Assert.Equal(first.VersionId, ReportItem(same.RootElement, first.Code).GetProperty("versionId").GetInt32());
        }

        // Ті самі методології під новими кодами: дві нові, бібліотека вже є.
        var firstCode = NewCode();
        var secondCode = NewCode();
        ItemOf(package, first.Code)["code"] = firstCode;
        ItemOf(package, second.Code)["code"] = secondCode;

        string planHash;
        using (var plan = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            Assert.True(plan.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.False(plan.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal("ready", plan.RootElement.GetProperty("outcome").GetString());
            planHash = plan.RootElement.GetProperty("planHash").GetString()!;

            var item = ReportItem(plan.RootElement, firstCode);
            Assert.Equal("createMethodology", item.GetProperty("action").GetString());
            Assert.True(item.GetProperty("selected").GetBoolean());
            Assert.Equal("1.0", item.GetProperty("version").GetString());
            Assert.Equal(1, item.GetProperty("tests").GetInt32());
            Assert.Empty(item.GetProperty("blockers").EnumerateArray());
            Assert.Contains(item.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "sourceNotPublished");
            Assert.DoesNotContain(item.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "scriptDiagnostics");
            Assert.Equal("unchanged", ReportItem(plan.RootElement, library.Code).GetProperty("action").GetString());
            Assert.Equal(2, plan.RootElement.GetProperty("totals").GetProperty("methodologiesToCreate").GetInt32());
        }

        await using (var db = Context())
        {
            Assert.False(await db.Methodologies.AnyAsync(m => m.Code == firstCode || m.Code == secondCode).ConfigureAwait(true));
        }

        // Запис лише ВИБРАНОЇ методології.
        int newVersionId;
        using (var applied = await JsonAsync(
                   await ImportAsync(editor, package, dryRun: false, planHash, [firstCode]).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            Assert.True(applied.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal("imported", applied.RootElement.GetProperty("outcome").GetString());
            newVersionId = ReportItem(applied.RootElement, firstCode).GetProperty("versionId").GetInt32();
            Assert.False(ReportItem(applied.RootElement, secondCode).GetProperty("selected").GetBoolean());
        }

        await using (var db = Context())
        {
            var methodology = await db.Methodologies.AsNoTracking().SingleAsync(m => m.Code == firstCode).ConfigureAwait(true);
            Assert.Equal(MethodologyKind.DataDriven, methodology.Kind);
            Assert.Equal("PKG", methodology.Group);
            Assert.Equal($"Пакет {first.Code}", methodology.NameL10n.Get("ru"));

            var version = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.Id == newVersionId).ConfigureAwait(true);
            Assert.Equal(TemplateVersionStatus.Draft, version.Status);
            Assert.Equal(MethodologyEngine.Script, version.Engine);
            Assert.Equal("1.0", version.Version);
            Assert.Equal(firstText, version.ScriptText);

            // Текст чистий (бібліотека опублікована, таблиця є) - виходи матеріалізовано, як після збереження в редакторі.
            Assert.Equal("OUT_A", (await db.MethodologyOutputs.AsNoTracking().SingleAsync(o => o.MethodologyVersionId == newVersionId).ConfigureAwait(true)).Code);

            var test = await db.Set<MethodologyTestCaseEntity>().AsNoTracking().SingleAsync(t => t.MethodologyVersionId == newVersionId).ConfigureAwait(true);
            Assert.Equal("case1", test.Code);
            Assert.Equal(0.5m, test.Tolerance);

            Assert.False(await db.Methodologies.AnyAsync(m => m.Code == secondCode).ConfigureAwait(true));
        }

        Assert.Equal(1, await CountEventsAsync("MethodologyPackageImported", firstCode).ConfigureAwait(true));

        // Старий хеш плану після запису: план застарів, нічого не пишеться.
        using (var stale = await JsonAsync(
                   await ImportAsync(editor, package, dryRun: false, planHash, [firstCode, secondCode]).ConfigureAwait(true), HttpStatusCode.Conflict).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0409.methodologyPackagePlanStale", stale.RootElement.GetProperty("messageKey").GetString());
        }

        await using (var db = Context())
        {
            Assert.False(await db.Methodologies.AnyAsync(m => m.Code == secondCode).ConfigureAwait(true));
        }

        using (var again = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            Assert.Equal("unchanged", ReportItem(again.RootElement, firstCode).GetProperty("action").GetString());
            Assert.Equal("createMethodology", ReportItem(again.RootElement, secondCode).GetProperty("action").GetString());
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "MPKG")]
    public async Task Зайнятий_номер_версії_замінюється_наступним_а_наявна_версія_лишається_як_була()
    {
        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);

        const string original = "const k = 5; function twice(a) = a * 2;";
        const string changed = "const k = 7; function twice(a) = a * 2;";
        var created = await CreateAsync(editor, original, kind: 2).ConfigureAwait(true);
        var package = await ExportAsync(editor, created.VersionId).ConfigureAwait(true);

        SetScript(ItemOf(package, created.Code), changed);

        string planHash;
        using (var plan = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            var item = ReportItem(plan.RootElement, created.Code);
            Assert.Equal("addVersion", item.GetProperty("action").GetString());
            Assert.Equal("1.1", item.GetProperty("version").GetString());
            Assert.Equal("1.0", item.GetProperty("requestedVersion").GetString());
            Assert.Equal(created.MethodologyId, item.GetProperty("methodologyId").GetInt32());
            Assert.Contains(item.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "versionRenumbered");
            planHash = plan.RootElement.GetProperty("planHash").GetString()!;
        }

        // Запис без хеша плану не проходить: перевірка обов'язкова.
        using (await JsonAsync(await ImportAsync(editor, package, dryRun: false).ConfigureAwait(true), HttpStatusCode.Conflict).ConfigureAwait(true))
        {
        }

        using (await JsonAsync(await ImportAsync(editor, package, dryRun: false, planHash).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
        }

        await using var db = Context();
        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.MethodologyId == created.MethodologyId).OrderBy(v => v.Id).ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, versions.Count);
        Assert.Equal(original, versions[0].ScriptText);
        Assert.Equal("1.0", versions[0].Version);
        Assert.Equal(changed, versions[1].ScriptText);
        Assert.Equal("1.1", versions[1].Version);
        Assert.Equal(TemplateVersionStatus.Draft, versions[1].Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "MPKG")]
    public async Task Блокери_не_дають_записати_вибране_а_решту_можна_імпортувати_окремо()
    {
        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);

        var good = await CreateAsync(editor, "const k = 5;", kind: 2).ConfigureAwait(true);
        var damaged = await CreateAsync(editor, "const m = 6;", kind: 2).ConfigureAwait(true);
        var otherKind = await CreateAsync(editor, "const n = 7;", kind: 2).ConfigureAwait(true);
        var package = await ExportAsync(editor, good.VersionId, damaged.VersionId, otherKind.VersionId).ConfigureAwait(true);

        var goodCode = NewCode();
        var damagedCode = NewCode();
        ItemOf(package, good.Code)["code"] = goodCode;
        ItemOf(package, damaged.Code)["code"] = damagedCode;
        ItemOf(package, damagedCode)["content"]!["scriptText"] = "const m = 600;"; // текст правлено руками, хеш старий
        ItemOf(package, otherKind.Code)["kind"] = "DataDriven"; // наявна методологія - бібліотека

        string planHash;
        using (var plan = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            planHash = plan.RootElement.GetProperty("planHash").GetString()!;
            Assert.Equal("ready", plan.RootElement.GetProperty("outcome").GetString());

            var broken = ReportItem(plan.RootElement, damagedCode);
            Assert.Equal("blocked", broken.GetProperty("action").GetString());
            Assert.False(broken.GetProperty("selected").GetBoolean());
            Assert.Equal("scriptHashMismatch", Assert.Single(broken.GetProperty("blockers").EnumerateArray()).GetProperty("code").GetString());

            var kind = ReportItem(plan.RootElement, otherKind.Code);
            Assert.Equal("blocked", kind.GetProperty("action").GetString());
            Assert.Equal("kindDiffers", Assert.Single(kind.GetProperty("blockers").EnumerateArray()).GetProperty("code").GetString());

            Assert.Equal("createMethodology", ReportItem(plan.RootElement, goodCode).GetProperty("action").GetString());
            Assert.Equal(2, plan.RootElement.GetProperty("totals").GetProperty("blocked").GetInt32());
        }

        // Вибрано заблоковану - 422, нічого не записано (і добру теж).
        using (var refused = await JsonAsync(
                   await ImportAsync(editor, package, dryRun: false, planHash, [goodCode, damagedCode]).ConfigureAwait(true),
                   HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageBlocked", refused.RootElement.GetProperty("messageKey").GetString());
        }

        using (var unknown = await JsonAsync(
                   await ImportAsync(editor, package, dryRun: false, planHash, ["NoSuchCode"]).ConfigureAwait(true),
                   HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageSelectUnknown", unknown.RootElement.GetProperty("messageKey").GetString());
        }

        await using (var db = Context())
        {
            Assert.False(await db.Methodologies.AnyAsync(m => m.Code == goodCode || m.Code == damagedCode).ConfigureAwait(true));
        }

        // Без вибору - усе, що можна: лише добра.
        using (var applied = await JsonAsync(await ImportAsync(editor, package, dryRun: false, planHash).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            Assert.Equal("imported", applied.RootElement.GetProperty("outcome").GetString());
        }

        await using (var db = Context())
        {
            Assert.True(await db.Methodologies.AnyAsync(m => m.Code == goodCode).ConfigureAwait(true));
            Assert.False(await db.Methodologies.AnyAsync(m => m.Code == damagedCode).ConfigureAwait(true));
            Assert.Equal(1, await db.MethodologyVersions.CountAsync(v => v.MethodologyId == otherKind.MethodologyId).ConfigureAwait(true));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "MPKG")]
    public async Task Скрипт_з_помилками_в_цій_базі_імпортується_чернеткою_з_попередженням()
    {
        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);

        var source = await CreateAsync(editor, "const k = 5;", kind: 2).ConfigureAwait(true);
        var package = await ExportAsync(editor, source.VersionId).ConfigureAwait(true);

        // Методологія з іншої інсталяції: таблиці й бібліотеки тут немає.
        var code = NewCode();
        var item = ItemOf(package, source.Code);
        item["code"] = code;
        item["kind"] = "DataDriven";
        item["rowActivityFilter"] = "SomeRegistry";
        item["content"]!["imports"] = new JsonArray("NoSuchLibrary");
        item["content"]!["notTransferred"] = new JsonObject { ["rules"] = 2, ["requiredInputs"] = 3 };
        const string text = "import NoSuchLibrary;\nrows from NoSuchTable_9;\noutput OUT_A : t = 1;";
        SetScript(item, text);

        string planHash;
        using (var plan = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            planHash = plan.RootElement.GetProperty("planHash").GetString()!;
            var report = ReportItem(plan.RootElement, code);
            Assert.Equal("createMethodology", report.GetProperty("action").GetString());
            var warnings = report.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()).ToList();
            Assert.Contains("scriptDiagnostics", warnings);
            Assert.Contains("libraryMissing", warnings);
            Assert.Contains("rulesNotTransferred", warnings);
            Assert.Contains("requiredInputsNotTransferred", warnings);
            Assert.Contains("rowActivityFilterNotTransferred", warnings);
        }

        using (await JsonAsync(await ImportAsync(editor, package, dryRun: false, planHash).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
        }

        await using var db = Context();
        var methodology = await db.Methodologies.AsNoTracking().SingleAsync(m => m.Code == code).ConfigureAwait(true);
        Assert.Null(methodology.RowActivityFilter);
        var version = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.MethodologyId == methodology.Id).ConfigureAwait(true);
        Assert.Equal(TemplateVersionStatus.Draft, version.Status);
        Assert.Equal(text, version.ScriptText);
        Assert.Equal(0, await db.MethodologyOutputs.CountAsync(o => o.MethodologyVersionId == version.Id).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "MPKG")]
    public async Task Відмови_формат_порожній_вибір_формульна_версія_і_права()
    {
        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);
        var viewer = await SignInAsync(app, ["Calculation.View"]).ConfigureAwait(true);
        var nobody = await SignInAsync(app, []).ConfigureAwait(true);

        var script = await CreateAsync(editor, "const k = 5;", kind: 2).ConfigureAwait(true);
        var formulas = await SeedFormulaVersionAsync().ConfigureAwait(true);
        var package = await ExportAsync(viewer, script.VersionId).ConfigureAwait(true);

        // Експорт.
        using (var empty = await JsonAsync(await PostAsync(editor, Export, new { versionIds = Array.Empty<int>() }).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageNothingSelected", empty.RootElement.GetProperty("messageKey").GetString());
        }

        using (var notScript = await JsonAsync(
                   await PostAsync(editor, Export, new { versionIds = new[] { script.VersionId, formulas.VersionId } }).ConfigureAwait(true),
                   HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageNotScript", notScript.RootElement.GetProperty("messageKey").GetString());
        }

        using (await JsonAsync(await PostAsync(editor, Export, new { versionIds = new[] { int.MaxValue } }).ConfigureAwait(true), HttpStatusCode.NotFound).ConfigureAwait(true))
        {
        }

        using (var denied = await PostAsync(nobody, Export, new { versionIds = new[] { script.VersionId } }).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        // Імпорт: читач не імпортує; пакет v1 і чужий файл - зрозуміла відмова.
        using (var denied = await ImportAsync(viewer, package, dryRun: true).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        var legacy = new JsonObject { ["format"] = "ecr-methodology-package", ["version"] = 1, ["methodologies"] = new JsonArray() };
        using (var refused = await JsonAsync(await ImportAsync(editor, legacy, dryRun: true).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageLegacy", refused.RootElement.GetProperty("messageKey").GetString());
        }

        var foreign = new JsonObject { ["format"] = "ecr-template-package", ["version"] = 2 };
        using (var refused = await JsonAsync(await ImportAsync(editor, foreign, dryRun: true).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageFormat", refused.RootElement.GetProperty("messageKey").GetString());
        }

        var newer = package.DeepClone();
        newer["version"] = 3;
        using (var refused = await JsonAsync(await ImportAsync(editor, newer, dryRun: true).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyPackageNewer", refused.RootElement.GetProperty("messageKey").GetString());
        }
    }

    /// <summary>
    /// ✎ AZ-8: назва й група з невидимими символами (U+202E, нульова ширина) — блокер пакета й 422 створення; звичайна назва
    /// того самого пакета — як і раніше.
    /// </summary>
    /// <remarks>Мутація: прибрати перевірки AZ-8 з <c>ImportMethodologyScriptPackageHandler</c> — дія «createMethodology», червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AZ-8")]
    public async Task Назва_й_група_з_невидимими_символами_блокують_імпорт_і_створення()
    {
        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);

        var source = await CreateAsync(editor, "const k = 5;", kind: 2).ConfigureAwait(true);
        var package = await ExportAsync(editor, source.VersionId).ConfigureAwait(true);
        var code = NewCode();
        var item = ItemOf(package, source.Code);
        item["code"] = code;
        item["name"]!["en"] = "Flare\u202Egnirts";
        item["group"] = "PKG\u200B";

        using (var plan = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            var blocked = ReportItem(plan.RootElement, code);
            Assert.Equal("blocked", blocked.GetProperty("action").GetString());
            Assert.Equal(
                ["groupInvalidCharacters", "nameInvalidCharacters"],
                blocked.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("code").GetString()).Order(StringComparer.Ordinal));
        }

        using (var badName = await JsonAsync(
                   await PostAsync(editor, "/api/v1/methodologies", new
                   {
                       code = NewCode(),
                       nameL10n = new Dictionary<string, string> { ["en"] = "Fla\u200Bre" },
                       kind = 0,
                   }).ConfigureAwait(true),
                   HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyNameInvalidCharacters", badName.RootElement.GetProperty("messageKey").GetString());
        }

        using (var badGroup = await JsonAsync(
                   await PostAsync(editor, "/api/v1/methodologies", new
                   {
                       code = NewCode(),
                       nameL10n = new Dictionary<string, string> { ["en"] = "Flare" },
                       kind = 0,
                       group = "G\u2066x\u2069",
                   }).ConfigureAwait(true),
                   HttpStatusCode.UnprocessableEntity).ConfigureAwait(true))
        {
            Assert.Equal("err.ECR-CALC-0422.methodologyGroupInvalidCharacters", badGroup.RootElement.GetProperty("messageKey").GetString());
        }
    }

    private async Task<int> CountEventsAsync(string eventType, string code)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = @type AND DetailsJson LIKE @code;";
        command.Parameters.AddWithValue("@type", eventType);
        command.Parameters.AddWithValue("@code", $"%\"{code}\"%");
        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>
    /// ✎ integ-ms-builders-script-2: склад речовин версії переноситься пакетом за кодами (довідник, запис). Код речовини, який
    /// є у двох довідниках, на свіжій базі без складу неоднозначний (<c>ambiguousSubstance</c>, матеріалізації немає); зі
    /// складом пакета - розв'язаний (виходи матеріалізовано, речовина - запис вказаного довідника). Запису немає - блокер плану.
    /// </summary>
    /// <remarks>Мутація: прибрати запис складу у WriteAsync - виходів немає, тест червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "MPKG")]
    public async Task Склад_речовин_пакета_розвязує_код_із_кількох_довідників_а_відсутній_запис_блокує()
    {
        var stand = await ArrangeAsync().ConfigureAwait(true);
        var number = Random.Shared.Next(7000, 9999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string airCode;
        long airEntryId;
        await using (var db = Context())
        {
            static LocalizedText Text(string v) => new(new Dictionary<string, string> { ["en"] = v });
            var air = new RegistryDef(EcrCode.Create($"SA{Guid.NewGuid():N}"[..20]), Text("air"), isTemporal: false);
            var other = new RegistryDef(EcrCode.Create($"SO{Guid.NewGuid():N}"[..20]), Text("other"), isTemporal: false);
            db.RegistryDefs.AddRange(air, other);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var airField = new RegistryFieldDef(air.Id, EcrCode.Create("SUBSTANCE_CODE"), Text("code"), CellDataType.String, 1).InRole("substance.code");
            var otherField = new RegistryFieldDef(other.Id, EcrCode.Create("SUBSTANCE_CODE"), Text("code"), CellDataType.String, 1).InRole("substance.code");
            db.RegistryFieldDefs.AddRange(airField, otherField);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var airEntry = new RegistryEntry(air.Id, EcrCode.Create($"E{number}"), Text(number));
            var otherEntry = new RegistryEntry(other.Id, EcrCode.Create($"C{number}"), Text(number));
            db.RegistryEntries.AddRange(airEntry, otherEntry);
            await db.SaveChangesAsync().ConfigureAwait(true);
            foreach (var (entry, field) in new[] { (airEntry, airField), (otherEntry, otherField) })
            {
                var value = new RegistryValue(entry.Id, field.Id);
                value.Set(CellDataType.String, number, unitId: null);
                db.RegistryValues.Add(value);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            airCode = air.Code;
            airEntryId = airEntry.Id;
        }

        using var app = new EcrApiFactory(sql);
        var editor = await SignInAsync(app, Editor).ConfigureAwait(true);
        var text = $"rows from {stand.TableCode};\nforeach substance S in (\"{number}\") {{\n    output OUT_S per S : t = row.{stand.NumberColumn};\n}}";

        JsonNode Package(string code, string entry) => new JsonObject
        {
            ["format"] = "ecr-methodology-package",
            ["version"] = 2,
            ["methodologies"] = new JsonArray(new JsonObject
            {
                ["code"] = code,
                ["name"] = new JsonObject { ["en"] = code },
                ["kind"] = "DataDriven",
                ["includedAsLibrary"] = false,
                ["content"] = new JsonObject
                {
                    ["version"] = "1.0",
                    ["status"] = "Published",
                    ["level"] = "Configuration",
                    ["numericMode"] = "Strict",
                    ["calendarMode"] = "Actual",
                    ["traceLevel"] = "ErrorsOnly",
                    ["scriptText"] = text,
                    ["scriptHash"] = Convert.ToHexStringLower(ScriptCompiler.Hash(text)),
                    ["imports"] = new JsonArray(),
                    ["tests"] = new JsonArray(),
                    ["substances"] = new JsonArray(new JsonObject { ["registry"] = airCode, ["entry"] = entry }),
                },
            }),
        };

        // Запису немає - блокер плану з довідником і кодом.
        var missingCode = NewCode();
        using (var plan = await JsonAsync(await ImportAsync(editor, Package(missingCode, "ENOPE"), dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            var item = ReportItem(plan.RootElement, missingCode);
            Assert.Equal("blocked", item.GetProperty("action").GetString());
            var blocker = Assert.Single(item.GetProperty("blockers").EnumerateArray());
            Assert.Equal("substanceMissing", blocker.GetProperty("code").GetString());
            Assert.Equal("ENOPE", blocker.GetProperty("params").GetProperty("entry").GetString());
        }

        // Запис є - речовина з указаного довідника, виходи матеріалізовано (перевірка оточення чиста).
        var code = NewCode();
        var package = Package(code, $"E{number}");
        string planHash;
        using (var plan = await JsonAsync(await ImportAsync(editor, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            Assert.Equal("createMethodology", ReportItem(plan.RootElement, code).GetProperty("action").GetString());
            planHash = plan.RootElement.GetProperty("planHash").GetString()!;
        }

        int versionId;
        using (var applied = await JsonAsync(await ImportAsync(editor, package, dryRun: false, planHash).ConfigureAwait(true), HttpStatusCode.OK).ConfigureAwait(true))
        {
            versionId = ReportItem(applied.RootElement, code).GetProperty("versionId").GetInt32();
        }

        await using (var db = Context())
        {
            Assert.Equal(airEntryId, (await db.MethodologySubstances.AsNoTracking().SingleAsync(s => s.MethodologyVersionId == versionId).ConfigureAwait(true)).SubstanceEntryId);
            Assert.True(await db.MethodologyOutputs.AnyAsync(o => o.MethodologyVersionId == versionId).ConfigureAwait(true));
        }

        // Експорт повертає склад тими самими кодами.
        var exported = await ExportAsync(editor, versionId).ConfigureAwait(true);
        var substance = Assert.Single(ItemOf(exported, code)["content"]!["substances"]!.AsArray())!;
        Assert.Equal(airCode, substance["registry"]!.GetValue<string>());
        Assert.Equal($"E{number}", substance["entry"]!.GetValue<string>());
    }
}
