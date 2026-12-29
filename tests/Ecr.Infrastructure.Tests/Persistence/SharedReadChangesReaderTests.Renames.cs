// tests/Ecr.Infrastructure.Tests/Persistence/SharedReadChangesReaderTests.Renames.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F344: a move renamed a column and another column of the new version has its old code. A record of the time before the move belongs to the renamed
/// column; by the code alone it was taken for the other one, and the change of the renamed column was missed.
/// </summary>
public sealed partial class SharedReadChangesReaderTests
{
    /// <summary>Mutation: find the column of an older record by its code only.</summary>
    /// <param name="calculated">The record is one of the calculation, and the column is asked as a calculated one.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "F344")]
    public async Task A_record_of_a_renamed_column_is_not_one_of_the_column_with_its_old_code(bool calculated)
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc);
        await RenamedAsync(doc.ProjectId, (doc.ColumnDefIds[1], next[2]));
        await CellAsync(doc, 0, 1, "5", "7", minutes: 1, calculated ? CellChangeOrigins.Recalculation : CellChangeOrigins.UserEdit);

        var renamed = await AskAsync(next[2]);
        var other = await AskAsync(next[1]);

        Assert.Equal((false, false), (renamed.Unknown, other.Unknown));
        Assert.Equal([(RowKeyOf(doc, 0), next[2])], renamed.Cells);
        Assert.Empty(other.Cells);

        Task<SharedReadChanges> AskAsync(int column) => calculated ? FindAsync(doc, columns: [], calculated: [column]) : FindAsync(doc, columns: [column]);
    }

    /// <summary>The column kept its code in one move and was renamed in the next: the pair starts at another version than the record, so nobody can tell.</summary>
    /// <remarks>Mutation: look only at the pairs of the column of the record itself.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "F344")]
    public async Task A_column_renamed_two_moves_later_is_unknown(bool calculated)
    {
        var doc = await _builder.BuildAsync(Period);
        var between = await SameStructureAsync(doc, version: "1.5.0");
        var next = await SameStructureAsync(doc);
        await RenamedAsync(doc.ProjectId, (between[1], next[2]));
        await CellAsync(doc, 0, 1, "5", "7", minutes: 1, calculated ? CellChangeOrigins.Recalculation : CellChangeOrigins.UserEdit);

        Assert.True((calculated ? await FindAsync(doc, columns: [], calculated: [next[2]]) : await FindAsync(doc, columns: [next[2]])).Unknown);
    }

    /// <summary>What another project renamed says nothing about this one: here the code is the column.</summary>
    /// <remarks>Mutation: take the pairs of all projects.</remarks>
    [Fact]
    [Trait("Finding", "F344")]
    public async Task A_rename_of_another_project_does_not_count()
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc);
        var foreign = await _builder.BuildAsync(Period);
        await RenamedAsync(foreign.ProjectId, (doc.ColumnDefIds[1], next[2]));
        await CellAsync(doc, 0, 1, "5", "7", minutes: 1);

        Assert.Equal([(RowKeyOf(doc, 0), next[1])], (await FindAsync(doc, columns: next)).Cells);
    }

    /// <summary>The table was renamed and a new one has its code: a deleted row of the old table changes the renamed one.</summary>
    /// <remarks>Mutation: find the table of an older row by its code only.</remarks>
    [Fact]
    [Trait("Finding", "F344")]
    public async Task A_deleted_row_of_a_renamed_table_is_not_one_of_the_table_with_its_old_code()
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc);
        var renamed = await RenamedTableAsync(doc, next);
        await RowAsync(doc, 0, RowChangeAction.Deleted, minutes: 1);

        Assert.Equal([(RowKeyOf(doc, 0), renamed[1])], (await FindAsync(doc, columns: [renamed[1]])).Cells);
        Assert.Empty((await FindAsync(doc, columns: [next[1]])).Cells);
    }

    /// <summary>A total that counts a late row is still found after its column was renamed and another one took the code.</summary>
    /// <remarks>Mutation: find the older record of a total by the code of its column only.</remarks>
    [Fact]
    [Trait("Finding", "F344")]
    public async Task A_total_of_a_renamed_column_that_counts_a_late_row_is_found()
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc);
        await RenamedAsync(doc.ProjectId, (doc.ColumnDefIds[1], next[2]));
        var (total, late) = (doc.RowIds[0], doc.RowIds[1]);
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedRowMark)
            VALUES ({doc.DocumentId}, {doc.SheetDefId}, {Period}, {(byte)DocumentStatus.Approved}, {Approved}, {total})
            """);
        await RowAsync(doc, 1, RowChangeAction.Added, minutes: 1);
        await CellAsync(doc, 0, 1, "5", "7", minutes: 2, CellChangeOrigins.Recalculation);
        var column = next[1];
        var table = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.TableDefId).SingleAsync();

        var held = await new SharedReadChangesReader(db).CountedWithLateRowsAsync(
            doc.DocumentId, new PeriodKey(Period),
            [.. next.Select(c => new TotalOverLateRows(new CellAddress(new PeriodKey(Period), total, c), table, late))], CancellationToken.None);

        Assert.Equal([next[2]], held.Select(c => c.ColumnDefId));
    }

    /// <summary>What a move of the project writes down: pairs "column, what it became".</summary>
    private async Task RenamedAsync(int projectId, params (int From, int To)[] pairs)
    {
        await using var db = _builder.CreateContext();
        foreach (var (from, to) in pairs)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({from}, {to}, 0);
                INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES ({from}, {to}, {projectId});
                """);
        }
    }

    /// <summary>Another table of the next version with the same columns, which the table of the document has become.</summary>
    /// <returns>The ids of its columns, in the order of the document's.</returns>
    private async Task<IReadOnlyList<int>> RenamedTableAsync(TestDocument doc, IReadOnlyList<int> next)
    {
        await using var db = _builder.CreateContext();
        var first = next[0];
        var sheet = await db.TableDefs.Where(t => db.ColumnDefs.Any(c => c.Id == first && c.TableDefId == t.Id)).Select(t => t.SheetDefId).SingleAsync();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Renamed" });
        var table = new TableDef(sheet, EcrCode.Create("RENAMED"), name, 2, TableLayoutKind.Static, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var codes = await db.ColumnDefs.Where(c => c.TableDefId == doc.TableDefId).ToDictionaryAsync(c => c.Id, c => c.Code);
        var columns = doc.ColumnDefIds.Select((id, i) => new ColumnDef(table.Id, EcrCode.Create(codes[id]), name, i + 1, CellDataType.Decimal)).ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        await RenamedAsync(doc.ProjectId, [.. doc.ColumnDefIds.Zip(columns, (was, now) => (was, now.Id))]);
        return [.. columns.Select(c => c.Id)];
    }
}
