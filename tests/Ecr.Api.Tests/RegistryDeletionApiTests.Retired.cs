// tests/Ecr.Api.Tests/RegistryDeletionApiTests.Retired.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// direct-ref-cleanup P4: остаточне видалення ВИВЕДЕНОГО довідника (<c>DeletionPolicy = Retired</c>, no-hardcode-templates PR6) —
/// жива версія блокує (скрипт, ребро використання, тест-кейс), неживі лише показано; разом із довідником зникають ребра
/// неживих версій, самі версії лишаються й відкриваються. Для будь-якого іншого довідника неживі посилання блокують, як доти.
/// </summary>
/// <remarks>
/// Мутації: (1) <c>DeadUse</c> → <c>1 = 0</c> — «ребра лишилися» червоний (409 FK); (2) <c>DeadUse</c> → <c>1 = 1</c> — крок
/// «жива блокує» червоний; (3) політика Retired → завжди <c>true</c> — тест іншого довідника червоний.
/// </remarks>
public sealed partial class RegistryDeletionApiTests
{
    private const string RetiredTestJson = """{"registry":"SRC_RETIRED_COMPOSITION"}""";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "direct-ref-cleanup")]
    public async Task Виведений_довідник_жива_версія_блокує_а_неживі_лише_показано_й_видалення_лишає_їх_читними()
    {
        await RemoveRetiredAsync();
        var registryId = await AddRetiredAsync();
        var neighbour = await AddRegistryAsync("RN", entries: 1);
        try
        {
            var (methodologyId, liveVersionId) = await AddMethodologyVersionAsync(
                null, "1.0", new DateOnly(1901, 1, 1), RetiredScript, registryId, neighbour.Id);
            var (formulaId, templateId, templateVersionId, projectId) = await AddRetiredFormulaAsync(registryId);
            var user = await AddUserAsync(RegistryDeletionHandler.Permission, "Calculation.View", "Template.View", "Registry.View");
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, user.Name);

            // Жива методологія: скрипт, тест-кейс і ребро — блокери; архів 409. Формула чернетки на архівному проєкті — лише показано.
            var live = await PreviewAsync(client, RetiredCode, app);
            var blockers = Locations(live, "blockers");
            Assert.Contains(blockers, b => b.Contains("v1.0", StringComparison.Ordinal) && b.EndsWith(" script", StringComparison.Ordinal));
            Assert.Contains(blockers, b => b.Contains("test case CASE1", StringComparison.Ordinal));
            Assert.Contains("cfg.RegistryUse.RegistryDefId", blockers);
            Assert.DoesNotContain(blockers, b => b.StartsWith("cfg.FormulaDef#", StringComparison.Ordinal));
            Assert.Contains($"cfg.FormulaDef#{formulaId}", Locations(live, "reported"));
            await AssertProblemAsync(
                await ActAsync(client, RetiredCode, "archive", "x"), HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app);

            // Новіша чинна версія без довідника заміняє першу ще до найранішого періоду — перша більше не жива.
            await AddMethodologyVersionAsync(methodologyId, "2.0", new DateOnly(1901, 1, 2), CleanScript, null, null);
            var dead = await PreviewAsync(client, RetiredCode, app);
            Assert.Empty(dead.GetProperty("blockers").EnumerateArray());
            var reported = Locations(dead, "reported");
            Assert.Contains(reported, r => r.Contains("v1.0", StringComparison.Ordinal) && r.EndsWith(" script", StringComparison.Ordinal));
            Assert.Contains(reported, r => r.Contains("test case CASE1", StringComparison.Ordinal));
            Assert.Contains("cfg.RegistryUse.RegistryDefId", reported);

            Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, RetiredCode, "archive", "P4")).StatusCode);

            // Нове живе посилання після архіву — перевірка в транзакції видалення: 409, нічого не стерто.
            await SetScriptAsync(methodologyId, "2.0", RetiredScript);
            await AssertProblemAsync(
                await PurgeAsync(client, RetiredCode, RetiredCode, "P4"), HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app);
            Assert.Equal(2, await UsesAsync(registryId));
            await SetScriptAsync(methodologyId, "2.0", CleanScript);

            var purge = await PurgeAsync(client, RetiredCode, RetiredCode, "P4 cleanup");
            Assert.True(purge.StatusCode == HttpStatusCode.NoContent, $"{purge.StatusCode}: {await purge.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

            await using var db = Context();
            Assert.False(await db.RegistryDefs.AnyAsync(d => d.Id == registryId));
            Assert.Equal(0, await UsesAsync(registryId));

            // Ребро тієї самої версії на ІНШИЙ довідник ціле; тексти неживих версій і формула — як були.
            Assert.Equal(1, await UsesAsync(neighbour.Id));
            Assert.Equal(RetiredScript, await db.MethodologyVersions.Where(v => v.Id == liveVersionId).Select(v => v.ScriptText).SingleAsync());
            Assert.Contains(RetiredCode, await db.FormulaDefs.Where(f => f.Id == formulaId).Select(f => f.Expression).SingleAsync(), StringComparison.Ordinal);

            // Журнал: причина, кількість стертих ребер і що було показано.
            var details = JsonDocument.Parse(await db.Database
                .SqlQuery<string>($"SELECT TOP (1) DetailsJson AS Value FROM aud.SecurityEvent WHERE ChangedByUserId = {user.Id} AND EventType = {RegistryDeletionHandler.DeletedEventType} ORDER BY Id DESC")
                .SingleAsync()).RootElement;
            Assert.Equal("P4 cleanup", details.GetProperty("reason").GetString());
            Assert.Equal(2, details.GetProperty("counts").GetProperty("RegistryUses").GetInt64());
            Assert.Contains(details.GetProperty("reported").EnumerateArray(), r => r.GetString()!.EndsWith(" script", StringComparison.Ordinal));

            // Замінена версія методології й чернетка шаблону відкриваються після видалення довідника.
            var script = await client.GetAsync(new Uri($"/api/v1/methodologies/{methodologyId}/versions/{liveVersionId}/script", UriKind.Relative));
            var scriptBody = await script.Content.ReadAsStringAsync();
            Assert.True(script.StatusCode == HttpStatusCode.OK, $"{script.StatusCode}: {scriptBody}\n{app.ErrorsText}");
            Assert.Contains(RetiredCode, scriptBody, StringComparison.Ordinal);
            var tests = await client.GetAsync(new Uri($"/api/v1/methodologies/{methodologyId}/versions/{liveVersionId}/tests", UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, tests.StatusCode);
            var versions = await client.GetAsync(new Uri($"/api/v1/templates/{templateId}/versions", UriKind.Relative));
            var versionsBody = await versions.Content.ReadAsStringAsync();
            Assert.True(versions.StatusCode == HttpStatusCode.OK, $"{versions.StatusCode}: {versionsBody}\n{app.ErrorsText}");
            Assert.Contains($"\"id\":{templateVersionId}", versionsBody, StringComparison.Ordinal);
            Assert.True(projectId > 0);
        }
        finally
        {
            await RemoveRetiredAsync();
        }
    }

    /// <summary>Не виведений довідник: посилання тих самих неживих версій блокують, як доти.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "direct-ref-cleanup")]
    public async Task Інший_довідник_блокують_і_неживі_версії()
    {
        var other = await AddRegistryAsync("RA", entries: 1);
        var (methodologyId, _) = await AddMethodologyVersionAsync(
            null, "1.0", new DateOnly(1901, 1, 1), RetiredScript.Replace(RetiredCode, other.Code, StringComparison.Ordinal), other.Id, null);
        await AddMethodologyVersionAsync(methodologyId, "2.0", new DateOnly(1901, 1, 2), CleanScript, null, null);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name);

        var preview = await PreviewAsync(client, other.Code, app);
        Assert.Empty(preview.GetProperty("reported").EnumerateArray());
        Assert.Contains("cfg.RegistryUse.RegistryDefId", Locations(preview, "blockers"));
        Assert.Contains(Locations(preview, "blockers"), b => b.EndsWith(" script", StringComparison.Ordinal));
        await AssertProblemAsync(
            await ActAsync(client, other.Code, "archive", "x"), HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app);
    }

    /// <summary>
    /// ✎ P4 (репетиція 01.12): видалена формула ОПУБЛІКОВАНОЇ версії шаблону й рядки формул живої версії-СКРИПТА — неживі: лише
    /// показано, архів і видалення проходять. Жива формула тієї самої версії, рушій формул і бібліотека з імпортером на формулах
    /// блокують (fail-closed).
    /// </summary>
    /// <remarks>
    /// Мутації (build OK): <c>LiveTemplateFormulas</c> без <c>IsDeleted = 0</c> — крок 2 червоний; з <c>1 = 0</c> — крок 1 червоний;
    /// <c>ExecutableFormulaVersions</c> з <c>1 = 1</c> — крок 2 червоний; <c>Engine &lt;&gt; 1</c> → <c>1 = 0</c> — крок 1 червоний;
    /// без <c>EXISTS</c> імпорту — крок 3 червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "direct-ref-cleanup")]
    public async Task Виведений_довідник_видалена_формула_й_формули_версії_скрипта_не_блокують_а_обчислювані_блокують()
    {
        await RemoveRetiredAsync();
        var registryId = await AddRetiredAsync();
        var formulaId = 0;
        var versionId = 0;
        try
        {
            (formulaId, _, var templateVersionId, var projectId) = await AddRetiredFormulaAsync(registryId);
            (var methodologyId, versionId) = await AddMethodologyVersionAsync(
                null, "1.0", new DateOnly(1901, 1, 1), CleanScript, null, null, MethodologyEngine.Formulas);
            await using (var db = Context())
            {
                await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 1 WHERE Id = {projectId}");
                await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {templateVersionId}");
                var row = new MethodologyFormula(versionId, EcrCode.Create("X"), $"REGFIND('{RetiredCode}', 1)");
                db.MethodologyFormulas.Add(row);
                await db.SaveChangesAsync();
            }

            var user = await AddUserAsync(RegistryDeletionHandler.Permission, "Calculation.View", "Template.View", "Registry.View");
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, user.Name);
            await using (var db = Context())
            {
                // Після старту застосунку: той перераховує ArgumentsCsv з виразу.
                await db.MethodologyFormulas.Where(f => f.MethodologyVersionId == versionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.ArgumentsCsv, RetiredCode));
            }

            async Task<(List<string> Blockers, List<string> Reported)> LocationsAsync()
            {
                var preview = await PreviewAsync(client, RetiredCode, app);
                return (Locations(preview, "blockers"), Locations(preview, "reported"));
            }

            // 1. Обчислюване блокує: жива формула опублікованої версії з ребром і рядок формули версії з рушієм формул.
            var template = $"cfg.FormulaDef#{formulaId}";
            var (blockers, reported) = await LocationsAsync();
            Assert.Single(blockers, template);
            Assert.DoesNotContain("cfg.RegistryUse.RegistryDefId", blockers);
            Assert.Contains(blockers, b => b.EndsWith(" v1.0.X", StringComparison.Ordinal));
            Assert.Contains(blockers, b => b.EndsWith(" v1.0.X arguments", StringComparison.Ordinal));
            Assert.DoesNotContain(template, reported);
            Assert.DoesNotContain(reported, r => r.Contains(" v1.0.X", StringComparison.Ordinal));
            await AssertProblemAsync(
                await ActAsync(client, RetiredCode, "archive", "x"), HttpStatusCode.Conflict, RegistryDeletionHandler.InUseKey, app);

            // Лише формула видалена — рядок методології на формулах блокує далі; лише скрипт — формула шаблону блокує далі.
            await SetDeadAsync(formulaId, deleted: true, versionId, MethodologyEngine.Formulas);
            (blockers, reported) = await LocationsAsync();
            Assert.Equal(2, blockers.Count);
            Assert.All(blockers, b => Assert.Contains(" v1.0.X", b, StringComparison.Ordinal));
            Assert.Contains(template, reported);
            await SetDeadAsync(formulaId, deleted: false, versionId, MethodologyEngine.Script);
            (blockers, reported) = await LocationsAsync();
            Assert.Equal([template], blockers);
            Assert.Equal(2, reported.Count(r => r.Contains(" v1.0.X", StringComparison.Ordinal)));

            // 2. Видалена формула й версія-скрипт — лише показано.
            await SetDeadAsync(formulaId, deleted: true, versionId, MethodologyEngine.Script);
            (blockers, reported) = await LocationsAsync();
            Assert.Empty(blockers);
            Assert.Contains(template, reported);
            Assert.Contains("cfg.RegistryUse.RegistryDefId", reported);
            Assert.Equal(2, reported.Count(r => r.Contains(" v1.0.X", StringComparison.Ordinal)));

            // 3. Методологію імпортує версія — її формули може рахувати імпортер на формулах: блокує.
            await using (var db = Context())
            {
                var importer = new Methodology(EcrCode.Create($"P4I_{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"), Text("importer"));
                db.Methodologies.Add(importer);
                await db.SaveChangesAsync();
                var importing = new MethodologyVersion(importer.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, DateTime.UtcNow);
                db.MethodologyVersions.Add(importing);
                await db.SaveChangesAsync();
                db.MethodologyImports.Add(new MethodologyImport(importing.Id, methodologyId, importer.Id));
                await db.SaveChangesAsync();
            }

            Assert.Equal(2, (await LocationsAsync()).Blockers.Count);
            await using (var db = Context())
            {
                await db.MethodologyImports.Where(i => i.ImportedMethodologyId == methodologyId).ExecuteDeleteAsync();
            }

            // 4. Архів і видалення проходять; рядки лишаються, перелік формул версії відкривається.
            Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, RetiredCode, "archive", "P4")).StatusCode);
            var purge = await PurgeAsync(client, RetiredCode, RetiredCode, "P4 cleanup");
            Assert.True(purge.StatusCode == HttpStatusCode.NoContent, $"{purge.StatusCode}: {await purge.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
            await using (var db = Context())
            {
                Assert.False(await db.RegistryDefs.AnyAsync(d => d.Id == registryId));
                Assert.Equal(0, await UsesAsync(registryId));
                Assert.True(await db.FormulaDefs.Where(f => f.Id == formulaId).Select(f => f.IsDeleted).SingleAsync());
            }

            var formulas = await client.GetAsync(new Uri($"/api/v1/methodologies/{methodologyId}/versions/{versionId}/formulas", UriKind.Relative));
            var formulasBody = await formulas.Content.ReadAsStringAsync();
            Assert.True(formulas.StatusCode == HttpStatusCode.OK, $"{formulas.StatusCode}: {formulasBody}\n{app.ErrorsText}");
            Assert.Contains(RetiredCode, formulasBody, StringComparison.Ordinal);
        }
        finally
        {
            await SetDeadAsync(formulaId, deleted: true, versionId, MethodologyEngine.Script);
            await RemoveRetiredAsync();
        }
    }

    /// <summary>Не виведений довідник: видалена формула й рядки формул версії-скрипта блокують, як доти.</summary>
    /// <remarks>Мутація: перевірка <c>DeletionPolicy == Retired</c> → <c>true</c> — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "direct-ref-cleanup")]
    public async Task Інший_довідник_блокують_видалена_формула_й_формули_версії_скрипта()
    {
        var other = await AddRegistryAsync("RS", entries: 1);
        var (_, versionId) = await AddMethodologyVersionAsync(
            null, "1.0", new DateOnly(1901, 1, 1), CleanScript, null, null, MethodologyEngine.Script);
        var (formulaId, _, _, _) = await AddRetiredFormulaAsync(other.Id, other.Code);
        await using (var db = Context())
        {
            db.MethodologyFormulas.Add(new MethodologyFormula(versionId, EcrCode.Create("X"), $"REGFIND('{other.Code}', 1)"));
            await db.SaveChangesAsync();
        }

        await SetDeadAsync(formulaId, deleted: true, versionId, MethodologyEngine.Script);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name);

        var preview = await PreviewAsync(client, other.Code, app);
        Assert.Empty(preview.GetProperty("reported").EnumerateArray());
        var blockers = Locations(preview, "blockers");
        Assert.Contains($"cfg.FormulaDef#{formulaId}", blockers);
        Assert.DoesNotContain("cfg.RegistryUse.RegistryDefId", blockers);
        Assert.Contains(blockers, b => b.EndsWith(" v1.0.X", StringComparison.Ordinal));
    }

    /// <summary>
    /// fx-registry-use-complete: a formula reads the registry without naming it. The live one blocks and is named; the use of a deleted one
    /// does not block and goes with the registry.
    /// </summary>
    /// <remarks>Mutation proof: remove <c>FormulaUsesAsync</c> - the first step is red; keep the row in the purge - the last one is.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Use_of_a_live_formula_blocks_and_of_a_deleted_one_does_not()
    {
        var other = await AddRegistryAsync("RT", entries: 1);
        var (formulaId, _, templateVersionId, projectId) = await AddRetiredFormulaAsync(other.Id, "ANOTHER_REGISTRY");
        await using (var db = Context())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 1 WHERE Id = {projectId}");
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {templateVersionId}");
        }

        var user = await AddUserAsync(RegistryDeletionHandler.Permission);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name);
        Assert.Equal([$"cfg.FormulaDef#{formulaId}"], Locations(await PreviewAsync(client, other.Code, app), "blockers"));

        await SetDeadAsync(formulaId, deleted: true, versionId: 0, MethodologyEngine.Script);

        Assert.Empty(Locations(await PreviewAsync(client, other.Code, app), "blockers"));
        Assert.Equal(HttpStatusCode.NoContent, (await ActAsync(client, other.Code, "archive", "x")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PurgeAsync(client, other.Code, other.Code, "x")).StatusCode);
        Assert.Equal(0, await UsesAsync(other.Id));
    }

    /// <summary>
    /// ✎ P4: чернетка (клон старої версії) з ЖИВОЮ формулою на вже видалений довідник не публікується (<c>expr.registryUnknown</c>),
    /// а з видаленою — цього зауваження не має.
    /// </summary>
    /// <remarks>Мутація: у <c>PublishTemplateVersionHandler</c> прибрати <c>FindRegistryMentions</c> — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "direct-ref-cleanup")]
    public async Task Чернетка_з_живою_формулою_на_видалений_довідник_не_публікується()
    {
        await RemoveRetiredAsync();
        var registryId = await AddRetiredAsync();
        var (formulaId, _, versionId, _) = await AddRetiredFormulaAsync(registryId);
        var user = await AddUserAsync("Template.Publish", "Template.View");
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name);
        async Task<string> PublishAsync()
        {
            var response = await client.PostAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/publish", UriKind.Relative), new { reason = "P4" });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.OK or HttpStatusCode.NoContent, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
            return body;
        }

        await RemoveRetiredAsync();
        var refused = await PublishAsync();
        Assert.Contains("expr.registryUnknown", refused, StringComparison.Ordinal);
        Assert.Contains(RetiredCode, refused, StringComparison.Ordinal);

        await SetDeadAsync(formulaId, deleted: true, 0, MethodologyEngine.Script);
        Assert.DoesNotContain("expr.registryUnknown", await PublishAsync(), StringComparison.Ordinal);
    }

    /// <summary>Стан «неживого»: ознака видалення формули шаблону й рушій версії методології.</summary>
    private async Task SetDeadAsync(int formulaId, bool deleted, int versionId, MethodologyEngine engine)
    {
        await using var db = Context();
        // ⚠ Формули опублікованої версії заморожено тригером (тож «відвидалити» їх у продукті нічим) — правка через чернетку.
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @v int = (SELECT s.TemplateVersionId FROM cfg.FormulaDef AS f JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
                                JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId WHERE f.Id = {formulaId});
            DECLARE @published bit = (SELECT CASE WHEN v.Status = 1 THEN 1 ELSE 0 END FROM cfg.TemplateVersion AS v WHERE v.Id = @v);
            IF @published = 1
                UPDATE cfg.TemplateVersion SET Status = 0, PublishedAt = NULL, PublishedByUserId = NULL WHERE Id = @v;
            UPDATE cfg.FormulaDef SET IsDeleted = {deleted} WHERE Id = {formulaId};
            IF @published = 1
                UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = @v;
            """);
        await db.MethodologyVersions.Where(v => v.Id == versionId).ExecuteUpdateAsync(s => s.SetProperty(v => v.Engine, engine));
    }

    private const string CleanScript = "rows from T1;\nvar x = 1;";

    private const string RetiredCode = "SRC_RETIRED_COMPOSITION"; // синтетичний виведений довідник (✎ no-hardcode PR11: перелік у коді прибрано)

    private static string RetiredScript => $"rows from T1;\nvar x = REGFIND(\"{RetiredCode}\", \"k\", row.A);";

    private static List<string> Locations(JsonElement preview, string list)
        => [.. preview.GetProperty(list).EnumerateArray().Select(b => b.GetProperty("location").GetString()!)];

    private async Task<int> AddRetiredAsync()
    {
        await using var db = Context();
        var registry = new RegistryDef(EcrCode.Create(RetiredCode), Text(RetiredCode), isTemporal: false);
        registry.ChangeDeletionPolicy(RegistryDeletionPolicy.Retired); // ✎ no-hardcode-templates PR6: виведений — дані
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        db.RegistryFieldDefs.Add(new RegistryFieldDef(registry.Id, EcrCode.Create("VALUE"), Text("VALUE"), CellDataType.String, 1));
        await db.SaveChangesAsync();
        return registry.Id;
    }

    /// <summary>Версія методології зі скриптом, чинна з дати; тест-кейс і ребра — за потреби.</summary>
    private async Task<(int MethodologyId, int VersionId)> AddMethodologyVersionAsync(
        int? methodologyId, string number, DateOnly from, string script, int? registryId, int? neighbourId,
        MethodologyEngine engine = MethodologyEngine.Formulas)
    {
        await using var db = Context();
        if (methodologyId is null)
        {
            var methodology = new Methodology(EcrCode.Create($"P4R_{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"), Text("retired"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        var version = new MethodologyVersion(methodologyId.Value, number, CalculationLevel.Configuration, createdByUserId: 1, DateTime.UtcNow, engine);
        version.SetScript(script, new byte[32]);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        if (registryId is { } id)
        {
            db.Set<MethodologyTestCaseEntity>().Add(version.AddTestCase("CASE1", RetiredTestJson, RetiredTestJson, 0m));
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "X", id, null));
        }

        if (neighbourId is { } other)
        {
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "X", other, null));
        }

        await db.SaveChangesAsync();
        version.Publish(1, "P4", from, testsPassed: true, DateTime.UtcNow);
        await db.SaveChangesAsync();
        return (methodologyId.Value, version.Id);
    }

    private async Task SetScriptAsync(int methodologyId, string number, string script)
    {
        await using var db = Context();
        Assert.Equal(1, await db.MethodologyVersions.Where(v => v.MethodologyId == methodologyId && v.Version == number)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.ScriptText, script)));
    }

    /// <summary>Формула ЧЕРНЕТКИ шаблону на архівному проєкті з ребром використання — нежива.</summary>
    private async Task<(int FormulaId, int TemplateId, int VersionId, int ProjectId)> AddRetiredFormulaAsync(int registryId, string? code = null)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        await using var db = Context();
        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column, $"REGFIELD(REGFIND('{code ?? RetiredCode}', 1), 'VALUE')", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registryId, null));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 4 WHERE Id = {document.ProjectId}");
        return (formula.Id, document.TemplateId, document.TemplateVersionId, document.ProjectId);
    }

    private async Task<int> UsesAsync(int registryId)
    {
        await using var db = Context();
        return await db.RegistryUses.CountAsync(u => u.RegistryDefId == registryId);
    }

    /// <summary>Код виведеного довідника один на базу: прибрати слід (і слід перерваного прогону).</summary>
    private async Task RemoveRetiredAsync()
    {
        await using var db = Context();
        if (await db.RegistryDefs.Where(d => d.Code == RetiredCode).Select(d => (int?)d.Id).SingleOrDefaultAsync() is { } id)
        {
            await db.RegistryUses.Where(u => u.RegistryDefId == id).ExecuteDeleteAsync();
            await new Ecr.Infrastructure.Persistence.RegistryDeletionStore(db).PurgeAsync(id, CancellationToken.None);
        }
    }
}
