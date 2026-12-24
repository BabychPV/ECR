// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.LateRow.cs
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private const decimal Approved = 1111.25m;

    /// <summary>
    /// An approved January with one row and the number <see cref="Approved"/>; <c>AddLateRowAsync</c> adds a row with the number
    /// 3333.25, <c>ArchiveAsync</c> moves the year to the archive. The year comes back whatever the test finds.
    /// </summary>
    private async Task WithApprovedJanuaryAsync(Func<TestDocumentBuilder, TestDocument, Task> arrange, Func<ApprovedJanuary, Task> act)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(false);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            January, columnCount: 3, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12)
            .ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(May)).ConfigureAwait(false);
        await arrange(builder, doc).ConfigureAwait(false);
        var userName = await UserAsync(builder, doc).ConfigureAwait(false);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({January}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1111.25, 0, 0);
            """).ConfigureAwait(false);
        await ApprovedMonths.ApproveAsync(sql, doc.DocumentId, doc.SheetDefId, new PeriodKey(January)).ConfigureAwait(false);
        var archived = false;
        try
        {
            await act(new ApprovedJanuary(
                doc,
                userName,
                () => ExecuteAsync($"""
                    DECLARE @late bigint = NEXT VALUE FOR doc.TableRowSeq;
                    INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
                    VALUES ({January}, @late, {doc.TableInstanceId}, N'LATER', 2, 0, SYSUTCDATETIME());
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                    VALUES ({January}, @late, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 3333.25, 0, 0);
                    """),
                async last =>
                {
                    archived = true;
                    await ArchiveAsync(doc, last).ConfigureAwait(false);
                })).ConfigureAwait(false);
        }
        finally
        {
            if (archived)
            {
                await RestoreAsync(doc).ConfigureAwait(false);
            }

            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}").ConfigureAwait(false);
        }
    }

    private sealed record ApprovedJanuary(
        TestDocument Doc, string UserName, Func<Task> AddLateRowAsync, Func<int, Task> ArchiveUpToAsync)
    {
        public Task ArchiveAsync() => ArchiveUpToAsync(Last);
    }
}
