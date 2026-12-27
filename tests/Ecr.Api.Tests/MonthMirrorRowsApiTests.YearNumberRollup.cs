// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberRollup.cs
using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of the year is a sum of October that a relation between two tables writes, and no formula writes a number of the year. It has to
/// follow October exactly as the number of a formula does (<c>YearNumberTriggers</c>).
/// </summary>
public sealed partial class MonthMirrorYearNumberTests
{
    /// <param name="trigger">What asks for the calculation.</param>
    /// <param name="approved">January, where the number is kept, is approved. Open, it is the control.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData("edit of October", false)]
    [InlineData("edit of October", true)]
    [InlineData("button in October", false)]
    [InlineData("button in October", true)]
    [InlineData("button in January", false)]
    [InlineData("button in January", true)]
    public Task A_sum_of_october_in_a_column_of_the_year_follows_october(string trigger, bool approved)
    {
        var edit = trigger.StartsWith("edit", StringComparison.Ordinal);
        var total = 0;
        return OnYearlyPageAsync(
            approved ? [1] : [],
            async (s, app, client, page) =>
            {
                string answer;
                if (edit)
                {
                    var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                    answer = await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M10", "5"))).ConfigureAwait(true);
                }
                else
                {
                    var period = trigger.EndsWith("October", StringComparison.Ordinal) ? Oct : Jan;
                    answer = await ExpectAsync(
                        app, HttpStatusCode.Accepted,
                        WorkflowStepAsync(client, s, "recalculate", new { periodKey = period, sheetDefId = (int?)null, full = true }))
                        .ConfigureAwait(true);
                }

                await ExpectTotalAsync(s, app, total, answer).ConfigureAwait(true);
            },
            beforeStart: async s => total = await OldSumOfOctoberAsync(s, october: edit ? 4m : 5m).ConfigureAwait(true));
    }

    /// <summary>Every month was approved with the old sum. October comes back to work, so the sum may change again: at once.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task The_return_of_october_renews_the_sum_of_october_when_every_month_was_approved()
    {
        var total = 0;
        return OnYearlyPageAsync(
            [.. Enumerable.Range(1, 12)],
            async (s, app, client, page) =>
            {
                var answer = await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 10)).ConfigureAwait(true);
                await ExpectTotalAsync(s, app, total, answer).ConfigureAwait(true);
            },
            beforeStart: async s => total = await OldSumOfOctoberAsync(s, october: 5m).ConfigureAwait(true));
    }

    /// <summary>
    /// January is approved with a sum of 4, and October becomes 5. The sum of a total is made of months, so it follows. The sum of a number that is made
    /// of one month stays, though the number itself follows October: what such a number reads beside the months isn't followed for a sum.
    /// </summary>
    /// <param name="ofTotal">The source is January + October; otherwise October * 2.</param>
    /// <param name="source">The source in the end.</param>
    /// <param name="expected">The sum in the end.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    [InlineData(true, 5, 5)]
    [InlineData(false, 10, 4)]
    public Task A_sum_of_a_shared_number_follows_only_if_it_is_made_of_months(bool ofTotal, int source, int expected)
    {
        var total = 0;
        return OnYearlyPageAsync(
            OnlyJanuary,
            async (s, app, client, page) =>
            {
                await TypeAsync(app, client, page, ("M10", "5")).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await ExpectAsync(s, app, "the edit").ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                await ExpectAsync(s, app, "a calculation of everything").ConfigureAwait(false);
            },
            beforeStart: async s =>
            {
                if (ofTotal)
                {
                    await AddTotalAsync(s, SharedNumber).ConfigureAwait(false);
                    // An empty cell is not a zero: January + October is empty while one of them is.
                    await PutAsync(s, Jan, s.RowKey, "M1", 0m).ConfigureAwait(false);
                }
                else
                {
                    await AddYearFormulaAsync(s, SharedNumber, readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
                }

                total = await OldSumOfOctoberAsync(s, october: ofTotal ? 4m : 2m, source: SharedNumber).ConfigureAwait(false);
            });

        async Task ExpectAsync(Scenario s, EcrApiFactory app, string after)
        {
            await using var db = s.Builder.CreateContext();
            var sum = await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == total).Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(false);
            var number = (await StoredInJanuaryAsync(s, SharedNumber).ConfigureAwait(false))[s.RowKey];
            var seen = $"After {after}: the number is {number}, its sum {sum}. ";
            output.WriteLine("SUM-FACT " + seen);
            Assert.True((number, sum) == (source, expected), $"{seen}{await StateAsync(s).ConfigureAwait(false)} {app.ErrorsText}");
        }
    }

    /// <summary>The sum becomes 5, and it is one number: kept in January and in no other month.</summary>
    private static async Task ExpectTotalAsync(Scenario s, EcrApiFactory app, int total, string answer)
    {
        async Task<List<string>> NumbersAsync()
        {
            await using var db = s.Builder.CreateContext();
            var cells = await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == total).OrderBy(c => c.PeriodKeyValue)
                .Select(c => new { c.PeriodKeyValue, c.ValueNumeric }).ToListAsync().ConfigureAwait(false);
            return [.. cells.Select(c => FormattableString.Invariant($"{c.PeriodKeyValue}: {c.ValueNumeric:0.##}"))];
        }

        await UntilAsync(async () => (await NumbersAsync().ConfigureAwait(false)).Contains($"{Jan}: 5")).ConfigureAwait(false);
        await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(false);
        var numbers = await NumbersAsync().ConfigureAwait(false);
        Assert.True(
            numbers is [var only] && only == $"{Jan}: 5",
            $"the sum: {string.Join("; ", numbers)}\nanswer: {answer}\n{await StateAsync(s).ConfigureAwait(false)}\nserver: {app.ErrorsText}");
    }

    /// <summary>A second table of the sheet with one row and a column that takes the sum of October; the sum there is still 4.</summary>
    /// <param name="s">Scenario.</param>
    /// <param name="october">What October has now.</param>
    /// <param name="source">Another column that is summed; <c>null</c> - October itself.</param>
    /// <returns>The column of the sum.</returns>
    private static async Task<int> OldSumOfOctoberAsync(Scenario s, decimal october, string? source = null)
    {
        await PutAsync(s, Oct, s.RowKey, "M10", october).ConfigureAwait(false);
        var second = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 1, rowCount: 1)
            .ConfigureAwait(false);
        var january = await s.Builder.AddPeriodInstanceAsync(second, new PeriodKey(Jan)).ConfigureAwait(false);

        await using (var db = s.Builder.CreateContext())
        {
            var column = new ColumnDef(
                second.TableDefId, EcrCode.Create("SUMOCT"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Sum of October" }), 90,
                CellDataType.Formula);
            db.ColumnDefs.Add(column);
            var relation = new TableRelationDef(
                EcrCode.Create($"RL{Guid.NewGuid():N}"[..12].ToUpperInvariant()), s.Doc.TableDefId, second.TableDefId, TableRelationKind.Rollup,
                """{"keys":[]}""");
            relation.Update(
                s.Doc.TableDefId, second.TableDefId, TableRelationKind.Rollup, relation.MatchJson,
                $$"""{"sourceColumn":"{{source ?? s.ColumnCodes["M10"]}}","targetColumn":"SUMOCT","aggregate":"sum"}""",
                TableRelationDef.OnSourceChangeRecalc, isActive: true);
            db.Add(relation);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(Jan), january.RowIds[0], column.Id), second.TableDefId,
                new CellValueData { ValueNumeric = 4m, IsCalculated = true }));
            await db.SaveChangesAsync().ConfigureAwait(false);
            await MayRecalculateAsync(s).ConfigureAwait(false);
            return column.Id;
        }
    }
}
