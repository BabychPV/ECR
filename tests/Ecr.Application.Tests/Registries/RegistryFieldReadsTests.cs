using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>Which recorded paths read a field: directly, through links of other registries, never by the name alone.</summary>
public sealed class RegistryFieldReadsTests
{
    private const int Pumps = 1;
    private const int Stations = 2;

    private static readonly Dictionary<int, RegistryDef> Definitions = Build();

    [Theory]
    [InlineData(Stations, "Area", true)]          // the field itself
    [InlineData(Stations, "area", true)]          // codes ignore the case
    [InlineData(Pumps, "Station.Area", true)]     // through a link of another registry
    [InlineData(Pumps, "Area", false)]            // the same code in another registry is another field
    [InlineData(Pumps, "Station.Name", false)]
    [InlineData(Pumps, "Name.Area", false)]       // Name is not a link
    [InlineData(Stations, null, false)]           // the registry as a whole names no field
    public void A_path_reads_the_field(int start, string? path, bool expected)
        => Assert.Equal(expected, RegistryFieldReads.Reads(start, path, Stations, "Area", Definitions));

    /// <summary>
    /// A formula reads a field of the entry in a lookup cell: no recorded path names it (the entry is known only at run time), so
    /// the answer comes from the text. A computed name keeps the path unknown.
    /// </summary>
    [Theory]
    [InlineData("REGFIELD([Pump], 'Station.Area')", "PUMPS:Station.Area")]
    [InlineData("REGSUM('STATIONS', ROW.Area)", "STATIONS:Area")]
    [InlineData("REGFIELD([Pump], [Which])", "PUMPS:?")]
    public void Field_reads_of_a_template_expression(string expression, string expected)
    {
        var parsed = new RealFormulaEngine().Parse(expression, ExpressionDialect.Template);
        var shapes = RegistryShapeCatalog.From([.. Definitions.Values], new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());

        var reads = TemplateRegistryUses.FieldReadsOf(
            parsed.Expression!.Root, [new LookupColumn("Pump", "PUMPS", Pumps, HasDefault: false)], shapes);

        Assert.Equal(
            expected,
            string.Join(',', reads.Select(r => r.RegistryCode + ":" + (r.Path is null ? "?" : string.Join('.', r.Path))).Distinct()));
    }

    /// <summary>What a computed path can reach: its own registry and everything linked from it.</summary>
    [Fact]
    public void A_computed_path_reaches_linked_registries_only()
    {
        Assert.True(RegistryFieldReads.MayReach(Pumps, Stations, Definitions));
        Assert.True(RegistryFieldReads.MayReach(Stations, Stations, Definitions));
        Assert.False(RegistryFieldReads.MayReach(Stations, Pumps, Definitions));
    }

    /// <summary>An older version counts only while a month that is not approved takes it; the newest published one always.</summary>
    [Theory]
    [InlineData("", "3")]
    [InlineData("2026-07-01", "3")]
    [InlineData("2026-03-01", "2,3")]
    [InlineData("2025-05-01", "1,3")]
    [InlineData("2025-05-01 2026-03-01", "1,2,3")]
    public void Current_versions_are_those_an_unapproved_month_takes(string months, string expected)
    {
        MethodologyReaderVersion[] versions =
        [
            new(1, 7, "M", "1", new DateOnly(2025, 1, 1), IsScript: true, MayReadField: true, IsPublished: false),
            new(2, 7, "M", "2", new DateOnly(2026, 1, 1), IsScript: true, MayReadField: true),
            new(3, 7, "M", "3", new DateOnly(2026, 6, 1), IsScript: true, MayReadField: true),
            new(4, 7, "M", "4", EffectiveFrom: null, IsScript: true, MayReadField: true),
        ];

        var current = CurrentMethodologyVersions.Of(
            versions,
            [.. months.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(m => DateOnly.Parse(m, System.Globalization.CultureInfo.InvariantCulture))
                .Select(m => (m, m.AddMonths(1).AddDays(-1)))]);

        Assert.Equal(expected, string.Join(',', current.Select(v => v.Version.Id).Order()));
    }

    private static Dictionary<int, RegistryDef> Build()
    {
        var pumps = Registry(Pumps, "PUMPS");
        var station = Field(Pumps, "Station", CellDataType.Lookup);
        station.PointTo(Stations);
        pumps.AddField(station);
        pumps.AddField(Field(Pumps, "Name", CellDataType.String));
        pumps.AddField(Field(Pumps, "Area", CellDataType.String));

        var stations = Registry(Stations, "STATIONS");
        stations.AddField(Field(Stations, "Area", CellDataType.String));
        stations.AddField(Field(Stations, "Name", CellDataType.String));
        return new Dictionary<int, RegistryDef> { [Pumps] = pumps, [Stations] = stations };
    }

    private static RegistryDef Registry(int id, string code)
    {
        var registry = new RegistryDef(EcrCode.Create(code), Text(code), isTemporal: false);
        typeof(RegistryDef).GetProperty(nameof(RegistryDef.Id))!.SetValue(registry, id);
        return registry;
    }

    private static RegistryFieldDef Field(int registryId, string code, CellDataType type)
        => new(registryId, EcrCode.Create(code), Text(code), type, ordinal: 1);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
