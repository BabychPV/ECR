// tests/Ecr.Api.Tests/UnitLimitsApiTests.Submission.cs
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: what the refused submission says, a copy of a sheet, a sheet of a thousand rows, and the commands a submission pays.</summary>
public sealed partial class UnitLimitsApiTests
{
    /// <summary>The refusal says the row, the column, the number, what is possible and what to do, in the language of the person.</summary>
    [Theory]
    [InlineData("en", "Row 1, Col 2: 1000 ", "allowed is 0 – 100. Correct the value, or the unit in the template if it is wrong.")]
    [InlineData("ru", "Row 1, Col 2: значение 1000 ", "допустимо 0 – 100. Исправьте значение или единицу в шаблоне, если она неверна.")]
    [InlineData("kz", "Row 1, Col 2: 1000 ", "рұқсат етілгені: 0 – 100. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз.")]
    public async Task The_refusal_names_the_place_the_number_and_what_to_do(string language, string start, string end)
    {
        var s = await ArrangeAsync(share: 1000m, density: 870m).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);

        using var answer = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Sheet(s.Doc), language).ConfigureAwait(true);

        var message = Assert.Single(answer.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal((s.RowKey, s.ShareCode), (message.GetProperty("rowKey").GetString(), message.GetProperty("columnCode").GetString()));
        var text = message.GetProperty("message").GetString();
        Assert.StartsWith(start, text, StringComparison.Ordinal);
        Assert.EndsWith(end, text, StringComparison.Ordinal);
    }

    /// <summary>A copy of the sheet is refused because of its own numbers; the original beside it goes, and the other way round.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_and_its_original_are_checked_each_by_its_own_numbers(bool wrongInCopy)
    {
        var s = await ArrangeAsync(share: wrongInCopy ? 42m : 1000m, density: 870m).ConfigureAwait(true);
        var copyId = await AddSheetCopyAsync(s.Doc, share: wrongInCopy ? 1000m : 42m).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);

        (await session.PostAsync(wrongInCopy ? HttpStatusCode.NoContent : HttpStatusCode.UnprocessableEntity, "submit", Sheet(s.Doc))
            .ConfigureAwait(true)).Dispose();
        using var ofCopy = await session.PostAsync(
            wrongInCopy ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.NoContent, "submit", Sheet(s.Doc, copyId)).ConfigureAwait(true);

        Assert.Equal(wrongInCopy, ofCopy.RootElement.GetRawText().Contains(RuleCode, StringComparison.Ordinal));
    }

    /// <summary>In a year page a month is refused because of its own number only; the other months go.</summary>
    [Fact]
    public async Task In_a_year_only_the_month_with_the_number_is_refused()
    {
        // January still holds an old copy of the number of May: it does not stop January.
        var year = await ArrangeYearAsync(january: 42m, may: 150m, mayLeftInJanuary: 160m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            using var refused = await session.PostAsync(
                HttpStatusCode.UnprocessableEntity, "submit", Sheet(year.Doc, period: May)).ConfigureAwait(true);
            (await session.PostAsync(HttpStatusCode.NoContent, "submit", Sheet(year.Doc)).ConfigureAwait(true)).Dispose();

            var message = Assert.Single(refused.RootElement.GetProperty("messages").EnumerateArray());
            Assert.Equal(
                (year.Shares, year.MonthCodes[5]), (message.GetProperty("rowKey").GetString(), message.GetProperty("columnCode").GetString()));
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A template with units costs the submission two commands more than the same one without them, and a refusal of 1,000 rows names all of
    /// them with the commands of a refusal of two rows.
    /// </summary>
    [Fact]
    public async Task The_submission_pays_two_reads_and_not_more_with_a_thousand_rows()
    {
        const int Rows = 1000;
        var plain = await ArrangeAsync(42m, 870m, units: false, required: true).ConfigureAwait(true);
        var possible = await ArrangeAsync(42m, 870m, required: true).ConfigureAwait(true);
        var few = await ArrangeAsync(140m, 870m).ConfigureAwait(true);
        var many = await ArrangeAsync(140m, 870m, rowCount: Rows).ConfigureAwait(true);
        await FillSharesAsync(few.Doc, 140m).ConfigureAwait(true);
        await FillSharesAsync(many.Doc, 140m).ConfigureAwait(true);

        var without = await MeasureAsync("submission without units", plain, "submit", HttpStatusCode.NoContent).ConfigureAwait(true);
        var with = await MeasureAsync("submission with units", possible, "submit", HttpStatusCode.NoContent).ConfigureAwait(true);
        var refusedFew = await MeasureAsync("refusal of 2 rows", few, "submit", HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);
        var refusedMany = await MeasureAsync("refusal of 1,000 rows", many, "submit", HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

        Assert.True(with.Commands == without.Commands + 2, $"{without.Commands} commands without units, {with.Commands} with them");
        Assert.True(refusedMany.Commands == refusedFew.Commands, $"{refusedFew.Commands} commands for 2 rows, {refusedMany.Commands} for 1,000");

        await using var session = await OpenAsync(many).ConfigureAwait(true);
        using var answer = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Sheet(many.Doc)).ConfigureAwait(true);
        output.WriteLine($"PRICE refusal of 1,000 rows: {answer.RootElement.GetRawText().Length} characters");
        Assert.Equal(Rows, answer.RootElement.GetProperty("messages").GetArrayLength());
        Assert.Equal("1000", answer.RootElement.GetProperty("messageCount").GetString());
    }

    private static object Sheet(TestDocument doc, long? copyId = null, int period = January)
        => new { sheetDefId = doc.SheetDefId, periodKey = period, acknowledgeWarnings = false, sheetCopyId = copyId };

    /// <summary>The same share in every row; the first one has it already.</summary>
    private async Task FillSharesAsync(TestDocument doc, decimal share)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.CellValues.AddRange(doc.RowIds.Skip(1).Select(row => new CellValue(
            new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = share })));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A copy of the sheet with rows of its own and a share in the first one.</summary>
    private async Task<long> AddSheetCopyAsync(TestDocument doc, decimal share)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var original = await db.DocumentSheets.SingleAsync(x => x.DocumentId == doc.DocumentId && x.SheetDefId == doc.SheetDefId).ConfigureAwait(false);
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", doc.RowIds.Count, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(doc.PeriodKey, instance, doc.DocumentId, doc.TableDefId, Now, copy.Id));
        var keys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == January && r.TableInstanceId == doc.TableInstanceId)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
        for (var i = 0; i < keys.Count; i++)
        {
            db.TableRows.Add(new TableRow(doc.PeriodKey, firstRow + i, instance, RowKey.Create(keys[i]), i + 1, Now));
        }

        db.CellValues.Add(new CellValue(
            new CellAddress(doc.PeriodKey, firstRow, doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = share }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return copy.Id;
    }
}
