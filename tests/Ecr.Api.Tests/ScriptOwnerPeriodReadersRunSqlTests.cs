using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// MS: НАСКРІЗНИЙ доказ прохідного перерахунку читачів колонки <c>Calculated</c> місяця з чужим власником
/// (<c>RecalculationJob.EnqueueOwnerPeriodReadersAsync</c>, версія YearWithMonthColumns, маршрутизоване зберігання).
/// Справжні <c>RecalculationJob</c> → оркестратор → <c>ScriptCalculationModule</c> → роутер → сховище результатів на
/// реальному SQL Server; у тесті підмінено лише планувальник задач: він записує поставлені coalesced-проходи, а тест
/// виконує їх тим самим справжнім завданням.
/// </summary>
/// <remarks>
/// <para>
/// Світ: документ місячного проєкту, таблиця TA «місяці в колонках» з колонками <c>IN_M01..12</c> (введення місяця),
/// <c>X_M01..12</c> (<c>Calculated</c>) і <c>ZRES</c> (<c>Calculated</c>, не місячна). Методологія-джерело S (скрипт
/// <c>output M02: kg = row.IN[2] * 2</c>) прив'язана до <c>X_M02</c>: власник місяця 2 — період 209902 (P). Методологія-читач
/// R (скрипт <c>output Z: kg = row.X[2]</c>) прив'язана до <c>ZRES</c> і читає <c>X_M02</c> у кожному періоді. Читач у
/// періоді Q (209903) бере число S з екземпляра періоду-власника P, тож прогін самого P без проходу лишив би Z(Q) старим.
/// </para>
/// <para>
/// Мутації: прибрати виклик <c>EnqueueOwnerPeriodReadersAsync</c> у <c>RecalculationJob.ExecuteAsync</c> — червоніє
/// перший тест; у <c>ReaderPassSkipAsync</c> завжди повертати <c>None</c> — див. примітку до другого тесту.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Year = 2099;
    private static readonly DateTime Now = new(Year, 1, 15, 9, 0, 0, DateTimeKind.Utc);

    private sealed record World(
        TestDocumentBuilder Builder,
        TestDocument Doc,
        IReadOnlyDictionary<int, long> Instances,
        Dictionary<int, long> Rows,
        Dictionary<int, int> InputColumns,
        string TableCode);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогін_лише_періоду_власника_ставить_прохід_і_читач_іншого_періоду_бачить_свіже_число()
    {
        var world = await ArrangeAsync();
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();

        // Базовий прогін усього документа: S(2) = 10 * 2 = 20, читач скрізь бачить 20.
        await SetInputAsync(world, month: 2, 10m);
        // Читачі періодів 1 і 3 у цьому прогоні ще не бачать числа власника (2) — їм ставиться прохід (L2b).
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 2));
        Assert.Empty(harness.Passes);

        // Правка входу ПЕРІОДУ-ВЛАСНИКА (P = 2) і прогін ЛИШЕ P.
        await SetInputAsync(world, month: 2, 30m);
        await harness.RunAsync(world, periodKey: Period(2));

        // Сам P уже свіжий; читач у Q (3) — ще ні, але прохід для нього (і для якоря 1) поставлено.
        Assert.Equal("Z|60", await ReaderValueAsync(world, 2));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal([Period(1), Period(3)], harness.Passes.Select(p => p.PeriodKey!.Value).Order().ToArray());
        Assert.All(harness.Passes, p => Assert.True(p.ForeignOwnerPass));

        // Виконуємо поставлені проходи справжнім завданням: число читача в Q свіже.
        await harness.RunPassesAsync(world);
        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        Assert.Equal("Z|60", await ReaderValueAsync(world, 1));
        Assert.Empty(harness.Passes);   // прохід нових не ставить
    }

    /// <summary>
    /// fx-recalc-owner-readers-cut (AC-D): with more than 5 000 bindings in the month-routed table a press of ONE month gives
    /// every month the numbers of a full recalculation. The reader pass used to read the first 5 000 bindings only, the
    /// reader's binding (the largest column id) was beyond the cut, and the other months kept the old number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-recalc-owner-readers-cut")]
    public async Task Above_five_thousand_bindings_a_month_press_gives_the_numbers_of_a_full_recalculation()
    {
        var world = await ArrangeAsync(olderBindings: 5_001);
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();

        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);

        await SetInputAsync(world, month: 2, 30m);
        await harness.RunAsync(world, periodKey: Period(2));
        await harness.RunPassesAsync(world);
        string[] pressed = [await ReaderValueAsync(world, 1), await ReaderValueAsync(world, 2), await ReaderValueAsync(world, 3)];

        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        string[] full = [await ReaderValueAsync(world, 1), await ReaderValueAsync(world, 2), await ReaderValueAsync(world, 3)];

        Assert.Equal("full run: Z|60, Z|60, Z|60", "full run: " + string.Join(", ", full));
        Assert.Equal("month press: Z|60, Z|60, Z|60", "month press: " + string.Join(", ", pressed));
    }

    /// <summary>
    /// fx-recalc-owner-readers-cut (review M1): an edit and then a run of the WHOLE document, with no month press before it.
    /// A full run queues the reader months from what the scripts really read, not from the list that was cut.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-recalc-owner-readers-cut")]
    public async Task Above_five_thousand_bindings_a_full_run_after_an_edit_gives_the_right_numbers()
    {
        var world = await ArrangeAsync(olderBindings: 5_001);
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();

        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);

        await SetInputAsync(world, month: 2, 30m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);

        string[] full = [await ReaderValueAsync(world, 1), await ReaderValueAsync(world, 2), await ReaderValueAsync(world, 3)];
        Assert.Equal(["Z|60", "Z|60", "Z|60"], full);
    }

    /// <summary>
    /// fx-recalc-owner-readers-cut (review M2): a reader month whose pass did not run keeps the old number. It was not listed as out of date,
    /// because only the month's own edits were looked at; since fx-missed-month-looks-current the run that changed the number says so.
    /// </summary>
    [Fact]
    [Trait("Requirement", Missed)]
    public async Task A_reader_month_whose_pass_did_not_run_is_out_of_date_with_the_old_number()
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);

        await SetInputAsync(world, month: 2, 30m);
        await using (var db = world.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin)
                VALUES ({Now.AddMinutes(1)}, {Period(2)}, {world.Doc.DocumentId}, {world.Rows[2]}, N'R1', {world.InputColumns[2]},
                        N'10', N'30', 1, {CellChangeOrigins.UserEdit})
                """);
        }

        Assert.Equal([Period(2)], await StaleMonthsAsync(world));   // the edited month itself is shown as out of date

        // The press of month 2, later than the edit; the queued reader passes are NOT executed (as when they are lost).
        await using var later = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await later.RefreshRegistryAsync();
        await later.RunAsync(world, periodKey: Period(2));

        Assert.Equal("Z|60", await ReaderValueAsync(world, 2));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 1));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal([Period(1), Period(3)], await StaleMonthsAsync(world));
    }

    /// <summary>
    /// A recalculation of the year with the queue in memory: every month starts when the year started. March is calculated after February and
    /// reads its new number, so it is up to date; January was calculated before February and waits for its pass.
    /// </summary>
    [Fact]
    [Trait("Requirement", Missed)]
    public async Task A_recalculation_of_the_year_leaves_no_later_month_out_of_date()
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await using (var harness = NewHarness())
        {
            await harness.RefreshRegistryAsync();
            await SetInputAsync(world, month: 2, 10m);
            await harness.RunAsync(world, periodKey: null);
            await harness.RunPassesAsync(world);
        }

        Assert.Empty(await StaleMonthsAsync(world));
        await SetInputAsync(world, month: 2, 30m);
        await using var later = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await later.RefreshRegistryAsync();
        await later.RunAsync(world, periodKey: null);

        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        Assert.DoesNotContain(Period(3), await StaleMonthsAsync(world));
        await later.RunPassesAsync(world);
        Assert.Empty(await StaleMonthsAsync(world));
    }

    private static async Task<int[]> StaleMonthsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var stale = await new DocumentCalcStatusStore(db).StaleMonthsAsync(
            world.Doc.DocumentId, world.Doc.ProjectId, Period(1), Year, CancellationToken.None);
        return [.. stale.Select(m => m.PeriodKey)];
    }

    /// <summary>
    /// Затверджений аркуш читача в Q: прохід його не перераховує (число лишається 20), аркуш отримує запис
    /// <c>SkippedApproved</c>; після Reopen і перерахунку число свіже. Якір (1) тримає те саме число: значення року одне, і Q його показує.
    /// </summary>
    /// <remarks>
    /// Мутація «затверджене не пропускати»: у <c>ReaderPassSkipAsync</c> повертати <c>None</c> — прохід Q ставиться, а
    /// запис <c>SkippedApproved</c> тоді пише лише сам прохід (його зупиняє загальний гейт запису); докази — у звіті до коміту.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Затверджений_аркуш_читача_в_іншому_періоді_не_перераховується_а_після_Reopen_свіжий()
    {
        var world = await ArrangeAsync();
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();

        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));

        // Аркуш TA у Q (3) затверджено.
        await using (var db = world.Builder.CreateContext())
        {
            var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(3));
            state.Submit(userId: 5, Now);
            state.Approve(userId: 6, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        await SetInputAsync(world, month: 2, 30m);
        await harness.RunAsync(world, periodKey: Period(2));
        await harness.RunPassesAsync(world);

        // Затверджений Q — старе число й позначка «пропущено». ZRES — одне значення на рік: його показує й затверджений Q,
        // тож і в якорі лишається те саме число (слово власника 24.12), доки Q не відкрито.
        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal("Z|20", await ReaderValueAsync(world, 1));
        Assert.Equal(1, await SkippedMarksAsync(world, 3));
        Assert.Equal(0, await SkippedMarksAsync(world, 1));

        // Reopen → перерахунок Q: число свіже.
        await using (var db = world.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(s =>
                s.DocumentId == world.Doc.DocumentId && s.SheetDefId == world.Doc.SheetDefId && s.PeriodKey == Period(3));
            state.Reopen(userId: 6, "правка", Now);
            await db.SaveChangesAsync();
        }

        await harness.RunAsync(world, periodKey: Period(3));
        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        await harness.RunAsync(world, periodKey: Period(1));
        Assert.Equal("Z|60", await ReaderValueAsync(world, 1));
    }

    /// <summary>
    /// fx-approved-month-mark MED1 (owner, 24.12): the number of a methodology in an approved month stays when an earlier month it reads
    /// changes, and the document says so. The open month gets no mark; the mark goes when the month is returned and calculated.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task An_approved_month_whose_methodology_reads_a_changed_month_is_marked()
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        await using (var db = world.Builder.CreateContext())
        {
            var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(3));
            state.Submit(userId: 5, Now);
            state.Approve(userId: 6, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        Assert.Empty(await harness.OutOfDateAsync(world, 3));

        // The month read is changed twice.
        foreach (var (before, value, minutes) in new[] { (10m, 30m, 1), (30m, 40m, 2) })
        {
            await SetInputAsync(world, month: 2, value);
            await JournalAsync(
                world, month: 2, before.ToString(CultureInfo.InvariantCulture), value.ToString(CultureInfo.InvariantCulture), minutes);
            await harness.RunAsync(world, periodKey: Period(2));
            await harness.RunPassesAsync(world);
        }

        // The result is one number of the whole year: the approved March shows it, so January keeps it too until March is returned.
        Assert.Equal(("Z|20", "Z|20"), (await ReaderValueAsync(world, 3), await ReaderValueAsync(world, 1)));
        Assert.Equal((Period(3), false, "approved"), Assert.Single(await harness.OutOfDateAsync(world, 3)));
        Assert.DoesNotContain(await harness.OutOfDateAsync(world, 1), m => m.Reason == "approved");
        await using (var db = world.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(s => s.DocumentId == world.Doc.DocumentId && s.PeriodKey == Period(3));
            state.Reopen(userId: 6, "correction", Now);
            await db.SaveChangesAsync();
        }

        await harness.RunAsync(world, periodKey: Period(3));
        Assert.Equal("Z|80", await ReaderValueAsync(world, 3));
        Assert.DoesNotContain(await harness.OutOfDateAsync(world, 3), m => m.Reason == "approved");
        await harness.RunAsync(world, periodKey: Period(1));
        Assert.Equal("Z|80", await ReaderValueAsync(world, 1));
    }

    /// <summary>
    /// While March is approved, January keeps the result of the whole year, because March shows it too, and calculates the result of its own
    /// column again, because no other month shows that one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-result-approved-month")]
    public async Task An_approved_month_holds_the_result_of_the_year_but_not_the_one_of_january_alone()
    {
        var world = await ArrangeAsync();
        await using (var db = world.Builder.CreateContext())
        {
            var ofJanuary = await db.ColumnDefs.Where(c => c.TableDefId == world.Doc.TableDefId && c.IsMonthColumn && c.MonthNumber == 1
                                                           && c.DataType == CellDataType.Calculated)
                .Select(c => c.Id).SingleAsync();
            var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await PublishAsync(
                world.Builder, world.Doc, unitId, "J" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
                "rows from " + world.TableCode + ";\noutput J: kg = row.IN[2] * 3;", "J", ofJanuary);
        }

        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        Assert.Equal(("Z|20", "J|30"), (await ReaderValueAsync(world, 1), await ReaderValueAsync(world, 1, "J")));
        await ApproveAsync(world, 3);

        await SetInputAsync(world, month: 2, 40m);
        await harness.RunAsync(world, periodKey: Period(2));
        await harness.RunPassesAsync(world);
        await harness.RunAsync(world, periodKey: Period(1));

        Assert.Equal(("Z|20", "J|120"), (await ReaderValueAsync(world, 1), await ReaderValueAsync(world, 1, "J")));
    }

    // ── fx-approved-month-mark: two states are compared, nothing is written ──────────
    // The mark of March: a value of an earlier month that its methodology may read is not the one it was at the approval.

    /// <summary>
    /// A run that changes a methodology number (here: an input changed past the journal) marks the approved months that read it, January
    /// too: its script takes the number of February. A run that changes nothing marks nothing.
    /// </summary>
    /// <remarks>
    /// The test said "marks nothing" before fx-approved-month-later-input: the numbers of a run were not known to the mark, so an approved month
    /// looked current next to a number that was another one now.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_recalculation_that_changes_a_number_marks_the_approved_months_that_read_it()
    {
        var world = await ArrangeAsync();
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, periodKey: null);
        await harness.RunPassesAsync(world);
        await ApproveAsync(world, 1);
        await ApproveAsync(world, 3);

        await harness.RunAsync(world, periodKey: Period(2));
        Assert.Empty(await MarkedAsync(world));
        await SetInputAsync(world, month: 2, 20m);
        await harness.RunAsync(world, periodKey: Period(2));

        Assert.Equal([Period(1), Period(3)], await MarkedAsync(world));
    }

    /// <summary>
    /// No run is needed, so a failed or cancelled one loses nothing. January is named too since fx-approved-month-later-input: its script reads
    /// February; an earlier month that does not read it stays unnamed (Work_in_a_later_month_marks_an_approved_one_only_if_it_may_read_it).
    /// </summary>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns)]
    [InlineData(TemplateLayout.PerMonthCopies)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_changed_value_marks_the_approved_months_that_read_it_without_any_run(TemplateLayout layout)
    {
        var world = await ArrangeAsync(layout: layout);
        await ApproveAsync(world, 1);
        await ApproveAsync(world, 3);

        await JournalAsync(world, month: 2, "10", "11", minutes: 1);

        Assert.Equal([Period(1), Period(3)], await MarkedAsync(world));
    }

    /// <summary>The table of the month becomes that of a copy of the sheet, and the copy is approved.</summary>
    private static async Task ApproveCopyAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        (await db.SheetDefs.SingleAsync(s => s.Id == world.Doc.SheetDefId)).SetCopyable(true);
        if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == world.Doc.DocumentId && s.SheetDefId == world.Doc.SheetDefId))
        {
            db.DocumentSheets.Add(new DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId));
        }

        await db.SaveChangesAsync();
        var copy = (await new DocumentSheetCopyStore(db)
            .AddCopyAsync(world.Doc.DocumentId, world.Doc.SheetDefId, CancellationToken.None)).SheetCopyId;
        var instance = world.Instances[month];
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.TableInstance SET SheetCopyId = {copy} WHERE PeriodKey = {Period(month)} AND Id = {instance}");
        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month), copy);
        state.Submit(userId: 5, Now);
        state.Approve(userId: 6, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>The approved sheet of the month is a copy: no methodology calculates it, so nothing it holds is made of what one reads.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task An_approved_copy_of_a_sheet_is_not_marked_by_what_a_methodology_reads()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 1);
        await ApproveCopyAsync(world, 3);

        Assert.Empty(await MarkedAsync(world));
        await JournalAsync(world, month: 2, "10", "11", minutes: 1);

        // January is approved as the original and is marked by the same change.
        Assert.Equal([Period(1)], await MarkedAsync(world));
    }

    /// <summary>
    /// The mark is read when a document is opened, so its price has a ceiling: only the newest records of a month are looked at, and a month
    /// with more of them and no difference there is named.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task Reading_the_mark_does_not_grow_with_the_journal()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        // Records of another document first: the trees of the journal have their depth before the first reading.
        await UnchangedRecordsAsync(world, from: 0, count: 20_000, world.Doc.DocumentId + 1_000_000);

        await UnchangedRecordsAsync(world, from: 0, count: 500, world.Doc.DocumentId);
        var (marked, few) = await CountReadsAsync(world);
        Assert.Empty(marked);

        await UnchangedRecordsAsync(world, from: 500, count: 4_500, world.Doc.DocumentId);
        (marked, var full) = await CountReadsAsync(world);
        Assert.Equal([Period(3)], marked);

        await UnchangedRecordsAsync(world, from: 5_000, count: 15_000, world.Doc.DocumentId);
        (marked, var many) = await CountReadsAsync(world);
        Assert.Equal([Period(3)], marked);

        // Four times the records: reading them all would cost four times the pages.
        Assert.True(few > 0 && many <= full * 2, $"reads of the journal: 500 records {few}, 5,000 {full}, 20,000 {many}");
    }

    /// <summary>The rule "a month with too many records to look at is named" holds also when they are all calculation errors.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_month_with_too_many_error_records_to_look_at_is_named()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        await UnchangedRecordsAsync(world, from: 0, count: 2_100, world.Doc.DocumentId, CellChangeOrigins.CalcError);

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>A kept answer costs a look at the newest record of each earlier month, also of a month that has none.</summary>
    /// <remarks>
    /// The first call after the records were written is named, not measured: the server renews the statistics of the journal with it, once for the
    /// database (7,000 pages after 50,000 records, 460 with the renewal switched off).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task Reading_a_kept_mark_does_not_read_the_journal_of_others()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        await UnchangedRecordsAsync(world, from: 0, count: 10_000, world.Doc.DocumentId + 2_000_000);
        await UnchangedRecordsAsync(world, from: 0, count: 50, world.Doc.DocumentId);
        using var cache = new CountingCache();
        await MarkedAsync(world, cache);
        var (smallFirst, small) = await SessionReadsAsync(world, cache);

        await UnchangedRecordsAsync(world, from: 10_000, count: 50_000, world.Doc.DocumentId + 2_000_000);
        var (largeFirst, large) = await SessionReadsAsync(world, cache);

        Assert.Equal(1, cache.Kept);
        // The same ceiling at six times the journal of others: it does not grow with them.
        Assert.True(
            small is > 0 and <= 300 && large <= 300,
            $"pages read for a kept answer: {small} next to 10,000 records of another document, {large} next to 60,000 "
            + $"(the first call after the records were written: {smallFirst}, {largeFirst})");
    }

    /// <summary>
    /// Ten people have the document open while the open month is edited: one comparison for all of them. A change of an earlier
    /// month costs one more, however many wait for it.
    /// </summary>
    /// <remarks>
    /// The first edit costs one of its own: with an empty journal nobody looked which later months the approved sheet reads. Not so when a library that
    /// somebody imports has a version newer than the approval, one of another test in the same database: then the first answer has looked already. The
    /// nine edits after it cost none, because the sheet does not read March.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task Ten_readers_and_ten_edits_of_the_open_month_cost_one_comparison()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 2);
        using var cache = new CountingCache();
        Task<int[][]> TenAsync() => Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => MarkedAsync(world, cache))));

        await TenAsync();
        Assert.Equal(1, cache.Kept);
        var kept = 0;
        for (var edit = 1; edit <= 10; edit++)
        {
            await JournalAsync(world, month: 3, "10", "11", minutes: edit);
            Assert.All(await TenAsync(), Assert.Empty);
            kept = edit == 1 ? cache.Kept : kept;
            Assert.True(
                cache.Kept == kept && kept <= 2,
                $"after edit {edit} of March ten readers have cost {cache.Kept} comparisons: 1 before it, {kept} after the first edit, at most 2 allowed");
        }

        await JournalAsync(world, month: 1, "10", "11", minutes: 11);
        Assert.All(await TenAsync(), marked => Assert.Equal([Period(2)], marked));
        Assert.Equal(kept + 1, cache.Kept);
    }

    /// <summary>Data entry in a month after the last approved one cannot change the answer, so the kept one stays.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_record_after_the_last_approved_month_does_not_throw_the_kept_answer_away()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 2);
        using var cache = new CountingCache();
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Equal(1, cache.Kept);

        // The first record ever: only now it is looked which later months the approved sheet reads, unless a newer version of a library that another
        // test left in the database had it looked at before.
        await JournalAsync(world, month: 3, "10", "11", minutes: 1);
        Assert.Empty(await MarkedAsync(world, cache));
        var kept = cache.Kept;
        Assert.InRange(kept, 1, 2);

        await JournalAsync(world, month: 3, "11", "12", minutes: 2);
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Equal(kept, cache.Kept);

        await JournalAsync(world, month: 1, "10", "11", minutes: 3);
        Assert.Equal([Period(2)], await MarkedAsync(world, cache));
        Assert.Equal(kept + 1, cache.Kept);
    }

    /// <summary>A value changed before the approval is part of what was approved.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_value_changed_just_before_the_approval_marks_nothing()
    {
        var world = await ArrangeAsync();
        await JournalAsync(world, month: 2, "10", "11", minutes: -1);
        await ApproveAsync(world, 3);

        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>Changed and changed back, or written again unchanged: the states are equal. The kept answer follows the journal.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_value_changed_back_marks_nothing()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await JournalAsync(world, month: 2, "7", "7", minutes: 1);
        Assert.Empty(await MarkedAsync(world, cache));
        await JournalAsync(world, month: 2, "10", "11", minutes: 2);
        // The first record after the approval holds 7, so 11 differs.
        Assert.Equal([Period(3)], await MarkedAsync(world, cache));
        await JournalAsync(world, month: 2, "11", "7", minutes: 3);
        Assert.Empty(await MarkedAsync(world, cache));
        // The same number written otherwise is no change.
        await JournalAsync(world, month: 2, "7", "7.00", minutes: 4);
        Assert.Empty(await MarkedAsync(world, cache));
    }

    /// <summary>After an administrator calculated the approved month again, only later changes count, also after a plain run.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_recalculation_of_the_approved_month_is_the_new_reference()
    {
        var world = await ArrangeAsync();
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await SetInputAsync(world, month: 2, 10m);
        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 2, "10", "11", minutes: 1);
        Assert.Equal([Period(3)], await MarkedAsync(world));

        await using (var db = world.Builder.CreateContext())
        {
            var correlation = RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, Period(3));
            var entityType = RecalculationSkips.AuditEntityType;
            var operation = RecalculationSkips.AuditRecalculatedApproved;
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId, CorrelationId)
                 VALUES ({Now.AddMinutes(2)}, 0, {entityType}, {world.Doc.SheetDefId}, 0, {operation}, 7, {correlation})
                 """);
        }

        Assert.Empty(await MarkedAsync(world));
        await harness.RunAsync(world, periodKey: Period(2));
        Assert.Empty(await MarkedAsync(world));

        await JournalAsync(world, month: 2, "11", "12", minutes: 3);
        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>Only a column that the approved month may read counts.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task A_changed_input_marks_only_a_month_that_reads_it()
    {
        var world = await ArrangeAsync();
        // The recorded reads: the source takes nothing of the table, the reader the X of other months.
        await ReadsAsync(world, "M02", MethodologyReadField.RecordedMarker, otherMonths: false);
        await ReadsAsync(world, "Z", MethodologyReadField.RecordedMarker, otherMonths: false);
        await ReadsAsync(world, "Z", "X", otherMonths: true);
        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 2, "10", "11", minutes: 1);

        Assert.Empty(await MarkedAsync(world));

        // The source now takes the IN of its own month: its number of February may differ, and March reads it.
        await ReadsAsync(world, "M02", "IN", otherMonths: false);

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    private static async Task JournalAsync(World world, int month, string? before, string after, int minutes, long? row = null)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(minutes)}, {Period(month)}, {world.Doc.DocumentId}, {row ?? world.Rows[month]}, N'r', {world.InputColumns[month]},
                     {before}, {after}, 7, N'Import')
             """);
    }

    /// <summary>Records of February that leave their cells as they were, on 300 rows of the column the methodologies read.</summary>
    private static async Task UnchangedRecordsAsync(World world, int from, int count, long documentId, string origin = "Import")
    {
        await using var db = world.Builder.CreateContext();
        db.Database.SetCommandTimeout(120);
        var (period, column, start) = (Period(2), world.InputColumns[2], Now.AddMinutes(1));
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             SELECT TOP ({count}) DATEADD(millisecond, n.N, CONVERT(datetime2(3), {start})), {period}, {documentId}, 900000000 + n.N % 300, N'r',
                    {column}, N'7', N'7', 7, {origin}
               FROM (SELECT {from} - 1 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                       FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
              ORDER BY n.N
             """);
    }

    /// <summary>The marked months and the pages of the journal read for them.</summary>
    /// <summary>
    /// All logical reads of one reading of the mark, from the counter of the session: the messages of STATISTICS IO of a single
    /// query are lost when its reader is closed.
    /// </summary>
    private static async Task<(long First, long Next)> SessionReadsAsync(World world, IMemoryCache cache)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.OpenConnectionAsync();

        async Task<long> SoFarAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();

        // The first call after a bulk insert also pays for the statistics and the plan the server renews: that is once, not per reading.
        async Task<long> OneAsync()
        {
            var before = await SoFarAsync();
            await new DocumentCalcStatusStore(db, cache: cache).ApprovedReadsChangedAsync(world.Doc.DocumentId, default);
            return await SoFarAsync() - before;
        }

        var first = await OneAsync();

        // The kept answer is the same question each time, so the smallest of several counts.
        var (next, _) = await PagesOf.SmallestAsync(db, async () =>
        {
            await new DocumentCalcStatusStore(db, cache: cache).ApprovedReadsChangedAsync(world.Doc.DocumentId, default);
            return true;
        });
        return (first, next);
    }

    private static async Task<(int[] Marked, long Reads)> CountReadsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.OpenConnectionAsync();
        var reads = 0L;
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => reads += Regex
            .Matches(e.Message, @"'CellChange'\. Scan count \d+, logical reads (\d+)")
            .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        await db.Database.ExecuteSqlRawAsync("SET STATISTICS IO ON");
        var marked = await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(world.Doc.DocumentId, default);
        return ([.. marked.Select(m => m.PeriodKey).Order()], reads);
    }

    /// <summary>Counts the answers put into the cache: one per comparison.</summary>
    private sealed class CountingCache : IMemoryCache
    {
        private readonly MemoryCache _inner = new(new MemoryCacheOptions());

        private int _kept;

        public int Kept => Volatile.Read(ref _kept);

        public ICacheEntry CreateEntry(object key)
        {
            Interlocked.Increment(ref _kept);
            return _inner.CreateEntry(key);
        }

        public bool TryGetValue(object key, out object? value) => _inner.TryGetValue(key, out value);

        public void Remove(object key) => _inner.Remove(key);

        public void Dispose() => _inner.Dispose();
    }

    private static async Task<int[]> MarkedAsync(World world, IMemoryCache? cache = null)
    {
        await using var db = world.Builder.CreateContext();
        var marked = await new DocumentCalcStatusStore(db, cache: cache).ApprovedReadsChangedAsync(world.Doc.DocumentId, default);
        return [.. marked.Select(m => m.PeriodKey).Order()];
    }

    /// <summary>
    /// What a publication records of the two scripts: the source reads the IN and the reader the X of any month. Without it a script counts as
    /// reading every column, its own result of the year too.
    /// </summary>
    private static async Task RecordReadsAsync(World world)
    {
        foreach (var (output, field) in new[] { ("M02", "IN"), ("Z", "X") })
        {
            await ReadsAsync(world, output, MethodologyReadField.RecordedMarker, otherMonths: false);
            await ReadsAsync(world, output, field, otherMonths: true);
        }
    }

    /// <summary>Records a field read of the methodology bound with <paramref name="output"/>, as publication does.</summary>
    private static async Task ReadsAsync(World world, string output, string field, bool otherMonths)
    {
        await using var db = world.Builder.CreateContext();
        var reader = await db.CalculationBindings
            .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == output)
            .Select(b => b.MethodologyId)
            .SingleAsync();
        var version = await db.MethodologyVersions.Where(v => v.MethodologyId == reader).Select(v => v.Id).SingleAsync();
        db.MethodologyReadFields.Add(new MethodologyReadField(version, field, otherMonths));
        await db.SaveChangesAsync();
    }

    private static async Task ApproveAsync(World world, int month, DateTime? at = null)
    {
        await using var db = world.Builder.CreateContext();
        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month));
        state.Submit(userId: 5, at ?? Now);
        state.Approve(userId: 6, at ?? Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    // ── читання ──────────────────────────────────────────────────────────

    /// <summary>Результат читача (вихід Z) у періоді: <c>Z|число</c>.</summary>
    private static async Task<string> ReaderValueAsync(World world, int month, string output = "Z")
    {
        await using var db = world.Builder.CreateContext();
        var rows = await new CalculationResultStore(db, new TestClock(Now))
            .ReadCurrentAsync(world.Doc.DocumentId, Period(month), default);
        var z = rows.Where(r => r.OutputCode == output && r.TableInstanceId == world.Instances[month]).ToList();
        if (z.Count != 1)
        {
            return $"{output}×{z.Count}";
        }

        return FormattableString.Invariant($"{output}|{z[0].Value:0.####}");
    }

    private static async Task<int> SkippedMarksAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var correlation = RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month));
        var entityType = RecalculationSkips.AuditEntityType;
        var operation = RecalculationSkips.AuditSkippedApproved;
        return await db.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.StructureChange
                 WHERE EntityType = {entityType} AND Operation = {operation} AND CorrelationId = {correlation}
                """)
            .SingleAsync();
    }

    private static async Task SetInputAsync(World world, int month, decimal value)
    {
        await using var db = world.Builder.CreateContext();
        var column = world.InputColumns[month];
        var rowId = world.Rows[month];
        var cell = await db.CellValues.SingleOrDefaultAsync(c =>
            c.PeriodKeyValue == Period(month) && c.TableRowId == rowId && c.ColumnDefId == column);
        if (cell is null)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(Key(month), rowId, column), world.Doc.TableDefId, new CellValueData { ValueNumeric = value }));
        }
        else
        {
            cell.Apply(new CellValueData { ValueNumeric = value });
        }

        await db.SaveChangesAsync();
    }

    // ── стенд ────────────────────────────────────────────────────────────

    private async Task<World> ArrangeAsync(int olderBindings = 0, TemplateLayout layout = TemplateLayout.YearWithMonthColumns)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 0);

        var instances = new Dictionary<int, long> { [1] = doc.TableInstanceId };
        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0] };
        for (var p = 2; p <= 3; p++)
        {
            var other = await builder.AddPeriodInstanceAsync(doc, Key(p));
            instances[p] = other.TableInstanceId;
            rows[p] = other.RowIds[0];
        }

        var inputs = new Dictionary<int, int>();
        int sourceColumn;
        int resultColumn;
        string tableCode;
        int unitId;
        await using (var db = builder.CreateContext())
        {
            foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
            {
                period.AdvanceTo(PeriodState.Open, Now);
            }

            var table = await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId);
            tableCode = table.Code;
            // fx-recalc-owner-readers-cut: columns bound earlier — smaller ids than the source and the reader columns.
            db.ColumnDefs.AddRange(Enumerable.Range(1, olderBindings).Select(i => new ColumnDef(
                table.Id, EcrCode.Create("OLD_" + i.ToString("00000", CultureInfo.InvariantCulture)), Name("OLD"), 1000 + i,
                CellDataType.Calculated)));
            await db.SaveChangesAsync();

            var columns = new List<ColumnDef>();
            for (var m = 1; m <= 12; m++)
            {
                var input = new ColumnDef(table.Id, EcrCode.Create(Code("IN", m)), Name("IN"), 10 + m, CellDataType.Decimal);
                input.SetMonth(true, (byte)m);
                var calculated = new ColumnDef(table.Id, EcrCode.Create(Code("X", m)), Name("X"), 30 + m, CellDataType.Calculated);
                calculated.SetMonth(true, (byte)m);
                columns.Add(input);
                columns.Add(calculated);
            }

            var result = new ColumnDef(table.Id, EcrCode.Create("ZRES"), Name("ZRES"), 99, CellDataType.Calculated);
            columns.Add(result);
            db.ColumnDefs.AddRange(columns);
            await db.SaveChangesAsync();

            for (var m = 1; m <= 12; m++)
            {
                inputs[m] = columns.Single(c => c.Code == Code("IN", m)).Id;
            }

            sourceColumn = columns.Single(c => c.Code == Code("X", 2)).Id;
            resultColumn = result.Id;
            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)layout} WHERE Id = {doc.TemplateVersionId}");
        }

        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var source = await PublishAsync(
            builder, doc, unitId, "S" + tag, "rows from " + tableCode + ";\noutput M02: kg = row.IN[2] * 2;",
            "M02", sourceColumn);
        var reader = await PublishAsync(
            builder, doc, unitId, "R" + tag, "rows from " + tableCode + ";\noutput Z: kg = row.X[2];", "Z", resultColumn);

        if (olderBindings > 0)
        {
            await BindOlderColumnsAsync(builder, doc, unitId, "F" + tag, tableCode, olderBindings);
        }

        await using (var db = builder.CreateContext())
        {
            // Залежність читача від джерела — те, що пише матеріалізація публікації (ScriptMaterializer).
            db.MethodologyDependencies.Add(new MethodologyDependency(reader.MethodologyId, source.MethodologyId));
            await db.SaveChangesAsync();
        }

        return new World(builder, doc, instances, rows, inputs, tableCode);
    }

    /// <summary>A third published methodology whose one output is bound to every <c>OLD_*</c> column of the table.</summary>
    private static async Task BindOlderColumnsAsync(
        TestDocumentBuilder builder, TestDocument doc, int unitId, string key, string tableCode, int count)
    {
        await using var db = builder.CreateContext();
        var first = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == doc.TableDefId && c.Code.StartsWith("OLD_"))
            .MinAsync(c => c.Id);
        var other = await PublishAsync(
            builder, doc, unitId, key, "rows from " + tableCode + ";\noutput F: kg = row.IN[1];", "F", first);
        var bound = await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
             SELECT c.TableDefId, c.Id, {other.MethodologyId}, N'F', N'{"{}"}', 1
             FROM cfg.ColumnDef c
             WHERE c.TableDefId = {doc.TableDefId} AND c.Code LIKE N'OLD[_]%' AND c.Id <> {first}
             """);
        Assert.Equal(count - 1, bound);

        // The third methodology reads only its own inputs: without a recorded field list it would count as "reads anything",
        // wake every month by itself and hide the cut.
        db.MethodologyReadFields.Add(new MethodologyReadField(other.VersionId, MethodologyReadField.RecordedMarker, otherMonths: false));
        await db.SaveChangesAsync();
        await db.MethodologyReadTables.Where(t => t.MethodologyVersionId == other.VersionId).ExecuteDeleteAsync();
    }

    /// <summary>
    /// Публікує версію-скрипт: текст через домен, вихід і прив'язка напряму, ТАБЛИЦІ ЧИТАННЯ — ті, що дає справжній
    /// компілятор (<c>CompiledScript.ReadTables</c>), як і матеріалізація публікації.
    /// </summary>
    private static async Task<(int MethodologyId, int VersionId)> PublishAsync(
        TestDocumentBuilder builder, TestDocument doc, int unitId, string key, string text, string output, int columnId,
        Func<string, CompiledScript?>? library = null)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false, library));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create("SC" + key), Name("script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var outputRow = new MethodologyOutput(version.Id, EcrCode.Create(output), unitId, 1);
        outputRow.SetPerSubstance(false);
        db.MethodologyOutputs.Add(outputRow);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, columnId, methodology.Id, output, "{}"));
        foreach (var code in compiled.Script!.ReadTables)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, code));
        }

        await db.SaveChangesAsync();
        return (methodology.Id, version.Id);
    }

    private Harness NewHarness() => new(sql.ConnectionString, Now);

    /// <summary>Every look at the clock is a little later than the one before, as in a real run.</summary>
    private sealed class RunningClock(TestClock clock) : Ecr.Domain.Abstractions.IClock
    {
        public DateTime UtcNow
        {
            get
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
                return clock.UtcNow;
            }
        }
    }

    /// <summary>Справжній контейнер; планувальник записує coalesced-проходи замість Quartz.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly TestClock _clock;
        private readonly Queue<object?> _formulas = [];

        /// <param name="connectionString">The database.</param>
        /// <param name="now">The moment of the clock.</param>
        /// <param name="running">The clock goes on with every reading.</param>
        /// <param name="allMonthColumns">The setting of <see cref="MonthColumnRouter"/>.</param>
        /// <param name="keepsRuns">
        /// Replaced runs stay, for a test that counts them. A host removes such a run right after the switch, so the number of the rows stays the same.
        /// </param>
        /// <param name="replace">Puts a service of the test in the place of a real one.</param>
        public Harness(
            string connectionString, DateTime now, bool running = false, bool allMonthColumns = false, bool keepsRuns = false,
            Action<IServiceCollection>? replace = null)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Ecr"] = connectionString,
                    [MonthColumnRouter.EnabledKey] = allMonthColumns ? "true" : null,
                    [SupersededPurgeOptions.EnabledKey] = keepsRuns ? "false" : null,
                })
                .Build();

            var scheduler = Substitute.For<IBackgroundJobScheduler>();
            scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
                    Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns(call =>
                {
                    // Coalesced: одна задача на ціль; нова постановка заміняє ту, що чекає.
                    var target = call.ArgAt<string>(0);
                    var request = (RecalculationRequest)call.ArgAt<object?>(1)!;
                    // The one that waits keeps its place, and the history of the passes is merged, as both queues do it.
                    Queue[target] = Queue.TryGetValue(target, out var waiting)
                        ? request with { ReaderPasses = ReaderPassHistory.Union(waiting.ReaderPasses, request.ReaderPasses) }
                        : request;
                    return Task.FromResult("job-" + target);
                });
            scheduler.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                    Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns(call =>
                {
                    _formulas.Enqueue(call.ArgAt<object?>(1));
                    return Task.FromResult("formulas-" + call.ArgAt<string>(0));
                });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration); // As a host does it.
            services.AddEcrInfrastructure(configuration);
            services.AddEcrCalculations();
            services.AddEcrApplication();
            services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
            _clock = new TestClock(now);
            services.AddSingleton<Ecr.Domain.Abstractions.IClock>(running ? new RunningClock(_clock) : _clock);
            services.AddSingleton(scheduler);

            // ⛔ Kept revisions are read again after five seconds of the real clock. On a slow machine that falls into a measured step, and its number of
            // commands says how fast the machine is. Here a revision is read once; every harness starts with an empty memory.
            services.AddSingleton(new CacheLifetimes(CacheLifetimes.Default.Metadata, CacheLifetimes.Default.AccessProfile, TimeSpan.FromHours(1)));
            replace?.Invoke(services);
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
            StandaloneQuartz.DetachLog();
        }

        public OrderedDictionary<string, RecalculationRequest> Queue { get; } = [];

        /// <summary>What the jobs have reported.</summary>
        public List<string> Messages { get; } = [];

        /// <summary>Поставлені проходи (ціль → завдання).</summary>
        public ICollection<RecalculationRequest> Passes => Queue.Values;

        public Task RefreshRegistryAsync()
            => _provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);

        /// <summary>Does something with the services of one scope.</summary>
        public async Task<T> UseAsync<T>(Func<IServiceProvider, Task<T>> action)
        {
            await using var scope = _provider.CreateAsyncScope();
            return await action(scope.ServiceProvider);
        }

        public async Task RunAsync(World world, int? periodKey)
        {
            await using var scope = _provider.CreateAsyncScope();
            var job = scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
            await job.ExecuteAsync(
                new RecalculationRequest(
                    ProjectId: world.Doc.ProjectId,
                    DocumentId: world.Doc.DocumentId,
                    PeriodKey: periodKey,
                    TriggeredByUserId: 7),
                new Said(Messages),
                CancellationToken.None);
        }

        /// <summary>What the return of an approved sheet does with the rows of its month (<c>ReopenDocumentHandler</c>).</summary>
        public async Task ReturnAsync(World world, int sheetDefId, int month, DateTime at)
        {
            await using var scope = _provider.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<EcrDbContext>();
            var period = Period(month);
            await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
                async ct =>
                {
                    var state = await db.ApprovalStates.SingleAsync(
                        a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == sheetDefId && a.PeriodKey == period, ct);
                    var mark = state.ApprovedRowMark;
                    state.Reopen(6, "correction", at);
                    await db.SaveChangesAsync(ct);
                    await services.GetRequiredService<IWorkflowStore>().ShowHiddenRowsAsync(state, ct);
                    await services.GetRequiredService<IRowStore>()
                        .AddMissingRowsOfYearAsync(world.Doc.DocumentId, sheetDefId, Key(month), mark, 6, at, null, ct);
                },
                CancellationToken.None);
        }

        /// <summary>What the job of an edit does for the months that read a month column which was typed.</summary>
        public async Task MarkReadersOfEditAsync(World world, int month)
        {
            await using var scope = _provider.CreateAsyncScope();
            var marks = scope.ServiceProvider.GetRequiredService<ReaderMonthMarks>();
            using (marks.FollowFormulas([Period(month)]))
            {
                await marks.OnMonthInputsAsync(
                    [(world.Doc.DocumentId, Period(month), world.InputColumns[month])], CancellationToken.None);
            }
        }

        /// <summary>What the calculation status of the document says about a month: (month, can be recalculated, why not).</summary>
        public async Task<List<(int Period, bool Recalculable, string? Reason)>> OutOfDateAsync(World world, int month)
        {
            var access = Substitute.For<IAccessDecisionService>();
            access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 7 }
                .Permission(GetDocumentCalcStatusHandler.Permission)
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                .Build());
            access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), world.Doc.DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
            access.DocumentProjectIdAsync(world.Doc.DocumentId, Arg.Any<CancellationToken>()).Returns(world.Doc.ProjectId);
            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(7);

            await using var scope = _provider.CreateAsyncScope();
            var status = await new GetDocumentCalcStatusHandler(
                    access, user, scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>(),
                    scope.ServiceProvider.GetRequiredService<SheetMonthState>(), new TestClock(Now))
                .HandleAsync(world.Doc.DocumentId, Period(month), CancellationToken.None);
            return [.. status.StaleMonths.Where(m => m.PeriodKey == Period(month)).Select(m => (m.PeriodKey, m.Recalculable, m.LockedReason))];
        }

        /// <summary>Виконує поставлені проходи справжнім завданням (кожен — у своєму scope), поки черга не спорожніє.</summary>
        public async Task RunPassesAsync(World world)
        {
            for (var round = 0; round < 3 && Queue.Count > 0; round++)
            {
                var batch = Queue.Values.OrderBy(r => r.PeriodKey).ToList();
                Queue.Clear();
                foreach (var request in batch)
                {
                    await using var scope = _provider.CreateAsyncScope();
                    var job = scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
                    _clock.Advance(TimeSpan.FromSeconds(1)); // One after the other, as in the queue: a run counts from its start.
                    await job.ExecuteAsync(request, new Said(Messages), CancellationToken.None);
                }
            }
        }

        /// <summary>Runs the jobs of formulas that a recalculation has put in the queue, with the real job.</summary>
        public async Task RunFormulasAsync()
        {
            while (_formulas.TryDequeue(out var payload))
            {
                await using var scope = _provider.CreateAsyncScope();
                _clock.Advance(TimeSpan.FromSeconds(1));
                await scope.ServiceProvider.GetRequiredService<IFormulaRecalculationJob>()
                    .ExecuteAsync(payload, new Said(Messages), CancellationToken.None);
            }
        }

        /// <summary>Runs everything that waits, and what that puts in the queue; an endless queue fails here.</summary>
        /// <returns>The months of the passes, in their order.</returns>
        public async Task<List<int>> DrainAsync()
        {
            var months = new List<int>();
            await RunFormulasAsync();
            while (Queue.Count > 0)
            {
                Assert.True(months.Count < 100, "The queue does not end: " + string.Join(", ", months));
                var (target, request) = Queue.First();
                Queue.Remove(target);
                months.Add(request.PeriodKey!.Value);
                await using (var scope = _provider.CreateAsyncScope())
                {
                    _clock.Advance(TimeSpan.FromSeconds(1));
                    await scope.ServiceProvider.GetRequiredService<IRecalculationJob>()
                        .ExecuteAsync(request, new Said(Messages), CancellationToken.None);
                }

                await RunFormulasAsync();
            }

            return months;
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            StandaloneQuartz.DetachLog();
        }
    }

    private sealed class Said(List<string> messages) : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            if (message is not null)
            {
                messages.Add(message);
            }

            return Task.CompletedTask;
        }
    }

    private static string Code(string prefix, int month) => prefix + "_M" + month.ToString("00", CultureInfo.InvariantCulture);

    private static int Period(int month) => (Year * 100) + month;

    private static PeriodKey Key(int month) => new(Period(month));

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
