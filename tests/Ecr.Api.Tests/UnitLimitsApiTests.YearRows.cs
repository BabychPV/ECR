// tests/Ecr.Api.Tests/UnitLimitsApiTests.YearRows.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: a year whose table holds its months in rows; the first month keeps the numbers of all of them.</summary>
public sealed partial class UnitLimitsApiTests
{
    private const int December = 202612;

    /// <summary>140 vol% in the row of December refuses December and not January, and the check names it in December only.</summary>
    [Fact]
    public async Task A_row_of_a_month_is_checked_in_its_own_month()
    {
        var year = await ArrangeYearRowsAsync(january: 42m, december: 140m, always: 42m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);

            Assert.Empty(await FoundInAsync(session, January).ConfigureAwait(true));
            Assert.Equal([$"{year.Rows[1]}.{year.Share}"], await FoundInAsync(session, December).ConfigureAwait(true));

            using var refused = await session.PostAsync(
                HttpStatusCode.UnprocessableEntity, "submit", Sheet(year.Doc, period: December)).ConfigureAwait(true);
            Assert.Equal([$"{year.Rows[1]}.{year.Share}"], PlacesOf(refused));
            (await session.PostAsync(HttpStatusCode.NoContent, "submit", Sheet(year.Doc)).ConfigureAwait(true)).Dispose();
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A row without a month belongs to every month. January is submitted, then the shared number gets wrong: December is refused because
    /// of it, and the check still counts it once, in the first month.
    /// </summary>
    [Fact]
    public async Task A_number_shared_by_the_year_is_checked_at_every_submission()
    {
        var year = await ArrangeYearRowsAsync(january: 42m, december: 42m, always: 42m).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await using var session = await OpenAsync(year.Doc.DocumentId, year.User).ConfigureAwait(true);
            (await session.PostAsync(HttpStatusCode.NoContent, "submit", Sheet(year.Doc)).ConfigureAwait(true)).Dispose();

            var shared = year.Doc.RowIds[2];
            Assert.Equal(1, await db.CellValues.Where(c => c.PeriodKeyValue == January && c.TableRowId == shared)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.ValueNumeric, 140m)).ConfigureAwait(true));

            using var refused = await session.PostAsync(
                HttpStatusCode.UnprocessableEntity, "submit", Sheet(year.Doc, period: December)).ConfigureAwait(true);
            Assert.Equal([$"{year.Rows[2]}.{year.Share}"], PlacesOf(refused));
            Assert.Equal([$"{year.Rows[2]}.{year.Share}"], await FoundInAsync(session, January).ConfigureAwait(true));
            Assert.Empty(await FoundInAsync(session, December).ConfigureAwait(true));
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [year.Doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    private static List<string> PlacesOf(JsonDocument refusal)
        => [.. refusal.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => $"{m.GetProperty("rowKey").GetString()}.{m.GetProperty("columnCode").GetString()}")];

    /// <summary>A share in vol% in a row of January, a row of December and a row without a month; January keeps all three.</summary>
    private async Task<YearRows> ArrangeYearRowsAsync(decimal january, decimal december, decimal always)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            January, columnCount: 2, rowCount: 3, layoutKind: TableLayoutKind.PerPeriodInstance).ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(December)).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var shareId = doc.ColumnDefIds[1];
        var share = await db.ColumnDefs.SingleAsync(c => c.Id == shareId).ConfigureAwait(false);
        share.SetUnit(await UnitIdAsync(db, "pct_vol").ConfigureAwait(false));
        var rows = await db.RowDefs.Where(r => r.TableDefId == doc.TableDefId).OrderBy(r => r.Ordinal).ToListAsync().ConfigureAwait(false);
        rows[0].SetMonthNumber(1);
        rows[1].SetMonthNumber(12);

        foreach (var (rowId, value) in doc.RowIds.Zip(new[] { january, december, always }))
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, rowId, shareId), doc.TableDefId, new CellValueData { ValueNumeric = value }));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);
        return new YearRows(
            doc, [.. rows.Select(r => r.RowKeyValue)], share.Code, await UserAsync(builder, doc.ProjectId).ConfigureAwait(false));
    }

    private sealed record YearRows(TestDocument Doc, IReadOnlyList<string> Rows, string Share, string User);
}
