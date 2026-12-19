// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.UnchangedScreen.cs
using Ecr.Application.Documents;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// S1 (SQL profile 19.12, <c>perf\RECALC-SQL-PROFILE-1219.md</c>): a month press with no input changes also recalculated every
/// later reader of its computed numbers (June — 7 months, 22 s instead of about 4 s). The screen month is always computed, but
/// later readers are woken only by a REAL change: an input change (the plan) or a change of the step's numbers (methodology
/// results or formula cells after the run). A real change still wakes them (lesson 457: "change A → B recalculated").
/// </summary>
/// <remarks>
/// MUTATIONS: put the screen month back into the closure sources in <c>ChangedMonthsAsync</c> — red
/// <see cref="Натискання_місяця_без_змін_не_будить_пізніших_читачів"/>; extend with readers in the step without checking whether
/// the numbers changed — the same test is red; skip the step result-change check — red
/// <see cref="Змінені_числа_місяця_на_екрані_будять_пізніших_читачів"/>.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>Shift of the values the fake orchestrator writes (methodology numbers change without input changes).</summary>
    private decimal _valueShift;

    [Fact]
    public async Task Натискання_місяця_без_змін_не_будить_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        var run = await PressAsync(builder, document, screen: 202603, Press);

        Assert.Equal([202603], run.Steps);
    }

    /// <summary>
    /// Press 2, identical to press 1: the unchanged March run of press 1 is newer by Id than the readers' runs, but its
    /// numbers are not (NumbersChangedRunId) — nothing wakes. After a real input change the readers wake again.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: the planner compares <c>Id</c> instead of <c>NumbersChangedRunId ?? Id</c> — red; the step does not record
    /// NumbersChangedRunId — red.
    /// </remarks>
    [Fact]
    public async Task Повторне_натискання_без_змін_не_будить_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press)).Steps);
        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(5))).Steps);

        await CellChangeAsync(document, 202603, MonthColumn(document, 3), CellChangeOrigins.UserEdit, Press.AddMinutes(10));
        Assert.Equal(
            [202603, 202604, 202605, 202606],
            (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(15))).Steps);
    }

    [Fact]
    public async Task Змінені_числа_місяця_на_екрані_будять_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);
        _valueShift = 1;

        var run = await PressAsync(builder, document, screen: 202603, Press);

        Assert.Equal([202603, 202604, 202605, 202606], run.Steps);
    }
}
