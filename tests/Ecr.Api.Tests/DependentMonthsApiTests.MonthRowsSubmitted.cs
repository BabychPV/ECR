// tests/Ecr.Api.Tests/DependentMonthsApiTests.MonthRowsSubmitted.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class DependentMonthsApiTests
{
    /// <summary>
    /// The months are rows, and the row of October is out of date: its calculation was lost. January is submitted. The submission writes the total
    /// of the year but not the row of October, so the total has to be made of the number October shows; the next calculation renews both.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task The_submission_of_january_makes_the_total_of_the_number_october_shows()
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [1, 10]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(true);
        }

        // October = its input * 2; the last row belongs to no month and shows October.
        await AddCellFormulaAsync(s, row: 1, $"[{s.RowKeys[1]}].[{s.ColumnCodes[Fuel]}] * 2", readsRow: 1, Fuel).ConfigureAwait(true);
        await AddCellFormulaAsync(s, row: 2, $"[{s.RowKeys[1]}].[{s.ColumnCodes[Free]}]", readsRow: 1, Free).ConfigureAwait(true);
        await PutKeptAsync(s, (1, Fuel, 5m, false), (1, Free, 8m, true), (2, Free, 8m, true)).ConfigureAwait(true);

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.NoContent, client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = s.Doc.SheetDefId, periodKey = Anchor, acknowledgeWarnings = true })).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal([null, 8m, 8m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Fuel, 6m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal([null, 12m, 12m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));
    }

    private static async Task AddCellFormulaAsync(Scenario s, int row, string expression, int readsRow, string reads)
    {
        await using var db = s.Builder.CreateContext();
        var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Cell, expression, ExpressionDialect.Template);
        formula.AssignCell(s.Doc.RowDefIds[row], s.ColumnIds[Free]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, s.RowKeys[readsRow], s.ColumnIds[reads],
            filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Puts numbers into the rows of the month the table is kept in.</summary>
    private static async Task PutKeptAsync(Scenario s, params (int Row, string Alias, decimal Value, bool Calculated)[] numbers)
    {
        await using var db = s.Builder.CreateContext();
        var rows = await (
                from instance in db.TableInstances.AsNoTracking()
                where instance.DocumentId == s.Doc.DocumentId && instance.TableDefId == s.Doc.TableDefId && instance.PeriodKeyValue == Anchor
                join kept in db.TableRows.AsNoTracking() on new { Period = instance.PeriodKeyValue, Instance = instance.Id }
                    equals new { Period = kept.PeriodKeyValue, Instance = kept.TableInstanceId }
                select new { kept.RowKeyValue, kept.Id })
            .ToDictionaryAsync(r => r.RowKeyValue, r => r.Id).ConfigureAwait(false);
        db.CellValues.AddRange(numbers.Select(n => new CellValue(
            new CellAddress(new PeriodKey(Anchor), rows[s.RowKeys[n.Row]], s.ColumnIds[n.Alias]), s.Doc.TableDefId,
            new CellValueData { ValueNumeric = n.Value, IsCalculated = n.Calculated })));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
