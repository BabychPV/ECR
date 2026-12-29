// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.Order.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class PermitUsageAfterMoveTests
{
    /// <summary>
    /// Two rows with the same number, the permit in the second column of the first row and in the first column of the second: a list of one line holds the
    /// first line of the whole list, live and archived. Which of the two that is, the row key says and not the column.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Rows_with_the_same_number_are_cut_in_the_order_of_the_whole_list(bool archived)
    {
        const int month = 202603;
        var permit = (await PermitsAsync(1)).Ids[0];
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: month, columnCount: 2, rowCount: 2);
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.TableRow SET Ordinal = 1 WHERE PeriodKey = {month} AND Id IN ({document.RowIds[0]}, {document.RowIds[1]});
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
            VALUES ({month}, {document.RowIds[0]}, {document.ColumnDefIds[1]}, {document.TableDefId}, {permit}, 0, 0),
                   ({month}, {document.RowIds[1]}, {document.ColumnDefIds[0]}, {document.TableDefId}, {permit}, 0, 0);
            """);
        var keys = await db.TableRows.Where(r => r.Id == document.RowIds[0] || r.Id == document.RowIds[1]).Select(r => r.RowKeyValue).ToListAsync();
        try
        {
            if (archived)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                    SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId FROM doc.TableInstance
                     WHERE PeriodKey = {month} AND DocumentId = {document.DocumentId};
                    INSERT arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                    SELECT PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt FROM doc.TableRow
                     WHERE PeriodKey = {month} AND Id IN ({document.RowIds[0]}, {document.RowIds[1]});
                    INSERT arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
                    SELECT PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty FROM doc.CellValue
                     WHERE PeriodKey = {month} AND TableRowId IN ({document.RowIds[0]}, {document.RowIds[1]});
                    DELETE doc.CellValue WHERE PeriodKey = {month} AND TableRowId IN ({document.RowIds[0]}, {document.RowIds[1]});
                    """);
            }

            async Task<List<string?>> RowsAsync(int take)
                => [.. (await new PermitStore(db).FindUsagesAsync(permit, [document.ProjectId], null, take, CancellationToken.None)).Usage.Items.Select(i => i.RowKey)];

            var whole = await RowsAsync(10);
            Assert.Equal(keys.Order(StringComparer.Ordinal), whole);
            Assert.Equal(whole.Take(1), await RowsAsync(1));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE arc.CellValue WHERE PeriodKey = {month} AND TableRowId IN ({document.RowIds[0]}, {document.RowIds[1]});
                DELETE arc.TableRow WHERE PeriodKey = {month} AND Id IN ({document.RowIds[0]}, {document.RowIds[1]});
                DELETE arc.TableInstance WHERE PeriodKey = {month} AND DocumentId = {document.DocumentId};
                """);
        }
    }
}
