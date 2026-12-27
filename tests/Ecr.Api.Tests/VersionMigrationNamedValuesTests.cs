using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// J01: the preview of a move names the unit and the registry a person knows, in the language of the request; an internal id says nothing.
/// </summary>
/// <remarks>Mutation: give the items of the plan to the report as they are in <c>MigrateDocumentVersionHandler</c> - red with the ids.</remarks>
[Collection("SqlServer")]
public sealed class VersionMigrationNamedValuesTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData("en", "% vol", "kg/m³", "Old list", "New list")]
    [InlineData("ru", "% об.", "кг/м3", "Старый список", "Новый список")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_preview_says_the_symbol_of_a_unit_and_the_name_of_a_registry(
        string language, string unitBefore, string unitAfter, string before, string after)
    {
        // A published version doesn't let its columns change: the target is published after the unit is set.
        var s = await new DocumentVersionMigrationTests(sql)
            .ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var percent = await db.Units.Where(u => u.Code == "pct_vol").Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var density = await db.Units.Where(u => u.Code == "kg_per_m3").Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            (await db.ColumnDefs.SingleAsync(c => c.Id == s.Doc.ColumnDefIds[1]).ConfigureAwait(true)).SetUnit(percent);
            (await db.ColumnDefs.SingleAsync(c => c.Id == s.TargetColumns["C2"]).ConfigureAwait(true)).SetUnit(density);

            var old = new RegistryDef(EcrCode.Create($"OLD_{Guid.NewGuid():N}"[..20]), Name("Old list", "Старый список"), isTemporal: false);
            var next = new RegistryDef(EcrCode.Create($"NEW_{Guid.NewGuid():N}"[..20]), Name("New list", "Новый список"), isTemporal: false);
            db.RegistryDefs.AddRange(old, next);
            await db.SaveChangesAsync().ConfigureAwait(true);

            Header(s.Doc.TemplateVersionId, old.Id);
            Header(s.TargetVersionId, next.Id);
            await db.SaveChangesAsync().ConfigureAwait(true);

            await PublishAsync(db, s.TargetVersionId).ConfigureAwait(true);

            void Header(int versionId, int registryId)
            {
                var field = new HeaderFieldDef(versionId, EcrCode.Create($"PLACE_{s.Tag}"), Name("Place", "Место"), 0, CellDataType.Lookup);
                field.SetLookup(registryId);
                db.HeaderFieldDefs.Add(field);
            }
        }

        using var report = await PreviewAsync(s, language).ConfigureAwait(true);
        Assert.Equal((unitBefore, unitAfter), Change("UnitId"));
        Assert.Equal((before, after), Change("LookupRegistryDefId"));

        (string? Before, string? After) Change(string field)
        {
            var item = Assert.Single(report.RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("field").GetString() == field);
            return (item.GetProperty("oldValue").GetString(), item.GetProperty("newValue").GetString());
        }
    }

    /// <summary>Changed default values of a row: the names of the columns, what each was and becomes, and an entry of a registry by its name.</summary>
    /// <remarks>Mutation: leave the defaults as they are stored - red with the JSON.</remarks>
    [Theory]
    [InlineData("en", "Status: Running → Stopped")]
    [InlineData("ru", "Состояние: Работает → Остановлен")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_preview_says_the_changed_default_values_of_a_row_column_by_column(string language, string expected)
    {
        var s = await new DocumentVersionMigrationTests(sql)
            .ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var registry = new RegistryDef(EcrCode.Create($"STA_{Guid.NewGuid():N}"[..20]), Name("States", "Состояния"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.RegistryEntries.AddRange(
                new RegistryEntry(registry.Id, EcrCode.Create("RUN"), Name("Running", "Работает")),
                new RegistryEntry(registry.Id, EcrCode.Create("STOP"), Name("Stopped", "Остановлен")));

            var status = $"STATUS_{s.Tag}";
            foreach (var (tableId, state) in new[] { (s.Doc.TableDefId, "RUN"), (s.TargetTableDefId, "STOP") })
            {
                var column = new ColumnDef(tableId, EcrCode.Create(status), Name("Status", "Состояние"), 9, CellDataType.Lookup);
                column.SetLookup(registry.Id);
                db.ColumnDefs.Add(column);
                (await db.RowDefs.Where(r => r.TableDefId == tableId).OrderBy(r => r.Ordinal).FirstAsync().ConfigureAwait(true))
                    .SetCellDefaults(new Dictionary<string, string> { [status] = state });
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            await PublishAsync(db, s.TargetVersionId).ConfigureAwait(true);
        }

        using var report = await PreviewAsync(s, language).ConfigureAwait(true);
        var item = Assert.Single(report.RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "DefaultValue");
        Assert.Equal(("RowDefaults", null, expected), (
            item.GetProperty("field").GetString(), item.GetProperty("oldValue").GetString(), item.GetProperty("newValue").GetString()));
    }

    /// <summary>The default of a column, changed or added: an entry of a registry by its name, a unit, which is stored as its id, by its symbol.</summary>
    /// <remarks>Mutation: resolve the defaults of rows only - red with the code and the id.</remarks>
    [Theory]
    [InlineData("en", "Running", "Stopped", "% vol", "kg/m³")]
    [InlineData("ru", "Работает", "Остановлен", "% об.", "кг/м3")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_preview_says_the_default_value_of_a_column_for_a_person(
        string language, string running, string stopped, string unitBefore, string unitAfter)
    {
        var s = await ArrangeListsAsync(rowDefaults: false).ConfigureAwait(true);

        using var report = await PreviewAsync(s.Scenario, language).ConfigureAwait(true);

        Assert.Equal((running, stopped), Default(report, "STATUS_" + s.Scenario.Tag));
        Assert.Equal((null, stopped), Default(report, "MORE_" + s.Scenario.Tag));
        Assert.Equal((null, stopped), Default(report, "NEWT_" + s.Scenario.Tag));
        Assert.Equal((unitBefore, unitAfter), Default(report, "MEASURE_" + s.Scenario.Tag));
    }

    /// <summary>A registry the reader is denied: neither its name nor those of its entries, and no code or id in their place.</summary>
    /// <remarks>Mutation: give <c>_ => false</c> for the denial in <c>MigrateDocumentVersionHandler</c> - red with the names.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_preview_tells_nothing_of_a_registry_the_reader_is_denied()
    {
        var s = await ArrangeListsAsync(rowDefaults: true).ConfigureAwait(true);
        await DenyAsync(sql, s.RegistryId, s.Scenario.UserId).ConfigureAwait(true);

        using var report = await PreviewAsync(s.Scenario, "en").ConfigureAwait(true);

        var body = report.RootElement.GetRawText();
        Assert.All(
            new[] { "Secret states", s.RegistryCode, "Running", "Stopped", "RUN_CODE", "STOP_CODE" },
            told => Assert.DoesNotContain(told, body, StringComparison.Ordinal));
        var items = report.RootElement.GetProperty("items").EnumerateArray().ToList();
        var registry = Assert.Single(items, i => i.GetProperty("field").GetString() == "LookupRegistryDefId");
        Assert.Equal(("{noAccess}", "Open list"), (registry.GetProperty("oldValue").GetString(), registry.GetProperty("newValue").GetString()));
        var row = Assert.Single(items, i => i.GetProperty("field").GetString() == "RowDefaults");
        Assert.Equal("Status: {noAccess} → {noAccess}", row.GetProperty("newValue").GetString());
        Assert.Equal(("{noAccess}", "{noAccess}"), Default(report, "STATUS_" + s.Scenario.Tag));
        Assert.Equal((null, "{noAccess}"), Default(report, "MORE_" + s.Scenario.Tag));
        Assert.Equal((null, "{noAccess}"), Default(report, "NEWT_" + s.Scenario.Tag));
    }

    /// <summary>
    /// A list column and a unit column with another default in the target, and a list column and a table with one that are new there. The header field takes its values from
    /// the same registry in the source and from an open one in the target.
    /// </summary>
    private async Task<(DocumentVersionMigrationTests.Scenario Scenario, int RegistryId, string RegistryCode)> ArrangeListsAsync(bool rowDefaults)
    {
        var s = await new DocumentVersionMigrationTests(sql)
            .ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var percent = await db.Units.Where(u => u.Code == "pct_vol").Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var density = await db.Units.Where(u => u.Code == "kg_per_m3").Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var states = new RegistryDef(EcrCode.Create($"SEC_{Guid.NewGuid():N}"[..20]), Name("Secret states", "Скрытые состояния"), isTemporal: false);
        var open = new RegistryDef(EcrCode.Create($"OPN_{Guid.NewGuid():N}"[..20]), Name("Open list", "Открытый список"), isTemporal: false);
        db.RegistryDefs.AddRange(states, open);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RegistryEntries.AddRange(
            new RegistryEntry(states.Id, EcrCode.Create("RUN_CODE"), Name("Running", "Работает")),
            new RegistryEntry(states.Id, EcrCode.Create("STOP_CODE"), Name("Stopped", "Остановлен")));

        foreach (var (tableId, versionId, fieldRegistry, state, unit) in new[]
                 {
                     (s.Doc.TableDefId, s.Doc.TemplateVersionId, states.Id, "RUN_CODE", percent),
                     (s.TargetTableDefId, s.TargetVersionId, open.Id, "STOP_CODE", density),
                 })
        {
            Column(tableId, "STATUS", Name("Status", "Состояние"), 9, CellDataType.Lookup, state);
            Column(tableId, "MEASURE", Name("Measure", "Единица"), 10, CellDataType.Unit, unit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var field = new HeaderFieldDef(versionId, EcrCode.Create($"PLACE_{s.Tag}"), Name("Place", "Место"), 0, CellDataType.Lookup);
            field.SetLookup(fieldRegistry);
            db.HeaderFieldDefs.Add(field);
            if (rowDefaults)
            {
                (await db.RowDefs.Where(r => r.TableDefId == tableId).OrderBy(r => r.Ordinal).FirstAsync().ConfigureAwait(false))
                    .SetCellDefaults(new Dictionary<string, string> { [$"STATUS_{s.Tag}"] = state });
            }
        }

        Column(s.TargetTableDefId, "MORE", Name("More", "Ещё"), 11, CellDataType.Lookup, "STOP_CODE");
        var table = new TableDef(
            s.TargetSheetDefId, EcrCode.Create($"NEWT_{s.Tag}"), Name("New table", "Новая таблица"), 9, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        Column(table.Id, "KIND", Name("Kind", "Вид"), 1, CellDataType.Lookup, "STOP_CODE");
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("N1"), 1, Name("First", "Первая"), RowKind.Item));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await PublishAsync(db, s.TargetVersionId).ConfigureAwait(false);
        return (s, states.Id, states.Code);

        void Column(int tableId, string code, LocalizedText header, int ordinal, CellDataType type, string value)
        {
            var column = new ColumnDef(tableId, EcrCode.Create($"{code}_{s.Tag}"), header, ordinal, type);
            if (type == CellDataType.Lookup)
            {
                column.SetLookup(states.Id);
            }

            column.SetPresentation(value, displayFormat: null, styleId: null);
            db.ColumnDefs.Add(column);
        }
    }

    /// <summary>Gives the user one more role, which denies the registry.</summary>
    internal static async Task DenyAsync(SqlServerFixture sql, int registryId, int userId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = new Role(EcrCode.Create($"D{Guid.NewGuid():N}"[..12]), Name("Limits", "Ограничения"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, registryId, GrantLevel.Read, isDeny: true));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static (string? Before, string? After) Default(JsonDocument report, string column)
    {
        var item = Assert.Single(report.RootElement.GetProperty("items").EnumerateArray(), i =>
            i.GetProperty("field").GetString() == "DefaultValue" && i.GetProperty("path").GetString()!.EndsWith("." + column, StringComparison.Ordinal));
        return (item.GetProperty("oldValue").GetString(), item.GetProperty("newValue").GetString());
    }

    private async Task<JsonDocument> PreviewAsync(DocumentVersionMigrationTests.Scenario s, string language)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(false);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        using var response = await DocumentVersionMigrationTests.PostAsync(client, s, "Safe", dryRun: true).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body} {app.ErrorsText}");
        return JsonDocument.Parse(body);
    }

    private static async Task PublishAsync(EcrDbContext db, int versionId)
    {
        (await db.TemplateVersions.SingleAsync(v => v.Id == versionId).ConfigureAwait(false))
            .Publish(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static LocalizedText Name(string en, string ru) => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
