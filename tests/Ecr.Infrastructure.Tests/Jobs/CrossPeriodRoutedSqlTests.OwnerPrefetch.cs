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
/// PR3 review: only a multi-period pass (year session) prefetches the year, bounded by a cell ceiling; the formula pass after
/// one edit (plain session) loads only the pairs it needs.
/// MUTATIONS: ignore the session scope (prefetch in every session) — the plain-session test is red; ignore the ceiling —
/// the ceiling test is red; make <c>OnWritten</c> a no-op — both write tests red (the stale owner value 7 is still served); a write to an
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
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            // Every view of the year, one by one, as the steps of a chain read them.
            for (var month = 1; month <= 12; month++)
            {
                await store.ReadSliceAsync(InstanceOf(world, month), new PeriodKey(Period(month)), CancellationToken.None);
            }
        }

        Assert.Equal(1, store.OwnerQueryCount);
        Assert.Equal(1, store.OwnerYearPrefetches);
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    [InlineData(false, 100_000)] // plain session: the formula pass after one edit
    [InlineData(true, 1)]        // year session over the ceiling
    public async Task PR3_без_року_або_понад_стелю_читаються_лише_потрібні_пари(bool year, int ceiling)
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        await SetCellAsync(world, Period(9), world.Doc.MonthColumnDefIds[8], 5m); // the year holds 2 owner cells > ceiling 1
        var m11 = world.Doc.MonthColumnDefIds[OwnerMonth - 1];

        await using var db = world.Builder.CreateContext();
        var store = new MonthRoutedCellStore(
            new NormalizedCellStore(db), new MonthColumnRouter(db, Config(true)), world.Metadata, db)
        {
            OwnerPrefetchMaxCells = ceiling,
        };
        using (store.BeginOwnerReadSession(prefetchYear: year))
        {
            var cells = await store.ReadSliceAsync(
                world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), CancellationToken.None);
            Assert.Equal(7m, M11(cells, m11));
        }

        Assert.Equal(0, store.OwnerYearPrefetches);

        // ✎ PR5 (review #1357 LOW): the next step's session does not probe the oversized year again — one per-pair read.
        // MUTATION: clear the oversized set at the session end — red, the probe (TOP ceiling + 1) is read again.
        if (year)
        {
            var before = store.OwnerQueryCount;
            using (store.BeginOwnerReadSession(prefetchYear: true))
            {
                var again = await store.ReadSliceAsync(
                    world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), CancellationToken.None);
                Assert.Equal(7m, M11(again, m11));
            }

            Assert.Equal(before + 1, store.OwnerQueryCount);
        }
    }

    [Fact]
    public void PR3_стеля_у_коді_дорівнює_appsettings()
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppSettingsPath()));
        var shipped = json.RootElement.GetProperty("Jobs").GetProperty("Recalculation").GetProperty("OwnerPrefetchMaxCells").GetInt32();

        Assert.Equal(MonthRoutedCellStore.DefaultOwnerPrefetchMaxCells, shipped);
    }

    private static string AppSettingsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Ecr.Api", "appsettings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("src/Ecr.Api/appsettings.json not found above the test output folder.");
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
        using (store.BeginOwnerReadSession(prefetchYear: true))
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

    /// <summary>
    /// C05: a session lasts for all months of a press, so it outlives the transactions of the months. A calculated number written over an
    /// entered one and rolled back leaves the entered one, in the session too.
    /// </summary>
    /// <remarks>MUTATION: remove only the cell from the slot instead of the slot itself (<c>OnWritten</c>) - red, the session has no number.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C05")]
    public async Task A_rolled_back_write_does_not_take_the_entered_number_out_of_the_session()
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        var ct = CancellationToken.None;
        var owner = world.Others[OwnerMonth];
        var m11 = world.Doc.MonthColumnDefIds[OwnerMonth - 1];

        await using var db = world.Builder.CreateContext();
        var store = Store(db, world);
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            Assert.Equal(7m, M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11));
            await store.ReadSliceAsync(owner.TableInstanceId, owner.PeriodKey, ct);
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                await store.ApplyAsync(
                    new CellChangeSet(
                        owner.TableInstanceId,
                        [new CellRecord(
                            new CellAddress(owner.PeriodKey, owner.RowIds[0], m11), world.Doc.TableDefId,
                            new CellValueData { ValueNumeric = 13m, IsCalculated = true })],
                        [], [owner.RowIds[0]], ChangedByUserId: 1, IsLateEdit: false),
                    ct);
                await transaction.RollbackAsync(ct);
            }

            Assert.Equal(7m, M11(await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), ct), m11));
        }
    }

    /// <summary>C05: after <c>ForgetOwnerReads</c> the open session shows what another request has written, and keeps it again.</summary>
    /// <remarks>MUTATION: <c>ForgetOwnerReads</c> does nothing - red, the session still shows 7.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C05")]
    public async Task A_session_that_forgot_reads_the_entered_number_again()
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        var m11 = world.Doc.MonthColumnDefIds[OwnerMonth - 1];

        await using var db = world.Builder.CreateContext();
        var store = Store(db, world);
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            Assert.Equal(7m, await ShownAsync());
            await SetOwnerValueAsync(world, 8m);
            store.ForgetOwnerReads();

            Assert.Equal(8m, await ShownAsync());
            Assert.Equal(8m, await ShownAsync());
            Assert.Equal(2, store.OwnerQueryCount);
        }

        async Task<decimal?> ShownAsync()
            => M11(
                await store.ReadSliceAsync(world.Doc.TableInstanceId, new PeriodKey(Period(ViewMonth)), CancellationToken.None), m11);
    }

    private MonthRoutedCellStore Store(Ecr.Infrastructure.Persistence.EcrDbContext db, World world)
        => new(new NormalizedCellStore(db), new MonthColumnRouter(db, Config(true)), world.Metadata, db);

    private static long InstanceOf(World world, int month)
        => month == ViewMonth ? world.Doc.TableInstanceId : world.Others[month].TableInstanceId;

    private static decimal? M11(IReadOnlyList<CellRecord> cells, int column)
        => cells.Where(c => c.Address.ColumnDefId == column && !c.Value.IsCalculated).Select(c => c.Value.ValueNumeric).SingleOrDefault();
}
