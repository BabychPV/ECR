// tests/Ecr.Api.Tests/UnitLimitsApiTests.Submission.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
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

    /// <summary>Nobody can correct the number of such a cell in the document: the refusal says who can, instead of "correct the value".</summary>
    [Theory]
    [InlineData("column", "en", "allowed is 0 – 100. This cell can't be edited in the document: correct the number in its source, or ask the template administrator to check the cell, its unit and the limits of the unit.")]
    [InlineData("row", "ru", "допустимо 0 – 100. Эту ячейку нельзя изменить в документе: исправьте число в источнике или попросите администратора шаблона проверить ячейку, её единицу и границы единицы.")]
    [InlineData("source", "kz", "рұқсат етілгені: 0 – 100. Бұл ұяшықты құжатта өзгерту мүмкін емес: санды дереккөзде түзетіңіз немесе үлгі әкімшісінен ұяшықты, оның бірлігін және бірлік шектерін тексеруді сұраңыз.")]
    public async Task A_cell_nobody_can_edit_names_who_can_correct_it(string locked, string language, string end)
    {
        var s = await ArrangeAsync(share: 1000m, density: 870m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (tableId, shareId) = (s.Doc.TableDefId, s.Doc.ColumnDefIds[1]);
        if (locked == "column")
        {
            await db.ColumnDefs.Where(c => c.Id == shareId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsReadOnly, true)).ConfigureAwait(true);
        }
        else if (locked == "row")
        {
            await db.RowDefs.Where(r => r.TableDefId == tableId).ExecuteUpdateAsync(u => u.SetProperty(r => r.IsReadOnly, true)).ConfigureAwait(true);
        }
        else
        {
            await BindToSourceAsync(db, s).ConfigureAwait(true);
        }

        await using var session = await OpenAsync(s).ConfigureAwait(true);
        using var answer = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Sheet(s.Doc), language).ConfigureAwait(true);
        Assert.EndsWith(end, OnlyTextOf(answer), StringComparison.Ordinal);

        // The check stores its finding: whoever reads it later reads the same.
        (await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(true)).Dispose();
        using var read = await session.GetAsync($"validation?periodKey={January}", language).ConfigureAwait(true);
        Assert.EndsWith(end, OnlyTextOf(read), StringComparison.Ordinal);
    }

    private static string? OnlyTextOf(JsonDocument answer)
        => Assert.Single(answer.RootElement.GetProperty("messages").EnumerateArray()).GetProperty("message").GetString();

    /// <summary>The share of the first row comes from a source, and nobody may put a number of his own in its place.</summary>
    private static async Task BindToSourceAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = new DataSource(EcrCode.Create($"ULSRC{tag}"), Name("Unit limits"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // Not active: an active one without a collection is a fault for the health check of other tests.
        var entity = new SourceEntity(source.Id, $"UlTag{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var map = EntityFieldMap.ToColumn(entity.Id, $"Share_{tag}", s.Doc.ColumnDefIds[1]);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var author = await db.Users.Where(u => u.UserName == s.User).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        db.CellSourceBindings.Add(CellSourceBinding.Create(
            map.Id, s.Doc.TableDefId, s.Doc.ColumnDefIds[1], s.RowKey, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
            allowManualOverride: false, author, Now));
        await db.SaveChangesAsync().ConfigureAwait(false);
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
        await FillSharesAsync(plain.Doc, 42m).ConfigureAwait(true);
        await FillSharesAsync(possible.Doc, 42m).ConfigureAwait(true);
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

    /// <summary>
    /// 5,200 wrong numbers: the refusal and the stored check name 5,000 of them, and one line more says how many are left. The number of all
    /// stands in the refusal.
    /// </summary>
    [Fact]
    public async Task Thousands_of_findings_are_cut_and_the_rest_is_counted()
    {
        const int Rows = 2600;
        const int Listed = 5000;
        var s = await ArrangeAsync(share: 140m, density: -1m, rowCount: Rows).ConfigureAwait(true);
        await FillSharesAsync(s.Doc, 140m).ConfigureAwait(true);
        await FillAsync(s.Doc, s.Doc.ColumnDefIds[2], -1m).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);

        using var check = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(true);
        AssertCut(check);
        using var refusal = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Sheet(s.Doc)).ConfigureAwait(true);
        AssertCut(refusal);
        Assert.Equal("5200", refusal.RootElement.GetProperty("messageCount").GetString());
        Assert.Equal("true", refusal.RootElement.GetProperty("truncated").GetString());

        static void AssertCut(JsonDocument answer)
        {
            var messages = answer.RootElement.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal(Listed + 1, messages.Count);
            Assert.All(messages, m => Assert.Equal(RuleCode, m.GetProperty("ruleCode").GetString()));
            Assert.StartsWith("200 more ", messages[^1].GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// F427: the numbers of a closed column are among those the refusal does not name one by one. The person is told how many lines the list has
    /// and that there is more, not how many there are; the commands do not grow with the rows.
    /// </summary>
    /// <param name="closed">Which of the two columns is closed: 1 - the share, 2 - the density.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_number_of_all_findings_is_not_told_to_whom_a_column_is_closed(int closed)
    {
        const int Rows = 2600;
        var s = await ArrangeAsync(share: 140m, density: -1m, rowCount: Rows).ConfigureAwait(true);
        await FillSharesAsync(s.Doc, 140m).ConfigureAwait(true);
        await FillAsync(s.Doc, s.Doc.ColumnDefIds[2], -1m).ConfigureAwait(true);
        var few = await ArrangeAsync(share: 140m, density: -1m).ConfigureAwait(true);
        foreach (var each in new[] { s, few })
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var role = await db.RoleAssignments
                .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == each.User)).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Column, each.Doc.ColumnDefIds[closed], GrantLevel.None, isDeny: true));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var ofFew = await MeasureAsync("refusal of 2 rows, one column closed", few, "submit", HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);
        var limited = await MeasureAsync("refusal, one column closed", s, "submit", HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);
        using var refusal = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Sheet(s.Doc)).ConfigureAwait(true);

        var messages = refusal.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var closedCode = closed == 1 ? s.ShareCode : s.DensityCode;
        Assert.DoesNotContain(messages, m => m.GetProperty("columnCode").GetString() == closedCode);
        Assert.DoesNotContain(" more ", messages[^1].GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(messages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), refusal.RootElement.GetProperty("messageCount").GetString());
        Assert.Equal("true", refusal.RootElement.GetProperty("truncated").GetString());
        Assert.True(limited.Commands == ofFew.Commands, $"{ofFew.Commands} commands for 2 rows, {limited.Commands} for {Rows}");
    }

    private static object Sheet(TestDocument doc, long? copyId = null, int period = January)
        => new { sheetDefId = doc.SheetDefId, periodKey = period, acknowledgeWarnings = false, sheetCopyId = copyId };

    /// <summary>The same share in every row; the first one has it already.</summary>
    private Task FillSharesAsync(TestDocument doc, decimal share) => FillAsync(doc, doc.ColumnDefIds[1], share);

    private async Task FillAsync(TestDocument doc, int columnId, decimal value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.CellValues.AddRange(doc.RowIds.Skip(1).Select(row => new CellValue(
            new CellAddress(doc.PeriodKey, row, columnId), doc.TableDefId, new CellValueData { ValueNumeric = value })));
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
