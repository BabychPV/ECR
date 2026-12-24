using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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
