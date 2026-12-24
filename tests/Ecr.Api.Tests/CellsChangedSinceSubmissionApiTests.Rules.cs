// tests/Ecr.Api.Tests/CellsChangedSinceSubmissionApiTests.Rules.cs
using System.Globalization;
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
    /// The value a rule asks for is changed in January and nothing has been calculated yet: the next reader of November sees the answer
    /// for the new value, not the one that was kept. This reader doesn't see January.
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
            Assert.Equal([$"{Nov} {s.Rows[0]} {s.Codes["CC11"]} 44 result"], Results(await ReadAsync(app, s, user), Nov));

            await using (var db = s.Builder.CreateContext())
            {
                await SetTypeAsync(db, s, s.Doc.RowIds[0], "B");
            }

            await JournalAsync(
                s.Builder, s.Doc.DocumentId,
                Change(Jan, s.Doc.RowIds[0], s.Rows[0], s.Doc.ColumnDefIds[0], NovSubmitted.AddDays(5), "A", "B"));

            Assert.Empty(Results(await ReadAsync(app, s, user), Nov));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>
    /// A binding is switched off, or gets another rule, and nothing is calculated: the grid shows no number there at once, and no frame may
    /// stay from the kept answer. Back as it was, the frame is back.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_changed_binding_is_seen_by_the_next_reader(bool anotherRule)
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

            await UpdateBindingAsync(s, "CC11", RuleOf(s.Doc, anotherRule ? "B" : "A"), isActive: anotherRule);
            Assert.Empty(Results(await ReadAsync(app, s, user), Nov));

            await UpdateBindingAsync(s, "CC11", RuleOf(s.Doc, "A"), isActive: true);
            Assert.Equal(frame, Results(await ReadAsync(app, s, user), Nov));
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    private static async Task UpdateBindingAsync(Scenario s, string columnCode, string rule, bool isActive)
    {
        await using var db = s.Builder.CreateContext();
        var code = s.Codes[columnCode];
        var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == s.Doc.TableDefId && c.Code == code);
        (await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == column.Id)).Update(rule, isActive);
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

    private static List<string> Results(System.Text.Json.JsonElement answer, int period)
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
