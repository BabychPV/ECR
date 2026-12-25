using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A workbook that writes two sheets, a single edit, and the submissions of two sheets, all of one month. A yearly column written by the
/// workbook is read by a formula of a third sheet, so the workbook locks that sheet too.
/// </summary>
public sealed partial class PatchCellsWorkbookTests
{
    /// <summary>
    /// Sheets 1, 2, 3. The workbook holds 2 and 3 (the importer takes them in advance) and still needs sheet 1, which reads its column. The
    /// edit holds sheet 1 and still needs sheet 2, which reads its column. Submissions of 1 and 2 wait behind them. Nobody writes the same
    /// cell, so all four end and both numbers are written.
    /// </summary>
    /// <param name="workbookIsRead">
    /// Sheet 1 reads the column of the workbook; without it the workbook needs no third sheet: this is the control.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "workbook-against-submission")]
    public async Task A_workbook_on_two_sheets_an_edit_and_two_submissions_all_end(bool workbookIsRead)
    {
        var world = await ArrangeAsync([1, 1]);
        var tables = world.Tables.OrderBy(t => t.SheetDefId).ToList();
        Assert.Equal(3, tables.Select(t => t.SheetDefId).Distinct().Count());
        var (first, second, third) = (tables[0], tables[1], tables[2]);
        var versions = await VersionsAsync(world);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;

        var bookHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var book = Outcome(async () =>
        {
            await using var db = world.Builder.CreateContext();
            var handler = Handler(db, Writer(world), decide: workbookIsRead ? ReadBy(second, first) : null);
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async inner =>
                {
                    var gate = new SheetEditGate(db);
                    var held = new Dictionary<(int SheetDefId, long? SheetCopyId), DocumentStatus>();
                    await gate.EnterStructureAsync(world.Doc.DocumentId, exclusive: false, inner);
                    held[(second.SheetDefId, null)] = await gate.EnterEditAsync(world.Doc.DocumentId, second.SheetDefId, Period, inner);
                    held[(third.SheetDefId, null)] = await gate.EnterEditNoWaitAsync(world.Doc.DocumentId, third.SheetDefId, Period, inner);
                    bookHolds.TrySetResult();
                    await go.Task.WaitAsync(inner);
                    await handler.HandleWorkbookAsync(
                        [Number(second, versions, 71m), Number(third, versions, 72m)], new List<RecalculationSeed>(), new List<RowWindowChange>(),
                        inner, held);
                },
                ct);
        });
        var edit = Outcome(async () =>
        {
            await using var db = world.Builder.CreateContext();
            var handler = Handler(
                db, Writer(world), gate: inner => new HoldingGate(inner, first.SheetDefId, editHolds, go.Task), decide: ReadBy(first, second));
            await handler.HandleAsync(Number(first, versions, 70m), ct);
        });
        Task<string> submissionOfFirst, submissionOfSecond;
        try
        {
            var bothHold = Task.WhenAll(bookHolds.Task, editHolds.Task);
            var ended = await Task.WhenAny(bothHold, book, edit, Task.Delay(TimeSpan.FromMinutes(1), ct));
            Assert.True(ended == bothHold, $"The locks were not set up: {(ended is Task<string> early ? await early : "timeout")}");
            submissionOfFirst = Outcome(() => LockForSubmissionAsync(world, first, ct));
            submissionOfSecond = Outcome(() => LockForSubmissionAsync(world, second, ct));
            await UntilWaitingAsync(2, ct);
        }
        finally
        {
            go.TrySetResult();
        }

        var text = $"Workbook on sheets 2 and 3: {await book}; edit on sheet 1: {await edit}; submission of sheet 1: {await submissionOfFirst}; "
                   + $"submission of sheet 2: {await submissionOfSecond}. Entered 70, 71, 72; the sheets show "
                   + $"{await NumberAsync(first)}, {await NumberAsync(second)}, {await NumberAsync(third)}.";
        Assert.True(
            await book == "done" && await edit == "done" && await submissionOfFirst == "done" && await submissionOfSecond == "done", text);
        Assert.True((await NumberAsync(first), await NumberAsync(second), await NumberAsync(third)) == (70m, 71m, 72m), text);
    }

    /// <summary>The cells of <paramref name="written"/> are yearly and a formula of the sheet of <paramref name="reader"/> reads them.</summary>
    private static Func<CellAddress, EditDecision, EditDecision> ReadBy(Table written, Table reader)
        => (address, decision) => written.ColumnIds.Contains(address.ColumnDefId)
            ? decision with
            {
                AnnualPeriods = [PeriodKeyValue],
                DependentInput = true,
                DependentOnlyOtherSheets = true,
                DependentReaderSheets = [new DependentReaderSheet(reader.SheetDefId, $"S{reader.SheetDefId}")],
            }
            : decision;

    private static PatchCellsRequest Number(Table table, Dictionary<long, Dictionary<string, string>> versions, decimal value)
        => new(
            table.InstanceId, PeriodKeyValue, "UserEdit",
            [new PatchRow(table.RowKeys[0], versions[table.InstanceId][table.RowKeys[0]], [new PatchCell(table.ColumnCodes[^1], value)])]);

    /// <summary>The locks of a submission, in its order: structure, header, the sheet.</summary>
    private static async Task LockForSubmissionAsync(World world, Table table, CancellationToken ct)
    {
        await using var db = world.Builder.CreateContext();
        await new UnitOfWork(db).ExecuteInTransactionAsync(
            async inner =>
            {
                var gate = new SheetEditGate(db);
                await gate.EnterStructureAsync(world.Doc.DocumentId, exclusive: false, inner);
                await gate.EnterHeaderAsync(world.Doc.DocumentId, exclusive: false, inner);
                await gate.EnterSubmitAsync(world.Doc.DocumentId, table.SheetDefId, Period, inner);
            },
            ct);
    }

    /// <summary>"done", or what the person is told.</summary>
    private static async Task<string> Outcome(Func<Task> action)
    {
        try
        {
            await action();
            return "done";
        }
        catch (Exception refusal)
        {
            return $"refused ({refusal.GetType().Name}: {refusal.Message})";
        }
    }

    private async Task UntilWaitingAsync(int count, CancellationToken ct)
    {
        while (true)
        {
            var waiting = 0;
            await QueryAsync(
                """
                SELECT COUNT(*) FROM sys.dm_tran_locks
                WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()
                  AND resource_description LIKE '%sheet-edit%'
                """,
                reader => waiting = reader.GetInt32(0));
            if (waiting >= count)
            {
                return;
            }

            await Task.Delay(50, ct);
        }
    }

    private async Task<decimal?> NumberAsync(Table table)
    {
        decimal? value = null;
        await QueryAsync(
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {PeriodKeyValue} AND TableRowId = {table.RowIds[0]} AND ColumnDefId = {table.ColumnIds[^1]}",
            reader => value = reader.IsDBNull(0) ? null : reader.GetDecimal(0));
        return value;
    }

    /// <summary>The real gate; it stops once, right after the lock of one sheet.</summary>
    private sealed class HoldingGate(ISheetEditGate inner, int sheet, TaskCompletionSource holds, Task go) : ISheetEditGate
    {
        public async Task<DocumentStatus> EnterEditAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        {
            var status = await inner.EnterEditAsync(documentId, sheetDefId, periodKey, ct);
            if (sheetDefId == sheet && holds.TrySetResult())
            {
                await go.WaitAsync(ct);
            }

            return status;
        }

        public Task<DocumentStatus> EnterEditNoWaitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
            => inner.EnterEditNoWaitAsync(documentId, sheetDefId, periodKey, ct);

        public Task EnterSubmitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
            => inner.EnterSubmitAsync(documentId, sheetDefId, periodKey, ct);

        public Task<int?> EnterStructureAsync(long documentId, bool exclusive, CancellationToken ct)
            => inner.EnterStructureAsync(documentId, exclusive, ct);

        public Task EnterHeaderAsync(long documentId, bool exclusive, CancellationToken ct)
            => inner.EnterHeaderAsync(documentId, exclusive, ct);
    }
}
