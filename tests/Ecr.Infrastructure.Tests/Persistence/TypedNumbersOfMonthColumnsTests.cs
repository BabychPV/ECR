// tests/Ecr.Infrastructure.Tests/Persistence/TypedNumbersOfMonthColumnsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// H14: the job that returns a project marks its typed numbers month by month. In a table with a column for each month the journal is read only for the
/// month of the column: read for the whole year, it is read twelve times. The entries of a former version of the template still count.
/// </summary>
[Collection("SqlServer")]
public sealed class TypedNumbersOfMonthColumnsTests(SqlServerFixture sql)
{
    private static readonly DateTime At = new(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Twelve calls for one month each read as many entries of the journal as one call for the year, and mark the same numbers; the cells found are not read
    /// again for each entry. A mark is looked for by its cell, not among all marks of the month, those of other documents too.
    /// </summary>
    /// <remarks>
    /// Mutations: read the journal of the whole year for a month column; look for a mark without naming the key; take the wanted codes from the found
    /// cells inside the statement (17 million rows for 2,400 cells and 7,200 entries).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task Twelve_months_one_by_one_do_not_read_the_journal_of_the_year_twelve_times()
    {
        const int rows = 200;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 1, rowCount: rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        for (var month = 2; month <= 12; month++)
        {
            _ = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202600 + month));
        }

        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        await db.Database.OpenConnectionAsync();
        db.Database.SetCommandTimeout(300);
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var bound = await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[0], await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext.CellSourceBinding
                (EntityFieldMapId, TableDefId, ColumnDefId, RowKey, Aggregation, IsStep, WindowKind, StartMonthOffset, StartDay, StartHour,
                 EndMonthOffset, EndDay, EndHour, AllowManualOverride, IsActive, CreatedByUserId, CreatedAt, ModifiedAt)
            SELECT b.EntityFieldMapId, b.TableDefId, c.Id, r.RowKey, b.Aggregation, b.IsStep, b.WindowKind, b.StartMonthOffset, b.StartDay, b.StartHour,
                   b.EndMonthOffset, b.EndDay, b.EndHour, b.AllowManualOverride, b.IsActive, b.CreatedByUserId, b.CreatedAt, b.ModifiedAt
              FROM ext.CellSourceBinding AS b
              JOIN cfg.ColumnDef AS c ON c.TableDefId = b.TableDefId AND c.IsMonthColumn = 1
              JOIN doc.TableRow AS r ON r.PeriodKey = {doc.PeriodKey.Value} AND r.TableInstanceId = {doc.TableInstanceId}
             WHERE b.Id = {bound.Id} AND (c.Id <> b.ColumnDefId OR r.RowKey <> b.RowKey);
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, 5, 0, 0
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.IsMonthColumn = 1 AND c.MonthNumber = i.PeriodKey % 100
             WHERE i.DocumentId = {doc.DocumentId};
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            SELECT DATEADD(hour, e.N, '2026-11-01'), r.PeriodKey, i.DocumentId, r.Id, r.RowKey, c.Id, NULL, N'5', {user}, N'UserEdit', 0, 0
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.IsMonthColumn = 1 AND c.MonthNumber = i.PeriodKey % 100
             CROSS JOIN (VALUES (1), (2), (3)) AS e (N)
             WHERE i.DocumentId = {doc.DocumentId};
            """);

        // First, while the table of the marks is as small as it gets here: this is when the server took the other index.
        List<PlanStep> steps;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            steps = [.. (await StepsOfMarchAsync(db, recorder, transaction, doc.ProjectId)).Where(s => s.Table == "CellFormulaOverride")];
            await transaction.RollbackAsync();
        }

        Assert.True(steps.Count(s => s.Lookups >= rows) >= 2, "The look before the marks and that at their insert:\n" + string.Join('\n', steps));
        Assert.True(
            steps.TrueForAll(s => s is { Index: "PK_CellFormulaOverride", SoughtBy: "ColumnDefId, PeriodKey, TableRowId" }),
            "A mark is looked for by something else than its cell:\n" + string.Join('\n', steps));

        (int From, int To)[] asYear = [(202601, 202612)];
        (int From, int To)[] byMonth = [.. Enumerable.Range(202601, 12).Select(m => (m, m))];
        const int cells = 12 * rows;
        Assert.Equal((cells, cells), (await MarksAsync(asYear), await MarksAsync(byMonth)));

        // Rows of the plans, not pages of the session: those hold what the server reads to compile, which differs between two runs.
        // A plan may start from the twelve tables of the year and read the found cells once for each: that is twelve rows for a cell, whatever the number of
        // cells. The defect read all found cells for each entry of the journal: 7,200 rows for a cell here.
        const int readsOfAYear = 4 * 12;
        foreach (var ranges in new[] { asYear, byMonth })
        {
            var read = await ReadAsync(ranges);
            var told = $"{ranges.Length} calls:\n" + string.Join('\n', read.OrderByDescending(s => s.Rows).Take(12));
            Assert.True(3 * cells == read.Where(s => s.Index == "IX_CellChange_Cell").Sum(s => s.Rows), "Each entry of the journal is read once. " + told);
            Assert.True(read.Where(s => s.Table.StartsWith('@')).Sum(s => s.Rows) <= readsOfAYear * cells, "The tables of the command are read a few times for a cell. " + told);
        }

        async Task<List<PlanStep>> ReadAsync((int From, int To)[] ranges)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var read = new List<PlanStep>();
            foreach (var (from, to) in ranges)
            {
                read.AddRange(await StepsAsync(db, recorder, transaction, doc.ProjectId, from, to));
            }

            await transaction.RollbackAsync();
            return read;
        }

        async Task<int> MarksAsync((int From, int To)[] ranges)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            foreach (var (from, to) in ranges)
            {
                await new FieldMapConversionStore(db, Router()).KeepHumanCellsOfReturnedMonthsAsync(doc.ProjectId, from, to, At, CancellationToken.None);
            }

            var marks = await db.CellFormulaOverrides.CountAsync(o => db.TableInstances.Any(i => i.Id == o.TableInstanceId && i.DocumentId == doc.DocumentId));
            await transaction.RollbackAsync();
            return marks;
        }
    }

    /// <summary>
    /// A number was typed when the template had one column for all months, and that month has a column of its own now: the entry stands under the former
    /// column in the same month. Typed in another month, it is the number of another column.
    /// </summary>
    /// <remarks>Mutation: leave out the entries of the former column.</remarks>
    [Theory]
    [InlineData(3, true)]
    [InlineData(5, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task A_number_typed_before_the_months_became_columns_is_kept_in_its_month(int typedIn, bool kept)
    {
        var (builder, doc, rows) = await YearTableAsync();
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId}");
        var former = (await EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "0", layout: 0, [("ONE_FOR_ALL", null)])).Columns[0];
        var formerVersion = await (
            from c in db.ColumnDefs
            join t in db.TableDefs on c.TableDefId equals t.Id
            join s in db.SheetDefs on t.SheetDefId equals s.Id
            where c.Id == former
            select s.TemplateVersionId).SingleAsync();
        var map = $$"""
            {"projectId":{{doc.ProjectId}},"fromVersionId":{{formerVersion}},"toVersionId":{{doc.TemplateVersionId}},"monthColumns":[{"o":{{former}},"m":3,"n":{{doc.MonthColumnDefIds[2]}}},{"o":{{former}},"m":5,"n":{{doc.MonthColumnDefIds[4]}}}]}
            """;
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId) VALUES (SYSUTCDATETIME(), N'DocumentVersionMigrated', {map}, {user})
            """);

        Assert.Equal(kept, await MarkedAsync(builder, db, doc, doc.MonthColumnDefIds[2], numberIn: 3, rows, former, typedIn));
    }

    /// <summary>
    /// The other way round: the number was typed when the column was that of March, and today one column is for the whole year. Its number stands in
    /// the first month, its entry in March, so here the journal of the whole year is read.
    /// </summary>
    /// <remarks>Mutation: read only the month of the cell for every column.</remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task A_number_typed_into_a_month_column_is_kept_where_one_column_is_for_the_year_now(int typedIn)
    {
        var (builder, doc, rows) = await YearTableAsync();
        await using var db = builder.CreateContext();
        var column = doc.ColumnDefIds[1];
        var code = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
        var former = (await EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "0", layout: 1, [(code, 3)])).Columns[0];

        Assert.True(await MarkedAsync(builder, db, doc, column, numberIn: 1, rows, former, typedIn));
    }

    /// <summary>
    /// The calendar of the project has no February: a number in the column of February stands in a month that is there, and is kept when that month returns.
    /// </summary>
    /// <remarks>Mutation: leave out the columns of all other months, also of those the calendar does not have.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task A_number_in_the_column_of_a_month_the_calendar_does_not_have_is_kept()
    {
        var (builder, doc, rows) = await YearTableAsync();
        await using var db = builder.CreateContext();
        Assert.False(await db.Periods.AnyAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == 202602));
        var february = doc.MonthColumnDefIds[1];

        Assert.True(await MarkedAsync(builder, db, doc, february, numberIn: 1, rows, february, typedIn: 1));
    }

    /// <summary>
    /// The marks of a returned month read the tables of the documents of that project only: 6,000 tables of other documents, 500 in each month, add none.
    /// </summary>
    /// <remarks>Mutation: ask for the tables of the month first and for their project after.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H14")]
    public async Task The_tables_of_other_documents_in_the_month_are_not_read()
    {
        var (builder, doc, rows) = await YearTableAsync();
        var other = await builder.BuildAsync(202601, columnCount: 1, rowCount: 1);
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        await ArrangeNumberAsync(db, doc, doc.MonthColumnDefIds[2], numberIn: 3, rows, doc.MonthColumnDefIds[2], typedIn: 3);

        await using var transaction = await db.Database.BeginTransactionAsync();
        var alone = await TablesReadAsync();
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @added TABLE (Id bigint NOT NULL);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @added (Id)
            SELECT d.ProjectId, LEFT(CONVERT(nvarchar(36), NEWID()), 30), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (500) 1 AS One FROM sys.all_columns) AS n
             WHERE d.Id = {other.DocumentId};
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT 202600 + m.N, NEXT VALUE FOR doc.TableInstanceSeq, a.Id, {other.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM @added AS a
             CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (N);
            """);
        var beside = await TablesReadAsync();
        await transaction.RollbackAsync();

        // The project has one table in March. Among a few tables the server may read them all, it costs the same; among 6,000 no step may.
        Assert.True(
            beside.Exists(s => s.Rows > 0) && beside.TrueForAll(s => s.Rows <= 1),
            $"tables read alone\n{string.Join('\n', alone)}\nbeside 6,000 of others\n{string.Join('\n', beside)}");

        async Task<List<PlanStep>> TablesReadAsync()
            => [.. (await StepsOfMarchAsync(db, recorder, transaction, doc.ProjectId)).Where(s => s.Table == "TableInstance")];
    }

    /// <summary>The seeks and scans of the marks of March, from the actual plans of its commands. The transaction is left as it was.</summary>
    private static Task<List<PlanStep>> StepsOfMarchAsync(EcrDbContext db, PlanRecorder recorder, IDbContextTransaction transaction, int projectId)
        => StepsAsync(db, recorder, transaction, projectId, 202603, 202603);

    private static async Task<List<PlanStep>> StepsAsync(
        EcrDbContext db, PlanRecorder recorder, IDbContextTransaction transaction, int projectId, int from, int to)
    {
        // A savepoint is gone once the transaction was rolled back to it.
        await transaction.CreateSavepointAsync("recorded");
        recorder.Commands.Clear();
        recorder.IsOn = true;
        await new FieldMapConversionStore(db, Router()).KeepHumanCellsOfReturnedMonthsAsync(projectId, from, to, At, CancellationToken.None);
        recorder.IsOn = false;
        await transaction.RollbackToSavepointAsync("recorded");

        await transaction.CreateSavepointAsync("replayed");
        var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), recorder);
        await transaction.RollbackToSavepointAsync("replayed");
        return steps;
    }

    /// <summary>A table with a column for each of the first five months and one for the year, with a copy in January, March and May.</summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Doc, Dictionary<int, long> Rows)> YearTableAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 5);
        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0] };
        foreach (var month in new[] { 3, 5 })
        {
            rows[month] = (await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202600 + month))).RowIds[0];
        }

        return (builder, doc, rows);
    }

    /// <summary>Connects the cell, whose number has an entry under the former column, and returns its month from the archive.</summary>
    private static async Task<bool> MarkedAsync(
        TestDocumentBuilder builder, EcrDbContext db, TestDocument doc, int column, int numberIn, Dictionary<int, long> rows, int former, int typedIn)
    {
        var month = await ArrangeNumberAsync(db, doc, column, numberIn, rows, former, typedIn);

        await using var own = builder.CreateContext();
        await new FieldMapConversionStore(own, Router()).KeepHumanCellsOfReturnedMonthsAsync(doc.ProjectId, month, month, At, CancellationToken.None);
        return await own.CellFormulaOverrides.AnyAsync(o => o.TableRowId == rows[numberIn] && o.ColumnDefId == column);
    }

    /// <summary>A connected cell with a number whose entry stands under the former column; answers its month.</summary>
    private static async Task<int> ArrangeNumberAsync(
        EcrDbContext db, TestDocument doc, int column, int numberIn, Dictionary<int, long> rows, int former, int typedIn)
    {
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        _ = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
        var month = 202600 + numberIn;
        db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(month), rows[numberIn], column), doc.TableDefId, new CellValueData { ValueNumeric = 9m }));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({new DateTime(2026, 11, 2, 1, 0, 0, DateTimeKind.Utc)}, {202600 + typedIn}, {doc.DocumentId}, {rows[typedIn]}, {rowKey}, {former},
                    NULL, N'9', {user}, N'UserEdit', 0, 0)
            """);
        return month;
    }

    private static IMonthColumnRouter Router()
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(true);
        return router;
    }
}
