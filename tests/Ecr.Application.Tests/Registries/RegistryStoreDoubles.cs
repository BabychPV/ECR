// tests/Ecr.Application.Tests/Registries/RegistryStoreDoubles.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;
using NSubstitute;

namespace Ecr.Application.Tests.Registries;

/// <summary>Doubles of <see cref="IRegistryStore"/>.</summary>
internal static class RegistryStoreDoubles
{
    /// <summary>
    /// A store that gives the entries of <see cref="IRegistryStore.FindEntryAsync"/> by a list of ids too, as the real one does: an entry that is not
    /// there is left out.
    /// </summary>
    internal static IRegistryStore WithEntriesById()
    {
        var store = Substitute.For<IRegistryStore>();
        store.FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var found = new List<RegistryEntry>();
            foreach (var id in call.Arg<IReadOnlyCollection<long>>().Distinct())
            {
                if (await store.FindEntryAsync(id, CancellationToken.None) is { } entry)
                {
                    found.Add(entry);
                }
            }

            return (IReadOnlyList<RegistryEntry>)found;
        });
        return store;
    }
}
