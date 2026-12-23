// tests/Ecr.Infrastructure.Tests/Persistence/SubmittedSheetChangesTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-submitted-sheet-source-data: what changed in a sheet since it was submitted — one entry per cell, the submitted value against
/// the present one; rows that came and rows that went, the latter with their values.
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
        var cells = await store.ReadCellsAsync(scope, 50, null, CancellationToken.None);
        var totals = await store.CountAsync(scope, CancellationToken.None);

        Assert.Equal(["->7", "10->12"], cells.Select(c => $"{c.OldValue}->{c.NewValue}"));
        Assert.Equal("SRC-A", cells[1].Reason);
        Assert.Equal((2, 0, 0, 5L), (totals.Cells, totals.RowsAdded, totals.RowsRemoved, totals.Records));

        // Page by page: nothing lost, nothing twice.
        var first = Assert.Single(await store.ReadCellsAsync(scope, 1, null, CancellationToken.None));
        var second = Assert.Single(await store.ReadCellsAsync(scope, 1, (first.ChangedAt, first.Id), CancellationToken.None));
        Assert.Equal("7,12", $"{first.NewValue},{second.NewValue}");
        Assert.Empty(await store.ReadCellsAsync(scope, 1, (second.ChangedAt, second.Id), CancellationToken.None));

        // A column the reader doesn't see gives neither an entry nor a count.
        var hidden = scope with { ColumnDefIds = [doc.ColumnDefIds[0]] };
        Assert.Empty(await store.ReadCellsAsync(hidden, 50, null, CancellationToken.None));
        Assert.Equal((0, 0L), ((await store.CountAsync(hidden, CancellationToken.None)).Cells, (await store.CountAsync(hidden, CancellationToken.None)).Records));

        // Nor does the original of the sheet show in the list of its copy.
        Assert.Empty(await store.ReadCellsAsync(scope with { SheetCopyId = 1 }, 50, null, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Removed_rows_come_first_with_their_last_values_then_the_added_ones()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc, Cell(doc, 1, 0, -9, null, "3"), Cell(doc, 1, 1, -8, null, "4"), Cell(doc, 1, 1, 1, "4", "8"));
        await new RowChangeAudit(db).WriteRowChangesAsync(
            [
                Row(doc, 1, 2, RowChangeAction.Deleted),
                Row(doc, 2, 3, RowChangeAction.Added),
                Row(doc, 0, 4, RowChangeAction.Deleted), // removed and restored: neither
                Row(doc, 0, 5, RowChangeAction.Restored),
            ],
            CancellationToken.None);
        await ExecuteAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {doc.RowIds[1]}");

        var store = new AuditReader(db);
        var scope = Scope(doc);
        var rows = await store.ReadRowsAsync(scope, 50, null, CancellationToken.None);
        var totals = await store.CountAsync(scope, CancellationToken.None);

        Assert.Equal([RowChangeAction.Deleted, RowChangeAction.Added], rows.Select(r => r.Change.Action));
        Assert.Equal(["3", "8"], rows[0].Values.Select(v => v.Value));
        Assert.All(rows[0].Values, v => Assert.NotNull(v.ColumnCode));
        Assert.Empty(rows[1].Values);

        // The cells of the removed row are with the row, not in the list of cells.
        Assert.Empty(await store.ReadCellsAsync(scope, 50, null, CancellationToken.None));
        Assert.Equal((0, 1, 1, 5L), (totals.Cells, totals.RowsAdded, totals.RowsRemoved, totals.Records));

        var next = Assert.Single(await store.ReadRowsAsync(scope, 1, (true, rows[0].Change.Id), CancellationToken.None));
        Assert.Equal(RowChangeAction.Added, next.Change.Action);
        Assert.Empty(await store.ReadRowsAsync(scope with { TableDefIds = [] }, 50, null, CancellationToken.None));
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
        var totals = await store.CountAsync(Scope(doc), CancellationToken.None);
        var page = await store.ReadCellsAsync(Scope(doc), 50, null, CancellationToken.None);
        await store.ReadRowsAsync(Scope(doc), 50, null, CancellationToken.None);

        Assert.Equal(cells, totals.Cells);
        Assert.Equal(Math.Min(cells, 50), page.Count);
        Assert.Equal(3, counter.Tally.Snapshot().Total);
    }

    private async Task<(TestDocument Doc, EcrDbContext Db)> ArrangeAsync(int rows = 3, int period = 202601)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: period, columnCount: 2, rowCount: rows, ct: CancellationToken.None);
        return (doc, builder.CreateContext());
    }

    private static SubmittedSheetScope Scope(TestDocument doc)
        => new(doc.DocumentId, doc.PeriodKey.Value, null, Submitted, doc.ColumnDefIds, [doc.TableDefId], null);

    private static Task WriteAsync(EcrDbContext db, TestDocument doc, params CellChangeRecord[] records)
        => new AuditWriter(db).WriteCellChangesAsync(records, CancellationToken.None);

    private static CellChangeRecord Cell(
        TestDocument doc, int row, int column, int minutes, string? old, string? now, string origin = CellChangeOrigins.Integration,
        string? reason = "SRC-A", string? correlation = null)
        => new(
            Submitted.AddMinutes(minutes), new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[column]), doc.DocumentId,
            $"R{row}", OldValue: old, NewValue: now, ChangedByUserId: 1, Origin: origin, IsLateEdit: false, CorrelationId: correlation,
            Reason: reason);

    private static RowChangeRecord Row(TestDocument doc, int row, int minutes, RowChangeAction action)
        => new(
            Submitted.AddMinutes(minutes), doc.DocumentId, doc.PeriodKey.Value, doc.TableInstanceId, doc.TableDefId, doc.RowIds[row],
            $"R{row}", action, 1, CellChangeOrigins.Integration, null);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }
}
