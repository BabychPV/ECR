// tests/Ecr.Application.Tests/Permits/LookupTargetInPlaceOfOwnerTests.cs
using Ecr.Application.Permits.Groups;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>F384: in place of the owner of a document a person chooses the entries that the owner may choose there.</summary>
[Trait("Requirement", "F384")]
public sealed class LookupTargetInPlaceOfOwnerTests
{
    private const int Target = 55;

    private static AccessBuilder Person(int id = 7) => new() { UserId = id };

    [Fact]
    public void The_choice_of_the_owner_is_open_only_with_the_owner()
    {
        var owner = Person(99).Grant(ResourceKind.Registry, Target, GrantLevel.Read).Build();
        var person = Person().Build();

        Assert.False(Chooses(person));
        Assert.True(Chooses(person.WithChoiceOf(owner)));
        Assert.False(Chooses(person.WithChoiceOf(owner), Target + 1));
        Assert.False(Chooses(Person().Deny(ResourceKind.Registry, Target).Build().WithChoiceOf(owner)));
    }

    [Fact]
    public void A_ban_on_the_owner_holds_unless_the_person_has_the_right_alone()
    {
        var owner = Person(99).Permission("Registry.View").Deny(ResourceKind.Registry, Target).Build();

        Assert.False(Chooses(Person().Build().WithChoiceOf(owner)));
        Assert.True(Chooses(Person().Permission("Registry.View").Build().WithChoiceOf(owner)));
    }

    [Fact]
    public void The_profile_with_the_choice_answers_everything_else_as_before()
    {
        var owner = Person(99).Permission("Registry.View").Permission("Document.View").Build();
        var person = Person().Build().WithChoiceOf(owner);

        Assert.False(PermissionCheck.IsGranted(person, "Registry.View"));
        Assert.False(person.HasInAnyProject("Document.View"));
        Assert.Equal(7, person.UserId);
    }

    private static bool Chooses(AccessProfile person, int registry = Target)
        => LookupTargetMatcher.Belongs(null, person, registry, registry) && LookupTargetMatcher.MayChoose(person, registry, null);
}
