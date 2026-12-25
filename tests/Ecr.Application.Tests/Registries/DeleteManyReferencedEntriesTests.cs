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

    /// <summary>Questions about references, whatever the size of the set: all together, and those of the entry that is named.</summary>
    private const int MaxQuestions = 2;

    /// <remarks>Mutation: ask for each entry of the set - red, 41 questions.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F40")]
    public async Task The_refusal_names_the_entry_in_use_without_a_question_for_each()
    {
        var registries = Substitute.For<IRegistryStore>();
        var definition = WithId<RegistryDef, int>(new RegistryDef(EcrCode.Create(RegistryCode), Text(RegistryCode), isTemporal: false), RegistryId);
        var ids = Enumerable.Range(0, Entries).Select(i => 7000L + i).ToList();
        registries.FindDefinitionAsync(RegistryCode, Arg.Any<CancellationToken>()).Returns(definition);
        registries.FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns([.. ids.Select(id => WithId<RegistryEntry, long>(new RegistryEntry(RegistryId, EcrCode.Create("E" + id), Text("E")), id))]);
        registries.ListCompositionChildrenAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
        registries.CountReferencesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<long>(0) == Used ? InCells : RegistryEntryReferences.None);
        registries.CountReferencesFromOutsideAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0).Contains(Used) ? InCells : RegistryEntryReferences.None);
        registries.CountReferencesByEntryAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RegistryEntryReferences> { [Used] = InCells });

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Grant(ResourceKind.Registry, RegistryId, GrantLevel.Write).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var handler = new DeleteRegistryEntryHandler(
            registries, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditWriter>(), access, user,
            new TestClock(new DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc)));

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => handler.HandleManyAsync(RegistryCode, ids, CancellationToken.None));

        Assert.Equal(Used, refusal.Details!["registryEntryId"]);
        Assert.Equal(InCells.Total, refusal.Details["references"]);
        var questions = registries.ReceivedCalls().Count(c => c.GetMethodInfo().Name.Contains("References", StringComparison.Ordinal));
        Assert.True(questions <= MaxQuestions, $"{questions} questions about the references of {Entries} entries");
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
