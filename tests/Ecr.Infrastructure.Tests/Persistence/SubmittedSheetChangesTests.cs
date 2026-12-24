// tests/Ecr.Infrastructure.Tests/Persistence/SubmittedSheetChangesTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-submitted-sheet-source-data: what changed in a sheet since it was submitted — one entry per cell, the submitted value against
/// the present one; the count of changed results and of the rows that wait.
/// </summary>
[Collection("SqlServer")]
public sealed class SubmittedSheetChangesTests(SqlServerFixture sql)
{
    private static readonly DateTime Submitted = new(2021, 5, 12, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task A_cell_is_listed_once_with_the_submitted_value_and_the_present_one()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc,
            Cell(doc, 0, 1, -5, "0", "10"), // before the submission: part of what was submitted
            Cell(doc, 0, 1, 1, "10", "11"),
            Cell(doc, 0, 1, 2, "11", "12"),
            Cell(doc, 1, 1, 3, "5", "6"),
            Cell(doc, 1, 1, 4, "6", "5"), // back to the submitted value: not a change
            Cell(doc, 2, 1, 5, null, "7", origin: CellChangeOrigins.Recalculation, reason: null),
            Cell(doc, 2, 0, 1, "1", "2", origin: CellChangeOrigins.Recalculation, reason: null,
                correlation: CellChangeOrigins.SubmitRecalculationCorrelation), // the submission's own recalculation
            Cell(doc, 0, 0, 6, null, "#DIV/0!", origin: "CalcError", reason: null));

        var store = new AuditReader(db);
        var scope = Scope(doc);
        var read = await store.ReadCellsAsync(scope, 50, 100, null, CancellationToken.None);
        var cells = read.Cells;

        Assert.Equal(["->7", "10->12"], cells.Select(c => $"{c.OldValue}->{c.NewValue}"));
        Assert.Equal("SRC-A", cells[1].Reason);
        Assert.Equal((2, null), (read.Count, read.ReadUpTo));
        Assert.Equal(5, await store.CountRecordsAsync(scope, CancellationToken.None));

        // Page by page: nothing lost, nothing twice.
        var first = Assert.Single((await store.ReadCellsAsync(scope, 1, 100, null, CancellationToken.None)).Cells);
        var second = Assert.Single((await store.ReadCellsAsync(scope, 1, 100, new JournalPosition(first.ChangedAt, first.Id), CancellationToken.None)).Cells);
        Assert.Equal("7,12", $"{first.NewValue},{second.NewValue}");
        Assert.Empty((await store.ReadCellsAsync(scope, 1, 100, new JournalPosition(second.ChangedAt, second.Id), CancellationToken.None)).Cells);

        // A column the reader doesn't see gives neither an entry nor a count.
        var hidden = scope with { ColumnDefIds = [doc.ColumnDefIds[0]] };
        Assert.Empty((await store.ReadCellsAsync(hidden, 50, 100, null, CancellationToken.None)).Cells);
        Assert.Equal(0, (await store.ReadCellsAsync(hidden, 50, 100, null, CancellationToken.None)).Count);
        Assert.Equal(0, await store.CountRecordsAsync(hidden, CancellationToken.None));

        // Nor does the original of the sheet show in the list of its copy.
        Assert.Empty((await store.ReadCellsAsync(scope with { SheetCopyId = 1 }, 50, 100, null, CancellationToken.None)).Cells);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Cells_of_a_removed_row_are_not_listed_and_shared_columns_are_read_in_their_own_month()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc, Cell(doc, 0, 0, 1, "1", "2"), Cell(doc, 1, 1, 2, "4", "8"));
        await ExecuteAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {doc.RowIds[1]}");
        var store = new AuditReader(db);
        Assert.Equal("2", Assert.Single((await store.ReadCellsAsync(Scope(doc), 50, 100, null, CancellationToken.None)).Cells).NewValue);

        // Read from another month of the year: only the column that is kept in this one.
        var other = Scope(doc) with
        {
            PeriodKey = 202602, SharedColumns = [new CellChangeOwnerColumns(doc.PeriodKey.Value, [doc.ColumnDefIds[0]])],
        };
        Assert.Equal(1, (await store.ReadCellsAsync(other, 50, 100, null, CancellationToken.None)).Count);
        Assert.Equal(1, await store.CountRecordsAsync(other, CancellationToken.None));
        Assert.Equal(2, (await store.ReadMarkAsync(other, 0, CancellationToken.None)).DocumentRecords);
        Assert.Equal(0, (await store.ReadCellsAsync(other with { SharedColumns = null }, 50, 100, null, CancellationToken.None)).Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Window_by_window_every_cell_comes_once_with_its_submitted_value()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc,
            Cell(doc, 0, 0, 1, "a", "b"), Cell(doc, 1, 0, 2, "c", "d"), Cell(doc, 0, 0, 3, "b", "e"),
            Cell(doc, 2, 0, 3, "g", "h"), Cell(doc, 2, 0, 4, "h", "g"), Cell(doc, 0, 1, 4, "i", "j"), Cell(doc, 0, 0, 5, "e", "f"));
        var store = new AuditReader(db);
        var seen = new List<string>();
        JournalPosition? after = null;
        var calls = 0;
        do
        {
            var read = await store.ReadCellsAsync(Scope(doc), 50, 2, after, CancellationToken.None);
            Assert.True(read.Count <= 2);
            seen.AddRange(read.Cells.Select(c => $"{c.OldValue}->{c.NewValue}"));
            after = read.ReadUpTo;
            calls++;
        }
        while (after is not null);

        Assert.Equal(["a->f", "i->j", "c->d"], seen);
        Assert.Equal(4, calls);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Changed_results_are_counted_after_the_submission_and_only_from_the_known_row_on()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(1, Submitted);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var store = new AuditReader(db);
        Assert.Equal(new SubmittedSheetMark(0, 0, 0, 0, 0), await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None));

        // The clock of the worker is behind the one that submitted: the row is still after the submission.
        await NoteAsync(3, Submitted.AddMinutes(-10));
        var first = await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None);
        await NoteAsync(4, Submitted.AddMinutes(1));
        var second = await store.ReadMarkAsync(Scope(doc), first.LastResultNote, CancellationToken.None);

        Assert.Equal(3, first.ResultChanges);
        Assert.Equal(4, second.ResultChanges);
        Assert.True(second.LastResultNote > first.LastResultNote);
        Assert.Equal(7, (await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None)).ResultChanges);

        // Returned to work: nobody approves it, no row.
        state.Reject(1, "again", Submitted.AddMinutes(2));
        await db.SaveChangesAsync();
        await NoteAsync(5, Submitted.AddMinutes(3));
        Assert.Equal(7, (await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None)).ResultChanges);

        Task NoteAsync(int numbers, DateTime now)
            => Ecr.Infrastructure.Jobs.SubmittedSheetResultNote.WriteAsync(
                db, now, doc.PeriodKey.Value,
                new Dictionary<(long, int, long), int> { [(doc.DocumentId, doc.SheetDefId, 0)] = numbers }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task One_command_per_read_whatever_the_number_of_cells(int cells)
    {
        var (doc, db) = await ArrangeAsync(rows: cells, period: 202502);
        await using var _ = db;
        await WriteAsync(db, doc, [.. Enumerable.Range(0, cells).Select(row => Cell(doc, row, 1, 1, "1", "2"))]);
        var store = new AuditReader(db);
        var own = $"{doc.DocumentId}";

        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command => command.Parameters.Contains("@documentId")
                       && Convert.ToString(command.Parameters["@documentId"].Value, System.Globalization.CultureInfo.InvariantCulture) == own);
        var records = await store.CountRecordsAsync(Scope(doc), CancellationToken.None);
        var page = await store.ReadCellsAsync(Scope(doc), 50, 1000, null, CancellationToken.None);
        await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None);

        Assert.Equal((cells, (long)cells), (page.Count, records));
        Assert.Equal(Math.Min(cells, 50), page.Cells.Count);
        Assert.Equal(3, counter.Tally.Snapshot().Total);
    }

    private async Task<(TestDocument Doc, EcrDbContext Db)> ArrangeAsync(int rows = 3, int period = 202601)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: period, columnCount: 2, rowCount: rows, ct: CancellationToken.None);
        return (doc, builder.CreateContext());
    }

    private static SubmittedSheetScope Scope(TestDocument doc)
        => new(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, null, Submitted, doc.ColumnDefIds, null);

    private static Task WriteAsync(EcrDbContext db, TestDocument doc, params CellChangeRecord[] records)
        => new AuditWriter(db).WriteCellChangesAsync(records, CancellationToken.None);

    private static CellChangeRecord Cell(
        TestDocument doc, int row, int column, int minutes, string? old, string? now, string origin = CellChangeOrigins.Integration,
        string? reason = "SRC-A", string? correlation = null)
        => new(
            Submitted.AddMinutes(minutes), new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[column]), doc.DocumentId,
            $"R{row}", OldValue: old, NewValue: now, ChangedByUserId: 1, Origin: origin, IsLateEdit: false, CorrelationId: correlation,
            Reason: reason);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }
}
