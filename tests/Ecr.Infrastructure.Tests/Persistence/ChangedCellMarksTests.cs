// tests/Ecr.Infrastructure.Tests/Persistence/ChangedCellMarksTests.cs
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-changed-cells-in-grid: the read of the marks costs one command whatever there is, looks at a limited number of records and
/// says so, and never takes the original of a sheet for its copy. What it finds is proven over HTTP (<c>CellsChangedSinceSubmissionApiTests</c>).
/// </summary>
[Collection("SqlServer")]
public sealed class ChangedCellMarksTests(SqlServerFixture sql)
{
    private static readonly DateTime Submitted = new(2021, 6, 12, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(300, 1)]
    [InlineData(1, 12)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task One_command_whatever_the_number_of_cells_and_months(int cells, int months)
    {
        var (doc, db) = await ArrangeAsync(cells);
        await using var _ = db;
        await WriteAsync(db, doc, [.. Enumerable.Range(0, cells).Select(row => Cell(doc, row, 1, "1", "2"))]);
        var own = doc.DocumentId.ToString(CultureInfo.InvariantCulture);
        IReadOnlyList<SubmittedMonthColumns> scope =
        [
            .. Enumerable.Range(0, months).Select(m => new SubmittedMonthColumns(doc.PeriodKey.Value + m, Submitted.AddMinutes(-m), doc.ColumnDefIds)),
        ];

        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command => command.Parameters.Contains("@documentId")
                       && Convert.ToString(command.Parameters["@documentId"].Value, CultureInfo.InvariantCulture) == own);
        var read = await Store(db).ReadAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);

        Assert.Equal((cells, false), (read.Stored.Count, read.MoreStored));
        Assert.Equal(1, counter.Tally.Snapshot().Total);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_full_window_is_said_and_the_submitted_value_older_than_it_is_still_found()
    {
        var (doc, db) = await ArrangeAsync(3);
        await using var _ = db;
        await WriteAsync(
            db, doc, Cell(doc, 0, 1, "a", "b"), Cell(doc, 1, 2, "c", "d"), Cell(doc, 2, 3, "g", "h"), Cell(doc, 2, 4, "h", "g"),
            Cell(doc, 0, 5, "b", "e"));
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, doc.ColumnDefIds)];

        var window = await Store(db).ReadAsync(doc.DocumentId, null, scope, 2, CancellationToken.None);
        var all = await Store(db).ReadAsync(doc.DocumentId, null, scope, 100, CancellationToken.None);

        // The newest two records: one cell, submitted as «a»; the other one is the submitted value again.
        Assert.Equal(("a", true), (Assert.Single(window.Stored).SubmittedValue, window.MoreStored));
        Assert.Equal(["a", "c"], all.Stored.OrderBy(c => c.Order.Row).Select(c => c.SubmittedValue));
        Assert.False(all.MoreStored);
        Assert.All(all.Stored, c => Assert.Equal("SRC-A", c.Source));

        // The copy of the sheet has none of the changes of the original.
        Assert.Empty((await Store(db).ReadAsync(doc.DocumentId, 1, scope, 100, CancellationToken.None)).Stored);
    }

    private static IChangedCellMarkStore Store(EcrDbContext db) => new AuditReader(db);

    private async Task<(TestDocument Doc, EcrDbContext Db)> ArrangeAsync(int rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: rows, ct: CancellationToken.None);
        return (doc, builder.CreateContext());
    }

    private static Task WriteAsync(EcrDbContext db, TestDocument doc, params CellChangeRecord[] records)
        => new AuditWriter(db).WriteCellChangesAsync([.. records.Select(r => r with { DocumentId = doc.DocumentId })], CancellationToken.None);

    private static CellChangeRecord Cell(TestDocument doc, int row, int minutes, string? old, string? now)
        => new(
            Submitted.AddMinutes(minutes), new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[1]), doc.DocumentId, $"R{row}", old,
            now, ChangedByUserId: 1, CellChangeOrigins.Integration, IsLateEdit: false, CorrelationId: null, Reason: "SRC-A");
}
