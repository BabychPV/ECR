using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What a change of a registry's definition means for those that read the registry.</summary>
public sealed partial class RegistryDefinitionKeysHttpTests
{
    private static readonly string[] NameFields = ["NAME"];

    /// <summary>
    /// F95d: a formula reads an attribute through the reference. The target of the reference cannot be changed while the formula counts; a version
    /// that a newer one replaced and that no month takes does not hold it.
    /// </summary>
    /// <param name="replaced">A newer version of the template is published, without the formula.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95d")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_reader_that_counts_now_keeps_the_target_of_a_reference(bool replaced)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app);
        var first = await CreateRegistryAsync(client, "RT", isTemporal: false);
        var other = await CreateRegistryAsync(client, "RU", isTemporal: false);
        var owner = await CreateRegistryAsync(client, "RO", isTemporal: false);
        await SaveLinkAsync(app, client, owner, linkId: null, nameId: null, first.Id, HttpStatusCode.OK);
        var fields = await FieldIdsAsync(client, owner.Code);
        await SeedReaderAsync(owner, replaced);

        var body = await SaveLinkAsync(
            app, client, owner, fields["LINK"], fields["NAME"], other.Id,
            replaced ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity);

        if (!replaced)
        {
            Assert.StartsWith(
                "err.ECR-REG-0422.lookupRetargetUsedBy", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString(),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// F95d: a rule reads an attribute through the reference. While it is on, the target cannot be changed. The save that switches it off may change
    /// the target too. Switched on again, the rule is checked against the new target and refused: the attribute is not there.
    /// </summary>
    /// <param name="listed">The rule is in the save as switched off; otherwise the save leaves it out, which means the same.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95d")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rule_switched_off_does_not_keep_the_target_of_a_reference(bool listed)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app);
        var first = await CreateRegistryAsync(client, "RT", isTemporal: false);
        var other = await CreateRegistryAsync(client, "RU", isTemporal: false);
        var owner = await CreateRegistryAsync(client, "RO", isTemporal: false);
        await SaveCapacityAsync(app, client, first);
        await SaveLinkAsync(app, client, owner, linkId: null, nameId: null, first.Id, HttpStatusCode.OK);
        var fields = await FieldIdsAsync(client, owner.Code);
        Task<string> SaveAsync(int target, HttpStatusCode expected, params object[] rules)
            => SaveLinkAsync(app, client, owner, fields["LINK"], fields["NAME"], target, expected, rules);

        await SaveAsync(first.Id, HttpStatusCode.OK, CapacityRule(null, isActive: true));
        var rule = (await DefinitionAsync(client, owner.Code)).GetProperty("rules")[0].GetProperty("id").GetInt32();

        var kept = JsonDocument.Parse(await SaveAsync(other.Id, HttpStatusCode.UnprocessableEntity, CapacityRule(rule, isActive: true))).RootElement;
        Assert.Equal("err.ECR-REG-0422.lookupRetargetUsedByRules", kept.GetProperty("messageKey").GetString());

        await SaveAsync(other.Id, HttpStatusCode.OK, listed ? [CapacityRule(rule, isActive: false)] : []);

        var again = JsonDocument.Parse(await SaveAsync(other.Id, HttpStatusCode.UnprocessableEntity, CapacityRule(rule, isActive: true))).RootElement;
        Assert.Equal("err.ECR-REG-0422.ruleExpressionInvalid", again.GetProperty("messageKey").GetString());
        var reason = Assert.Single(again.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("expr.registryFieldUnknown", reason.GetProperty("messageKey").GetString());
        Assert.Equal(other.Code, reason.GetProperty("params").GetProperty("registry").GetString());
        Assert.Equal("CAP", reason.GetProperty("params").GetProperty("field").GetString());
    }

    /// <summary>
    /// F95f: REGFIND searches by the active primary key. Another primary key finds another entry, so what was calculated from the registry is out of
    /// date, as after a change of an entry. A key that only guards against duplicates changes no result.
    /// </summary>
    /// <param name="primary">The new key is the primary one.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95f")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_primary_key_counts_as_a_change_of_the_registry_data(bool primary)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app);
        var registry = await GroupedRegistryAsync(client);
        await CreateAsync(client, registry, "A", new() { ["NAME"] = "x", ["GROUP"] = "y" });
        await CreateAsync(client, registry, "B", new() { ["NAME"] = "y", ["GROUP"] = "x" });
        await SaveKeysAsync(app, client, registry, [Key(null, "BY_NAME", NameFields, isPrimary: true, isActive: true)]);
        var nameKey = (await DefinitionAsync(client, registry.Code)).GetProperty("keys")[0].GetProperty("id").GetInt32();
        var before = await RevisionAsync(registry);

        await SaveKeysAsync(
            app, client, registry,
            [
                Key(nameKey, "BY_NAME", NameFields, isPrimary: true, isActive: !primary),
                Key(null, "BY_GROUP", GroupFields, isPrimary: primary, isActive: true),
            ]);

        var after = await RevisionAsync(registry);
        Assert.True(
            (after > before) == primary,
            $"primary key switched: {primary}; the revision of the data was {before} and is {after}, so the months that read the registry are "
            + (after > before ? "out of date" : "not marked"));
    }

    private static object Key(int? id, string code, string[] fieldCodes, bool isPrimary, bool isActive)
        => new { id, code, nameL10n = Name(code), fieldCodes, isPrimary, ignoreCase = true, isActive };

    private static async Task SaveKeysAsync(EcrApiFactory app, HttpClient client, Registry registry, object[] keys)
    {
        // Both fields are required: a primary key takes no empty part.
        var saved = await client.PutDefinitionAsync(
            new Uri($"/api/v1/registries/{registry.Code}/definition", UriKind.Relative),
            new
            {
                fields = new object[]
                {
                    Field(registry.FieldIds["NAME"], "NAME", "String", 1, isKey: true, isRequired: true),
                    Field(registry.FieldIds["GROUP"], "GROUP", "String", 2, isRequired: true),
                },
                rules = Array.Empty<object>(),
                reason = "another key",
                keys,
            });
        Assert.True(saved.IsSuccessStatusCode, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
    }

    private async Task<int> RevisionAsync(Registry registry)
    {
        await using var db = new EcrDbContext(Options());
        return await db.RegistryDefs.Where(d => d.Id == registry.Id).Select(d => d.DataRevision).SingleAsync();
    }

    private static object CapacityRule(int? id, bool isActive)
        => new
        {
            id, code = "CAP_POSITIVE", ruleKind = "Expression", expression = "ROW.LINK.CAP > 0", severity = "Error",
            messageL10n = Name("The capacity is positive"), parametersJson = (string?)null, isActive,
        };

    private static async Task SaveCapacityAsync(EcrApiFactory app, HttpClient client, Registry registry)
    {
        var saved = await client.PutDefinitionAsync(
            new Uri($"/api/v1/registries/{registry.Code}/definition", UriKind.Relative),
            new
            {
                fields = new object[] { Field(null, "NAME", "String", 1, isKey: true), Field(null, "CAP", "Decimal", 2) },
                rules = Array.Empty<object>(),
                reason = "a capacity",
            });
        Assert.True(saved.IsSuccessStatusCode, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
    }

    /// <summary>Saves the owner with the reference LINK to <paramref name="target"/>.</summary>
    private static async Task<string> SaveLinkAsync(
        EcrApiFactory app, HttpClient client, Registry owner, int? linkId, int? nameId, int target, HttpStatusCode expected, params object[] rules)
    {
        var saved = await client.PutDefinitionAsync(
            new Uri($"/api/v1/registries/{owner.Code}/definition", UriKind.Relative),
            new
            {
                fields = new object[]
                {
                    Field(nameId, "NAME", "String", 1, isKey: true),
                    new
                    {
                        id = linkId, code = "LINK", nameL10n = Name("LINK"), dataType = "Lookup", ordinal = 2, isRequired = false,
                        isKey = false, lookupRegistryDefId = (int?)target, unitId = (int?)null,
                    },
                },
                rules,
                reason = "another target",
            });
        var body = await saved.Content.ReadAsStringAsync();
        Assert.True(saved.StatusCode == expected, $"{(int)saved.StatusCode} instead of {(int)expected}: {body}\n{app.ErrorsText}");
        return body;
    }

    /// <summary>A published template version whose formula reads LINK.CAP of the owner; no document uses the template.</summary>
    private async Task SeedReaderAsync(Registry owner, bool replaced)
    {
        var tag = owner.Tag;
        var now = new DateTime(2026, 1, 10, 9, 0, 0, DateTimeKind.Utc);
        await using var db = new EcrDbContext(Options());
        var template = new Template(EcrCode.Create($"RR{tag}"), En("Template"), 1, now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var reading = new TemplateVersion(template.Id, "1.0.0.0", 1, now);
        db.TemplateVersions.Add(reading);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(reading.Id, EcrCode.Create($"S{tag}"), En("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"T{tag}"), En("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var total = new ColumnDef(table.Id, EcrCode.Create("Total"), En("Total"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(total);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(
            table.Id, FormulaScope.Column, $"REGFIELD(REGFIND('{owner.Code}', 'x'), 'LINK.CAP')", ExpressionDialect.Template);
        formula.AssignColumn(total.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, owner.Id, "LINK.CAP"));
        await db.SaveChangesAsync();
        await PublishedAsync(db, reading.Id, now);
        if (replaced)
        {
            var newer = new TemplateVersion(template.Id, "2.0.0.0", 1, now);
            db.TemplateVersions.Add(newer);
            await db.SaveChangesAsync();
            await PublishedAsync(db, newer.Id, now.AddDays(1));
        }
    }

    private static Task<int> PublishedAsync(EcrDbContext db, int versionId, DateTime at)
        => db.TemplateVersions.Where(v => v.Id == versionId).ExecuteUpdateAsync(s => s
            .SetProperty(v => v.Status, TemplateVersionStatus.Published)
            .SetProperty(v => v.PublishedAt, (DateTime?)at)
            .SetProperty(v => v.PublishedByUserId, (int?)1));

    private static LocalizedText En(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
