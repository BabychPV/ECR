// tests/Ecr.Api.Tests/DependencyGraphEndpointTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations.Sources;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// B179 L4/L5: <c>GET /api/v1/dependency-graph</c> і <c>PUT /api/v1/document-sources/{id}/flags</c> — диференційна
/// пара Allow/Deny за правом <c>Calculation.ManageSourceBinding</c> на справжньому шляху HTTP, форма графа (вузли, ребра
/// з доказами, зв'язка, рівні), аудит і ефект перемикання бітів.
/// </summary>
/// <remarks>
/// Мутації (локально): прибрати <c>PermissionCheck.RequireAsync</c> у <c>GetDependencyGraphHandler</c> /
/// <c>SwitchDocumentSourceFlagsHandler</c> - Deny-тести червоні; не писати подію аудиту у <c>SwitchDocumentSourceFlagsHandler</c> -
/// тест аудиту червоний; не викликати <c>SetFlags</c> - тест перемикання червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class DependencyGraphEndpointTests(SqlServerFixture sql)
{
    private static readonly Uri Graph = new("/api/v1/dependency-graph", UriKind.Relative);
    private static readonly DateTime Now = new(2099, 10, 1, 9, 0, 0, DateTimeKind.Utc);

    private sealed record World(string SourceCode, int SourceTemplateId, int ConsumerTemplateId);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "B179")]
    public async Task З_правом_граф_віддає_вузли_ребра_з_доказами_зв_язку_і_рівні()
    {
        var w = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, SwitchDocumentSourceStateHandler.Permission);

        var response = await admin.GetAsync(Graph);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement;

        Assert.False(string.IsNullOrEmpty(root.GetProperty("revision").GetString()));
        Assert.Contains(
            root.GetProperty("nodes").EnumerateArray(),
            n => n.GetProperty("kind").GetString() == "template" && n.GetProperty("code").GetString() == w.SourceCode);

        var read = Assert.Single(
            root.GetProperty("edges").EnumerateArray(),
            e => e.GetProperty("kind").GetString() == "documentReference" && e.GetProperty("fromId").GetInt32() == w.SourceTemplateId);
        Assert.Equal("template", read.GetProperty("fromKind").GetString());
        Assert.Equal(w.ConsumerTemplateId, read.GetProperty("toId").GetInt32());
        Assert.True(read.GetProperty("evidenceTotal").GetInt32() >= 1);

        var link = Assert.Single(
            root.GetProperty("templateDependencies").EnumerateArray(),
            d => d.GetProperty("sourceTemplateId").GetInt32() == w.SourceTemplateId);
        Assert.False(link.TryGetProperty("bindingId", out _));
        Assert.Equal(w.SourceTemplateId, link.GetProperty("sourceTemplateId").GetInt32());
        Assert.Equal(w.ConsumerTemplateId, link.GetProperty("consumerTemplateId").GetInt32());
        Assert.True(link.GetProperty("viaTemplateFormula").GetBoolean());

        int LevelOf(int templateId) => root.GetProperty("levels").EnumerateArray()
            .Single(l => l.GetProperty("templateIds").EnumerateArray().Any(t => t.GetInt32() == templateId))
            .GetProperty("level").GetInt32();
        Assert.True(LevelOf(w.SourceTemplateId) < LevelOf(w.ConsumerTemplateId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "B179")]
    public async Task Без_права_граф_і_перемикання_бітів_403_з_кодом_права_і_біти_не_змінюються()
    {
        var w = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var viewer = await SystemHealthControllerTests.SignedInAsync(sql, app, "System.ViewHealth", "Calculation.View");

        var graph = await viewer.GetAsync(Graph);
        Assert.Equal(HttpStatusCode.Forbidden, graph.StatusCode);
        var body = await graph.Content.ReadAsStringAsync();
        Assert.Contains(SwitchDocumentSourceStateHandler.Permission, body, StringComparison.Ordinal);
        Assert.DoesNotContain(w.SourceCode, body, StringComparison.Ordinal);

        var put = await viewer.PutAsJsonAsync(FlagsUri(w.SourceTemplateId), new { recalculateDependents = false });
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Contains(SwitchDocumentSourceStateHandler.Permission, await put.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(await FlagsAsync(w.SourceTemplateId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "B179")]
    public async Task Перемикання_бітів_міняє_їх_пише_подію_аудиту_і_повтор_нічого_не_робить()
    {
        var w = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, SwitchDocumentSourceStateHandler.Permission);

        var first = await admin.PutAsJsonAsync(FlagsUri(w.SourceTemplateId), new { recalculateDependents = false });
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, $"{first.StatusCode}: {firstBody}");
        var result = JsonDocument.Parse(firstBody).RootElement;
        Assert.True(result.GetProperty("changed").GetBoolean());
        Assert.False(result.GetProperty("source").GetProperty("recalculateDependents").GetBoolean());
        Assert.False(await FlagsAsync(w.SourceTemplateId));

        var events = await AuditAsync(w.SourceCode);
        var single = Assert.Single(events);
        Assert.Contains("\"kind\":\"flags\"", single, StringComparison.Ordinal);
        Assert.Contains("\"oldRecalculateDependents\":true", single, StringComparison.Ordinal);
        Assert.Contains("\"newRecalculateDependents\":false", single, StringComparison.Ordinal);

        // Повтор: нічого не змінилося — і другої події немає.
        var again = await admin.PutAsJsonAsync(FlagsUri(w.SourceTemplateId), new { recalculateDependents = false });
        Assert.False(JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("changed").GetBoolean());
        Assert.Single(await AuditAsync(w.SourceCode));

        // Назад — друга подія.
        var second = await admin.PutAsJsonAsync(FlagsUri(w.SourceTemplateId), new { recalculateDependents = true });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(await FlagsAsync(w.SourceTemplateId));
        Assert.Equal(2, (await AuditAsync(w.SourceCode)).Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "B179")]
    public async Task Перемикання_бітів_без_жодного_біта_422_а_невідома_зв_язка_404()
    {
        var w = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, SwitchDocumentSourceStateHandler.Permission);

        var empty = await admin.PutAsJsonAsync(FlagsUri(w.SourceTemplateId), new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        var problem = JsonDocument.Parse(await empty.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("err.ECR-REQ-0422.sourceFlagsInvalid", problem.GetProperty("messageKey").GetString());
        Assert.True(await FlagsAsync(w.SourceTemplateId));

        var missing = await admin.PutAsJsonAsync(FlagsUri(int.MaxValue), new { recalculateDependents = false });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private static Uri FlagsUri(int id) => new($"/api/v1/document-sources/{id}/flags", UriKind.Relative);

    private async Task<bool> FlagsAsync(int id)
    {
        await using var db = sql.CreateContext();
        return await db.Templates.AsNoTracking().Where(x => x.Id == id).Select(x => x.SourceRecalculateDependents).SingleAsync();
    }

    private async Task<List<string>> AuditAsync(string bindingCode)
    {
        await using var db = sql.CreateContext();
        var pattern = "%\"code\":\"" + bindingCode + "\"%";
        return await db.Database
            .SqlQuery<string>($"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType = N'DocumentSourceChanged' AND DetailsJson LIKE {pattern}")
            .ToListAsync();
    }

    /// <summary>Шаблон-споживач (опублікована версія) читає документ шаблону-джерела формулою.</summary>
    private async Task<World> ArrangeAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();

        await using var db = sql.CreateContext();
        await db.Templates.Where(x => x.Id == source.TemplateId).ExecuteUpdateAsync(x => x
            .SetProperty(y => y.SingleDocumentPerProject, true).SetProperty(y => y.SourceRecalculateDependents, true));
        await db.TableDefs.Where(x => x.Id == source.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(y => y.Code, "FG_Internal"));
        var sourceCode = await db.Templates.Where(x => x.Id == source.TemplateId).Select(x => x.Code).SingleAsync();

        var template = new Template(EcrCode.Create($"B179C{tag}"), Name("consumer"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("S1"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T1"), Name("T1"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create("CNT"), Name("CNT"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item));
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, $"DOCVALUE('{sourceCode}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        version.Publish(1, Now);
        await db.SaveChangesAsync();

        return new World(sourceCode, source.TemplateId, template.Id);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
