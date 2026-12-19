// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OwnerPrefetch.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR3 (AC-7 prefetch): inside an owner-read session the owner input cells of the WHOLE document year are read by one
/// set-based query, and the job's own writes keep that cache equal to the database (an input value in place, a calculated
/// cell over a cached input address removes it). A read in the session must equal a fresh read without a session.
/// </summary>
/// <remarks>
/// MUTATIONS: make <c>OnWritten</c> a no-op — both write tests red (the stale owner value 7 is still served); a write to an
/// instance never read in the session is handled by clearing the cache (no stale value, one more read);
/// <c>OwnerYearScopeAsync</c> returns only the needed pairs — the one-query test is red.
/// </remarks>
public sealed partial class CrossPeriodRoutedSqlTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task PR3_сесія_читає_власників_усього_року_одним_запитом()
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);

        await using var db = world.Builder.CreateContext();
        var store = Store(db, world);
        using (store.BeginOwnerReadSession())
        {
            // Every view of the year, one by one, as the steps of a chain read them.
            for (var month = 1; month <= 12; month++)
            {
                await store.ReadSliceAsync(InstanceOf(world, month), new PeriodKey(Period(month)), CancellationToken.None);
            }
        }

        Assert.Equal(1, store.OwnerQueryCount);
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PR3_власний_запис_задачі_не_лишає_застарілого_власника_в_кеші_сесії(bool calculated)
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        var ct = CancellationToken.None;
        var owner = world.Others[OwnerMonth];
        var m11 = world.Doc.MonthColumnDefIds[OwnerMonth - 1];

        await using var db = world.Builder.CreateContext();
        var store = Store(db, world);
        using (store.BeginOwnerReadSession())
        {
            Assert.Equal(7m, M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11));

            // The step of the owner period reads its own instance, then writes the owner cell (input 9, or a calculated 13 over
            // it) through the same store.
            await store.ReadSliceAsync(owner.TableInstanceId, owner.PeriodKey, ct);
            await store.ApplyAsync(
                new CellChangeSet(
                    owner.TableInstanceId,
                    [new CellRecord(
                        new CellAddress(owner.PeriodKey, owner.RowIds[0], m11), world.Doc.TableDefId,
                        new CellValueData { ValueNumeric = calculated ? 13m : 9m, IsCalculated = calculated })],
                    [], [owner.RowIds[0]], ChangedByUserId: 1, IsLateEdit: false),
                ct);

            var inSession = M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11);

            await using var freshDb = world.Builder.CreateContext();
            var fresh = M11(
                await Store(freshDb, world).ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11);

            Assert.Equal(fresh, inSession);
            Assert.NotEqual(7m, inSession);
            if (!calculated)
            {
                // Updated in place: no second owner read.
                Assert.Equal(9m, inSession);
                Assert.Equal(1, store.OwnerQueryCount);
            }
        }
    }

    private MonthRoutedCellStore Store(Ecr.Infrastructure.Persistence.EcrDbContext db, World world)
        => new(new NormalizedCellStore(db), new MonthColumnRouter(db, Config(true)), world.Metadata, db);

    private static long InstanceOf(World world, int month)
        => month == ViewMonth ? world.Doc.TableInstanceId : world.Others[month].TableInstanceId;

    private static decimal? M11(IReadOnlyList<CellRecord> cells, int column)
        => cells.Where(c => c.Address.ColumnDefId == column && !c.Value.IsCalculated).Select(c => c.Value.ValueNumeric).SingleOrDefault();
}
