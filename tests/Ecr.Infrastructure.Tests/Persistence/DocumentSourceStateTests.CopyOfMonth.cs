// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStateTests.CopyOfMonth.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class DocumentSourceStateTests
{
    private const int January = (March / 100 * 100) + 1;

    /// <summary>
    /// March of the source has no number in its own instance, so the reader takes the one the instance of January has for March. Changed
    /// there, it marks the approved March of the reader. With a number of its own March does not read the copy: no mark. A draft is marked too.
    /// </summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [Trait("Finding", "H04")]
    public async Task A_number_of_March_changed_in_the_January_instance_of_the_source_is_marked(bool ownNumber, bool approved, bool expected)
    {
        var w = await ArrangeAsync(recordRun: false);
        var versionId = w.World.Source.TemplateVersionId;

        // The panel is about approved months; an open one is asked for by the submission, which it refuses.
        async Task<IReadOnlyList<SourceIssueRow>> MarksAsync()
        {
            if (approved)
            {
                return await ListAsync(w);
            }

            await using var context = sql.CreateContext();
            return await new DocumentSourceMonthGate(context, DependencyGraphTestKit.Provider(context))
                .ListOutdatedMonthsAsync(w.World.Land.DocumentId, [March], CancellationToken.None);
        }

        try
        {
            await using var db = sql.CreateContext();
            var (table, column) = await db.TableInstances.Where(i => i.Id == w.InstanceId)
                .Join(db.ColumnDefs, i => i.TableDefId, c => c.TableDefId, (i, c) => new ValueTuple<int, int>(i.TableDefId, c.Id))
                .SingleAsync();
            var ids = new BulkCellLoader(sql.ConnectionString, 1000);
            var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            var row = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(new PeriodKey(January), instance, w.World.Source.DocumentId, table, Approved.AddDays(-2)));
            db.TableRows.Add(new TableRow(new PeriodKey(January), row, instance, RowKey.Create("CH4"), 1, Approved.AddDays(-2)));
            db.RowDefs.Add(new RowDef(
                table, RowKey.Create("CH4"), 7, new LocalizedText(new Dictionary<string, string> { ["en"] = "CH4" }), RowKind.Item));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {versionId};
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                VALUES ({January}, {row}, {column}, {table}, 1.5, 0, 0);
                """);
            if (ownNumber)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                    VALUES ({March}, {w.RowIds[0]}, {column}, {table}, 7.5, 0, 0);
                    """);
            }

            await JobAsync(w, new RecordingRunner(), includeApproved: false, Approved.AddDays(-1));
            if (approved)
            {
                await SourceIssueWorld.AddStateAsync(
                    sql, w.World.Land.DocumentId, w.World.Land.SheetDefId, March, Approved.AddHours(-1), Approved);
            }

            Assert.Empty(await MarksAsync());

            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.CellValue SET ValueNumeric = 2.5 WHERE PeriodKey = {January} AND TableRowId = {row} AND ColumnDefId = {column};
                UPDATE doc.TableRow SET IsDeleted = IsDeleted WHERE PeriodKey = {January} AND Id = {row};
                """);

            var code = await db.Templates.Where(t => t.Id == w.World.SourceTemplateId).Select(t => t.Code).SingleAsync();
            var reader = new SourceDocumentReader(
                db, new CalculationResultStore(db, new TestClock(DateTime.UtcNow)), new SourceDocumentCompositionCache());
            var read = (await reader.GetAsync(w.World.Source.ProjectId, code, March / 100, CancellationToken.None))!.Values;
            Assert.Equal(ownNumber ? 7.5m : 2.5m, Assert.Single(read, v => v.Month == 3 && v.Row == "CH4").Value);
            Assert.Equal(expected, (await MarksAsync()).Count == 1);
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {versionId}");
        }
    }
}
