// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OwnerSession.cs
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR5 part 2 (integ-recalc-owner-session, AC-1/AC-U/AC-P): one formula pass of a document over many months (the real
/// <c>FormulaRecalculationJob</c> with the real <c>MonthRoutedCellStore</c>) starts exactly ONE owner-read session — the
/// pass-wide one of <c>RecalculationSharedLoad</c>; every per-instance session of <c>ComputeAsync</c> nests in it — and reads
/// the owners a constant number of times whatever the number of months.
/// </summary>
/// <remarks>
/// MUTATION (AC-M, local, not committed): in <c>FormulaRecalculationJob.ExecuteAsync</c> create the shared load per period
/// (<c>using var stepShared = recalculation.NewSharedLoad();</c> inside the loop, passed instead of <c>shared</c>) or drop
/// <c>_ownerSession</c> in <c>RecalculationSharedLoad</c> — red: one session start (and one owner read) per instance or month.
/// The whole-document press of <c>RecalculationJob</c> is pinned by <c>YearPressSkipsUnchangedMonthsTests</c>
/// (<c>Стан_джерел_читається_раз_на_натискання</c>).
/// </remarks>
public sealed partial class CrossPeriodRoutedSqlTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    [InlineData(false)] // 4 months (1, 9, 10, 11), plain M11 formula
    [InlineData(true)]  // 12 months, M11 with neighbour offsets
    public async Task PR5_прохід_по_місяцях_відкриває_одну_сесію_власників_і_читає_їх_сталу_кількість_разів(bool fullYear)
    {
        var world = await ArrangeAsync(offsets: fullYear, fullYear: fullYear);
        await SetOwnerValueAsync(world, 7m);

        var (progress, store) = await RunJobWithStoreAsync(world, [], OwnerRequest(world), routing: true);

        // Not an empty pass: every month of the world is written (4 or 12).
        Assert.Equal(fullYear ? 12 : 4, progress.Periods.Count);

        // AC-1/AC-U: one session start for the whole pass, whatever the months.
        Assert.Equal(1, store.OwnerSessionStarts);

        // AC-P: the owner year is read once — the same single read for 4 and for 12 months.
        Assert.Equal(1, store.OwnerYearPrefetches);
        Assert.Equal(1, store.OwnerQueryCount);
    }
}
