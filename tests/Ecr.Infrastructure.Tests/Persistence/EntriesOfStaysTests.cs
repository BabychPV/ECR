using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F187: the project was on version 1, went to version 2 and came back with a rename, so the number typed into the first column stands in the second one
/// of the same version. Both rules of the marks and "where this value comes from" say so; the load itself is tested over HTTP in <c>Ecr.Api.Tests</c>.
/// </summary>
[Collection("SqlServer")]
public sealed class EntriesOfStaysTests(SqlServerFixture sql)
{
    private static readonly DateTime First = new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);

    /// <param name="kept">The moves left their records.</param>
    /// <remarks>
    /// Mutations: leave out the stay (<c>Visit</c>) in the join of either rule, or in the grouping of the last entries; without records nothing says
    /// that the number has moved, and the source, which wrote last under that code, speaks for the first column.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public async Task The_marks_and_the_origin_follow_the_number_of_a_returned_project(bool kept)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202603, columnCount: 3, rowCount: 1);
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var (before, now) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        var code = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == before).Select(c => c.Code).SingleAsync();
        var other = await EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "2", layout: 0, [(code, null)]);
        var otherVersion = await db.TableDefs.Where(t => t.Id == other.TableId)
            .Join(db.SheetDefs, t => t.SheetDefId, s => s.Id, (_, s) => s.TemplateVersionId).SingleAsync();
        var back = other.Columns[0];
        await db.Database.ExecuteSqlAsync($"""
            INSERT cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({back}, {now}, 0);
            INSERT cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES ({back}, {now}, {doc.ProjectId});
            """);
        if (kept)
        {
            await RecordAsync(First, new VersionPathRecord(
                doc.TemplateId, doc.TemplateVersionId, otherVersion, 0, DateTime.MinValue, 0, false, [], [], [[doc.TableDefId, other.TableId]]));
            await RecordAsync(First.AddDays(1), new VersionPathRecord(
                doc.TemplateId, otherVersion, doc.TemplateVersionId, 0, First, 1, false, [[back, now]], [], [[other.TableId, doc.TableDefId]]));
        }

        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var cells = new List<ConvertedCellTarget>();
        foreach (var column in new[] { before, now })
        {
            var binding = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
            cells.Add(new ConvertedCellTarget(binding.Id, doc.TableDefId, column, rowKey));
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, doc.RowIds[0], column), doc.TableDefId, new CellValueData { ValueNumeric = 9m, IsCalculated = false }));
        }

        await db.SaveChangesAsync();
        await JournalAsync(First.AddHours(-1), before, CellChangeOrigins.UserEdit);
        await JournalAsync(First.AddDays(2), before, CellChangeOrigins.Integration);

        var byConnection = await MarkedByAsync(s => s.KeepHumanCellsAsManualAsync(cells, "test", user, First.AddDays(3), CancellationToken.None));
        var byMove = await MarkedByAsync(s => s.KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, First.AddDays(3), CancellationToken.None));
        var origins = new List<string?>();
        foreach (var column in new[] { before, now })
        {
            origins.Add((await new CellSourceStore(db, Substitute.For<IUnitCatalog>())
                .LastWriteAsync(doc.DocumentId, doc.TableDefId, rowKey, column, [doc.PeriodKey.Value], CancellationToken.None))?.Origin);
        }

        Assert.Equal(byConnection, byMove);
        if (kept)
        {
            Assert.Equal(now, Assert.Single(byMove));
            Assert.Equal(CellChangeOrigins.Integration, origins[0]);
            Assert.Equal(CellChangeOrigins.UserEdit, origins[1]);
        }
        else
        {
            Assert.DoesNotContain(before, byMove);
        }

        async Task RecordAsync(DateTime at, VersionPathRecord record)
        {
            var json = JsonSerializer.Serialize(record, JsonSerializerOptions.Web);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId)
                VALUES ({at}, 0, {VersionPathRecord.EntityType}, {doc.ProjectId}, 0, {VersionPathRecord.Operation}, {json}, {user})
                """);
        }

        Task<int> JournalAsync(DateTime at, int column, string origin) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({at}, {doc.PeriodKey.Value}, {doc.DocumentId}, {doc.RowIds[0]}, {rowKey}, {column}, NULL, N'9', {user}, {origin}, 0, 0)
            """);

        async Task<List<int>> MarkedByAsync(Func<FieldMapConversionStore, Task> rule)
        {
            await using var own = builder.CreateContext();
            await using var transaction = await own.Database.BeginTransactionAsync();
            await rule(new FieldMapConversionStore(own));
            var marks = await own.CellFormulaOverrides.AsNoTracking().Where(o => o.TableInstanceId == doc.TableInstanceId).Select(o => o.ColumnDefId).ToListAsync();
            await transaction.RollbackAsync();
            return [.. marks.Order()];
        }
    }
}
