// tests/Ecr.Infrastructure.Tests/Persistence/TypedNumbersOfMonthColumnsTests.cs
using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    /// Twelve calls for one month each read about as much as one call for the year, and mark the same numbers. The marks other documents have in
    /// these months cost neither of them anything: a mark is looked for by its cell, not among all marks of the month.
    /// </summary>
    /// <remarks>
    /// Mutations: read the journal of the whole year for a month column; look for a mark without naming the key. The fifth above the first price is for an
    /// index that got one more level.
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

        await using var db = builder.CreateContext();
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

        var year = await PriceAsync([(202601, 202612)]);
        var months = await PriceAsync([.. Enumerable.Range(202601, 12).Select(m => (m, m))]);

        Assert.Equal((12 * rows, 12 * rows), (year.Marks, months.Marks));
        Assert.True(months.Pages < 2 * year.Pages, $"the year at once: {year.Pages} pages, month by month: {months.Pages}");

        // Marks refer to no row, so those of others need no document; the shared database is left as it was.
        const int others = 5_000;
        const string reason = "Marks of others";
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.CellFormulaOverride
                    (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
                SELECT 202600 + m.N, -n.N, {doc.MonthColumnDefIds[0]}, -1, {reason}, {user}, {At}, 0, NULL
                  FROM (SELECT TOP ({others}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (N)
                """);

            // Told that there is one mark, the server must read no more: a fresh database, or many marks since the last count, looks to it like this.
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.CellFormulaOverride WITH ROWCOUNT = 1, PAGECOUNT = 1;");
            var yearBeside = await PriceAsync([(202601, 202612)]);
            var monthsBeside = await PriceAsync([.. Enumerable.Range(202601, 12).Select(m => (m, m))]);

            Assert.Equal((year.Marks, months.Marks), (yearBeside.Marks, monthsBeside.Marks));
            Assert.True(
                yearBeside.Pages <= year.Pages * 1.2 && monthsBeside.Pages <= months.Pages * 1.2,
                $"beside {others} marks of others in each month: the year {year.Pages} -> {yearBeside.Pages} pages, month by month {months.Pages} -> {monthsBeside.Pages}");
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM doc.CellFormulaOverride WHERE TableRowId < 0 AND Reason = {reason}");
            await db.Database.ExecuteSqlRawAsync("DBCC UPDATEUSAGE (0, 'doc.CellFormulaOverride') WITH COUNT_ROWS, NO_INFOMSGS;");
        }

        async Task<(int Marks, long Pages)> PriceAsync((int From, int To)[] ranges)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var before = await PagesAsync();
            foreach (var (from, to) in ranges)
            {
                await new FieldMapConversionStore(db, Router()).KeepHumanCellsOfReturnedMonthsAsync(doc.ProjectId, from, to, At, CancellationToken.None);
            }

            var pages = await PagesAsync() - before;
            var marks = await db.CellFormulaOverrides.CountAsync(o => db.TableInstances.Any(i => i.Id == o.TableInstanceId && i.DocumentId == doc.DocumentId));
            await transaction.RollbackAsync();
            return (marks, pages);
        }

        Task<long> PagesAsync()
            => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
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
        var recorder = new Recorder();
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

        Assert.True(alone.Rows > 0, alone.Text);
        Assert.True(beside.Rows == alone.Rows, $"tables read alone: {alone.Rows}, beside 6,000 of others: {beside.Rows}\nalone\n{alone.Text}\nbeside\n{beside.Text}");

        // The commands of one call, run once more with their actual plans: which of them read doc.TableInstance, and how many rows.
        async Task<(long Rows, string Text)> TablesReadAsync()
        {
            await transaction.CreateSavepointAsync("before");
            recorder.Commands.Clear();
            recorder.IsOn = true;
            await new FieldMapConversionStore(db, Router()).KeepHumanCellsOfReturnedMonthsAsync(doc.ProjectId, 202603, 202603, At, CancellationToken.None);
            recorder.IsOn = false;
            Assert.True(await db.CellFormulaOverrides.AnyAsync(o => o.TableRowId == rows[3] && o.ColumnDefId == doc.MonthColumnDefIds[2]));
            await transaction.RollbackToSavepointAsync("before");

            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var (read, lines) = (0L, new List<string>());
            foreach (var (text, parameters) in recorder.Commands)
            {
                await using var command = (SqlCommand)db.Database.GetDbConnection().CreateCommand();
                command.Transaction = (SqlTransaction)transaction.GetDbTransaction();
                command.Parameters.AddRange(parameters);
                command.CommandText = "SET STATISTICS XML ON;\n" + text + "\nSET STATISTICS XML OFF;";
                await using var reader = await command.ExecuteReaderAsync();
                do
                {
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount != 1 || reader.GetValue(0) is not string xml || !xml.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        foreach (var step in XDocument.Parse(xml).Descendants(ns + "RelOp"))
                        {
                            if (!step.Elements().Where(e => e.Name != ns + "RelOp").Elements(ns + "Object").Any(o => (string?)o.Attribute("Table") == "[TableInstance]"))
                            {
                                continue;
                            }

                            var count = step.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                                .Sum(t => Math.Max((long?)t.Attribute("ActualRowsRead") ?? 0, (long?)t.Attribute("ActualRows") ?? 0));
                            read += count;
                            var statement = ((string?)step.Ancestors(ns + "StmtSimple").FirstOrDefault()?.Attribute("StatementText") ?? string.Empty)
                                .Replace('\r', ' ').Replace('\n', ' ');
                            lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {count} by {(string?)step.Attribute("PhysicalOp")}: {statement[..Math.Min(statement.Length, 110)]}"));
                        }
                    }
                }
                while (await reader.NextResultAsync());
            }

            await transaction.RollbackToSavepointAsync("before");
            return (read, string.Join('\n', lines));
        }
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public bool IsOn { get; set; }

        public List<(string Text, SqlParameter[] Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (IsOn)
            {
                Commands.Add((command.CommandText, [.. command.Parameters.OfType<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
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
