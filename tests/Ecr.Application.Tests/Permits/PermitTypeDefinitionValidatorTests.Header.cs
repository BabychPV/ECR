using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>Header of a permit type: any codes, the meaning of a field is its role (integ-permit-field-roles, header editor).</summary>
/// <remarks>Mutation: look a field up by a creation code instead of its role - every case with the codes of this file turns red.</remarks>
public sealed partial class PermitTypeDefinitionValidatorTests
{
    private const string Number = "permit.number";
    private const string End = "permit.actualEnd";

    private static readonly PermitTypeColumnDto[] Header =
    [
        Key("Ref") with { SystemRole = Number }, Col("Closed", "Date") with { SystemRole = End }, Col("Extended", "Date"), Col("Rep_N", "Bool"),
    ];

    [Fact]
    public void Header_with_its_own_codes_and_both_required_roles_is_published()
    {
        var content = WithHeader(Header);
        Assert.Null(Record.Exception(() => PermitTypeDefinitionValidator.Validate("T1", content, null)));
        Assert.Null(Record.Exception(() => PermitTypeDefinitionValidator.ValidateForPublish(content)));
    }

    [Fact]
    public void Header_that_cannot_be_stored_is_refused()
    {
        Refused("headerFieldCodeInvalid", WithHeader([.. Header, Col("1x", "String")]));
        Refused("headerFieldDuplicate", WithHeader([.. Header, Col("closed", "Date")]));
        Refused("headerFieldType", WithHeader([.. Header, Col("Site", "Lookup")]));
        Refused("nameRequired", WithHeader([.. Header, Col("Site", "String") with { NameL10n = [] }]));
        Refused("headerWithoutKey", WithHeader([.. Header.Select(f => f with { Key = false })]));
        Refused("headerTooManyFields", WithHeader([.. Header, .. Enumerable.Range(0, PermitTypeLimits.MaxColumnsPerTable).Select(i => Col($"F{i}", "String"))]));
    }

    [Fact]
    public void Role_is_known_stands_once_and_fits_the_type_of_its_field()
    {
        Refused("roleUnknown", WithHeader([.. Header, Col("X", "String") with { SystemRole = "no.such.role" }]));
        Refused("roleTaken", WithHeader([.. Header, Col("X", "Date") with { SystemRole = End }]));
        Refused("roleType", WithHeader([Header[0], Col("Closed", "Bool") with { SystemRole = End }]));
    }

    [Fact]
    public void Published_field_keeps_its_place_type_and_key_but_a_role_may_move()
    {
        var published = WithHeader(Header);
        Refused("headerFieldRemoved", WithHeader([.. Header.Where(f => f.Code != "Extended")]), published);
        Refused("headerFieldRetyped", WithHeader([.. Header.Select(f => f.Code == "Rep_N" ? f with { DataType = "String" } : f)]), published);
        Refused("headerKeyChanged", WithHeader([.. Header.Select(f => f.Code == "Extended" ? f with { Key = true } : f)]), published);

        var moved = WithHeader([.. Header.Select(f => f.Code switch
        {
            "Closed" => f with { SystemRole = null },
            "Extended" => f with { SystemRole = End },
            _ => f,
        })]);
        PermitTypeDefinitionValidator.Validate("T1", moved, published);
        PermitTypeDefinitionValidator.ValidateForPublish(moved);
    }

    [Fact]
    public void Draft_may_lack_a_required_role_a_published_version_may_not()
    {
        var content = WithHeader([.. Header.Select(f => f with { SystemRole = f.SystemRole == End ? null : f.SystemRole })]);
        PermitTypeDefinitionValidator.Validate("T1", content, null);
        Refused2("headerRoleRequired", () => PermitTypeDefinitionValidator.ValidateForPublish(content));
    }

    /// <summary>The form of a permit fills fields by role: a required field without one would stop every new permit.</summary>
    [Fact]
    public void Required_field_without_a_role_is_not_published()
        => Refused2(
            "headerRequiredWithoutRole",
            () => PermitTypeDefinitionValidator.ValidateForPublish(WithHeader([.. Header, Col("Note", "String") with { Required = true }])));

    private static PermitTypeContent WithHeader(PermitTypeColumnDto[] header) => Content(Table("T", Key("A"))) with { HeaderFields = header };
}
