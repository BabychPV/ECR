using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>
    /// F229: in a year layout the permit of a row belongs to the first month of the year. An older one left stored in a later month is shown on no
    /// page, so the report by permit must not credit the number of that month to it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F229")]
    public async Task A_permit_left_in_a_later_month_of_a_year_layout_is_neither_on_the_page_nor_in_the_report()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            EcrApiFactory created;
            Environment.SetEnvironmentVariable(RoutingFlag, "false");
            try
            {
                created = new EcrApiFactory(sql);
            }
            finally
            {
                Environment.SetEnvironmentVariable(RoutingFlag, null);
            }

            using var app = created;
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var september = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == YearSeptember && r.TableInstanceId == s.SeptemberInstanceId && r.RowKeyValue == s.RowKey)
                .Select(r => r.Id).SingleAsync().ConfigureAwait(true);
            var permit = await db.ColumnDefs.AsNoTracking()
                .Where(c => c.LookupRegistryDefId != null && db.ColumnDefs.Any(m => m.Id == s.SepColumnId && m.TableDefId == c.TableDefId))
                .Select(c => new { c.Id, c.TableDefId }).SingleAsync().ConfigureAwait(true);
            var permitA = await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == YearAnchor && c.ColumnDefId == permit.Id).Select(c => c.ValueRegistryEntryId).SingleAsync().ConfigureAwait(true);
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(YearSeptember), september, s.SepColumnId), permit.TableDefId, new CellValueData { ValueNumeric = 12m }));
            await db.SaveChangesAsync().ConfigureAwait(true);

            var shown = await PermitOnPageAsync(s.AnchorInstanceId).ConfigureAwait(true);
            Assert.Equal(shown, await PermitOnPageAsync(s.SeptemberInstanceId).ConfigureAwait(true));
            Assert.Equal([permitA], await PermitsInReportAsync().ConfigureAwait(true));

            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(YearSeptember), september, permit.Id), permit.TableDefId, new CellValueData { ValueRegistryEntryId = s.PermitBId }));
            await db.SaveChangesAsync().ConfigureAwait(true);

            // The page of either month still shows permit A, and so must the report.
            Assert.Equal(shown, await PermitOnPageAsync(s.AnchorInstanceId).ConfigureAwait(true));
            Assert.Equal(shown, await PermitOnPageAsync(s.SeptemberInstanceId).ConfigureAwait(true));
            Assert.Equal([permitA], await PermitsInReportAsync().ConfigureAwait(true));

            async Task<string> PermitOnPageAsync(long instanceId)
                => (await SliceRowAsync(app, client, s, instanceId).ConfigureAwait(false)).GetProperty("cells").GetProperty(s.PermitColumnCode).GetRawText();

            Task<List<long?>> PermitsInReportAsync() => db.Database.SqlQuery<long?>(
                $"SELECT CAST(PermitId AS bigint) AS Value FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {s.DocumentId} AND ColumnCode = {s.SepColumnCode}").ToListAsync();
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }
}
