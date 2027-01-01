// tests/Ecr.Application.Tests/Registries/RegistryArchivedMeanwhileTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// F445: a save of entries that lost to the archiving of the registry says so; one that lost to another definition says that.
/// </summary>
public sealed class RegistryArchivedMeanwhileTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData("SUBSTANCE", true, "err.ECR-REG-0409.registryArchived")]
    [InlineData("SUBSTANCE", false, "err.ECR-REG-0409.definitionChanged")]
    [InlineData("OTHER_ONE", true, "err.ECR-REG-0409.registryArchived")]
    public async Task The_refusal_says_what_has_happened(string code, bool archived, string key)
    {
        var definition = new RegistryDef(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), isTemporal: false);
        var registries = Substitute.For<IRegistryStore>();
        registries.LockDefinitionIsStaleAsync(definition.Id, definition.DefinitionVersion, Arg.Any<CancellationToken>()).Returns(true);
        registries.IsArchivedNowAsync(definition.Id, Arg.Any<CancellationToken>()).Returns(archived);

        var refused = await Record.ExceptionAsync(() => RegistryEntryVersionCheck.ChangedAsync(
            Substitute.For<IRegistryRowsQuery>(), registries, definition, new Dictionary<long, RegistryRowStamp>(), CancellationToken.None));

        var details = Assert.IsAssignableFrom<EcrException>(refused).Details!;
        Assert.Equal(key, details["messageKey"]);
        Assert.Equal(code, details["registryCode"]);
    }
}
