// tests/Ecr.Api.Tests/UnitLimitsApiTests.Versions.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: the submission in new and older versions, the language of the reader, and a year with the units on its rows.</summary>
public sealed partial class UnitLimitsApiTests
{
    private const int May = 202605;

    /// <summary>
    /// A new version stops the submission and says why. In a version published before the limits existed the same number is a warning of the
    /// check, and the submission passes as before.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_version_stops_the_submission_an_older_one_warns(bool enforces)
    {
        var s = await ArrangeAsync(share: 1000m, density: 870m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        if (!enforces)
        {
            await db.TemplateVersions.Where(v => v.Id == s.Doc.TemplateVersionId)
                .ExecuteUpdateAsync(u => u.SetProperty(v => v.EnforcesUnitLimits, false)).ConfigureAwait(true);
        }

        await using var session = await OpenAsync(s).ConfigureAwait(true);
        using var check = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(true);
        var finding = Assert.Single(check.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(enforces ? "Error" : "Warning", finding.GetProperty("severity").GetString());

        using var answer = await session.PostAsync(
            enforces ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.NoContent, "submit",
            new { sheetDefId = s.Doc.SheetDefId, periodKey = January, acknowledgeWarnings = false }).ConfigureAwait(true);

        var submitted = await db.ApprovalStates.AsNoTracking()
            .AnyAsync(a => a.DocumentId == s.Doc.DocumentId && a.Status == DocumentStatus.Submitted).ConfigureAwait(true);
        Assert.Equal(!enforces, submitted);
        if (enforces)
        {
            Assert.Contains("1000", answer.RootElement.GetProperty("messages").GetRawText(), StringComparison.Ordinal);
        }
    }

    /// <summary>The stored finding is read by people with other languages: everyone gets the number, what is possible and what to do.
    /// The unit is shown by its symbol: the seed gives <c>pct_vol</c> no symbol of its own, and the code is no word for a person.</summary>
    [Theory]
    [InlineData("en", "1000 % vol is not possible, allowed is 0 – 100.")]
    [InlineData("ru", "значение 1000 % vol невозможно, допустимо 0 – 100. Исправьте значение или единицу в шаблоне, если она неверна.")]
    [InlineData("kz", "1000 % vol мәні мүмкін емес, рұқсат етілгені: 0 – 100. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз.")]
    public async Task The_stored_finding_is_read_in_the_language_of_the_reader(string language, string expected)
    {
        var s = await ArrangeAsync(share: 1000m, density: 870m).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);
        (await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(true)).Dispose();

        using var read = await session.GetAsync($"validation?periodKey={January}", language).ConfigureAwait(true);

        var text = Assert.Single(read.RootElement.GetProperty("messages").EnumerateArray()).GetProperty("message").GetString();
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("pct_vol", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Components in rows, the twelve months in columns, one document a year. A wrong number is found in its own month, once, and not
    /// in each of the other months; a density beside it may be more than 100.
    /// </summary>
    [Fact]
    public async Task In_a_year_the_unit_of_the_row_finds_a_number_once_in_its_own_month()
    {
        // Left in the first month by an import of the whole year: the value of May is the one May holds.
        var year = await ArrangeYearAsync(january: 140m, may: 150m, mayLeftInJanuary: 160m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            Assert.Equal([$"{year.Shares}.{year.MonthCodes[1]}"], await FoundInAsync(session, January).ConfigureAwait(true));
            Assert.Equal([$"{year.Shares}.{year.MonthCodes[5]}"], await FoundInAsync(session, May).ConfigureAwait(true));
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>A document of the year: a row of shares and a row of densities, the months in columns, numbers in January and in May.</summary>
    private async Task<Year> ArrangeYearAsync(decimal january, decimal may, decimal? mayLeftInJanuary = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            January, columnCount: 1, rowCount: 2, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        var inMay = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(May)).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var rows = await db.RowDefs.Where(r => r.TableDefId == doc.TableDefId).OrderBy(r => r.Ordinal).ToListAsync().ConfigureAwait(false);
        rows[0].SetUnit(await UnitIdAsync(db, "pct_vol").ConfigureAwait(false));
        rows[1].SetUnit(await UnitIdAsync(db, "kg_per_m3").ConfigureAwait(false));

        void Cell(int period, long rowId, int month, decimal value)
            => db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), rowId, doc.MonthColumnDefIds[month - 1]), doc.TableDefId,
                new CellValueData { ValueNumeric = value }));
        Cell(January, doc.RowIds[0], 1, january);
        Cell(January, doc.RowIds[1], 1, 870m);
        Cell(May, inMay.RowIds[0], 5, may);
        Cell(May, inMay.RowIds[1], 5, 870m);
        if (mayLeftInJanuary is { } left)
        {
            Cell(January, doc.RowIds[0], 5, left);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);

        var codes = await db.ColumnDefs.Where(c => c.TableDefId == doc.TableDefId && c.IsMonthColumn)
            .ToDictionaryAsync(c => (int)c.MonthNumber!.Value, c => c.Code).ConfigureAwait(false);
        return new Year(doc, rows[0].RowKeyValue, codes, await UserAsync(builder, doc.ProjectId).ConfigureAwait(false));
    }

    private static async Task<List<string>> FoundInAsync(Session session, int period)
    {
        using var answer = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = period }).ConfigureAwait(false);
        return [.. answer.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("ruleCode").GetString() == RuleCode)
            .Select(m => $"{m.GetProperty("rowKey").GetString()}.{m.GetProperty("columnCode").GetString()}")];
    }

    private sealed record Year(TestDocument Doc, string Shares, IReadOnlyDictionary<int, string> MonthCodes, string User);
}
