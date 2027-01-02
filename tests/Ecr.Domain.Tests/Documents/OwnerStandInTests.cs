using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Documents;

/// <summary>F384: the entry by which one person works for some days in the documents of an owner.</summary>
public sealed class OwnerStandInTests
{
    private const int Owner = 99;
    private const int Person = 7;
    private const int Setter = 3;

    private static readonly DateOnly Today = new(2027, 1, 10);
    private static readonly DateTime Now = new(2027, 1, 10, 6, 0, 0, DateTimeKind.Utc);

    private static OwnerStandInTerms Terms(int first = 0, int last = 5, IReadOnlyCollection<long>? documents = null, bool mayApprove = false)
        => new(Today.AddDays(first), Today.AddDays(last), documents, mayApprove);

    private static OwnerStandIn Entry(OwnerStandInTerms terms, int person = Person, int by = Setter)
        => OwnerStandIn.Create(projectId: 1, Owner, person, terms, by, Today, Now);

    private static string? KeyOf(Action act) => Assert.Throws<DomainException>(act).Details?["messageKey"] as string;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void It_is_in_force_from_the_first_day_to_the_last_one_and_not_after_its_end()
    {
        var entry = Entry(Terms(first: 1, last: 3));

        Assert.False(entry.IsInForce(Today));
        Assert.True(entry.IsInForce(Today.AddDays(1)));
        Assert.True(entry.IsInForce(Today.AddDays(3)));
        Assert.False(entry.IsInForce(Today.AddDays(4)));
        Assert.True(entry.AllDocuments);

        entry.End(Person, Now);
        entry.End(Setter, Now.AddHours(1));
        Assert.False(entry.IsInForce(Today.AddDays(1)));
        Assert.Equal((Person, Now), (entry.EndedByUserId, entry.EndedAt));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Nobody_is_put_in_their_own_place_or_names_themselves()
    {
        Assert.Equal("err.ECR-DOC-0422.standInIsOwner", KeyOf(() => Entry(Terms(), person: Owner)));
        Assert.Equal("err.ECR-DOC-0422.standInNamesSelf", KeyOf(() => Entry(Terms(), by: Person)));
        Assert.Equal("err.ECR-DOC-0422.standInNamesSelf", KeyOf(() => Entry(Terms()).Change(Terms(last: 9), Person, Today)));
        Assert.Equal(Owner, Entry(Terms(), by: Owner).CreatedByUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Days_and_documents_have_limits()
    {
        long[] Many(int count) => [.. Enumerable.Range(1, count).Select(i => (long)i)];

        Assert.Equal("err.ECR-DOC-0422.standInDays", KeyOf(() => Entry(Terms(first: 4, last: 3))));
        Assert.Equal("err.ECR-DOC-0422.standInPast", KeyOf(() => Entry(Terms(first: -3, last: -1))));
        Assert.Equal("err.ECR-DOC-0422.standInTooLong", KeyOf(() => Entry(Terms(last: OwnerStandIn.MaxDays))));
        Assert.Equal("err.ECR-DOC-0422.standInNoDocuments", KeyOf(() => Entry(Terms(documents: []))));
        Assert.Equal("err.ECR-DOC-0422.standInTooManyDocuments", KeyOf(() => Entry(Terms(documents: Many(OwnerStandIn.MaxDocuments + 1)))));

        Assert.True(Entry(Terms(last: 0)).IsInForce(Today));
        Assert.Equal(Today.AddDays(OwnerStandIn.MaxDays - 1), Entry(Terms(last: OwnerStandIn.MaxDays - 1)).LastDay);
        Assert.Equal(OwnerStandIn.MaxDocuments, Entry(Terms(documents: [.. Many(OwnerStandIn.MaxDocuments), 1])).Documents.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void A_change_takes_all_the_terms_and_an_entry_that_is_over_stays_as_it_was()
    {
        var entry = Entry(Terms(documents: [11, 12]));
        entry.Change(Terms(first: 1, last: 8, documents: [12, 13], mayApprove: true), Owner, Today);

        Assert.Equal([12L, 13L], entry.Documents.Select(d => d.DocumentId).Order());
        Assert.False(entry.AllDocuments);
        Assert.True(entry.MayApprove);
        Assert.Equal((Today.AddDays(1), Today.AddDays(8)), (entry.FirstDay, entry.LastDay));

        entry.Change(Terms(), Owner, Today);
        Assert.True(entry.AllDocuments);
        Assert.Empty(entry.Documents);

        Assert.Equal("err.ECR-DOC-0409.standInOver", KeyOf(() => entry.Change(Terms(last: 20), Owner, Today.AddDays(6))));
        entry.End(Owner, Now);
        Assert.Equal("err.ECR-DOC-0409.standInOver", KeyOf(() => entry.Change(Terms(), Owner, Today)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void More_approval_is_told_from_less()
    {
        var some = Entry(Terms(documents: [11, 12], mayApprove: true));

        Assert.False(some.WidensApproval(Terms(documents: [11, 12], mayApprove: true)));
        Assert.False(some.WidensApproval(Terms(first: 1, last: 4, documents: [11], mayApprove: true)));
        Assert.False(some.WidensApproval(Terms(first: -1, last: 9)));
        Assert.True(some.WidensApproval(Terms(last: 6, documents: [11], mayApprove: true)));
        Assert.True(some.WidensApproval(Terms(first: -1, documents: [11], mayApprove: true)));
        Assert.True(some.WidensApproval(Terms(documents: [11, 13], mayApprove: true)));
        Assert.True(some.WidensApproval(Terms(mayApprove: true)));
        Assert.True(Entry(Terms()).WidensApproval(Terms(documents: [11], mayApprove: true)));
        Assert.False(Entry(Terms(mayApprove: true)).WidensApproval(Terms(documents: [11], mayApprove: true)));
    }
}
