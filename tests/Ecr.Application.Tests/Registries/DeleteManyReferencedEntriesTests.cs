// tests/Ecr.Application.Tests/Registries/DeleteManyReferencedEntriesTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// A set of entries is not deleted, because something uses one of them. The refusal names that entry with its own numbers, and finds it without
/// a question for each entry: every one of them scans the archive.
/// </summary>
public sealed class DeleteManyReferencedEntriesTests
{
    private const int UserId = 9;
    private const int RegistryId = 602;
    private const string RegistryCode = "OPEN_REG";
    private const int Entries = 40;
    private const long Used = 7000 + Entries - 1;

    /// <summary>Questions about references, whatever the size of the set.</summary>
    private const int MaxQuestions = 1;

    /// <remarks>Mutation: ask for each entry of the set - red, 41 questions.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F40")]
    public async Task The_refusal_names_the_entry_in_use_without_a_question_for_each()
    {
        var ids = Enumerable.Range(0, Entries).Select(i => 7000L + i).ToList();
        var registries = Registries(ids, alone: id => id == Used ? InCells : RegistryEntryReferences.None);

        var refusal = await RefusalAsync(registries, ids);

        Assert.Equal(Used, refusal.Details!["registryEntryId"]);
        Assert.Equal(InCells.Total, refusal.Details["references"]);
        var questions = registries.ReceivedCalls().Count(c => c.GetMethodInfo().Name.Contains("References", StringComparison.Ordinal));
        Assert.True(questions <= MaxQuestions, $"{questions} questions about the references of {Entries} entries");
    }

    /// <summary>
    /// The first entry is used only by the second one, and both are to be deleted: that does not stop it. A document uses the second one, so the refusal
    /// names the second.
    /// </summary>
    /// <remarks>Mutation: count the references of each entry alone (<c>CountReferencesAsync</c>) - red, the first entry is named.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F40")]
    public async Task The_refusal_does_not_name_an_entry_that_only_the_same_deletion_uses()
    {
        const long usedInside = 7000;
        var inside = RegistryEntryReferences.None with { RegistryValues = 1 };
        var registries = Registries([usedInside, Used], alone: id => id == Used ? InCells : inside);

        var refusal = await RefusalAsync(registries, [usedInside, Used]);

        Assert.Equal(Used, refusal.Details!["registryEntryId"]);
        Assert.Equal(InCells.Total, refusal.Details["references"]);
    }

    /// <summary>Entries of one registry. From outside the set only <see cref="Used"/> is used.</summary>
    /// <param name="ids">The entries.</param>
    /// <param name="alone">The references of an entry when it is asked for alone.</param>
    private static IRegistryStore Registries(List<long> ids, Func<long, RegistryEntryReferences> alone)
    {
        var registries = Substitute.For<IRegistryStore>();
        var definition = WithId<RegistryDef, int>(new RegistryDef(EcrCode.Create(RegistryCode), Text(RegistryCode), isTemporal: false), RegistryId);
        registries.FindDefinitionAsync(RegistryCode, Arg.Any<CancellationToken>()).Returns(definition);
        registries.FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns([.. ids.Select(id => WithId<RegistryEntry, long>(new RegistryEntry(RegistryId, EcrCode.Create("E" + id), Text("E")), id))]);
        registries.ListCompositionChildrenAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
        registries.CountReferencesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(call => alone(call.ArgAt<long>(0)));
        registries.CountReferencesFromOutsideAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0).Contains(Used) ? InCells : RegistryEntryReferences.None);
        registries.CountReferencesByEntryAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RegistryEntryReferences> { [Used] = InCells });
        return registries;
    }

    private static Task<BusinessRuleException> RefusalAsync(IRegistryStore registries, List<long> ids)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Grant(ResourceKind.Registry, RegistryId, GrantLevel.Write).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var handler = new DeleteRegistryEntryHandler(
            registries, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), access, user,
            new TestClock(new DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc)));
        return Assert.ThrowsAsync<BusinessRuleException>(() => handler.HandleManyAsync(RegistryCode, ids, CancellationToken.None));
    }

    private static RegistryEntryReferences InCells => RegistryEntryReferences.None with { Cells = 3 };

    private static T WithId<T, TId>(T entity, TId id)
        where T : Ecr.Domain.Abstractions.Entity<TId>
        where TId : IEquatable<TId>
    {
        typeof(Ecr.Domain.Abstractions.Entity<TId>).GetProperty("Id")!.SetValue(entity, id);
        return entity;
    }

    private static LocalizedText Text(string en) => new(new Dictionary<string, string> { ["en"] = en });
}
