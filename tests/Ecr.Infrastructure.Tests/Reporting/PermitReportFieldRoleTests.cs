// tests/Ecr.Infrastructure.Tests/Reporting/PermitReportFieldRoleTests.cs
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// integ-permit-field-roles: the report objects <c>rpt.v_Permit</c>, <c>rpt.fn_PermitWindows</c>, <c>rpt.v_PermitAirSource</c> and
/// <c>rpt.v_PermitAirSourceSubstance</c> find tables and fields by role. The same permit entered in a type with the codes of the
/// system and in a type with codes nobody has seen gives the same row.
/// </summary>
/// <remarks>
/// Every column gets a value of its own, so a role read into a neighbouring column is seen too. Mutation proof: put one former code
/// back into one of the objects - the "other codes" row loses that value.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class PermitReportFieldRoleTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly (string Code, string Role, CellDataType Type)[] Header =
    [
        ("Permit_Number", "permit.number", CellDataType.String), ("Location", "permit.location", CellDataType.String),
        ("Issue_Date", "permit.issueDate", CellDataType.Date), ("Actual_End_Date", "permit.actualEnd", CellDataType.Date),
        ("Form_300", "report.form300", CellDataType.Bool), ("Form_301", "report.form301", CellDataType.Bool),
        ("Form_302", "report.form302", CellDataType.Bool), ("TOx", "report.tox", CellDataType.Bool),
    ];

    private static readonly (string Code, string Role, CellDataType Type)[] Sources =
    [
        ("NAE", "air.nae", CellDataType.Lookup), ("REGION", "air.region", CellDataType.String), ("AREA", "air.area", CellDataType.String),
        ("SITE_LABEL", "air.siteLabel", CellDataType.String), ("PRODUCTION_CODE", "air.productionCode", CellDataType.String),
        ("SOURCE_NAME", "air.sourceName", CellDataType.String), ("QUANTITY", "air.quantity", CellDataType.Decimal),
        ("HOURS_PER_YEAR", "air.hoursPerYear", CellDataType.Decimal), ("POINT_NAME", "air.pointName", CellDataType.String),
        ("SOURCE_TYPE", "air.sourceType", CellDataType.String), ("HEIGHT", "air.height", CellDataType.Decimal),
        ("DIAMETER", "air.diameter", CellDataType.Decimal), ("VELOCITY", "air.velocity", CellDataType.Decimal),
        ("VOLUME", "air.volume", CellDataType.Decimal), ("TEMPERATURE", "air.temperature", CellDataType.Decimal),
        ("X1", "air.x1", CellDataType.Decimal), ("Y1", "air.y1", CellDataType.Decimal),
        ("X2", "air.x2", CellDataType.Decimal), ("Y2", "air.y2", CellDataType.Decimal),
    ];

    private static readonly (string Code, string Role, CellDataType Type)[] Substances =
    [
        ("SOURCE", "air.source", CellDataType.Lookup), ("SUBSTANCE", "air.substance", CellDataType.Lookup),
        ("GRAMS_PER_SECOND", "air.gramsPerSecond", CellDataType.Decimal), ("MG_PER_NM3", "air.mgPerNm3", CellDataType.Decimal),
        ("TONS_PER_YEAR", "air.tonsPerYear", CellDataType.Decimal),
    ];

    private readonly string _tag = Guid.NewGuid().ToString("N")[..7].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Permit_header_view_and_windows_give_the_same_for_a_type_with_other_codes()
    {
        var usual = await PermitAsync("A", otherCodes: false);
        var other = await PermitAsync("B", otherCodes: true);

        const string header =
            "SELECT PermitNumber, Location, IssueDate, ValidFrom, ValidTo, ActualEnd, IsActive, Form300, Form301, Form302, Tox FROM rpt.v_Permit WHERE PermitId = ";
        var expected = Assert.Single(await RowsAsync(header + usual.PermitId));
        Assert.Equal("N-1|North|2025-12-20|2026-01-01|2027-01-01|2026-09-30|True|True|False|True|False", expected);
        Assert.Equal(expected, Assert.Single(await RowsAsync(header + other.PermitId)));

        // The flag is named by its code (data of the calculation), everything else by role: the actual end cuts the window.
        const string windows = "SELECT PermitLabel, IsUnknown, ValidFrom, ValidTo FROM rpt.fn_PermitWindows(N'{0}', N'{1}') ORDER BY ValidFrom";
        var windowsExpected = await RowsAsync(string.Format(CultureInfo.InvariantCulture, windows, usual.TypeCode, "Form_300"));
        Assert.Equal(
            ["Unknown permit|True|0001-01-01|2026-01-01", "N-1|False|2026-01-01|2026-10-01", "Unknown permit|True|2026-10-01|9999-12-31"],
            windowsExpected);
        Assert.Equal(windowsExpected, await RowsAsync(string.Format(CultureInfo.InvariantCulture, windows, other.TypeCode, Other("Form_300"))));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Emission_views_give_the_same_for_a_type_with_other_codes()
    {
        var other = await PermitAsync("C", otherCodes: true);

        const string source =
            "SELECT NaeCode, Region, Area, SiteLabel, ProductionCode, SourceName, Quantity, HoursPerYear, PointName, SourceType, Height, Diameter, "
            + "Velocity, Volume, Temperature, X1, Y1, X2, Y2 FROM rpt.v_PermitAirSource WHERE PermitId = ";
        Assert.Equal(
            "0001|REGION|AREA|SITE_LABEL|PRODUCTION_CODE|SOURCE_NAME|7|8|POINT_NAME|SOURCE_TYPE|11|12|13|14|15|16|17|18|19",
            Assert.Single(await RowsAsync(source + other.PermitId)));

        const string substance =
            "SELECT NaeCode, SubstanceCode, GramsPerSecond, MgPerNm3, TonsPerYear FROM rpt.v_PermitAirSourceSubstance WHERE PermitId = ";
        Assert.Equal("0001|301|3|4|5", Assert.Single(await RowsAsync(substance + other.PermitId)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Table_without_the_role_is_not_an_emission_table_whatever_its_code_is()
    {
        var plain = await PermitAsync("D", otherCodes: false, tableRoles: false);

        Assert.Empty(await RowsAsync("SELECT NaeCode FROM rpt.v_PermitAirSource WHERE PermitId = " + plain.PermitId));
    }

    private static string Other(string code) => "Z_" + code.Replace("_", string.Empty, StringComparison.Ordinal);

    /// <summary>A published type with both emission tables and one permit: a source with one substance.</summary>
    private async Task<(string TypeCode, long PermitId)> PermitAsync(string letter, bool otherCodes, bool tableRoles = true)
    {
        await using var db = sql.CreateContext();
        var prefix = $"RL{letter}{_tag}";
        string Code(string code) => otherCodes ? Other(code) : code;

        var header = await RegistryAsync(db, $"PRM_{prefix}");
        var sources = await RegistryAsync(db, $"PRM_{prefix}_S");
        var substances = await RegistryAsync(db, $"PRM_{prefix}_U");
        var nae = await RegistryAsync(db, $"{prefix}_NAE");
        var substance = await RegistryAsync(db, $"{prefix}_SUB");

        var headerFields = await FieldsAsync(db, header, Header, Code);
        var sourceFields = await FieldsAsync(db, sources, Sources, Code, header);
        var substanceFields = await FieldsAsync(db, substances, Substances, Code, header);
        var naeCode = await FieldAsync(db, nae, Code("NaeCode"), "nae.code", CellDataType.String, 1);
        var substanceCode = await FieldAsync(db, substance, Code("SUBSTANCE_CODE"), "substance.code", CellDataType.String, 1);

        var type = new PermitTypeDef(EcrCode.Create(prefix), Name(prefix), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        var sourceTable = new PermitTypeTable(type.Id, EcrCode.Create(Code("AIR_SOURCES")), Name("Sources"), 1, sources.Id);
        var substanceTable = new PermitTypeTable(type.Id, EcrCode.Create(Code("AIR_SOURCE_SUBSTANCES")), Name("Substances"), 2, substances.Id);
        if (tableRoles)
        {
            sourceTable.AssignSystemRole("air.sources");
            substanceTable.AssignSystemRole("air.sourceSubstances");
        }

        db.PermitTypeTables.AddRange(sourceTable, substanceTable);
        type.Publish(1, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var permit = await EntryAsync(db, header, $"P{prefix}", new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1));
        Set(db, permit, headerFields["Permit_Number"], "N-1");
        Set(db, permit, headerFields["Location"], "North");
        Set(db, permit, headerFields["Issue_Date"], new DateOnly(2025, 12, 20));
        Set(db, permit, headerFields["Actual_End_Date"], new DateOnly(2026, 9, 30));
        foreach (var (flag, value) in new[] { ("Form_300", true), ("Form_301", false), ("Form_302", true), ("TOx", false) })
        {
            Set(db, permit, headerFields[flag], value);
        }

        var node = await EntryAsync(db, nae, $"N{prefix}");
        Set(db, node, naeCode, "0001");
        var pollutant = await EntryAsync(db, substance, $"E{prefix}");
        Set(db, pollutant, substanceCode, "301");

        var row = await EntryAsync(db, sources, $"R{prefix}");
        Fill(db, row, Sources, sourceFields, permit.Id, new() { ["NAE"] = node.Id });
        var limit = await EntryAsync(db, substances, $"L{prefix}");
        Fill(db, limit, Substances, substanceFields, permit.Id, new() { ["SOURCE"] = row.Id, ["SUBSTANCE"] = pollutant.Id });
        await db.SaveChangesAsync();
        return (type.Code, permit.Id);
    }

    /// <summary>Text column - its usual code, number - its position: no two columns share a value.</summary>
    private static void Fill(
        EcrDbContext db, RegistryEntry row, (string Code, string Role, CellDataType Type)[] columns,
        Dictionary<string, RegistryFieldDef> fields, long permitId, Dictionary<string, long> links)
    {
        Set(db, row, fields["PERMIT"], permitId);
        for (var i = 0; i < columns.Length; i++)
        {
            var (code, _, type) = columns[i];
            Set(db, row, fields[code], type switch
            {
                CellDataType.Lookup => links[code],
                CellDataType.String => code,
                _ => (decimal)(i + 1),
            });
        }
    }

    private static async Task<Dictionary<string, RegistryFieldDef>> FieldsAsync(
        EcrDbContext db, RegistryDef registry, (string Code, string Role, CellDataType Type)[] columns, Func<string, string> code,
        RegistryDef? parent = null)
    {
        var result = new Dictionary<string, RegistryFieldDef>(StringComparer.Ordinal);
        if (parent is not null)
        {
            var link = new RegistryFieldDef(registry.Id, EcrCode.Create("PERMIT"), Name("Permit"), CellDataType.Lookup, 0);
            link.PointTo(parent.Id);
            link.ComposeInto(ParentDeletePolicy.Restrict);
            db.RegistryFieldDefs.Add(link);
            await db.SaveChangesAsync();
            result["PERMIT"] = link;
        }

        for (var i = 0; i < columns.Length; i++)
        {
            result[columns[i].Code] = await FieldAsync(db, registry, code(columns[i].Code), columns[i].Role, columns[i].Type, i + 1);
        }

        return result;
    }

    private static async Task<RegistryFieldDef> FieldAsync(
        EcrDbContext db, RegistryDef registry, string code, string role, CellDataType type, int ordinal)
    {
        var field = new RegistryFieldDef(registry.Id, EcrCode.Create(code), Name(code), type, ordinal).InRole(role);
        db.RegistryFieldDefs.Add(field);
        await db.SaveChangesAsync();
        return field;
    }

    private static async Task<RegistryDef> RegistryAsync(EcrDbContext db, string code)
    {
        var registry = new RegistryDef(EcrCode.Create(code), Name(code), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return registry;
    }

    private static async Task<RegistryEntry> EntryAsync(EcrDbContext db, RegistryDef registry, string code, DateOnly? from = null, DateOnly? to = null)
    {
        var entry = new RegistryEntry(registry.Id, EcrCode.Create(code), Name(code), 1, DateTime.UtcNow);
        if (from is not null)
        {
            entry.SetValidity(from, to);
        }

        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        return entry;
    }

    private static void Set(EcrDbContext db, RegistryEntry entry, RegistryFieldDef field, object value)
    {
        var stored = new RegistryValue(entry, field.Id);
        stored.Set(field.DataType, value, null);
        db.RegistryValues.Add(stored);
    }

    private static LocalizedText Name(string en) => new(new Dictionary<string, string> { ["en"] = en });

    private async Task<List<string>> RowsAsync(string query)
    {
        var rows = new List<string>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "-" : reader.GetValue(i) switch
            {
                DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                decimal number => number.ToString("0.###", CultureInfo.InvariantCulture),
                var value => Convert.ToString(value, CultureInfo.InvariantCulture),
            })));
        }

        return rows;
    }
}
