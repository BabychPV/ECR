using System.Text;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Units;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>F313, M8: a file of a registry reads units like the paste does; <c>Mg</c> is not the <c>mg</c> the database finds for it.</summary>
public sealed class RegistryEntryImportUnitCaseTests
{
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitStore _units = Substitute.For<IUnitStore>();

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task A_unit_in_the_case_of_another_one_is_refused_in_every_row(int rowsOfEach)
    {
        var definition = WithId(new RegistryDef(EcrCode.Create("SAMPLES"), Text("Samples"), isTemporal: false), 11);
        definition.AddField(WithId(new RegistryFieldDef(11, EcrCode.Create("UNIT"), Text("Unit"), CellDataType.Unit, ordinal: 1), 501));
        _registries.FindDefinitionAsync("SAMPLES", Arg.Any<CancellationToken>()).Returns(definition);
        _registries.FindEntriesByCodesAsync(11, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        _registries.ListValuesForEntriesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
        _user.UserId.Returns(9);
        _user.Language.Returns("en");
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(UpsertRegistryEntryHandler.Permission).Build());

        // The collation of the database: without regard to case.
        var milligram = WithId(new Unit(EcrCode.Create("mg"), Text("mg"), Text("Milligram"), 1, false, 0.000001m, 0m), 7);
        _units.FindUnitByCodeAsync(Arg.Is<string>(c => string.Equals(c, "mg", StringComparison.OrdinalIgnoreCase)), Arg.Any<CancellationToken>()).Returns(milligram);

        var csv = new StringBuilder("code,UNIT\r\n");
        for (var i = 0; i < rowsOfEach; i++)
        {
            csv.Append('A').Append(i).Append(",mg\r\n").Append('B').Append(i).Append(",Mg\r\n");
        }

        var content = csv.ToString();
        var handler = new ImportRegistryEntriesHandler(
            _registries, _audit, _access, _user, _clock, new RegistryEntryWriter(_registries, _uow, _audit, _user, _clock), units: _units);
        var report = await handler.HandleAsync(
            "SAMPLES", content, Encoding.UTF8.GetByteCount(content), ImportRegistryEntriesHandler.DefaultMaxBytes, dryRun: true, CancellationToken.None);

        Assert.Equal(rowsOfEach, report.Errors.Count);
        Assert.All(report.Errors, e =>
        {
            Assert.StartsWith("B", e.Key, StringComparison.Ordinal);
            Assert.Equal(("UNIT", ImportRegistryEntriesHandler.UnitCodeUnknownKey), (e.Field, e.MessageKey));
        });

        // One read for a text, however many rows have it.
        Assert.Equal(2, _units.ReceivedCalls().Count());
    }

    private static T WithId<T>(T entity, int id)
        where T : class
    {
        typeof(T).GetProperty("Id")!.DeclaringType!.GetProperty("Id")!.SetValue(entity, id);
        return entity;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
