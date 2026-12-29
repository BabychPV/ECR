// tests/Ecr.Infrastructure.Tests/Jobs/RestoreYearTests.BoundWhileArchived.cs
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class RestoreYearTests
{
    /// <summary>
    /// A cell was connected to its source while its month lay in the archive, where the connection finds no numbers. The return marks the one a person
    /// typed as a manual value; without the mark the next load writes over it. The number of the source gets none, and a second return adds nothing.
    /// </summary>
    /// <param name="approved">The month is approved: it gets the mark as well, so the number is safe when the month is opened again.</param>
    /// <remarks>Mutations: do not look at the bindings after the return; leave the approved months out.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task A_number_typed_before_the_archive_is_marked_when_its_cell_was_connected_there(bool approved)
    {
        const int month = 202703;
        await ExecuteAsync($"""
            DELETE arc.CellValue WHERE PeriodKey = {month};
            DELETE arc.TableRow WHERE PeriodKey = {month};
            DELETE arc.TableInstance WHERE PeriodKey = {month};
            """);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: month, columnCount: 2, rowCount: 2);
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var column = doc.ColumnDefIds[1];
        string[] keys = [await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0), await CellSourceBindingTestKit.RowKeyAsync(db, doc, 1)];
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 3, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};
            UPDATE cfg.ColumnDef SET DataType = 6 WHERE Id = {column};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({month}, {doc.RowIds[0]}, {column}, {doc.TableDefId}, 50, 0, 0), ({month}, {doc.RowIds[1]}, {column}, {doc.TableDefId}, 60, 0, 0);
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ('2026-11-02', {month}, {doc.DocumentId}, {doc.RowIds[0]}, N'{keys[0]}', {column}, NULL, N'50', {user}, N'UserEdit', 0, 0),
                   ('2026-11-02', {month}, {doc.DocumentId}, {doc.RowIds[1]}, N'{keys[1]}', {column}, NULL, N'60', {user}, N'Integration', 0, 0);
            """);
        if (approved)
        {
            await ExecuteAsync($"""
                INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
                VALUES ({doc.DocumentId}, {doc.SheetDefId}, {month}, 2, '2026-11-03');
                """);
        }

        await ArchiveAsync(doc.ProjectId, month, month);
        var typed = await CellSourceBindingTestKit.BindAsync(db, doc, column, keys[0]);
        _ = await CellSourceBindingTestKit.BindAsync(db, doc, column, keys[1]);

        await ReturnAsync();
        var first = await MarksAsync();
        await ReturnAsync();

        var expected = $"{month}|{doc.RowIds[0]}|1|{typed.Id}|{user}";
        Assert.Equal((First: expected, Second: expected), (First: first, Second: await MarksAsync()));

        async Task ReturnAsync()
        {
            await using var context = PartOfYearInterceptor.Context(sql.ConnectionString);
            var capabilities = NSubstitute.Substitute.For<Ecr.Application.Ports.ISqlCapabilities>();
            NSubstitute.SubstituteExtensions.Returns(capabilities.ArchiveBatchSize, 500_000);
            var run = await new Ecr.Infrastructure.Jobs.ArchiveRestoreExecutor(context, capabilities)
                .ExecuteAsync(doc.ProjectId, month, month, CancellationToken.None);
            Assert.Equal("Completed", run?.Status);
        }

        Task<string> MarksAsync() => ScalarAsync<string>(
            $"SELECT ISNULL(STRING_AGG(CONCAT(PeriodKey, '|', TableRowId, '|', SourceKind, '|', BindingId, '|', SetByUserId), ';'), '') "
            + $"FROM doc.CellFormulaOverride WHERE ColumnDefId = {column}");
    }
}
