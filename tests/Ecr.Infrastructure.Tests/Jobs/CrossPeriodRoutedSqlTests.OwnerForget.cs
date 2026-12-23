// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OwnerForget.cs
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Review H1 (perf-owner-one-session), values not counts: an owner input edited by another connection while a year session is
/// open is NOT seen by the cached read (the reason the press must watch <c>doc.Document.ModifiedAt</c>), and IS seen after
/// <c>ForgetOwnerCache</c>: the month computed after the edit takes the new yearly value.
/// </summary>
/// <remarks>MUTATION: make <c>MonthRoutedCellStore.ForgetOwnerCache</c> a no-op - the last assertion is red (7 instead of 9).</remarks>
public sealed partial class CrossPeriodRoutedSqlTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task H1_правка_власника_під_відкритою_сесією_видна_лише_після_скидання_кешу()
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        var ct = CancellationToken.None;
        var m11 = world.Doc.MonthColumnDefIds[OwnerMonth - 1];

        await using var db = world.Builder.CreateContext();
        var store = Store(db, world);
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            Assert.Equal(7m, M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11));

            // A person changes the yearly value on another connection; the press' session is still open (no document lock held).
            await SetOwnerValueAsync(world, 9m);
            Assert.Equal(7m, M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11));

            store.ForgetOwnerCache();
            Assert.Equal(9m, M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11));
            Assert.Equal(1, store.OwnerCacheResets);
        }
    }
}
