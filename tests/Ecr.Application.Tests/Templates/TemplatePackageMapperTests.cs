// tests/Ecr.Application.Tests/Templates/TemplatePackageMapperTests.cs
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Templates.Package;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// Пакет шаблону <c>ecr-template-package</c> v1 (<see cref="TemplatePackageMapper"/>): усі внутрішні й зовнішні посилання —
/// кодами, жодного Id бази; видалене не вивантажується; залежності — з описом і записами.
/// </summary>
/// <remarks>
/// ⚠ Усі Id графа — семизначні числа з префіксом <c>91…99</c>, яких більше ніде немає: поява будь-якого з них у тексті
/// пакета — витік Id (<see cref="У_тексті_пакета_немає_жодного_Id_бази"/>).
/// Мутаційні докази (локально): у мапері віддати <c>c.CascadeFromColumnId</c> числом замість коду — червоний тест на
/// витік; прибрати фільтр <c>!f.IsDeleted</c> у формулах — червоний <see cref="Видалене_не_вивантажується_а_обірване_посилання_названо"/>.
/// </remarks>
public sealed class TemplatePackageMapperTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    private const int StatusRegistry = 9_300_001;
    private const int PermitHeaderRegistry = 9_300_002;
    private const int GroupRegistry = 9_300_003;
    private const int UnitTonne = 9_500_001;
    private const int StyleHead = 9_600_001;
    private const int PermitTypeId = 9_700_001;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Колонки_рядки_й_формули_посилаються_кодами()
    {
        var package = Map();

        Assert.Equal("ecr-template-package", package.Format);
        Assert.Equal(1, package.Version);
        Assert.Equal("TPL_PKG", package.Template.Code);
        Assert.Equal("ECR,Land", string.Join(",", package.Template.Tags));
        Assert.Equal(3, package.Template.MaxDocumentsPerProject);

        var table = package.TemplateVersion.Sheets.Single().Tables.Single(t => t.Code == "T1");
        Assert.Equal("HEAD", table.HeaderStyle);

        var status = table.Columns.Single(c => c.Code == "STATUS");
        Assert.Equal("STATUSES", status.LookupRegistry);
        Assert.Equal("level=L1", status.LookupFilter);

        var city = table.Columns.Single(c => c.Code == "CITY");
        Assert.Equal(new TemplatePackageColumnRefDto("S1", "T1", "STATUS"), city.CascadeFrom);

        var qty = table.Columns.Single(c => c.Code == "QTY");
        Assert.Equal("t", qty.Unit);
        Assert.Equal("HEAD", qty.Style);
        Assert.Equal("G2", qty.HeaderGroup);
        Assert.Equal((byte)18, qty.Precision);
        Assert.Equal((byte)4, qty.Scale);
        Assert.Equal("G1", table.HeaderGroups.Single(g => g.Code == "G2").Parent);
        Assert.Null(table.HeaderGroups.Single(g => g.Code == "G1").Parent);

        var r2 = table.Rows.Single(r => r.RowKey == "R2");
        Assert.Equal("R1", r2.ParentRowKey);
        Assert.Equal("HEAD", r2.Style);
        Assert.Equal("t", r2.Unit);
        Assert.Equal("ACT", table.Rows.Single(r => r.RowKey == "R1").CellDefaults!["STATUS"]);

        Assert.Contains(table.Formulas, f => f is { Scope: FormulaScope.Column, Column: "QTY", RowKey: null });
        Assert.Contains(table.Formulas, f => f is { Scope: FormulaScope.Row, Column: null, RowKey: "R2" });
        Assert.Equal("QTY", table.ValidationRules.Single().Column);
        Assert.Equal(new TemplatePackageMonthInputAliasDto("QTY_JAN", 1, "QTY"), table.MonthInputAliases.Single());

        var relation = package.TemplateVersion.Relations.Single();
        Assert.Equal(new TemplatePackageTableRefDto("S1", "T1"), relation.Source);
        Assert.Equal(new TemplatePackageTableRefDto("S1", "T2"), relation.Target);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Правило_рядків_що_не_рахуються_несе_пари_довідник_і_запис()
    {
        var exclusion = Map().TemplateVersion.Sheets.Single().Tables.Single(t => t.Code == "T1").RowExclusion;

        Assert.NotNull(exclusion);
        Assert.Equal("STATUS", exclusion.StatusColumn);
        Assert.Equal(
            new[] { new TemplatePackageEntryRefDto("STATUSES", "ACT"), new TemplatePackageEntryRefDto("STATUSES", "OLD") },
            exclusion.CountedEntries);
        Assert.True(exclusion.StatusRequired);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Залежності_довідники_з_записами_дозволи_без_записів_одиниці_й_методології_посиланнями()
    {
        var dependencies = Map().Dependencies;

        Assert.Equal(new[] { new TemplatePackageUnitRefDto("t", Text("t")) }, dependencies.Units, new UnitComparer());
        Assert.Equal("M1,M2", string.Join(",", dependencies.Methodologies.Select(m => m.Code)));

        var statuses = dependencies.Registries.Single(r => r.Code == "STATUSES");
        Assert.Null(statuses.EntriesOmitted);
        Assert.Equal("L1", statuses.Levels.Single().Code);
        Assert.Equal("COLOR", string.Join(",", statuses.Keys.Single().Fields));
        Assert.Equal("STATUSES", statuses.Fields.Single(f => f.Code == "PARENTREF").RefRegistry);
        var rule = Assert.Single(statuses.Rules!);
        Assert.Equal(("R1", RegistryRuleKind.Expression, "1 = 1"), (rule.Code, rule.RuleKind, rule.Expression));
        Assert.Equal("t", statuses.Fields.Single(f => f.Code == "RATE").Unit);

        Assert.Equal("ACT,IDLE", string.Join(",", statuses.Entries.Select(e => e.Code)));
        var idle = statuses.Entries.Single(e => e.Code == "IDLE");
        Assert.Equal("ACT", idle.Parent);
        Assert.Equal("L1", idle.Level);
        Assert.Equal(new TemplatePackageEntryRefDto("STATUSES", "ACT"), idle.Values.Single(v => v.Field == "PARENTREF").Ref);
        var rate = idle.Values.Single(v => v.Field == "RATE");
        Assert.Equal("2.50", rate.Numeric);
        Assert.Equal("t", rate.Unit);

        // ⛔ Рішення 12: реєстр типу дозволу — опис без записів (записи там — самі дозволи).
        var header = dependencies.Registries.Single(r => r.Code == "PTHDR");
        Assert.Equal(TemplatePackageMapper.PermitDataOmitted, header.EntriesOmitted);
        Assert.Empty(header.Entries);
        Assert.Equal("NUM", header.Fields.Single().Code);

        var permit = dependencies.PermitTypes.Single();
        Assert.Equal("PT1", permit.Code);
        Assert.Equal("PTHDR", permit.HeaderRegistry);
        Assert.Equal(new TemplatePackagePermitTableDto("TBL", Text("TBL"), 1, "PTHDR"), permit.Tables.Single(), new PermitTableComparer());
        Assert.Equal(("PTHDR", "NUM"), (permit.Fields.Single().Registry, permit.Fields.Single().Field));

        var group = dependencies.PermitGroups.Single();
        Assert.Equal("PRMG_GRP", group.Registry);
        Assert.Equal("PT1", group.Members.Single().PermitType);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Видалене_не_вивантажується_а_обірване_посилання_названо()
    {
        var package = Map();
        var table = package.TemplateVersion.Sheets.Single().Tables.Single(t => t.Code == "T1");

        Assert.DoesNotContain(table.Columns, c => c.Code == "DEL");
        Assert.DoesNotContain(table.Rows, r => r.RowKey == "RDEL");
        Assert.Equal(2, table.Formulas.Count);
        Assert.Contains(package.Warnings, w => w.Contains("формула", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void У_тексті_пакета_немає_жодного_Id_бази()
    {
        var json = JsonSerializer.Serialize(Map(), ExportTemplatePackageHandler.SerializerOptions);

        // Жодне з семизначних Id графа (91xxxxx…99xxxxx) не просочилося — ні числом, ні рядком.
        Assert.DoesNotMatch(new Regex(@"9[1-9]\d{5}", RegexOptions.None, TimeSpan.FromSeconds(1)), json);

        // І жодна властивість на кшталт «…Id» з числом.
        using var document = JsonDocument.Parse(json);
        var leaks = new List<string>();
        Walk(document.RootElement, "$", leaks);
        Assert.True(leaks.Count == 0, string.Join(Environment.NewLine, leaks));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Той_самий_граф_дає_той_самий_текст()
    {
        var first = JsonSerializer.Serialize(Map(), ExportTemplatePackageHandler.SerializerOptions);
        var second = JsonSerializer.Serialize(Map(), ExportTemplatePackageHandler.SerializerOptions);

        Assert.Equal(first, second);
    }

    private static void Walk(JsonElement element, string path, List<string> leaks)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Number
                        && (property.Name.EndsWith("Id", StringComparison.Ordinal)
                            || string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase)))
                    {
                        leaks.Add($"{path}.{property.Name}");
                    }

                    Walk(property.Value, $"{path}.{property.Name}", leaks);
                }

                break;

            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, $"{path}[{i++}]", leaks);
                }

                break;
        }
    }

    // ── Граф ───────────────────────────────────────────────────────────────────────

    private static TemplatePackageDto Map() => TemplatePackageMapper.Map(Source(), Now, "1.2.3");

    internal static TemplatePackageSource Source()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 9_200_001, NextId = 9_100_001 };
        var sheet = builder.Sheet("S1");
        var t1 = builder.Table(sheet, "T1");
        var t2 = builder.Table(sheet, "T2");

        var status = builder.Column(t1, "STATUS", CellDataType.Lookup);
        status.SetLookup(StatusRegistry, "level=L1");
        var city = builder.Column(t1, "CITY", CellDataType.Lookup);
        city.SetLookup(StatusRegistry);
        Set(city, nameof(ColumnDef.CascadeFromColumnId), status.Id);
        var qty = builder.Column(t1, "QTY", unitId: UnitTonne);
        qty.SetNumericFormat(18, 4);
        qty.SetPresentation(null, "0.00", StyleHead);
        var deleted = builder.Column(t1, "DEL");
        TemplateBuilder.Delete(deleted);
        builder.Column(t2, "X");

        var g1 = new ColumnHeaderGroupDef(t1.Id, EcrCode.Create("G1"), Text("G1"), 1);
        SetId(g1, 9_100_901);
        var g2 = new ColumnHeaderGroupDef(t1.Id, EcrCode.Create("G2"), Text("G2"), 1, g1.Id);
        SetId(g2, 9_100_902);
        t1.AddHeaderGroup(g1);
        t1.AddHeaderGroup(g2);
        qty.SetHeaderGroup(g2.Id);
        Set(t1, nameof(TableDef.HeaderStyleId), (int?)StyleHead);

        var r1 = builder.Row(t1, "R1");
        r1.SetCellDefaults(new Dictionary<string, string> { ["STATUS"] = "ACT" });
        var r2 = builder.Row(t1, "R2");
        r2.SetParent(r1.Id);
        r2.SetStyle(StyleHead);
        r2.SetUnit(UnitTonne);
        var rowDeleted = builder.Row(t1, "RDEL");
        TemplateBuilder.Delete(rowDeleted);

        builder.Formula(t1, "1 + 1", FormulaScope.Column, column: qty);
        builder.Formula(t1, "2 + 2", FormulaScope.Row, row: r2);
        builder.Formula(t1, "3 + 3", FormulaScope.Column, column: deleted);

        var rule = new ValidationRule(
            t1.Id, EcrCode.Create("V1"), ValidationSeverity.Error, 1, "[QTY] >= 0", Text("neg"), qty.Id);
        SetId(rule, 9_100_801);
        t1.AddValidationRule(rule);

        t1.SetRowExclusion(new TableRowExclusion("STATUS", [9_400_001, 9_400_003], StatusRequired: true));

        var version = builder.Version(templateId: 9_200_101);
        var template = new Template(EcrCode.Create("TPL_PKG"), Text("Template"), 1, Now);
        SetId(template, 9_200_101);
        Set(template, nameof(Template.TagsJson), "[\"ECR\",\"Land\"]");
        Set(template, nameof(Template.MaxDocumentsPerProject), (int?)3);

        var style = new StyleDef(version.Id, EcrCode.Create("HEAD"));
        SetId(style, StyleHead);
        style.SetAppearance("Arial", 10.5m, true, false, null, null, null, null, null, false, null);

        var relation = new TableRelationDef(EcrCode.Create("REL1"), t1.Id, t2.Id, TableRelationKind.Check, "{}");
        SetId(relation, 9_100_701);

        var alias = new MonthInputAlias(t1.Id, "QTY_JAN", 1, qty.Id);
        SetId(alias, 9_100_601);

        return new TemplatePackageSource(
            template,
            version,
            [style],
            [],
            [new SheetGroupRule(version.Id, "GRP", 0, null)],
            [relation],
            [alias],
            ["M2", "M1", "M1"],
            new Dictionary<int, TemplatePackageUnitSource> { [UnitTonne] = new("t", Text("t")) },
            [StatusRegistrySource(), PermitHeaderSource(), GroupRegistrySource()],
            new Dictionary<long, TemplatePackageEntryKey> { [9_400_003] = new("STATUSES", "OLD") },
            [PermitSource()],
            [Group()]);
    }

    private static TemplatePackageRegistrySource StatusRegistrySource()
    {
        var registry = new RegistryDef(EcrCode.Create("STATUSES"), Text("Statuses"), isTemporal: false);
        SetId(registry, StatusRegistry);

        var level = new RegistryLevelDef(StatusRegistry, 1, EcrCode.Create("L1"), Text("L1"), isOptional: false);
        SetId(level, 9_300_101);

        var color = new RegistryFieldDef(StatusRegistry, EcrCode.Create("COLOR"), Text("Color"), CellDataType.String, 1);
        SetId(color, 9_300_201);
        Set(color, nameof(RegistryFieldDef.IsRequired), true);
        var parentRef = new RegistryFieldDef(StatusRegistry, EcrCode.Create("PARENTREF"), Text("Ref"), CellDataType.Lookup, 2);
        SetId(parentRef, 9_300_202);
        Set(parentRef, nameof(RegistryFieldDef.RefRegistryDefId), (int?)StatusRegistry);
        var rate = new RegistryFieldDef(StatusRegistry, EcrCode.Create("RATE"), Text("Rate"), CellDataType.Decimal, 3);
        SetId(rate, 9_300_203);
        Set(rate, nameof(RegistryFieldDef.UnitId), (int?)UnitTonne);

        var key = new RegistryKeyDef(StatusRegistry, EcrCode.Create("K1"), Text("K1"), [color], true, false, 1, Now);
        SetId(key, 9_300_301);
        var keyField = key.Fields.Single();
        Set(keyField, nameof(RegistryKeyField.RegistryKeyDefId), key.Id);

        var act = new RegistryEntry(StatusRegistry, EcrCode.Create("ACT"), Text("Active"));
        SetLongId(act, 9_400_001);
        act.SetOrdinal(1);
        var idle = new RegistryEntry(StatusRegistry, EcrCode.Create("IDLE"), Text("Idle"));
        SetLongId(idle, 9_400_002);
        idle.SetOrdinal(2);
        idle.SetParent(act.Id);
        idle.SetLevel(level.Id);

        var colorValue = new RegistryValue(act.Id, color.Id);
        colorValue.Set(CellDataType.String, "green", null);
        var refValue = new RegistryValue(idle.Id, parentRef.Id);
        Set(refValue, nameof(RegistryValue.ValueRefEntryId), (long?)act.Id);
        var rateValue = new RegistryValue(idle.Id, rate.Id);
        rateValue.Set(CellDataType.Decimal, 2.50m, UnitTonne);

        var rule = new RegistryRuleDef(StatusRegistry, EcrCode.Create("R1"), RegistryRuleKind.Expression, "1 = 1", ValidationSeverity.Warning, Text("rule"));
        SetId(rule, 9_300_401);

        return new TemplatePackageRegistrySource(
            registry, [color, parentRef, rate], [level], [key], [keyField], [act, idle],
            [colorValue, refValue, rateValue], EntriesOmitted: false, [rule]);
    }

    private static TemplatePackageRegistrySource PermitHeaderSource()
    {
        var registry = new RegistryDef(EcrCode.Create("PTHDR"), Text("Header"), isTemporal: false);
        SetId(registry, PermitHeaderRegistry);
        var field = new RegistryFieldDef(PermitHeaderRegistry, EcrCode.Create("NUM"), Text("No"), CellDataType.String, 1);
        SetId(field, 9_300_204);

        return new TemplatePackageRegistrySource(registry, [field], [], [], [], [], [], EntriesOmitted: true);
    }

    private static TemplatePackageRegistrySource GroupRegistrySource()
    {
        var registry = new RegistryDef(EcrCode.Create("PRMG_GRP"), Text("Group"), isTemporal: false);
        SetId(registry, GroupRegistry);
        return new TemplatePackageRegistrySource(registry, [], [], [], [], [], [], EntriesOmitted: true);
    }

    private static TemplatePackagePermitTypeSource PermitSource()
    {
        var type = new PermitTypeDef(EcrCode.Create("PT1"), Text("Permit"), PermitCategory.Air, PermitHeaderRegistry);
        SetId(type, PermitTypeId);
        var table = new PermitTypeTable(PermitTypeId, EcrCode.Create("TBL"), Text("TBL"), 1, PermitHeaderRegistry);
        SetId(table, 9_700_101);
        var meta = new PermitFieldMeta(9_300_204, PermitTypeId, null, null, null, null, null, null);

        return new TemplatePackagePermitTypeSource(type, [table], [meta]);
    }

    private static PermitGroup Group()
    {
        var group = new PermitGroup(EcrCode.Create("GRP"), Text("Group"), Text("Group of permits"), GroupRegistry, 1, Now);
        SetId(group, 9_700_201);
        group.ReplaceMembers([PermitTypeId], 1, Now);
        return group;
    }

    internal static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static void SetId(Entity<int> entity, int id)
        => typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(entity, id);

    private static void SetLongId(Entity<long> entity, long id)
        => typeof(Entity<long>).GetProperty(nameof(Entity<long>.Id))!.SetValue(entity, id);

    private static void Set(object target, string name, object? value)
        => target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!.SetValue(target, value);

    private sealed class UnitComparer : IEqualityComparer<TemplatePackageUnitRefDto>
    {
        public bool Equals(TemplatePackageUnitRefDto? x, TemplatePackageUnitRefDto? y) => x?.Code == y?.Code;

        public int GetHashCode(TemplatePackageUnitRefDto obj) => obj.Code.GetHashCode(StringComparison.Ordinal);
    }

    private sealed class PermitTableComparer : IEqualityComparer<TemplatePackagePermitTableDto>
    {
        public bool Equals(TemplatePackagePermitTableDto? x, TemplatePackagePermitTableDto? y)
            => x?.Code == y?.Code && x?.Ordinal == y?.Ordinal && x?.Registry == y?.Registry;

        public int GetHashCode(TemplatePackagePermitTableDto obj) => obj.Code.GetHashCode(StringComparison.Ordinal);
    }
}
