// tests/Ecr.Adapters.Tests/Excel/ExcelImportApplyWorkbookTests.Locks.cs
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Ecr.Adapters.Excel;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>H09: an import takes the locks of all its sheets at once, in the order of all writers, right before it writes.</summary>
public sealed partial class ExcelImportApplyWorkbookTests
{
    /// <summary>
    /// Sheets 1, 2, 3. The import writes 2 and 3 and needs sheet 1 too, which reads its column. The edit holds sheet 1 and needs
    /// sheet 2, which reads its column. Submissions of 1 and 2 come meanwhile. Nobody writes the same cell, so all four end and the
    /// three numbers are written.
    /// </summary>
    /// <param name="importIsRead">Sheet 1 reads the column of the import; without it the import needs no third sheet: the control.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task An_import_an_edit_and_two_submissions_all_end(bool importIsRead)
    {
        var world = await ArrangeAsync([1, 1, 1]);
        var tables = world.Tables.OrderBy(t => t.SheetDefId).ToList();
        var (first, second, third) = (tables[0], tables[1], tables[2]);
        var plan = await PlanOfAsync(world, [(second, 71m), (third, 72m)]);
        var version = (await VersionsAsync(first))[first.RowKeys[0]];
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var importDecided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var import = OutcomeAsync(async () =>
        {
            await using var db = CreateContext();
            var importer = Parts(
                db, Writer(world), plan, decide: importIsRead ? ReadBy(second, first) : null,
                decided: async () =>
                {
                    importDecided.TrySetResult();
                    await go.Task.WaitAsync(ct);
                }).Importer;
            await importer.ApplyAsync(world.Doc.DocumentId, Token, ct);
        });
        var edit = OutcomeAsync(async () =>
        {
            await using var db = CreateContext();
            var patch = Parts(
                db, Writer(world), plan, gates: inner => new HoldingGate(inner, first.SheetDefId, editHolds, go.Task),
                decide: ReadBy(first, second)).Patch;
            await patch.HandleAsync(
                new PatchCellsRequest(
                    first.TableInstanceId, PeriodKeyValue, "UserEdit",
                    [new PatchRow(first.RowKeys[0], version, [new PatchCell(first.ColumnCodes[^1], 70m)])]),
                ct);
        });
        Task<string> submissionOfFirst, submissionOfSecond;
        try
        {
            var bothStand = Task.WhenAll(importDecided.Task, editHolds.Task);
            var ended = await Task.WhenAny(bothStand, import, edit, Task.Delay(TimeSpan.FromMinutes(1), ct));
            Assert.True(ended == bothStand, $"The set-up failed: {(ended is Task<string> early ? await early : "timeout")}");
            submissionOfFirst = OutcomeAsync(() => SubmitAsync(world, first, sheetIsMarked: false, ct));
            submissionOfSecond = OutcomeAsync(() => SubmitAsync(world, second, sheetIsMarked: false, ct));
            await UntilWaitingOrEndedAsync("sheet-edit", ct, submissionOfFirst, submissionOfSecond);
        }
        finally
        {
            go.TrySetResult();
        }

        var numbers = (await import, await edit, await submissionOfFirst, await submissionOfSecond);
        var text = $"Import on sheets 2 and 3: {numbers.Item1}; edit on sheet 1: {numbers.Item2}; submission of sheet 1: {numbers.Item3}; "
                   + $"submission of sheet 2: {numbers.Item4}. Entered 70, 71, 72; the sheets show "
                   + $"{await NumberAsync(first)}, {await NumberAsync(second)}, {await NumberAsync(third)}.";
        Assert.True(numbers == ("done", "done", "done", "done"), text);
        Assert.True((await NumberAsync(first), await NumberAsync(second), await NumberAsync(third)) == (70m, 71m, 72m), text);
    }

    /// <summary>The number of commands does not grow with the number of sheets: the locks are one call, their states another.</summary>
    /// <remarks>
    /// One sheet needs one command less than two or ten: its state is read with the rights, and the states of all other sheets are one question
    /// (<c>AccessDecisionService</c>), which is not asked when there are none.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task An_import_costs_the_same_commands_for_1_and_for_10_sheets()
    {
        var world = await ArrangeAsync([.. Enumerable.Repeat(1, 10)]);
        await using var db = CreateContext();
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await connection.OpenAsync();
        connection.StatisticsEnabled = true;

        async Task<(long Commands, int Locks, TimeSpan Held, List<string> Texts)> MeasureAsync(int sheets)
        {
            var texts = new List<string>();
            var plan = await PlanOfAsync(world, [.. world.Tables.Take(sheets).Select((t, i) => (t, 100m + i))]);
            FirstSheetGate? gate = null;
            var importer = Parts(db, Writer(world), plan, gates: inner =>
            {
                var proxy = FirstSheetGate.Over(inner);
                gate = (FirstSheetGate)(object)proxy;
                return proxy;
            }).Importer;
            await using var transaction = await db.Database.BeginTransactionAsync();
            connection.ResetStatistics();
            PatchCellsResponse response;
            using (new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (ReferenceEquals(command.Connection, connection))
                {
                    texts.Add(command.CommandText);
                }

                return true;
            }))
            {
                response = await importer.ApplyAsync(world.Doc.DocumentId, Token, CancellationToken.None);
            }

            var held = Stopwatch.GetElapsedTime(gate!.FirstAt);
            var statistics = connection.RetrieveStatistics();
            var commands = Convert.ToInt64(statistics["UnpreparedExecs"], CultureInfo.InvariantCulture)
                           + Convert.ToInt64(statistics["PreparedExecs"], CultureInfo.InvariantCulture);
            var locks = await db.Database
                .SqlQuery<int>($"""
                    SELECT COUNT(*) AS Value FROM sys.dm_tran_locks
                     WHERE resource_type = 'APPLICATION' AND request_session_id = @@SPID AND resource_description LIKE '%sheet-edit%'
                    """)
                .SingleAsync();
            await transaction.RollbackAsync();
            Assert.Equal(sheets, response.AppliedCells);
            return (commands, locks, held, texts);
        }

        await MeasureAsync(10);   // the caches of the process
        var one = await MeasureAsync(1);
        var two = await MeasureAsync(2);
        var ten = await MeasureAsync(10);

        var text = $"1 sheet: {one.Commands} commands, {one.Locks} locks, {one.Held.TotalMilliseconds:0} ms from the first lock to the end; "
                   + $"2 sheets: {two.Commands} commands; "
                   + $"10 sheets: {ten.Commands} commands, {ten.Locks} locks, {ten.Held.TotalMilliseconds:0} ms.\n"
                   + "Only with ten sheets: " + string.Join("\n---\n", ten.Texts.Except(one.Texts));
        Assert.Equal((1, 2, 10), (one.Locks, two.Locks, ten.Locks));
        Assert.True(two.Commands == ten.Commands, text);
        Assert.True(ten.Commands - one.Commands is 0 or 1, text);
    }

    /// <summary>
    /// The readers of a column are worked out under the lock of the structure. A copy of a reader sheet, which needs this lock alone, waits
    /// for the end of the import, so the import knows all sheets it has to lock.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task A_copy_of_a_reader_sheet_waits_until_the_import_has_ended()
    {
        var world = await ArrangeAsync([1, 1]);
        var (reader, written) = (world.Tables[0], world.Tables[1]);
        var plan = await PlanOfAsync(world, [(written, 71m)]);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        Task<string>? copying = null;
        decimal? seenByCopy = null;

        await using var db = CreateContext();
        var importer = Parts(db, Writer(world), plan, decide: ReadBy(written, reader), decided: async () =>
        {
            copying = OutcomeAsync(async () =>
            {
                await using var other = CreateContext();
                await new UnitOfWork(other).ExecuteInTransactionAsync(
                    async inner =>
                    {
                        await new SheetEditGate(other).EnterStructureAsync(world.Doc.DocumentId, exclusive: true, inner);
                        seenByCopy = await NumberAsync(written);
                    },
                    ct);
            });
            await UntilWaitingOrEndedAsync("doc-structure", ct, copying);
        }).Importer;
        await importer.ApplyAsync(world.Doc.DocumentId, Token, ct);

        Assert.Equal("done", await copying!);
        Assert.Equal(71m, seenByCopy);
    }

    /// <summary>
    /// A sheet is submitted while the workbook is checked. The submission doesn't wait for the import; the import sees it under its locks,
    /// is refused as for a submitted sheet, and writes nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task A_sheet_submitted_while_the_workbook_is_checked_refuses_the_import()
    {
        var world = await ArrangeAsync([1, 1]);
        var plan = await PlanOfAsync(world, [(world.Tables[0], 71m), (world.Tables[1], 72m)]);
        var before = await StateAsync(world);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        Task<string>? submission = null;

        await using var db = CreateContext();
        var importer = Parts(db, Writer(world), plan, decided: async () =>
        {
            submission = OutcomeAsync(() => SubmitAsync(world, world.Tables[1], sheetIsMarked: true, ct));
            await UntilWaitingOrEndedAsync("sheet-edit", ct, submission);
        }).Importer;
        var error = await Record.ExceptionAsync(() => importer.ApplyAsync(world.Doc.DocumentId, Token, ct));

        Assert.Equal("done", await submission!);
        var denied = Assert.IsType<AccessDeniedException>(error);
        Assert.Equal(nameof(EditDenyReason.DocumentSubmitted), denied.Details!["reason"]?.ToString());
        Assert.Equal(before, await StateAsync(world));
    }

    /// <summary>
    /// The second sheet of the workbook is being submitted at the moment of the locks. The import does not wait with the first sheet in
    /// hand: it is refused with a reason that passes, holds nothing and has written nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task A_sheet_that_is_being_submitted_refuses_the_import_at_once()
    {
        var world = await ArrangeAsync([1, 1]);
        var tables = world.Tables.OrderBy(t => t.SheetDefId).ToList();
        var plan = await PlanOfAsync(world, [(tables[0], 71m), (tables[1], 72m)]);
        var before = await StateAsync(world);

        await using var other = CreateContext();
        await using var submitting = await other.Database.BeginTransactionAsync();
        await new SheetEditGate(other).EnterSubmitAsync(world.Doc.DocumentId, tables[1].SheetDefId, Period, CancellationToken.None);

        await using var db = CreateContext();
        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Parts(db, Writer(world), plan).Importer.ApplyAsync(world.Doc.DocumentId, Token, CancellationToken.None));

        Assert.Equal("ECR-DOC-4091", error.ErrorCode);
        Assert.Equal("err.ECR-DOC-4091.sheetBeingSubmitted", error.Details!["messageKey"]);
        Assert.Equal((1, 0), await SheetLocksAsync("sheet-edit"));   // the submission alone
        Assert.Equal(before, await StateAsync(world));
    }

    /// <summary>The cells of <paramref name="written"/> belong to the year and a formula of the sheet of <paramref name="reader"/> reads them.</summary>
    private static Func<CellAddress, EditDecision, EditDecision> ReadBy(ExtraTable written, ExtraTable reader)
        => (address, decision) => written.ColumnDefIds.Contains(address.ColumnDefId)
            ? decision with
            {
                AnnualPeriods = [PeriodKeyValue],
                DependentInput = true,
                DependentOnlyOtherSheets = true,
                DependentReaderSheets = [new DependentReaderSheet(reader.SheetDefId, $"S{reader.SheetDefId}")],
            }
            : decision;

    /// <summary>A preview with one new number in the first row of each table.</summary>
    private async Task<string> PlanOfAsync(World world, IReadOnlyList<(ExtraTable Table, decimal Value)> changes)
    {
        var diffs = new List<TableDiff>();
        foreach (var (table, value) in changes)
        {
            diffs.Add(new TableDiff(
                table.TableInstanceId, PeriodKeyValue, [new ImportChange(table.RowKeys[0], table.ColumnCodes[^1], null, value)], [],
                await VersionsAsync(table)));
        }

        return JsonSerializer.Serialize(new ImportPlan(world.Doc.DocumentId, PeriodKeyValue, diffs), Options);
    }

    private async Task<Dictionary<string, string>> VersionsAsync(ExtraTable table)
    {
        await using var db = CreateContext();
        var rows = await new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now))
            .GetRowsBatchAsync([table.TableInstanceId], Period, CancellationToken.None);
        return rows[table.TableInstanceId].ToDictionary(s => s.RowKey, s => s.RowVersion, StringComparer.Ordinal);
    }

    /// <summary>The locks of a submission, in its order: structure, header, the sheet; it may leave the sheet submitted.</summary>
    private async Task SubmitAsync(World world, ExtraTable table, bool sheetIsMarked, CancellationToken ct)
    {
        await using var db = CreateContext();
        await new UnitOfWork(db).ExecuteInTransactionAsync(
            async inner =>
            {
                var gate = new SheetEditGate(db);
                await gate.EnterStructureAsync(world.Doc.DocumentId, exclusive: false, inner);
                await gate.EnterHeaderAsync(world.Doc.DocumentId, exclusive: false, inner);
                await gate.EnterSubmitAsync(world.Doc.DocumentId, table.SheetDefId, Period, inner);
                if (sheetIsMarked)
                {
                    var state = new ApprovalState(world.Doc.DocumentId, table.SheetDefId, PeriodKeyValue);
                    state.Submit(userId: 1, Now);
                    db.ApprovalStates.Add(state);
                    await db.SaveChangesAsync(inner);
                }
            },
            ct);
    }

    /// <summary>"done", or what the person is told.</summary>
    private static async Task<string> OutcomeAsync(Func<Task> action)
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

    /// <summary>Until each of the tasks waits for a lock of the kind or has ended.</summary>
    private async Task UntilWaitingOrEndedAsync(string kind, CancellationToken ct, params Task[] tasks)
    {
        while ((await SheetLocksAsync(kind)).Waiting + tasks.Count(t => t.IsCompleted) < tasks.Length)
        {
            await Task.Delay(50, ct);
        }
    }

    /// <summary>Application locks of the kind in this database: how many are held and how many are waited for.</summary>
    private async Task<(int Held, int Waiting)> SheetLocksAsync(string kind)
    {
        var (held, waiting) = (0, 0);
        await QueryAsync(
            $"""
            SELECT ISNULL(SUM(CASE WHEN request_status = 'GRANT' THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN request_status = 'GRANT' THEN 0 ELSE 1 END), 0)
              FROM sys.dm_tran_locks
             WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID() AND resource_description LIKE '%{kind}%'
            """,
            reader => (held, waiting) = (reader.GetInt32(0), reader.GetInt32(1)));
        return (held, waiting);
    }

    private async Task<decimal?> NumberAsync(ExtraTable table)
    {
        decimal? value = null;
        await QueryAsync(
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {PeriodKeyValue} AND TableRowId = {table.RowIds[0]} AND ColumnDefId = {table.ColumnDefIds[^1]}",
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

    /// <summary>The real gate, call for call; it notes when a sheet is asked for the first time.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from this type at run time, so it can't be sealed.
    private class FirstSheetGate : DispatchProxy
#pragma warning restore CA1852
    {
        private ISheetEditGate _inner = null!;

        public long FirstAt { get; private set; }

        public static ISheetEditGate Over(ISheetEditGate inner)
        {
            var proxy = Create<ISheetEditGate, FirstSheetGate>();
            ((FirstSheetGate)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (FirstAt == 0 && (targetMethod!.Name.StartsWith("EnterEdit", StringComparison.Ordinal)
                                 || targetMethod.Name.StartsWith("EnterSheets", StringComparison.Ordinal)))
            {
                FirstAt = Stopwatch.GetTimestamp();
            }

            return targetMethod!.Invoke(_inner, args);
        }
    }
}
