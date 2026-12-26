// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.MovedLateColumn.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Permits.Validity;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-common-column-added-mid-year: the next version adds a column that people fill in, and the calculated column the document has already
/// reads it. The approved months don't have the new column, but they do show the calculated number.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    private const string TypedColumn = "NEWX";

    /// <summary>
    /// January to March are approved and show 500. Whoever types 100 into the new column in April would make it 600 there too, so the move is
    /// refused and names the months.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 2 })]
    public async Task An_old_number_made_of_a_column_added_later_does_not_change_in_an_approved_month(int[] approved)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                approved,
                async (s, app, client, page) =>
                {
                    Assert.Equal(500m, await ShownInJanuaryAsync(client, page).ConfigureAwait(true));
                    using var move = await MoveToAsync(app, user, s, target, dryRun: false).ConfigureAwait(true);
                    var answer = await move.Content.ReadAsStringAsync().ConfigureAwait(true);
                    if (move.StatusCode == HttpStatusCode.OK)
                    {
                        await AfterTheMoveAsync(client, page).ConfigureAwait(true);
                        var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                        await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, (TypedColumn, "100"))).ConfigureAwait(true);
                        await UntilAsync(async () => await ShownInJanuaryAsync(client, page).ConfigureAwait(false) == 600m).ConfigureAwait(true);
                    }

                    var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(true);
                    Assert.True(
                        shown == 500m,
                        $"Approved months {string.Join(", ", approved)} showed 500 and show {shown} after 100 was typed into the new column; the "
                        + $"move answered {(int)move.StatusCode}. {await StateAsync(s).ConfigureAwait(true)}");

                    Assert.True(move.StatusCode == HttpStatusCode.Conflict, $"{(int)move.StatusCode}: {answer} {app.ErrorsText}");
                    var problem = JsonDocument.Parse(answer).RootElement;
                    Assert.EndsWith("." + MovedColumn, problem.GetProperty("columns").GetString(), StringComparison.Ordinal);
                    Assert.Equal(
                        $"{s.Doc.SheetCode}: {PermitMonthCoverage.DescribePeriods([.. approved.Select(m => 202600 + m)])}",
                        problem.GetProperty("months").GetString());
                },
                beforeStart: async s => (target, user) =
                    await NextVersionAsync(
                        s, [], "500", $"500 + [{TypedColumn}]", 500m,
                        (db, version) => version == s.Doc.TemplateVersionId ? Task.CompletedTask : AddTypedColumnAsync(db, s, version)).ConfigureAwait(false))
                .ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>A column people fill in that only this version has, and the calculated column reads it.</summary>
    private static async Task AddTypedColumnAsync(EcrDbContext db, Scenario s, int versionId)
    {
        var table = await db.ColumnDefs.Where(c => c.Code == MovedColumn)
            .Join(db.TableDefs, c => c.TableDefId, t => t.Id, (_, t) => t)
            .Join(db.SheetDefs.Where(x => x.TemplateVersionId == versionId), t => t.SheetDefId, x => x.Id, (t, _) => t.Id)
            .SingleAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(
            table, EcrCode.Create(TypedColumn), new LocalizedText(new Dictionary<string, string> { ["en"] = "Typed" }), 95, CellDataType.Decimal));
        await db.SaveChangesAsync().ConfigureAwait(false);
        s.ColumnCodes[TypedColumn] = TypedColumn;
        await SetFormulaAsync(db, s, versionId, MovedColumn, expression: null, [new FormulaRead(TypedColumn)]).ConfigureAwait(false);
    }
}
