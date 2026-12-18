// tests/Ecr.Calculations.Tests/MethodologyVersionBatchResolveTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 5): версії методологій прогону — одним пакетним читанням
/// (<see cref="IMethodologyStore.GetPublishedVersionsOfAsync"/>), з тим самим правилом вибору, що й поштучно; методологію
/// без жодної опублікованої версії (G14) питають поштучно — відповідь та сама, що до кроку.
/// </summary>
/// <remarks>МУТАЦІЯ: у <c>ResolveBindingVersionsAsync</c> питати поштучно кожну — червоний перший тест (3 запити замість 0).</remarks>
public sealed class MethodologyVersionBatchResolveTests
{
    private static readonly DateOnly OnDate = new(2026, 6, 30);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-5")]
    public async Task Три_методології_одним_пакетом_і_той_самий_вибір_що_поштучно()
    {
        var store = Substitute.For<IMethodologyStore>();
        var versions = new List<MethodologyVersion>
        {
            Published(1, 101, new DateOnly(2025, 1, 1)),
            Published(1, 102, new DateOnly(2026, 1, 1)),
            Published(1, 103, new DateOnly(2027, 1, 1)),
            Published(2, 201, new DateOnly(2024, 1, 1)),
            Published(3, 301, new DateOnly(2027, 1, 1)),
        };
        store.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(versions);
        var resolver = new MethodologyResolver(store, Substitute.For<ICellStore>(), Substitute.For<IRowStore>());

        var batch = await resolver.ResolveBindingVersionsAsync([1, 2, 3, 1], OnDate, CancellationToken.None);

        Assert.Equal(102, batch[1].Descriptor!.MethodologyVersionId);
        Assert.Equal(201, batch[2].Descriptor!.MethodologyVersionId);
        Assert.Null(batch[3].Descriptor);
        Assert.False(batch[3].NoPublishedVersion);
        await store.Received(1).GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetPublishedVersionsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());

        // Той самий вибір, що поштучний шлях.
        foreach (var id in new[] { 1, 2, 3 })
        {
            store.GetPublishedVersionsAsync(id, Arg.Any<CancellationToken>())
                 .Returns(versions.Where(v => v.MethodologyId == id).ToList());
            var single = await resolver.ResolveBindingVersionAsync(id, OnDate, CancellationToken.None);
            Assert.Equal(single.Descriptor?.MethodologyVersionId, batch[id].Descriptor?.MethodologyVersionId);
            Assert.Equal(single.NoPublishedVersion, batch[id].NoPublishedVersion);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-5")]
    public async Task Методологія_без_публікацій_як_і_доти_позначена_прапором()
    {
        var store = Substitute.For<IMethodologyStore>();
        store.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns([Published(1, 101, new DateOnly(2025, 1, 1))]);
        store.GetPublishedVersionsAsync(9, Arg.Any<CancellationToken>()).Returns(new List<MethodologyVersion>());
        var resolver = new MethodologyResolver(store, Substitute.For<ICellStore>(), Substitute.For<IRowStore>());

        var batch = await resolver.ResolveBindingVersionsAsync([1, 9], OnDate, CancellationToken.None);

        Assert.Equal(101, batch[1].Descriptor!.MethodologyVersionId);
        Assert.True(batch[9].NoPublishedVersion);
    }

    private static MethodologyVersion Published(int methodologyId, int versionId, DateOnly effectiveFrom)
    {
        var utcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var version = new MethodologyVersion(
            methodologyId, "1.0.0.0", CalculationLevel.Configuration, createdByUserId: 1, utcNow);
        version.Publish(publishedByUserId: 2, changeReason: "стенд тесту", effectiveFrom: effectiveFrom, testsPassed: true, utcNow);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, versionId);
        return version;
    }
}
