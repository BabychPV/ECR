// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.RunMarks.cs
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-run-marks-no-input: a recalculation writes "a number this month reads changed in another month" into the journal of the rows. No row was
/// changed: the mark is about its own month, until a run of that month that starts later.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private const string RunMarks = "fx-run-marks-no-input";

    /// <summary>March is marked: the press calculates March and the month on the screen, whatever the setting for later months is.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", RunMarks)]
    public async Task A_mark_of_a_run_wakes_only_its_own_month(bool skip)
    {
        _laterMonths = skip ? RecalculationJob.UnreadChanges.Skip : RecalculationJob.UnreadChanges.Watch;
        var (builder, document) = await ArrangeAsync();
        await JournalRowAsync(document, 202603, Baseline.AddMinutes(1), action: 3, CellChangeOrigins.ReadByOtherMonth);

        Assert.Equal([202603, 202605], (await PressAsync(builder, document, screen: 202605, Press)).Steps);
    }

    /// <summary>The run of March started after its mark and has read the number: a press within the next hour finds nothing.</summary>
    [Fact]
    [Trait("Requirement", RunMarks)]
    public async Task A_mark_that_the_run_of_its_month_took_away_wakes_nothing()
    {
        var (builder, document) = await ArrangeAsync();
        await JournalRowAsync(document, 202603, Baseline.AddMinutes(-5), action: 3, CellChangeOrigins.ReadByOtherMonth);

        Assert.Equal([202605], (await PressAsync(builder, document, screen: 202605, Press)).Steps);
    }

    /// <summary>Control, green before the repair: a marked month is out of date, no press leaves it out.</summary>
    [Fact]
    [Trait("Requirement", RunMarks)]
    public async Task A_marked_month_is_never_left_out_of_a_press()
    {
        var (builder, document) = await ArrangeAsync();
        await JournalRowAsync(document, 202604, Baseline.AddMinutes(1), action: 3, CellChangeOrigins.ReadByOtherMonth);

        Assert.Contains(202604, (await PressAsync(builder, document, screen: 202601, Press)).Steps);
    }

    /// <summary>Control, green before the repair: a row added (1), deleted (2) or restored (3) may stand in several months, so it wakes all of them.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("Requirement", RunMarks)]
    public async Task A_changed_row_still_wakes_every_month(int action)
    {
        var (builder, document) = await ArrangeAsync();
        await JournalRowAsync(document, 202603, Baseline.AddMinutes(1), action, CellChangeOrigins.UserEdit);

        Assert.Equal(Months, (await PressAsync(builder, document, screen: 202605, Press)).Steps);
    }

    /// <summary>
    /// April to June are in the plan although they read nothing that changed, and the run of April then changes a number: leaving it out would
    /// have been wrong. The mark of March must not hide that behind "needed for another reason": an administrator decides by these verdicts.
    /// </summary>
    [Fact]
    [Trait("Requirement", RunMarks)]
    public async Task A_mark_of_one_month_does_not_hide_a_wrong_skip_of_another()
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        await JournalRowAsync(document, 202603, Baseline.AddMinutes(1), action: 3, CellChangeOrigins.ReadByOtherMonth);
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => period == 202604 ? RecalculatedAsync(document, 202604, changed, at) : Task.CompletedTask);

        await CascadeAsync(builder, document, Press, 202603);

        Assert.Equal(["202604:wrong", "202605:right", "202606:right"], await VerdictsAsync());
    }

    /// <summary>May itself is marked: leaving months out would calculate it, so watching says that it reads a change.</summary>
    [Fact]
    [Trait("Requirement", RunMarks)]
    public async Task Watching_says_that_a_marked_month_reads_a_change()
    {
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        await JournalRowAsync(document, 202605, Baseline.AddMinutes(1), action: 3, CellChangeOrigins.ReadByOtherMonth);

        await CascadeAsync(builder, document, Press, 202603);

        Assert.Equal(["202604:right", "202605:read", "202606:right"], await VerdictsAsync());
    }

    /// <summary>An entry of the journal of the rows; without a row, as the marks are, when it is one of them.</summary>
    private async Task JournalRowAsync(TestDocument document, int period, DateTime at, int action, string origin)
    {
        var mark = origin == CellChangeOrigins.ReadByOtherMonth;
        var (row, key) = mark ? (0L, string.Empty) : (document.RowIds[0], "R9");
        await using var db = Sql.CreateContext();
        var written = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                                       ChangedByUserId, Origin)
            SELECT {at}, i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, {row}, {key}, {action}, 0, {origin}
              FROM doc.TableInstance AS i
             WHERE i.DocumentId = {document.DocumentId} AND i.PeriodKey = {period} AND i.TableDefId = {document.TableDefId}
            """);
        Assert.Equal(1, written);
    }
}
