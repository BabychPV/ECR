using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ P-1124-1 → integ-ms-formulas-api-retire (17.12): формульний авторинг виведено з сервера остаточно. Нових формульних
/// версій API не заводить НІКОЛИ — жодного ключа, що повертав би старий шлях, більше немає (колишній
/// <c>Calculations:FormulaEngineAuthoring:Enabled=true</c> нічого не змінює): порожня чернетка <c>Formulas</c>, клон
/// формульної версії, публікація формульної версії й правило рядків формульної чернетки відповідають <c>422</c> з
/// <c>err.ECR-CALC-0422.formulaEngineRetired</c>; порожня чернетка без рушія стає скриптом; дій формульного авторингу
/// (formulas PUT/DELETE, constants, categories, category-rule, outputs, import) на сервері немає.
/// </summary>
/// <remarks>
/// Мутації: повернути будь-яку з перевірок рушія в обробниках (умовою на конфігурацію) — відповідна перевірка червоніє;
/// повернути будь-яку дію формульного авторингу в контролер — червоніє перевірка маршрутів.
/// Читання наявних версій (GET formulas, GET rules) і перерахунок ними — не зачеплені (див. EndpointCoverageTests).
/// </remarks>
[Collection("SqlServer")]
public sealed class FormulaEngineAuthoringApiTests(SqlServerFixture sql)
{
    private const string Retired = "err.ECR-CALC-0422.formulaEngineRetired";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Нова_формульна_чернетка_відхиляється_а_без_рушія_стає_скриптом()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var off = LegacyKeyOn(app);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, off, "Calculation.View", "Calculation.EditFormula");

        var formulas = await client.PostAsJsonAsync(
            Versions(stand.MethodologyId),
            new { versionNumber = "F1", copyFromVersionId = (int?)null, level = "Configuration", engine = "Formulas" });
        await AssertRetiredAsync(formulas);

        var implicitEngine = await client.PostAsJsonAsync(
            Versions(stand.MethodologyId),
            new { versionNumber = "S1", copyFromVersionId = (int?)null, level = "Configuration" });
        var body = await implicitEngine.Content.ReadAsStringAsync();
        Assert.True(implicitEngine.IsSuccessStatusCode, $"{implicitEngine.StatusCode}: {body}");
        using var created = JsonDocument.Parse(body);
        Assert.Equal("Script", created.RootElement.GetProperty("engine").GetString());

        // ✎ UI-прохід 24.11: свіжа чернетка зі стартової заготовки — 0 проблем у «Problems».
        var versionId = created.RootElement.GetProperty("id").GetInt32();
        var script = await client.GetAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/versions/{versionId}/script", UriKind.Relative));
        var scriptBody = await script.Content.ReadAsStringAsync();
        Assert.True(script.IsSuccessStatusCode, $"{script.StatusCode}: {scriptBody}");
        using var starter = JsonDocument.Parse(scriptBody);
        Assert.Equal(0, starter.RootElement.GetProperty("diagnostics").GetArrayLength());

        // Жива перевірка того самого тексту (її показує редактор) — теж 0.
        var text = starter.RootElement.GetProperty("text").GetString();
        Assert.False(string.IsNullOrWhiteSpace(text));
        var validation = await client.PostAsJsonAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/versions/{versionId}/script/validate", UriKind.Relative),
            new { text });
        var validationBody = await validation.Content.ReadAsStringAsync();
        Assert.True(validation.IsSuccessStatusCode, $"{validation.StatusCode}: {validationBody}");
        using var checkedStarter = JsonDocument.Parse(validationBody);
        Assert.Equal(0, checkedStarter.RootElement.GetProperty("diagnostics").GetArrayLength());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Клон_формульної_версії_відхиляється()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var off = LegacyKeyOn(app);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, off, "Calculation.View", "Calculation.EditFormula");

        var clone = await client.PostAsJsonAsync(
            Versions(stand.MethodologyId),
            new { versionNumber = "C1", copyFromVersionId = stand.FormulasDraftId, level = "Configuration", engine = "Script" });
        await AssertRetiredAsync(clone);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Публікація_формульної_версії_відхиляється()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var off = LegacyKeyOn(app);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, off, "Calculation.View", "Calculation.Publish");

        var publish = await client.PostAsJsonAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/versions/{stand.FormulasDraftId}/publish", UriKind.Relative),
            new { changeReason = "P-1124-1", effectiveFrom = "2024-01-01" });
        await AssertRetiredAsync(publish);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Правило_рядків_формульної_чернетки_відхиляється()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var off = LegacyKeyOn(app);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, off, "Calculation.View", "Calculation.EditRule");

        var rule = await client.PutAsJsonAsync(
            new Uri($"/api/v1/methodologies/{stand.MethodologyId}/versions/{stand.FormulasDraftId}/rules/ALL", UriKind.Relative),
            new { matchJson = "{}", priority = 1, isActive = true });
        await AssertRetiredAsync(rule);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Дій_формульного_авторингу_на_сервері_немає()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var off = LegacyKeyOn(app);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, off,
            "Calculation.View", "Calculation.EditFormula", "Calculation.EditConstant", "Calculation.EditRule", "Calculation.Publish");

        var v = $"/api/v1/methodologies/{stand.MethodologyId}/versions/{stand.FormulasDraftId}";
        var package = new { format = "ecr-methodology-package", version = 1, library = "Common", methodologies = Array.Empty<object>(), blockers = (string[]?)null };
        (HttpMethod Method, string Url, object? Body)[] retired =
        [
            (HttpMethod.Put, $"{v}/formulas/TONS", new { expression = "1", resultType = 0, outputUnitId = (int?)null, argumentsCsv = (string?)null }),
            (HttpMethod.Delete, $"{v}/formulas/TONS", null),
            (HttpMethod.Get, $"{v}/constants", null),
            (HttpMethod.Put, $"{v}/constants/K1", new { kind = 0, value = 5m, unitId = (int?)null }),
            (HttpMethod.Get, $"{v}/categories", null),
            (HttpMethod.Put, $"{v}/categories/GAS", new { description = (string?)null, ordinal = (int?)null, isRetired = (bool?)null }),
            (HttpMethod.Delete, $"{v}/categories/GAS", null),
            (HttpMethod.Get, $"{v}/category-rule", null),
            (HttpMethod.Put, $"{v}/category-rule", new { expression = "'A'" }),
            (HttpMethod.Delete, $"{v}/category-rule", null),
            (HttpMethod.Get, $"{v}/outputs", null),
            (HttpMethod.Put, $"{v}/outputs/EXTRA", new { unitId = 1, ordinal = 2 }),
            (HttpMethod.Post, "/api/v1/methodologies/import?dryRun=true", package),
            (HttpMethod.Post, "/api/v1/methodologies/import?dryRun=false", package),
        ];

        var alive = new List<string>();
        foreach (var (method, url, body) in retired)
        {
            using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative))
            {
                Content = body is null ? null : JsonContent.Create(body),
            };
            using var response = await client.SendAsync(request);
            if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
            {
                alive.Add($"{method} {url} -> {(int)response.StatusCode}");
            }
        }

        Assert.True(alive.Count == 0, "Дії формульного авторингу ще відповідають:\n" + string.Join("\n", alive));

        // Читання наявної версії лишається (lossless): формули й правила наявної версії читаються.
        foreach (var read in new[] { $"{v}/formulas", $"{v}/rules" })
        {
            using var response = await client.GetAsync(new Uri(read, UriKind.Relative));
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {read} -> {response.StatusCode}");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Ключа_формульного_авторингу_немає_в_конфігурації()
    {
        // ⛔ Ключ, що повертав би формульний авторинг, прибрано: його поява в будь-якому appsettings*.json застосунку —
        // ознака, що хтось повертає старий шлях (або що оператор думає, ніби він щось вмикає).
        var api = Path.Combine(SolutionRoot(), "src", "Ecr.Api");
        var files = Directory.GetFiles(api, "appsettings*.json");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            Assert.False(
                json.RootElement.TryGetProperty("Calculations", out var calc) && calc.TryGetProperty("FormulaEngineAuthoring", out _),
                $"{Path.GetFileName(file)} оголошує {LegacyKey}: ключа більше немає");
        }
    }

    /// <summary>Колишній ключ увімкнено явно: він більше нічого не відкриває.</summary>
    private const string LegacyKey = "Calculations:FormulaEngineAuthoring:Enabled";

    private static WebApplicationFactory<Program> LegacyKeyOn(EcrApiFactory app)
        => app.WithWebHostBuilder(b => b.UseSetting(LegacyKey, "true"));

    private static Uri Versions(int methodologyId) => new($"/api/v1/methodologies/{methodologyId}/versions", UriKind.Relative);

    private static async Task AssertRetiredAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}");
        using var problem = JsonDocument.Parse(body);
        Assert.Equal("ECR-CALC-0422", problem.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(Retired, problem.RootElement.GetProperty("messageKey").GetString());
    }

    private async Task<Stand> ArrangeAsync()
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

        var methodology = new Methodology(
            EcrCode.Create($"FEA{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Formula authoring retired" }));
        var draft = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1,
            new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));
        methodology.AddVersion(draft);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        Assert.Equal(MethodologyEngine.Formulas, draft.Engine);

        return new Stand(methodology.Id, draft.Id);
    }

    private static string SolutionRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Ecr.sln не знайдено.");
    }

    private sealed record Stand(int MethodologyId, int FormulasDraftId);
}
