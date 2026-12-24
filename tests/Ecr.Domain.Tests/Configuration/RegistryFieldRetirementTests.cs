using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Domain.Tests.Configuration;

/// <summary>A retired field stops being required and returns as optional; a later save does not make it required again.</summary>
public sealed class RegistryFieldRetirementTests
{
    [Fact]
    public void A_required_field_is_optional_while_retired_and_after_bringing_back()
    {
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Area code" });
        var field = new RegistryFieldDef(1, EcrCode.Create("AreaCode"), name, CellDataType.String, ordinal: 1);
        field.Update(name, 1, isRequired: true);

        field.Retire(7, new DateTime(2099, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        field.Update(name, 2, isRequired: true);

        Assert.True(field.IsRetired);
        Assert.False(field.IsRequired);
        Assert.Equal(7, field.RetiredByUserId);

        field.BringBack();

        Assert.False(field.IsRetired);
        Assert.False(field.IsRequired);
        Assert.Null(field.RetiredByUserId);
    }
}
