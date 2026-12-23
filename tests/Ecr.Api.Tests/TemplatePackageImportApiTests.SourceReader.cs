// tests/Ecr.Api.Tests/TemplatePackageImportApiTests.SourceReader.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-source-doc-reader-generic: the two source reader settings (zero-month rule of a table, short formula target of a row) in a
/// package. A package exported before they existed imports with the former shape rules; an explicit "off" stays off.
/// </summary>
public sealed partial class TemplatePackageImportApiTests
{
    private const string SourceTable = "SRC_A";
    private const string CalculatedKey = "F_Total";

    /// <remarks>Mutation: import the fields as they are (no fill in the draft writer) - red: rule off, no target.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Package_exported_before_the_fields_imports_with_the_former_rules()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddSourceTableAsync(seeded.VersionId, zeroMonthRule: true, target: "Total").ConfigureAwait(true);
        await PublishAsync(seeded.VersionId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        Assert.Empty(await FormerRuleWarningsAsync(client, package).ConfigureAwait(true));
        package = WithoutReaderFields(package);

        // The plan says which tables get the former rules (a hand-written package may not want them).
        Assert.Equal(SourceTable, Assert.Single(await FormerRuleWarningsAsync(client, package).ConfigureAwait(true)));
        var created = await ApplyAsync(client, package).ConfigureAwait(true);

        var before = await SourceTableAsync(seeded.VersionId).ConfigureAwait(true);
        var after = await SourceTableAsync(created.GetProperty("templateVersionId").GetInt32()).ConfigureAwait(true);
        Assert.True(after.ZeroInputMonthGivesZeroResults);
        var targets = Targets(after);
        Assert.Equal(CalculatedKey, targets["Total"]);
        Assert.Equal(Targets(before), targets);
        Assert.Null(after.Rows.Single(r => r.RowKeyValue == "In_Gas").CalculationTarget); // an input row has no target
    }

    /// <summary>The plan compares with the same rules filled in: a draft that already holds them is not imported again.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Package_exported_before_the_fields_is_unchanged_against_its_own_draft()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddSourceTableAsync(seeded.VersionId, zeroMonthRule: true, target: "Total").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = WithoutReaderFields(await ExportAsync(client, seeded.VersionId).ConfigureAwait(true));

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);

        Assert.Equal("unchanged", plan.GetProperty("outcome").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Package_with_the_rule_explicitly_off_stays_off()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddSourceTableAsync(seeded.VersionId, zeroMonthRule: false, target: null).ConfigureAwait(true);
        await PublishAsync(seeded.VersionId).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);

        Assert.False(TableNode(package)["zeroInputMonthGivesZeroResults"]?.GetValue<bool>() ?? true, "The export must write the value.");
        var created = await ApplyAsync(client, package).ConfigureAwait(true);

        var after = await SourceTableAsync(created.GetProperty("templateVersionId").GetInt32()).ConfigureAwait(true);
        Assert.False(after.ZeroInputMonthGivesZeroResults);
        Assert.Equal([CalculatedKey], Targets(after).Keys);
    }

    /// <remarks>Mutation: do not check the target in <c>TemplatePackageGraph</c> - red (500 on apply, no blocker here).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Too_long_target_in_a_package_is_a_blocker()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddSourceTableAsync(seeded.VersionId, zeroMonthRule: true, target: "Total").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        TableNode(package)["rows"]!.AsArray().Single(r => r!["rowKey"]!.GetValue<string>() == CalculatedKey)!["calculationTarget"]
            = new string('x', RowDef.MaxCalculationTargetLength + 1);

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);

        Assert.Contains(plan.GetProperty("blockers").EnumerateArray(), b =>
            b.GetProperty("kind").GetString() == "structureInvalid"
            && b.GetProperty("location").GetString()!.EndsWith("/" + CalculatedKey, StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Structure_shows_the_rule_and_the_target()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddSourceTableAsync(seeded.VersionId, zeroMonthRule: true, target: "Total").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);

        var id = seeded.VersionId.ToString(CultureInfo.InvariantCulture);
        var structure = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/template-versions/{id}/structure", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);

        var table = structure.GetProperty("sheets").EnumerateArray().SelectMany(s => s.GetProperty("tables").EnumerateArray())
            .Single(t => t.GetProperty("code").GetString() == SourceTable);
        Assert.True(table.TryGetProperty("zeroInputMonthGivesZeroResults", out var rule) && rule.GetBoolean());
        var row = table.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == CalculatedKey);
        Assert.True(row.TryGetProperty("calculationTarget", out var target));
        Assert.Equal("Total", target.GetString());
    }

    /// <summary>Tables named by the plan warning about the former rules.</summary>
    private static async Task<List<string?>> FormerRuleWarningsAsync(HttpClient client, JsonNode package)
    {
        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(false), HttpStatusCode.OK)
            .ConfigureAwait(false);
        return
        [
            .. plan.GetProperty("warnings").EnumerateArray()
                .Where(w => w.GetProperty("messageKey").GetString() == "templatePackage.msg.formerReaderRules")
                .Select(w => w.GetProperty("params").GetProperty("tables").GetString()),
        ];
    }

    private static Dictionary<string, string> Targets(TableDef table)
        => MonthColumnCalculatedRows.Targets(MonthColumnCalculatedRows.TargetsOf(table).Select(r => (r.Key, r.Value)));

    private static JsonNode TableNode(JsonNode package)
        => package["templateVersion"]!["sheets"]!.AsArray().SelectMany(s => s!["tables"]!.AsArray())
            .Single(t => t!["code"]!.GetValue<string>() == SourceTable)!;

    /// <summary>The package as a build without the two fields wrote it.</summary>
    private static JsonNode WithoutReaderFields(JsonNode package)
    {
        foreach (var table in package["templateVersion"]!["sheets"]!.AsArray().SelectMany(s => s!["tables"]!.AsArray()))
        {
            table!.AsObject().Remove("zeroInputMonthGivesZeroResults");
            foreach (var row in table["rows"]!.AsArray())
            {
                row!.AsObject().Remove("calculationTarget");
            }
        }

        return package;
    }

    private async Task AddSourceTableAsync(int versionId, bool zeroMonthRule, string? target)
    {
        await using var db = Context();
        var sheetId = await db.SheetDefs.Where(s => s.TemplateVersionId == versionId).Select(s => s.Id).SingleAsync().ConfigureAwait(false);
        var table = new TableDef(
            sheetId, EcrCode.Create(SourceTable), Name("Source"), 2, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        table.SetZeroInputMonthGivesZeroResults(zeroMonthRule);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var month = new ColumnDef(table.Id, EcrCode.Create("M01"), Name("M01"), 1, CellDataType.Decimal);
        month.SetMonth(true, 1);
        db.ColumnDefs.Add(month);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("In_Gas"), 1, Name("Gas"), RowKind.Item));
        var calculated = new RowDef(table.Id, RowKey.Create(CalculatedKey), 2, Name("Total"), RowKind.Item);
        calculated.SetCalculationRole(RowCalculationRole.Calculated);
        calculated.SetCalculationTarget(target);
        db.RowDefs.Add(calculated);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task PublishAsync(int versionId)
    {
        await using var db = Context();
        (await db.TemplateVersions.SingleAsync(v => v.Id == versionId).ConfigureAwait(false)).Publish(1, Now);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<TableDef> SourceTableAsync(int versionId)
    {
        await using var db = Context();
        return await db.TableDefs.AsNoTracking().Include(t => t.Rows)
            .Where(t => t.Code == SourceTable && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == versionId))
            .SingleAsync().ConfigureAwait(false);
    }
}
