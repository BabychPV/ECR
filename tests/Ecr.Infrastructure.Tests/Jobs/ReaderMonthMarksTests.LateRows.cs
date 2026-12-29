using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A21 in the job of an edit: a month column typed into a row that an approved month does not have.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// A methodology reads the column of January for the other months. March is approved, then a value of January is typed into a row added after that: March
    /// does not have the row, so nothing there is out of date; February is open and is marked. A row of the template is in March, and marks both.
    /// </summary>
    /// <remarks>Mutation: the job tells no row - red.</remarks>
    /// <param name="later">The row was added after the approval.</param>
    [Theory]
    [Trait("Requirement", "A21")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_month_column_typed_into_a_row_added_later_does_not_mark_the_approved_month(bool later)
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        await ApproveAsync(s, Mar);
        var row = s.Doc.RowIds[0];
        await using (var db = s.Builder.CreateContext())
        {
            var mark = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE wf.ApprovalState SET ApprovedRowMark = {mark} WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Mar}");
            if (later)
            {
                row = mark + 1;
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), row, s.Doc.TableInstanceId, RowKey.Create("LATER"), 99, EditAt));
                await db.SaveChangesAsync();
            }
        }

        await using (var db = s.Builder.CreateContext())
        {
            await new FormulaRecalculationJob(
                    FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db,
                    readerMonths: Marks(db, s, metadata: await MetadataAsync(s)))
                .ExecuteAsync(
                    new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(row, s.MonthColumn)]),
                    Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        Assert.Equal(later ? [Feb] : LaterMonths, await MarkedAsync(s));
    }
}
