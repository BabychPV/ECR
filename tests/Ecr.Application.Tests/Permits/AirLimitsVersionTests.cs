using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>
/// F403: the tables of air limits keep the list of entries for the whole request, and a row gets its version later. Somebody may have changed the row in
/// between: the row is then given out as it belongs to the version, not as it was listed.
/// </summary>
/// <remarks>Mutation: take the entry of the list in <c>AirLimitsData.ReadAsync</c> - red.</remarks>
public sealed class AirLimitsVersionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task A_row_is_given_out_as_it_belongs_to_its_version(bool hasValues)
    {
        const long Id = 5;
        var def = new RegistryDef(EcrCode.Create("AIR_ROWS"), Text("Rows"), isTemporal: false);
        var version = new RegistryRowStamp(17, new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc));
        var listed = RegistryEntry.ForSnapshot(Id, def.Id, EcrCode.Create("R1"), Text("Before"), 1);
        var changed = RegistryEntry.ForSnapshot(Id, def.Id, EcrCode.Create("R1"), Text("After"), 1);
        changed.SetValidity(null, new DateOnly(2027, 1, 1));
        var field = new RegistryFieldDef(def.Id, EcrCode.Create("NOTE"), Text("Note"), CellDataType.String, 1);
        IReadOnlyList<RegistryRowValue> values = hasValues ? [new RegistryRowValue(Id, field.Id, null, "x", null, null, null, null, null)] : [];
        var rows = Substitute.For<IRegistryRowsQuery>();
        rows.ListEntriesAsync(def.Id, null, Arg.Any<CancellationToken>()).Returns([listed]);
        rows.ReadRowsAsync(Arg.Any<IReadOnlyCollection<long>>(), null, Arg.Any<CancellationToken>()).Returns(
            new RegistryRowsSlice(
                values, new Dictionary<long, RegistryRowStamp> { [Id] = version }, [], new Dictionary<long, RegistryEntry> { [Id] = changed }));
        var data = new AirLimitsData(Substitute.For<IPermitTypeStore>(), Substitute.For<IRegistryStore>(), rows, AirTestSettings.Air);

        var row = (await data.ReadAsync(def, [Id], CancellationToken.None))[Id];

        Assert.Equal(version, row.Version);
        Assert.Equal("After", row.Entry.DisplayL10n.Values["en"]);
        Assert.Equal(new DateOnly(2027, 1, 1), row.Entry.ValidTo);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
