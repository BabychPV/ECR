// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.RowFormulaCells.cs
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// A formula writes PLAIN in the row TOTAL. A number typed there is refused as in any computed cell; otherwise it is saved and the next calculation
    /// replaces it without a word.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "row-formula-readers")]
    [InlineData(FormulaScope.Cell)]
    [InlineData(FormulaScope.Row)]
    public Task A_number_typed_into_a_cell_that_a_formula_of_the_row_writes_is_refused(FormulaScope scope)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                var row = await RowOnPageAsync(client, page, TotalRow).ConfigureAwait(true);
                using var response = await page.PatchSeenRowAsync(client, row, ("PLAIN", "99")).ConfigureAwait(true);
                var answer = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
                if (response.IsSuccessStatusCode)
                {
                    await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
                    var after = await RowOnPageAsync(client, page, TotalRow).ConfigureAwait(true);
                    Assert.Fail($"99 was saved.\nthe row before: {row}\nafter the calculation: {after}\nanswer: {answer}\nserver: {app.ErrorsText}");
                }

                Assert.Contains(nameof(EditDenyReason.CalculatedCell), answer, StringComparison.Ordinal);
            },
            beforeStart: async s =>
            {
                await OldNumbersOfTotalRowAsync(s, readsRegistry: false).ConfigureAwait(true);
                if (scope == FormulaScope.Cell)
                {
                    var (table, column) = (s.Doc.TableDefId, (int?)s.ColumnIds["PLAIN"]);
                    await using var db = s.Builder.CreateContext();
                    Assert.Equal(1, await db.FormulaDefs.Where(f => f.TableDefId == table && f.Scope == FormulaScope.Row)
                        .ExecuteUpdateAsync(u => u.SetProperty(f => f.Scope, FormulaScope.Cell).SetProperty(f => f.ColumnDefId, column))
                        .ConfigureAwait(true));
                }
            });
}
