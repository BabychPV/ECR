// tests/Ecr.Api.Tests/SourceDocumentPublishEdgeTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ hse400-direct-ref P2 (AC-3, огляд R3 H3): публікація версії шаблону з <c>DOCVALUE</c> через HTTP пише ребро
/// <c>cfg.FormulaDependency</c> виду 6 із шаблоном-джерелом, а петля <c>DOCVALUE</c> на власний шаблон відхиляється.
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): <c>FormulaDependency.BindSourceTemplate</c> не ставить шаблон → обидва червоні (CHECK /
/// немає петлі); у <c>DependencyCyclePublishCheck</c> не передавати <c>sources</c> → петля червона.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Directive", "hse400-direct-ref")]
public sealed class SourceDocumentPublishEdgeTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2099, 10, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-3")]
    public async Task Публікація_формули_DOCVALUE_пише_ребро_виду_6_із_шаблоном_джерелом()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = await TemplateAsync($"DREFS{tag}", single: true);
        await VersionAsync(source, "1.0.0.0", formula: null, publish: true);
        var consumer = await TemplateAsync($"DREFC{tag}", single: false);
        var draft = await VersionAsync(consumer, "1.0.0.0", $"DOCVALUE('DREFS{tag}', 'FG_Internal', 'Density20')", publish: false);

        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, "Template.View", "Template.Publish");
        using var response = await PublishAsync(client, draft.VersionId);
        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        await using var db = Context();
        var edge = Assert.Single(await db.FormulaDependencies.AsNoTracking()
            .Where(d => d.FormulaDefId == draft.FormulaId && d.DependsOnKind == FormulaDependency.SourceDocumentKind).ToListAsync());
        Assert.Equal(source, edge.SourceTemplateId);
        Assert.Equal($"DREFS{tag}", edge.RowKey);

        // ✎ no-hardcode PR3: ребро несе таблицю джерела — таблицю опублікованої версії шаблону-джерела (не зі списку в коді).
        var sourceTable = await (
                from v in db.TemplateVersions.AsNoTracking()
                where v.TemplateId == source
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                join t in db.TableDefs.AsNoTracking() on s.Id equals t.SheetDefId
                select t.Id)
            .SingleAsync();
        Assert.Equal(((byte?)FormulaDependency.SourceTableLiteral, (int?)sourceTable), (edge.SourceTableKind, edge.SourceTableDefId));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-3")]
    public async Task Петля_DOCVALUE_на_власний_шаблон_відхиляється_зі_шляхом()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var code = $"DREFL{tag}";
        var template = await TemplateAsync(code, single: true);
        await VersionAsync(template, "1.0.0.0", formula: null, publish: true);
        var draft = await VersionAsync(template, "1.0.1.0", $"DOCVALUE('{code}', 'FG_Internal', 'Density20')", publish: false);

        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, "Template.View", "Template.Publish");
        using var response = await PublishAsync(client, draft.VersionId);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");

        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-TMPL-0422", problem.GetProperty("errorCode").GetString());
        Assert.Equal(DependencyCyclePublishCheck.MessageKey, problem.GetProperty("messageKey").GetString());
        Assert.Equal($"{code} → {code}", problem.GetProperty("cycle").GetString());

        await using var db = Context();
        Assert.False(await db.FormulaDependencies.AnyAsync(d => d.FormulaDefId == draft.FormulaId));
    }

    private static Task<HttpResponseMessage> PublishAsync(HttpClient client, int versionId)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/publish", UriKind.Relative), new { reason = "direct-ref H3" });

    private async Task<int> TemplateAsync(string code, bool single)
    {
        await using var db = Context();
        var template = new Template(EcrCode.Create(code), Name(code), 1, Now);
        template.SetSingleDocumentPerProject(single);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        return template.Id;
    }

    /// <summary>Версія з таблицею-потоком <c>FG_Internal</c>, рядком <c>Density20</c> і (не обов'язково) формулою колонки.</summary>
    private async Task<(int VersionId, int FormulaId)> VersionAsync(int templateId, string number, string? formula, bool publish)
    {
        await using var db = Context();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("S1"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("FG_Internal"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(
            table.Id, EcrCode.Create("V"), Name("V"), 1, formula is null ? CellDataType.Decimal : CellDataType.Formula);
        db.ColumnDefs.Add(column);

        // ✎ fx-source-tables-month-rule: таблицю джерела робить місячна колонка (SourceLinks.ReadableTableIds).
        var month = new ColumnDef(table.Id, EcrCode.Create("M01"), Name("M01"), 2, CellDataType.Decimal);
        month.SetMonth(true, 1);
        db.ColumnDefs.Add(month);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("Density20"), 1, Name("Density20"), RowKind.Item));
        await db.SaveChangesAsync();

        var formulaId = 0;
        if (formula is not null)
        {
            var def = new FormulaDef(table.Id, FormulaScope.Column, formula, ExpressionDialect.Template);
            def.AssignColumn(column.Id);
            db.FormulaDefs.Add(def);
            await db.SaveChangesAsync();
            formulaId = def.Id;
        }

        if (publish)
        {
            version.Publish(1, Now);
            await db.SaveChangesAsync();
        }

        return (version.Id, formulaId);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
