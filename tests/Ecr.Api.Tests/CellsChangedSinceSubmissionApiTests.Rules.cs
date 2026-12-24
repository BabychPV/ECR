// tests/Ecr.Api.Tests/CellsChangedSinceSubmissionApiTests.Rules.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Which number a cell shows is decided as in the grid: rules of the bindings, the run in force, copies, the role of a row.</summary>
public sealed partial class CellsChangedSinceSubmissionApiTests
{
    private const string Newer = "OUT_NEW";

    /// <summary>
    /// The rule asks for an entered column that isn't a month column: it is kept in the first month of the year alone, November's rows
    /// don't have it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_binding_with_a_rule_is_chosen_by_the_row_of_the_year(bool olderBindingForEveryRow)
    {
        var s = await ArrangeAsync();
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                await SetTypeAsync(db, s, s.Doc.RowIds[1], "B");
                var older = await BindAsync(db, s, 11, Newer, RuleOf(s.Doc, "A"));
                older.Update("{}", olderBindingForEveryRow);
                await db.SaveChangesAsync();
            }

            var nov = s.Instances[Nov];
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false,
                Of(s, nov, 0, Output, 44m), Of(s, nov, 0, Newer, 77m), Of(s, nov, 1, Output, 45m), Of(s, nov, 1, Newer, 78m));
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddDays(4), current: true, wholeProject: false,
                Of(s, nov, 0, Output, 55m), Of(s, nov, 0, Newer, 88m), Of(s, nov, 1, Output, 56m), Of(s, nov, 1, Newer, 89m));

            using var app = Boot();
            var seen = await ReadAsync(app, s, await AddUserAsync(s, Jan, Nov));

            string[] expected = olderBindingForEveryRow
                ? [$"{Nov} {s.Rows[0]} {s.Codes["CC11"]} 77 result", $"{Nov} {s.Rows[1]} {s.Codes["CC11"]} 45 result"]
                : [$"{Nov} {s.Rows[0]} {s.Codes["CC11"]} 77 result"];
            Assert.Equal(expected.Order(StringComparer.Ordinal), Results(seen, Nov));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>The numbers of the newest binding disagree: the grid shows nothing then, not the number of an older binding.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Numbers_that_disagree_are_not_replaced_by_an_older_binding()
    {
        var s = await ArrangeAsync();
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                (await BindAsync(db, s, 11, Newer, "{}")).Update("{}", isActive: true);
                await db.SaveChangesAsync();
            }

            var nov = s.Instances[Nov];
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false,
                Of(s, nov, 0, Output, 44m), Of(s, nov, 0, Newer, 1m), Of(s, nov, 0, Newer, 2m), Of(s, nov, 1, Output, 45m), Of(s, nov, 1, Newer, 9m));
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddDays(4), current: true, wholeProject: false,
                Of(s, nov, 0, Output, 55m), Of(s, nov, 0, Newer, 3m), Of(s, nov, 0, Newer, 4m), Of(s, nov, 1, Output, 45m), Of(s, nov, 1, Newer, 3m), Of(s, nov, 1, Newer, 4m));

            using var app = Boot();
            var seen = await ReadAsync(app, s, await AddUserAsync(s, Jan, Nov));

            // The first row showed nothing and shows nothing; the second one showed 9.
            Assert.Equal([$"{Nov} {s.Rows[1]} {s.Codes["CC11"]} 9 result"], Results(seen, Nov));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>A run of the whole project was in force at the submission: its number is the submitted one, not that of an older run of the document.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task The_submitted_number_is_the_one_of_the_run_in_force_of_whichever_kind()
    {
        var s = await ArrangeAsync();
        try
        {
            var may = s.Instances[May];
            await RunAsync(s.Builder, s.Doc, May, NovSubmitted.AddHours(-3), current: false, wholeProject: false, Of(s, may, 0, Output, 100m));
            await RunAsync(s.Builder, s.Doc, May, NovSubmitted.AddHours(-2), current: false, wholeProject: true, Of(s, may, 0, Output, 200m));
            await using (var db = s.Builder.CreateContext())
            {
                var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, May);
                state.Submit(1, NovSubmitted);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }

            await RunAsync(s.Builder, s.Doc, May, NovSubmitted.AddDays(1), current: true, wholeProject: false, Of(s, may, 0, Output, 300m));

            using var app = Boot();
            var seen = await ReadAsync(app, s, await AddUserAsync(s, Jan, Nov));

            Assert.Equal([$"{May} {s.Rows[0]} {s.Codes["CC5"]} 200 result"], Results(seen, May));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>A copy of a sheet keeps every column in the month it was opened in, the month columns of other months too.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_copy_of_a_year_sheet_marks_the_columns_of_every_month()
    {
        var s = await ArrangeAsync();
        try
        {
            long copyId, row;
            await using (var db = s.Builder.CreateContext())
            {
                var original = await db.DocumentSheets.SingleAsync(d => d.DocumentId == s.Doc.DocumentId);
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;

                var loader = new BulkCellLoader(sql.ConnectionString, 1000);
                var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
                db.TableInstances.Add(new TableInstance(new PeriodKey(Jan), instance, s.Doc.DocumentId, s.Doc.TableDefId, Now, copyId));
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), row, instance, RowKey.Create(s.Rows[0]), 1, Now));
                var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Jan, copyId);
                state.Submit(1, JanSubmitted);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }

            await JournalAsync(
                s.Builder, s.Doc.DocumentId,
                Change(Jan, row, s.Rows[0], s.Doc.MonthColumnDefIds[0], JanSubmitted.AddDays(1), "21", "22"),
                Change(Jan, row, s.Rows[0], s.Doc.MonthColumnDefIds[4], JanSubmitted.AddDays(1), "25", "26"));

            using var app = Boot();
            var user = await AddUserAsync(s, Jan, Nov);

            Assert.Equal(
                new[] { $"{Jan} {s.Rows[0]} {s.Codes["M1"]} 21 SRC-A", $"{Jan} {s.Rows[0]} {s.Codes["M5"]} 25 SRC-A" }.Order(StringComparer.Ordinal),
                Cells(await ReadAsync(app, s, user, copyId)).Order(StringComparer.Ordinal));

            // The original has none of the changes of its copy.
            Assert.DoesNotContain(Cells(await ReadAsync(app, s, user)), c => c.Contains(" 21 ", StringComparison.Ordinal) || c.Contains(" 25 ", StringComparison.Ordinal));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>A result named like a month column belongs to a calculated row alone; in an entered row the grid shows the entered value.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_result_named_like_a_month_column_marks_a_calculated_row_only()
    {
        var s = await ArrangeAsync();
        try
        {
            int foreign, second;
            await using (var db = s.Builder.CreateContext())
            {
                var id = s.Doc.RowDefIds[0];
                (await db.RowDefs.SingleAsync(r => r.Id == id)).SetCalculationRole(RowCalculationRole.Calculated);
                (_, foreign) = await AddMethodologyAsync(db, "Bound to nothing");
                (var bound, second) = await AddMethodologyAsync(db, "Bound to the table too");
                var code = s.Codes["CC11"];
                var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == s.Doc.TableDefId && c.Code == code);
                db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, column.Id, bound, Newer, "{}"));
                await db.SaveChangesAsync();
            }

            var (jan, nov, m1, m11) = (s.Instances[Jan], s.Instances[Nov], s.Codes["M1"], s.Codes["M11"]);

            // November: the calculated row, one number written twice (shown once) and one of a methodology the table isn't bound to
            // (doesn't count).
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false,
                Of(s, nov, 0, m11, 30m), Of(s, nov, 0, m11, 30m), Of(s, nov, 0, m11, 50m) with { VersionId = foreign });
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddDays(4), current: true, wholeProject: false,
                Of(s, nov, 0, m11, 31m), Of(s, nov, 0, m11, 51m) with { VersionId = foreign });

            // January: two methodologies of the table disagreed at the submission, the cell was empty; now they agree.
            // The second row is an entered one.
            await RunAsync(
                s.Builder, s.Doc, Jan, JanSubmitted.AddMinutes(-1), current: false, wholeProject: false,
                Of(s, jan, 0, m1, 60m), Of(s, jan, 0, m1, 61m) with { VersionId = second }, Of(s, jan, 1, m1, 40m));
            await RunAsync(
                s.Builder, s.Doc, Jan, JanSubmitted.AddDays(4), current: true, wholeProject: false,
                Of(s, jan, 0, m1, 60m), Of(s, jan, 0, m1, 60m) with { VersionId = second }, Of(s, jan, 1, m1, 41m));

            using var app = Boot();
            var seen = await ReadAsync(app, s, await AddUserAsync(s, Jan, Nov));

            Assert.Equal([$"{Nov} {s.Rows[0]} {m11} 30 result"], Results(seen, Nov));
            Assert.Equal([$"{Jan} {s.Rows[0]} {m1} - result"], Results(seen, Jan));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>
    /// Where the grid shows results only, a stored value that changed was never on the screen and gets no frame: a month column of a
    /// calculated row and a calculated column with a binding. Without an active binding the grid shows what is stored, so there it does.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_stored_value_that_the_grid_does_not_show_has_no_frame(bool bound)
    {
        var s = await ArrangeAsync();
        try
        {
            var (entered, calculated) = (s.Codes["M1"], s.Codes["CC1"]);
            int column;
            await using (var db = s.Builder.CreateContext())
            {
                var id = s.Doc.RowDefIds[0];
                (await db.RowDefs.SingleAsync(r => r.Id == id)).SetCalculationRole(RowCalculationRole.Calculated);
                await db.SaveChangesAsync();
                column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == calculated).Select(c => c.Id).SingleAsync();
                if (!bound)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {s.Doc.TableDefId}");
                }
            }

            // The first row's month column was changed by the arrangement already (10).
            await JournalAsync(
                s.Builder, s.Doc.DocumentId,
                Change(Jan, s.Doc.RowIds[1], s.Rows[1], s.Doc.MonthColumnDefIds[0], JanSubmitted.AddDays(1), "3", "4"),
                Change(Jan, s.Doc.RowIds[1], s.Rows[1], column, JanSubmitted.AddDays(1), "1", "2"));

            using var app = Boot();
            var seen = Cells(await ReadAsync(app, s, await AddUserAsync(s, Jan, Jan))).Where(c => c.EndsWith(" SRC-A", StringComparison.Ordinal));

            var shown = $"{Jan} {s.Rows[1]} {entered} 3 SRC-A";
            string[] expected = bound
                ? [shown]
                : [$"{Jan} {s.Rows[0]} {entered} 10 SRC-A", $"{Jan} {s.Rows[1]} {calculated} 1 SRC-A", shown];
            Assert.Equal(expected.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>
    /// November was calculated again and the run of its submission is gone. A number whose rule the row doesn't meet is shown nowhere, so
    /// there is nothing to compare; with a binding for every row the same number is shown, and it is said that it can't be compared.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_result_that_no_cell_shows_is_not_counted_as_not_compared(bool bindingForEveryRow, int expected)
    {
        var s = await ArrangeAsync();
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                await SetTypeAsync(db, s, s.Doc.RowIds[0], "B");
                if (bindingForEveryRow)
                {
                    var code = s.Codes["CC11"];
                    var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == s.Doc.TableDefId && c.Code == code);
                    (await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == column.Id)).Update("{}", isActive: true);
                    await db.SaveChangesAsync();
                }
            }

            using var app = Boot();
            var seen = await ReadAsync(app, s, await AddUserAsync(s, Jan, Nov));

            Assert.Equal(expected, seen.GetProperty("resultsNotCompared").GetInt32());
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>
    /// The value a rule asks for is changed in January and nothing has been calculated yet: the next reader of November isn't shown the
    /// answer that was kept. Which number the cell showed at the submission isn't known for certain any more: it is said, not guessed. With
    /// the old value back the frame is back. This reader doesn't see January.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_changed_value_of_a_rule_is_seen_by_the_next_reader()
    {
        var s = await ArrangeAsync();
        try
        {
            var nov = s.Instances[Nov];
            await RunAsync(s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false, Of(s, nov, 0, Output, 44m));
            await RunAsync(s.Builder, s.Doc, Nov, NovSubmitted.AddDays(4), current: true, wholeProject: false, Of(s, nov, 0, Output, 55m));

            using var app = Boot();
            var user = await AddUserAsync(s, Nov, Nov);
            Assert.Equal([$"{Nov} {s.Rows[0]} {s.Codes["CC11"]} 44 result"], Results(await ReadAsync(app, s, user, opened: Nov), Nov));

            await using (var db = s.Builder.CreateContext())
            {
                await SetTypeAsync(db, s, s.Doc.RowIds[0], "B");
            }

            await JournalAsync(
                s.Builder, s.Doc.DocumentId,
                Change(Jan, s.Doc.RowIds[0], s.Rows[0], s.Doc.ColumnDefIds[0], NovSubmitted.AddDays(5), "A", "B"));

            AssertNotCompared(1, await ReadAsync(app, s, user, opened: Nov), Nov);

            await using (var db = s.Builder.CreateContext())
            {
                await SetTypeAsync(db, s, s.Doc.RowIds[0], "A");
            }

            await JournalAsync(
                s.Builder, s.Doc.DocumentId,
                Change(Jan, s.Doc.RowIds[0], s.Rows[0], s.Doc.ColumnDefIds[0], NovSubmitted.AddDays(6), "B", "A"));

            var back = await ReadAsync(app, s, user, opened: Nov);
            Assert.Equal([$"{Nov} {s.Rows[0]} {s.Codes["CC11"]} 44 result"], Results(back, Nov));
            Assert.Equal(0, back.GetProperty("resultsNotCompared").GetInt32());
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>
    /// A binding is switched off, or gets another rule, and nothing is calculated: the grid shows no number there at once, no frame may stay
    /// from the kept answer, and the cell is counted as not compared. Back as it was, the frame is back. A binding switched off without a
    /// record of its change is recognised by its number in the run of the submission; another rule without a record isn't.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_changed_binding_is_seen_by_the_next_reader(bool anotherRule, bool recorded)
    {
        var s = await ArrangeAsync();
        try
        {
            var nov = s.Instances[Nov];
            await RunAsync(s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false, Of(s, nov, 0, Output, 44m));
            await RunAsync(s.Builder, s.Doc, Nov, NovSubmitted.AddDays(4), current: true, wholeProject: false, Of(s, nov, 0, Output, 55m));
            string[] frame = [$"{Nov} {s.Rows[0]} {s.Codes["CC11"]} 44 result"];

            using var app = Boot();
            var user = await AddUserAsync(s, Jan, Nov);
            Assert.Equal(frame, Results(await ReadAsync(app, s, user), Nov));

            await UpdateBindingAsync(s, "CC11", RuleOf(s.Doc, anotherRule ? "B" : "A"), isActive: anotherRule, recorded ? NovSubmitted.AddDays(5) : null);
            AssertNotCompared(1, await ReadAsync(app, s, user), Nov);

            await UpdateBindingAsync(s, "CC11", RuleOf(s.Doc, "A"), isActive: true, recorded ? NovSubmitted.AddDays(6) : null);
            var back = await ReadAsync(app, s, user);
            Assert.Equal(frame, Results(back, Nov));
            Assert.Equal(0, back.GetProperty("resultsNotCompared").GetInt32());
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>
    /// What the cell showed at the submission was chosen by the row and the bindings of that moment. Now another number is shown: by another
    /// value in the row, or by a binding that replaced the old one. The submitted run has a number for the new choice too, one that was
    /// never on the screen; it isn't given out as the submitted one.
    /// </summary>
    [Theory]
    [InlineData("value")]
    [InlineData("binding")]
    [InlineData("binding without a record")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_number_that_was_never_shown_is_not_given_out_as_the_submitted_one(string changed)
    {
        var s = await ArrangeAsync();
        try
        {
            var nov = s.Instances[Nov];
            var recorded = changed == "binding";
            await using (var db = s.Builder.CreateContext())
            {
                if (changed == "value")
                {
                    await BindAsync(db, s, 11, Newer, RuleOf(s.Doc, "B"));
                    await SetTypeAsync(db, s, s.Doc.RowIds[0], "B");
                }
                else
                {
                    var older = await BindAsync(db, s, 11, Newer, "{}");
                    if (recorded)
                    {
                        var newer = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == older.ColumnDefId && b.Id != older.Id);
                        await RecordAsync(db, newer.Id, NovSubmitted.AddDays(2), null, (newer.MatchJson, true));
                        await RecordAsync(db, older.Id, NovSubmitted.AddDays(2), (older.MatchJson, true), (older.MatchJson, false));
                    }

                    older.Update(older.MatchJson, isActive: false);
                    await db.SaveChangesAsync();
                }
            }

            if (changed == "value")
            {
                await JournalAsync(
                    s.Builder, s.Doc.DocumentId,
                    Change(Jan, s.Doc.RowIds[0], s.Rows[0], s.Doc.ColumnDefIds[0], NovSubmitted.AddDays(2), "A", "B"));
            }

            // Without a record only a cell that would be «submitted: empty» is recognised.
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false,
                changed == "binding without a record" ? [Of(s, nov, 0, Output, 44m)] : [Of(s, nov, 0, Output, 44m), Of(s, nov, 0, Newer, 77m)]);
            await RunAsync(
                s.Builder, s.Doc, Nov, NovSubmitted.AddDays(4), current: true, wholeProject: false,
                Of(s, nov, 0, Output, 55m), Of(s, nov, 0, Newer, 88m));

            using var app = Boot();
            AssertNotCompared(1, await ReadAsync(app, s, await AddUserAsync(s, Nov, Nov), opened: Nov), Nov);
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>Nothing has been calculated since the submission, the binding was replaced all the same: the cell shows another number.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_replaced_binding_is_said_in_a_month_without_a_new_run()
    {
        var s = await ArrangeAsync();
        try
        {
            var may = s.Instances[May];
            await RunAsync(
                s.Builder, s.Doc, May, NovSubmitted.AddHours(-1), current: true, wholeProject: false,
                Of(s, may, 0, Output, 100m), Of(s, may, 0, Newer, 5m), Of(s, may, 1, Output, 100m));
            await using (var db = s.Builder.CreateContext())
            {
                var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, May);
                state.Submit(1, NovSubmitted);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }

            using var app = Boot();
            var user = await AddUserAsync(s, May, May);
            AssertNotCompared(0, await ReadAsync(app, s, user, opened: May), May);

            await using (var db = s.Builder.CreateContext())
            {
                var older = await BindAsync(db, s, 5, Newer, "{}");
                var newer = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == older.ColumnDefId && b.Id != older.Id);
                await RecordAsync(db, newer.Id, NovSubmitted.AddDays(1), null, ("{}", true));
                await RecordAsync(db, older.Id, NovSubmitted.AddDays(1), ("{}", true), ("{}", false));
                older.Update("{}", isActive: false);
                await db.SaveChangesAsync();
            }

            AssertNotCompared(2, await ReadAsync(app, s, user, opened: May), May);
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>The purge was stopped between the results and the row of the run: what is left of the run says nothing about the submission.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_run_of_the_submission_without_results_is_not_an_empty_submission()
    {
        var s = await ArrangeAsync();
        try
        {
            await RunAsync(s.Builder, s.Doc, Nov, NovSubmitted.AddHours(-1), current: false, wholeProject: false);

            using var app = Boot();
            AssertNotCompared(1, await ReadAsync(app, s, await AddUserAsync(s, Nov, Nov), opened: Nov), Nov);
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>No frame with a submitted number in the month, and that many cells are said not to be compared.</summary>
    private static void AssertNotCompared(int expected, JsonElement answer, int period)
    {
        Assert.Empty(Results(answer, period));
        Assert.Equal(expected, answer.GetProperty("resultsNotCompared").GetInt32());
    }

    /// <summary>The record that a change of a binding on its page leaves.</summary>
    private static Task RecordAsync(
        EcrDbContext db, int bindingId, DateTime at, (string Rule, bool IsActive)? before, (string Rule, bool IsActive) after)
        => new AuditWriter(db).WriteStructureChangeAsync(
            new StructureChangeRecord(
                at, TemplateVersionId: 0, "cfg.CalculationBinding", bindingId, ChangeClass.Guarded, before is null ? "Create" : "Update",
                before is { } old ? JsonSerializer.Serialize(new { matchJson = old.Rule, isActive = old.IsActive }) : null,
                JsonSerializer.Serialize(new { matchJson = after.Rule, isActive = after.IsActive }),
                ChangeReason: null, ChangedByUserId: 1, CorrelationId: null),
            CancellationToken.None);

    private static async Task UpdateBindingAsync(Scenario s, string columnCode, string rule, bool isActive, DateTime? recordedAt)
    {
        await using var db = s.Builder.CreateContext();
        var code = s.Codes[columnCode];
        var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == s.Doc.TableDefId && c.Code == code);
        var binding = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == column.Id);
        if (recordedAt is { } at)
        {
            await RecordAsync(db, binding.Id, at, (binding.MatchJson, binding.IsActive), (rule, isActive));
        }

        binding.Update(rule, isActive);
        await db.SaveChangesAsync();
    }

    private static Task<int> SetTypeAsync(EcrDbContext db, Scenario s, long row, string value)
        => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.CellValue SET ValueString = {value} WHERE PeriodKey = {Jan} AND TableRowId = {row} AND ColumnDefId = {s.Doc.ColumnDefIds[0]}");

    private static async Task<(int Id, int VersionId)> AddMethodologyAsync(EcrDbContext db, string name)
    {
        var methodology = new Methodology(EcrCode.Create($"CSX{Guid.NewGuid():N}"[..11].ToUpperInvariant()), Name(name));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        return (methodology.Id, version.Id);
    }

    private static Number Of(Scenario s, long instance, int row, string code, decimal value) => new(s.VersionId, instance, s.Rows[row], code, value);

    private static List<string> Results(JsonElement answer, int period)
        => [.. Cells(answer)
            .Where(c => c.StartsWith($"{period} ", StringComparison.Ordinal) && c.EndsWith(" result", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    /// <summary>One more binding of the month's calculated column, newer than the one it has; gives that older one back.</summary>
    private static async Task<CalculationBinding> BindAsync(EcrDbContext db, Scenario s, int month, string output, string matchJson)
    {
        var code = s.Codes[$"CC{month}"];
        var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == s.Doc.TableDefId && c.Code == code);
        var older = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == column.Id);
        db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, column.Id, older.MethodologyId, output, matchJson));
        await db.SaveChangesAsync();
        return older;
    }
}
