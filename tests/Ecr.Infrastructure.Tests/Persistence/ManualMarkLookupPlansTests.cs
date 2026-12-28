// tests/Ecr.Infrastructure.Tests/Persistence/ManualMarkLookupPlansTests.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Whether a cell has a mark of a manual value (<c>doc.CellFormulaOverride</c>) is asked by its whole key. By the month alone every cell goes through all
/// marks of the month, those of other documents too: the server chose that while the table was small, and a plan that is kept stays so when it has grown.
/// </summary>
/// <remarks>
/// One pass over the marks of the month for all cells together (a hash or merge join) is allowed: it does not grow with the cells.
/// Mutation: leave the choice of the key to the server.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "H14")]
public sealed class ManualMarkLookupPlansTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Rows = 200;
    private const int Others = 5_000;
    private const int First = 202601;
    private const int Month = 202603;

    [Theory]
    [InlineData("the cells a load may write")]
    [InlineData("numbers typed right after the binding")]
    [InlineData("numbers without a formula, counted")]
    [InlineData("numbers without a formula, taken")]
    [InlineData("the first month of a year move")]
    [InlineData("calculated numbers written")]
    public async Task A_mark_is_asked_by_the_key_of_its_cell(string question)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(First, columnCount: 3, rowCount: Rows);
        _ = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Month));
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var (typed, calculated) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, i.TableDefId, 5, CASE WHEN c.Id = {calculated} THEN 1 ELSE 0 END, 0
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             CROSS JOIN (VALUES ({typed}), ({calculated})) AS c (Id)
             WHERE i.DocumentId = {doc.DocumentId} AND i.PeriodKey = {Month};
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            SELECT '2026-11-02', r.PeriodKey, i.DocumentId, r.Id, r.RowKey, {typed}, NULL, N'5', {user}, N'UserEdit', 0, 0
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = {doc.DocumentId} AND i.PeriodKey = {Month};
            """);
        var keys = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == First && doc.RowIds.Contains(r.Id)).Select(r => r.RowKeyValue).ToListAsync();
        Assert.Equal(Rows, keys.Count);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await transaction.CreateSavepointAsync("asked");
        await AskAsync(question, db, recorder, doc, keys);
        await transaction.RollbackToSavepointAsync("asked");

        // One mark in the month, and the server knows it: with statistics left to chance the plan without the key was wrong in one run and right in the next.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
            VALUES ({Month}, {-Others - 1}, {typed}, -1, N'Mark of another', {user}, '2026-11-03', 0, NULL);
            UPDATE STATISTICS doc.CellFormulaOverride WITH FULLSCAN;
            """);
        var few = await StepsAsync(db, transaction, recorder);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
            SELECT {Month}, -n.N, {typed}, -1, N'Marks of others', {user}, '2026-11-03', 0, NULL
              FROM (SELECT TOP ({Others}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
            """);
        var many = await StepsAsync(db, transaction, recorder);
        await transaction.RollbackAsync();

        var report = $"{question}\nfew marks\n{string.Join('\n', few)}\n{Others} marks of others in the month\n{string.Join('\n', many)}";
        output.WriteLine(report);
        Assert.True(few.Count > 0 && many.Count > 0, "The marks are not asked: the check proves nothing.\n" + report);
        Assert.True(
            few.Concat(many).All(s => s.SoughtBy == "ColumnDefId, PeriodKey, TableRowId" || s.Lookups <= 1),
            "A mark is looked for by something else than its cell:\n" + report);
    }

    /// <summary>The seeks and scans of the marks, from the actual plans. The transaction is left as it was.</summary>
    private static async Task<List<PlanStep>> StepsAsync(EcrDbContext db, IDbContextTransaction transaction, PlanRecorder recorder)
    {
        await transaction.CreateSavepointAsync("replayed");
        var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), recorder);
        await transaction.RollbackToSavepointAsync("replayed");
        return [.. steps.Where(s => s.Table == "CellFormulaOverride")];
    }

    /// <summary>Puts the commands of the question into the recorder.</summary>
    private static async Task AskAsync(string question, EcrDbContext db, PlanRecorder recorder, TestDocument doc, List<string> keys)
    {
        var (typed, calculated) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        ColumnWithoutFormula[] lost = [new(calculated, calculated, Month: 0, OnceForYear: false, AllRows: true, Rows: [])];
        switch (question)
        {
            case "the cells a load may write":
                recorder.Commands.Add((MaterializeCollectedDataJob.SyncCellsSql,
                [
                    Json("@folds", Array.Empty<object>()),
                    Json("@cells", keys.Select((r, n) => new { k = Month, b = n + 1, r, c = typed, v = 7, y = (string?)null })),
                    new("@now", SqlDbType.DateTime2) { Value = DBNull.Value },
                    new("@readAt", SqlDbType.DateTime2) { Value = DBNull.Value },
                    Number("@tableDef", doc.TableDefId),
                    Number("@project", doc.ProjectId),
                ]));
                break;
            case "numbers typed right after the binding":
                recorder.Commands.Add((MaterializeCollectedDataJob.TypedMeanwhileSql,
                [
                    Json("@bindings", keys.Select((r, n) => new { b = n + 1, c = typed, r, f = "2026-11-01T00:00:00.000", u = "2026-11-30T00:00:00.000" })),
                    Number("@project", doc.ProjectId),
                    Number("@from", Month),
                    Number("@to", Month),
                ]));
                break;
            case "numbers without a formula, counted":
                recorder.IsOn = true;
                var counted = await new DocumentVersionMigrationStore(db).CountNumbersWithoutFormulaAsync(doc.ProjectId, First, lost, [], CancellationToken.None);
                Assert.Equal(Rows, counted.Sum(c => c.Numbers));
                break;
            case "numbers without a formula, taken":
                recorder.IsOn = true;
                var taken = await new DocumentVersionMigrationStore(db).TakeNumbersWithoutFormulaAsync(
                    doc.ProjectId, First, lost, [], batch: 10_000, CancellationToken.None);
                Assert.Equal(Rows, taken.Count);
                break;
            case "calculated numbers written":
                var rows = await db.TableRows.AsNoTracking()
                    .Where(r => r.PeriodKeyValue == Month && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == doc.DocumentId))
                    .Select(r => r.Id).ToListAsync();
                Assert.Equal(Rows, rows.Count);
                var seven = new CellValueData { ValueNumeric = 7, IsCalculated = true };
                CellRecord[] cells = [.. rows.Select(r => new CellRecord(new CellAddress(new PeriodKey(Month), r, calculated), doc.TableDefId, seven))];
                recorder.Commands.Add((NormalizedCellStore.UpsertSql,
                [
                    new("@cells", SqlDbType.Structured) { TypeName = "doc.CellValueTvp", Value = NormalizedCellStore.ToCellRecords(cells) },
                ]));
                break;
            default:
                recorder.Commands.Add((
                    DocumentVersionMigrationStore.Prelude + DocumentVersionMigrationStore.AnchorScopeSql + DocumentVersionMigrationStore.AnchorCandidatesSql,
                [
                    Number("@projectId", doc.ProjectId),
                    new("@templateId", SqlDbType.Int) { Value = DBNull.Value },
                    new("@isPrimary", SqlDbType.Bit) { Value = true },
                    Number("@fromPeriod", 0),
                    Json("@sheets", new[] { new { o = doc.SheetDefId, n = doc.SheetDefId } }),
                    Json("@tables", new[] { new { o = doc.TableDefId, n = doc.TableDefId } }),
                    Json("@columns", new[] { new { o = typed, n = typed, t = doc.TableDefId } }),
                    Json("@monthColumns", Array.Empty<object>()),
                    Json("@rows", doc.RowDefIds.Select(r => new { o = r, n = r })),
                    Json("@headers", Array.Empty<object>()),
                    Json("@newRows", Array.Empty<object>()),
                    Json("@anchorColumns", new[] { typed }),
                    new("@apply", SqlDbType.Bit) { Value = false },
                    new("@now", SqlDbType.DateTime2) { Value = DBNull.Value },
                ]));
                break;
        }

        recorder.IsOn = false;
        Assert.NotEmpty(recorder.Commands);
    }

    private static SqlParameter Json(string name, object value) => new(name, SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(value) };

    private static SqlParameter Number(string name, int value) => new(name, SqlDbType.Int) { Value = value };
}
