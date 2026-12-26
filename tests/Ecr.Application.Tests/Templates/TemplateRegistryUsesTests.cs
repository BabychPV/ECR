using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// fx-registry-use-complete: the registries the formulas of a template version read, as they are recorded at its publication.
/// </summary>
/// <remarks>
/// <c>FUEL</c> refers to <c>GRP</c>; the lookup column <c>Fuel</c> and the header field <c>Permit</c> point to <c>FUEL</c> and <c>PERMIT</c>;
/// <c>Zone</c> points to <c>ZONE</c> and has a default value.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed class TemplateRegistryUsesTests
{
    /// <summary>Expected: <c>CODE</c> or <c>CODE:field path</c>.</summary>
    [Theory]
    [InlineData("[Cap] + 1", "")]
    [InlineData("REGCOUNT('GRP')", "GRP")]
    [InlineData("regcount('grp')", "GRP")]
    [InlineData("REGFIELD(REGFIND('FUEL', 1), 'GROUP.RATE')", "FUEL,FUEL:GROUP.RATE,GRP")]
    [InlineData("REGFIELD([Fuel], 'RATE')", "FUEL")]
    [InlineData("REGFIELD([Fuel], 'GROUP.RATE')", "FUEL,GRP")]
    [InlineData("RegField([Fuel], 'GROUP.RATE')", "FUEL,GRP")]
    [InlineData("REGFIELD(IF([Cap] > 0, [Fuel], REGFIND('PERMIT', 1)), 'RATE')", "FUEL,PERMIT")]
    [InlineData("REGFIELD(HDR.Permit, 'RATE')", "PERMIT")]
    [InlineData("REGSUM('FUEL', ROW.GROUP.RATE)", "FUEL,FUEL:GROUP.RATE,GRP")]
    [InlineData("[Zone]", "ZONE")]
    public void Registries_of_a_formula(string expression, string expected)
    {
        var (version, definitions) = Arrange(expression);
        var engine = new RealFormulaEngine();
        Assert.NotNull(engine.Parse(expression, ExpressionDialect.Template).Expression);
        var dependencies = PublishChecks.Dependencies(version, engine);

        var uses = TemplateRegistryUses.CanExist(version, dependencies)
            ? TemplateRegistryUses.Of(version, dependencies, engine, definitions)
            : [];

        Assert.All(uses, u => Assert.Equal((RegistryUse.TemplateFormulaSource, 501, null), (u.SourceKind, u.SourceId, u.FormulaCode)));
        var codes = definitions.ToDictionary(d => d.Id, d => d.Code);
        Assert.Equal(
            expected,
            string.Join(',', uses.Select(u => codes[u.RegistryDefId] + (u.FieldPath is { } path ? ":" + path : string.Empty))
                .Order(StringComparer.Ordinal)));
    }

    /// <summary>F164. Expected: "registry.attribute" of the finding; empty - the formula may be published.</summary>
    [Theory]
    [InlineData("REGFIELD([Fuel], 'RATE')", "")]
    [InlineData("REGFIELD([Fuel], 'group.rate')", "")]
    [InlineData("REGFIELD([Fuel], 'CAP')", "FUEL.CAP")]
    [InlineData("REGFIELD([Fuel], 'GROUP.CAP')", "GRP.CAP")]
    [InlineData("regfield(REGFIND('FUEL', 1), 'GROUP.CAP')", "GRP.CAP")]
    [InlineData("REGFIELD(HDR.Permit, 'CAP')", "PERMIT.CAP")]
    [InlineData("REGSUM('FUEL', ROW.GROUP.CAP)", "GRP.CAP")]
    [InlineData("REGFIELD([Fuel], 'CAP') + REGFIELD([Zone], 'WIDTH')", "FUEL.CAP,ZONE.WIDTH")]
    [InlineData("[Fuel] + 1", "")]
    [InlineData("REGFIELD(IF([Cap] > 0, [Fuel], REGFIND('PERMIT', 1)), 'GROUP')", "")]
    [InlineData("REGFIELD(IF([Cap] > 0, REGFIND('PERMIT', 1), [Fuel]), 'GROUP')", "")]
    [InlineData("REGFIELD(IFERROR(REGFIND('PERMIT', 1), [Fuel]), 'GROUP')", "")]
    [InlineData("REGFIELD(IFERROR([Fuel], REGFIND('PERMIT', 1)), 'CAP')", "")]
    [InlineData("REGFIELD(REGFIELD(IF([Cap] > 0, REGFIND('PERMIT', 1), [Fuel]), 'GROUP'), 'RATE')", "")]
    [InlineData("REGFIELD(IF([Cap] > 0, [Fuel], REGFIND('FUEL', 1)), 'CAP')", "FUEL.CAP")]
    [InlineData("REGFIELD(IF([Cap] > 0, REGFIELD([Fuel], 'GROUP'), REGFIND('GRP', 1)), 'CAP')", "GRP.CAP")]
    [InlineData("REGFIELD(IF([Cap] > 0, REGFIND('PERMIT', 1), [Fuel]), 'GROUP') + REGFIELD([Zone], 'CAP')", "ZONE.CAP")]
    [InlineData("IFERROR(REGFIELD([Fuel], 'CAP'), 0)", "FUEL.CAP")]
    public void Attribute_that_its_registry_does_not_have_is_found(string expression, string expected)
    {
        var (version, definitions) = Arrange(expression);

        var found = FormulaAttributeCheck.Run(version, new RealFormulaEngine(), definitions);

        Assert.Equal(expected, string.Join(',', found.Select(f => $"{f.MessageParams!["registry"]}.{f.MessageParams["field"]}")));
        Assert.All(found, f => Assert.Equal((FormulaAttributeCheck.MessageKey, "S1 / T1 / Total"), (f.MessageKey, f.MessageParams!["place"])));
    }

    /// <summary>F218: a path that goes on behind an attribute that is not a reference has nothing to read either.</summary>
    [Theory]
    [InlineData("REGFIELD([Fuel], 'RATE.CAP')", "FUEL.RATE")]
    [InlineData("REGFIELD([Fuel], 'GROUP.RATE.CAP')", "GRP.RATE")]
    [InlineData("REGSUM('FUEL', ROW.GROUP.RATE.CAP)", "GRP.RATE")]
    [InlineData("REGFIELD(IF([Cap] > 0, [Fuel], REGFIND('PERMIT', 1)), 'RATE.CAP')", "")]
    [InlineData("REGFIELD([Fuel], 'GROUP.RATE')", "")]
    public void Path_behind_an_attribute_that_is_no_reference_is_found(string expression, string expected)
    {
        var (version, definitions) = Arrange(expression);

        var found = FormulaAttributeCheck.Run(version, new RealFormulaEngine(), definitions);

        Assert.Equal(expected, string.Join(',', found.Select(f => $"{f.MessageParams!["registry"]}.{f.MessageParams["field"]}")));
        Assert.All(found, f => Assert.Equal("err.ECR-TMPL-0422.formulaAttributeNoReference", f.MessageKey));
        Assert.All(
            FormulaAttributeCheck.ToldTo(found, _ => false),
            f => Assert.Equal(
                ("err.ECR-TMPL-0422.formulaAttributeNoReferenceHidden", false),
                (f.MessageKey, f.MessageParams!.ContainsKey("registry"))));
    }

    [Fact]
    public void Path_through_a_reference_to_a_registry_that_is_switched_off_is_not_judged()
    {
        var (version, definitions) = Arrange("REGFIELD([Fuel], 'GROUP.RATE')");

        Assert.Empty(FormulaAttributeCheck.Run(version, new RealFormulaEngine(), [.. definitions.Where(d => d.Code != "GRP")]));
    }

    /// <summary>F218: the active rules of a live table are looked at too, by the code of the rule.</summary>
    [Theory]
    [InlineData(true, "S1 / T1 / R1")]
    [InlineData(false, "")]
    public void Attribute_that_a_validation_rule_reads_is_found(bool active, string expected)
    {
        var (version, definitions) = Arrange("[Cap] + 1");
        var table = version.Sheets[0].Tables[0];
        var rule = new ValidationRule(
            table.Id, EcrCode.Create("R1"), ValidationSeverity.Warning, 1, "REGFIELD([Fuel], 'CAP') > 0", Name("Above zero"));
        rule.Update(rule.Severity, rule.Scope, rule.Expression, Name("Above zero"), columnDefId: null, isActive: active);
        table.AddValidationRule(rule);

        var found = FormulaAttributeCheck.Run(version, new RealFormulaEngine(), definitions);

        Assert.Equal(expected, string.Join(',', found.Select(f => f.MessageParams!["place"])));
    }

    [Fact]
    public void Attribute_read_by_a_deleted_formula_is_not_looked_for()
    {
        var (version, definitions) = Arrange("REGFIELD([Fuel], 'CAP')");
        version.Sheets[0].Tables[0].Formulas[0].SoftDelete();

        Assert.Empty(FormulaAttributeCheck.Run(version, new RealFormulaEngine(), definitions));
    }

    /// <summary>A deleted formula calculates nothing: it reads nothing.</summary>
    [Fact]
    public void Deleted_formula_has_no_uses()
    {
        var (version, definitions) = Arrange("REGCOUNT('GRP')");
        version.Sheets[0].Tables[0].Formulas[0].SoftDelete();
        var engine = new RealFormulaEngine();

        Assert.Empty(TemplateRegistryUses.Of(version, PublishChecks.Dependencies(version, engine), engine, definitions));
    }

    private static (TemplateVersion Version, IReadOnlyList<RegistryDef> Definitions) Arrange(string expression)
    {
        var group = Registry(1, "GRP");
        var fuel = Registry(2, "FUEL");
        var reference = new RegistryFieldDef(2, EcrCode.Create("GROUP"), Name("Group"), CellDataType.Lookup, 2);
        reference.PointTo(1);
        fuel.AddField(reference);

        var version = new TemplateVersion(1, "1.0.0.0", 1, DateTime.UnixEpoch);
        var sheet = SetId(new SheetDef(version.Id, EcrCode.Create("S1"), Name("S1"), 1), 101);
        var table = SetId(
            new TableDef(sheet.Id, EcrCode.Create("T1"), Name("T1"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed), 201);
        sheet.AddTable(table);
        version.AddSheet(sheet);
        table.AddColumn(SetId(new ColumnDef(table.Id, EcrCode.Create("Cap"), Name("Cap"), 1, CellDataType.Decimal), 301));
        table.AddColumn(Lookup(302, table.Id, "Fuel", registry: 2));
        var zone = Lookup(303, table.Id, "Zone", registry: 4);
        table.AddColumn(zone);
        var total = SetId(new ColumnDef(table.Id, EcrCode.Create("Total"), Name("Total"), 4, CellDataType.Decimal), 304);
        table.AddColumn(total);
        var row = new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item);
        row.SetCellDefaults(new Dictionary<string, string> { ["Zone"] = "Z1" });
        table.AddRow(row);
        var permit = new HeaderFieldDef(version.Id, EcrCode.Create("Permit"), Name("Permit"), 1, CellDataType.Lookup);
        permit.SetLookup(3);
        version.AddHeaderField(permit);

        var formula = SetId(new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template), 501);
        formula.AssignColumn(total.Id);
        table.AddFormula(formula);
        return (version, [group, fuel, Registry(3, "PERMIT"), Registry(4, "ZONE")]);
    }

    private static ColumnDef Lookup(int id, int tableId, string code, int registry)
    {
        var column = SetId(new ColumnDef(tableId, EcrCode.Create(code), Name(code), id - 300, CellDataType.Lookup), id);
        column.SetLookup(registry);
        return column;
    }

    private static RegistryDef Registry(int id, string code)
    {
        var registry = SetId(new RegistryDef(EcrCode.Create(code), Name(code), isTemporal: false), id);
        registry.AddField(new RegistryFieldDef(id, EcrCode.Create("RATE"), Name("Rate"), CellDataType.Decimal, 1));
        return registry;
    }

    private static T SetId<T>(T entity, int id)
        where T : Entity<int>
    {
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(entity, id);
        return entity;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}

/// <summary>fx-registry-use-complete: the publication itself writes and replaces the uses.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed class PublishTemplateRegistryUsesTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The clone of a version brings a stale row; the publication leaves only what the formula reads. Other versions stay.</summary>
    [Fact]
    public async Task Publication_replaces_the_uses_of_the_version()
    {
        await using var db = Context();
        var (read, stale) = (Registry("R"), Registry("O"));
        db.RegistryDefs.AddRange(read, stale);
        await db.SaveChangesAsync();
        var (versionId, formulaId) = await DraftAsync(db, $"REGCOUNT('{read.Code}', TRUE)");
        var (_, otherFormulaId) = await DraftAsync(db, $"REGCOUNT('{stale.Code}', TRUE)");
        db.RegistryUses.AddRange(
            RegistryUse.ForTemplateFormula(formulaId, stale.Id, null), RegistryUse.ForTemplateFormula(otherFormulaId, stale.Id, null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await PublishAsync(versionId);

        var uses = await db.RegistryUses.AsNoTracking()
            .Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && (u.SourceId == formulaId || u.SourceId == otherFormulaId))
            .OrderBy(u => u.SourceId)
            .Select(u => new { u.SourceId, u.RegistryDefId })
            .ToListAsync();
        Assert.Equal([(formulaId, read.Id), (otherFormulaId, stale.Id)], uses.Select(u => (u.SourceId, u.RegistryDefId)));
    }

    private async Task PublishAsync(int versionId)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Template.Publish").Build());
        await using var db = Context();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await new PublishTemplateVersionHandler(
            new Repository<TemplateVersion, int>(db), new TemplateVersionStore(db), new RealFormulaEngine(), new CalculationBindingStore(db),
            new MetadataCache(memory, db), new UnitCatalog(db), access, user, new AuditWriter(db), new UnitOfWork(db), new TestClock(Now),
            new Ecr.Infrastructure.Reporting.ReportViewGenerator(db),
            registries: new RegistryStore(db), registryUses: new RegistryUseStore(db))
            .PublishAsync(versionId, userId: 9, reason: "Test", CancellationToken.None);
    }

    private static async Task<(int VersionId, int FormulaId)> DraftAsync(EcrDbContext db, string expression)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var template = new Template(EcrCode.Create($"RU{tag}"), Name("Template"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create($"S{tag}"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"T{tag}"), Name("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create("Total"), Name("Total"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("R1"), 1, Name("Row"), RowKind.Item));
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return (version.Id, formula.Id);
    }

    private static RegistryDef Registry(string prefix)
        => new(EcrCode.Create(prefix + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()), Name("Registry"), isTemporal: false);

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
