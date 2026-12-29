using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F332 through HTTP: a formula over a column that a methodology fills is refused when it is saved, in the editor and at publication, with one
/// text. A version published before the refusal stays; its copy opens and is published once the formula is changed.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F332")]
public sealed class MethodologyResultInFormulaTests(SqlServerFixture sql)
{
    private const string Key = "expr.ref.methodologyResultColumn";
    private static readonly DateTime Now = new(2026, 9, 24, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Saving_and_the_editor_say_the_same_and_a_rule_may_read_the_result()
    {
        var draft = await ArrangeAsync(published: false);
        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Template.View", "Template.Edit", "Template.Publish", "Calculation.View");

        var saved = await RefusedAsync(
            await client.PutAsJsonAsync(Formula(draft), new { dialect = "Template", expression = "[RES] * 2" }), Key);
        Assert.Contains("RES", saved.GetProperty("detail").GetString(), StringComparison.Ordinal);

        Assert.Equal([Key], await EditorAsync(client, draft, isRule: false));
        Assert.Empty(await EditorAsync(client, draft, isRule: true));

        using var rule = await client.PutAsJsonAsync(
            Url($"/api/v1/template-versions/{draft.VersionId}/tables/{draft.TableId}/validation-rules/R1"),
            new
            {
                severity = "Warning", scope = 1, expression = "[RES] >= 0",
                messageL10n = new Dictionary<string, string> { ["en"] = "Not below zero" }, columnDefId = (int?)null, isActive = true,
            });
        Assert.True(rule.IsSuccessStatusCode, await rule.Content.ReadAsStringAsync());

        await RefusedAsync(
            await client.PutAsJsonAsync(
                Url($"/api/v1/template-versions/{draft.VersionId}/relations/REL"),
                new
                {
                    sourceTableDefId = draft.TableId, targetTableDefId = draft.OtherTableId, relationKind = "Rollup",
                    matchJson = """{"keys":[{"source":"NUM","target":"NUM"}]}""",
                    mapJson = """{"sourceColumn":"RES","targetColumn":"TOTAL","aggregate":"sum"}""",
                    onSourceChange = 0, isActive = true,
                }),
            "err.ECR-TMPL-0422.relationReadsMethodologyResult");
    }

    [Fact]
    public async Task A_published_version_stays_and_its_copy_is_published_after_the_formula_is_changed()
    {
        var source = await ArrangeAsync(published: true);
        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Template.View", "Template.Edit", "Template.Publish");

        using var cloned = await client.PostAsJsonAsync(Url($"/api/v1/template-versions/{source.VersionId}/clone"), new { newVersion = "2.0.0.0" });
        Assert.True(cloned.StatusCode == HttpStatusCode.Created, await cloned.Content.ReadAsStringAsync());
        await using var db = sql.CreateContext();
        var copy = await (from v in db.TemplateVersions
                          where v.TemplateId == source.TemplateId && v.Id != source.VersionId
                          join s in db.SheetDefs on v.Id equals s.TemplateVersionId
                          join t in db.TableDefs on s.Id equals t.SheetDefId
                          join c in db.ColumnDefs on t.Id equals c.TableDefId
                          where c.Code == "OUT"
                          select new Draft(v.TemplateId, v.Id, t.Id, c.Id, 0)).SingleAsync();

        var publish = Url($"/api/v1/template-versions/{copy.VersionId}/publish");
        await RefusedAsync(await client.PostAsJsonAsync(publish, new { reason = "copy" }), Key);

        using var changed = await client.PutAsJsonAsync(Formula(copy), new { dialect = "Template", expression = "[NUM] * 2" });
        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        using var published = await client.PostAsJsonAsync(publish, new { reason = "copy" });
        Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());

        Assert.Equal(
            "[RES] * 2", await db.FormulaDefs.AsNoTracking().Where(f => f.TableDefId == source.TableId).Select(f => f.Expression).SingleAsync());
    }

    private static async Task<List<string?>> EditorAsync(HttpClient client, Draft draft, bool isRule)
    {
        using var response = await client.PostAsJsonAsync(
            Url("/api/v1/expressions/validate"),
            new
            {
                expression = "[RES] > 0", dialect = "Template", templateVersionId = draft.VersionId, tableDefId = draft.TableId,
                rowKey = (string?)null, columnDefId = draft.ColumnId, isRule,
            });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("messageKey").GetString())];
    }

    private static async Task<JsonElement> RefusedAsync(HttpResponseMessage response, string key)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {body}");
            var problem = JsonDocument.Parse(body).RootElement.Clone();
            Assert.Equal(key, problem.GetProperty("messageKey").GetString());
            return problem;
        }
    }

    private static Uri Formula(Draft draft)
        => Url($"/api/v1/template-versions/{draft.VersionId}/tables/{draft.TableId}/formulas/column/{draft.ColumnId}");

    private static Uri Url(string path) => new(path, UriKind.Relative);

    /// <summary>One table: a number, a result, a formula. The published one already has a formula over the result.</summary>
    private async Task<Draft> ArrangeAsync(bool published)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();
        var template = new Template(EcrCode.Create($"F332{tag}"), Name("Air"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create($"S{tag}"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create($"T{tag}"), Name("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var target = new ColumnDef(table.Id, EcrCode.Create("OUT"), Name("Out"), 3, CellDataType.Formula);
        db.ColumnDefs.AddRange(
            new ColumnDef(table.Id, EcrCode.Create("NUM"), Name("Number"), 1, CellDataType.Decimal),
            new ColumnDef(table.Id, EcrCode.Create("RES"), Name("Result"), 2, CellDataType.Calculated),
            target);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item));
        var other = new TableDef(sheet.Id, EcrCode.Create($"O{tag}"), Name("Other"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(other);
        await db.SaveChangesAsync();
        var total = new ColumnDef(other.Id, EcrCode.Create("TOTAL"), Name("Total"), 2, CellDataType.Formula);
        db.ColumnDefs.AddRange(new ColumnDef(other.Id, EcrCode.Create("NUM"), Name("Number"), 1, CellDataType.Decimal), total);
        db.RowDefs.Add(new RowDef(other.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item));
        await db.SaveChangesAsync();

        if (published)
        {
            var ofOther = new FormulaDef(other.Id, FormulaScope.Column, "[NUM] + 1", ExpressionDialect.Template);
            ofOther.AssignColumn(total.Id);
            db.FormulaDefs.Add(ofOther);
            var formula = new FormulaDef(table.Id, FormulaScope.Column, "[RES] * 2", ExpressionDialect.Template);
            formula.AssignColumn(target.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            version.Publish(1, Now);
            await db.SaveChangesAsync();
        }

        return new Draft(template.Id, version.Id, table.Id, target.Id, other.Id);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Draft(int TemplateId, int VersionId, int TableId, int ColumnId, int OtherTableId = 0);
}
