// tests/Ecr.Infrastructure.Tests/Persistence/ConnectedAfterRenameTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A number was typed, the project moved to a version that names the column otherwise, and the cell was connected to its source after that. The journal
/// knows the number under the former column. Without the mark the first load writes over it.
/// </summary>
/// <remarks>Mutation: give the statement of the connection no renames, or those of every project.</remarks>
[Collection("SqlServer")]
public sealed class ConnectedAfterRenameTests(SqlServerFixture sql)
{
    /// <param name="own">The rename was made by the move of this project; otherwise by that of another one, and it says nothing here.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task A_number_typed_before_a_rename_is_kept_when_its_cell_is_connected(bool own)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        var project = own ? doc.ProjectId : (await builder.BuildAsync(202601, columnCount: 1, rowCount: 1)).ProjectId;
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var column = doc.ColumnDefIds[1];
        var former = (await EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "0", layout: 0, [("NAMED_BEFORE", null)])).Columns[0];
        db.ColumnRenames.Add(new ColumnRename(former, column));
        db.ColumnRenameProjects.Add(new ColumnRenameProject(former, column, project));
        db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, doc.RowIds[0], column), doc.TableDefId, new CellValueData { ValueNumeric = 9m }));
        var binding = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({new DateTime(2026, 11, 2, 1, 0, 0, DateTimeKind.Utc)}, {doc.PeriodKey.Value}, {doc.DocumentId}, {doc.RowIds[0]}, {rowKey}, {former},
                    NULL, N'9', {user}, N'UserEdit', 0, 0)
            """);
        ConvertedCellTarget[] cells = [new(binding.Id, doc.TableDefId, column, rowKey)];
        var at = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(false);

        async Task<bool> MarkedAsync(Func<FieldMapConversionStore, Task> rule)
        {
            await using var context = builder.CreateContext();
            await using var transaction = await context.Database.BeginTransactionAsync();
            await rule(new FieldMapConversionStore(context, router));
            var marked = await context.CellFormulaOverrides.AnyAsync(o => o.TableRowId == doc.RowIds[0] && o.ColumnDefId == column);
            await transaction.RollbackAsync();
            return marked;
        }

        var told = (await new FieldMapConversionStore(db, router).CountHumanCellsAsync(cells, CancellationToken.None)).GetValueOrDefault((column, rowKey));
        var connection = await MarkedAsync(s => s.KeepHumanCellsAsManualAsync(cells, "test", user, at, CancellationToken.None));
        var move = await MarkedAsync(s => s.KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, at, CancellationToken.None));

        Assert.Equal((Told: own ? 1 : 0, Connection: own, Move: own), (Told: told, Connection: connection, Move: move));
    }

    /// <summary>
    /// A load names cells of two versions, that of today and the former one, whose table stands only in another month of the project. In the month of the
    /// load the former column is no column of today: its entry is that of the renamed one, and the typed number stays.
    /// </summary>
    /// <remarks>Mutation: take the tables of the project in all its months.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task A_former_table_in_another_month_does_not_hide_the_rename()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var column = doc.ColumnDefIds[1];
        var (formerTable, formerColumns) = await EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "0", layout: 0, [("NAMED_BEFORE", null)]);
        var former = formerColumns[0];
        db.ColumnRenames.Add(new ColumnRename(former, column));
        db.ColumnRenameProjects.Add(new ColumnRenameProject(former, column, doc.ProjectId));
        db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, doc.RowIds[0], column), doc.TableDefId, new CellValueData { ValueNumeric = 9m }));
        var binding = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES (202602, NEXT VALUE FOR doc.TableInstanceSeq, {doc.DocumentId}, {formerTable}, SYSUTCDATETIME(), SYSUTCDATETIME());
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({new DateTime(2026, 11, 2, 1, 0, 0, DateTimeKind.Utc)}, {doc.PeriodKey.Value}, {doc.DocumentId}, {doc.RowIds[0]}, {rowKey}, {former},
                    NULL, N'9', {user}, N'UserEdit', 0, 0)
            """);
        ConvertedCellTarget[] cells = [new(binding.Id, doc.TableDefId, column, rowKey), new(binding.Id, formerTable, former, rowKey)];
        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(false);

        await new FieldMapConversionStore(db, router).KeepHumanCellsOfFoldAsync(
            cells, doc.ProjectId, 202601, 202601, new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        Assert.True(await db.CellFormulaOverrides.AnyAsync(o => o.TableRowId == doc.RowIds[0] && o.ColumnDefId == column));
    }
}
