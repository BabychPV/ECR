// tests/Ecr.Infrastructure.Tests/Jobs/SourceMonthChangeSqlTests.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The statement <c>ecr:source-month-change</c> (<see cref="SourceMonthChangeSql"/>): the answers for every kind of question, and what it
/// reads. A change in a table without month columns once cost a read of all columns of that table for every change and every asked month.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "source-month-change")]
public sealed partial class SourceMonthChangeSqlTests(SqlServerFixture sql)
{
    private const int Anchor = 202601;
    private const int Other = 202602;

    private static readonly DateTime At = new(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Each document has one kind of change (or an early and a late one); it is asked with every kind of question and with a limit before,
    /// at, between and after the changes. The answers are the ones of the rule as it was written first.
    /// </summary>
    /// <remarks>
    /// MUTATION (each tried, each red): <c>K = -2</c> treated as 0; <c>CalcErrorResolved</c> counted; <c>mc.IsDeleted = 0</c> dropped;
    /// <c>LastAt &gt;= Since</c> dropped; <c>MIN(Since)</c> as <c>MAX</c>; the part of <c>K = -1</c> off; the rows without <c>K = -2</c>; the
    /// period of the run dropped.
    /// </remarks>
    [Fact]
    public async Task Every_kind_of_question_gets_the_answer_of_the_first_rule()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var months = await builder.BuildAsync(monthColumns: 3, ct: ct);
        var plain = await builder.BuildAsync(ct: ct);
        var deletedMonth = await builder.BuildAsync(monthColumns: 1, ct: ct);
        await using var db = sql.CreateContext();
        await db.ColumnDefs.Where(c => c.TableDefId == deletedMonth.TableDefId && c.IsMonthColumn)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);
        await db.ColumnDefs.Where(c => c.Id == months.ColumnDefIds[2]).ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);

        var year = months.ColumnDefIds[1];
        var month = months.MonthColumnDefIds[0];
        var late = At.AddMinutes(10);
        var documents = new Dictionary<string, long>();
        async Task<long> NewAsync(string name)
        {
            var document = new Document(months.ProjectId, $"SMC-{months.ProjectId}-{documents.Count}", 1, At.AddDays(-30));
            db.Documents.Add(document);
            await db.SaveChangesAsync(ct);
            documents[name] = document.Id;
            return document.Id;
        }

        async Task CellAsync(string name, int column, string origin, int period = Anchor, DateTime? at = null)
            => await CellChangesAsync(db, documents.TryGetValue(name, out var id) ? id : await NewAsync(name), period, [column], origin, at ?? At, ct);

        foreach (var origin in new[]
                 {
                     CellChangeOrigins.UserEdit, CellChangeOrigins.Import, CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError,
                     CellChangeOrigins.CalcErrorResolved,
                 })
        {
            await CellAsync($"year column, {origin}", year, origin);
            await CellAsync($"month column, {origin}", month, origin);
        }

        await CellAsync("year column of another period", year, CellChangeOrigins.UserEdit, Other);
        await CellAsync("deleted year column", months.ColumnDefIds[2], CellChangeOrigins.UserEdit);
        await CellAsync("table without months", plain.ColumnDefIds[1], CellChangeOrigins.UserEdit);
        await CellAsync("table with a deleted month", deletedMonth.ColumnDefIds[1], CellChangeOrigins.UserEdit);
        await CellAsync("edit, later recalculated", year, CellChangeOrigins.UserEdit);
        await CellAsync("edit, later recalculated", year, CellChangeOrigins.Recalculation, at: late);
        await CellAsync("edit, later a table without months", year, CellChangeOrigins.UserEdit);
        await CellAsync("edit, later a table without months", plain.ColumnDefIds[1], CellChangeOrigins.UserEdit, at: late);
        await CellAsync("table without months, later an edit", plain.ColumnDefIds[1], CellChangeOrigins.UserEdit);
        await CellAsync("table without months, later an edit", year, CellChangeOrigins.UserEdit, at: late);

        var row = await NewAsync("row");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            VALUES ({At}, {row}, {Other}, 1, {months.TableDefId}, 1, N'R1', 1, 1, {CellChangeOrigins.UserEdit})
            """, ct);
        foreach (var (name, period, status, finished) in new[]
                 {
                     ("current run", (int?)Anchor, "Current", (DateTime?)At), ("current run of another period", Other, "Current", At),
                     ("current run without an end", Anchor, "Current", null), ("replaced run", Anchor, "Superseded", At),
                 })
        {
            var document = await NewAsync(name);
            var started = finished is null ? At : At.AddHours(-1);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, Status, StartedAt, FinishedAt, DocumentId)
                VALUES ({months.ProjectId}, {period}, {status}, {started}, {finished}, {document})
                """, ct);
        }

        foreach (var period in new[] { Anchor, Other })
        {
            var document = await NewAsync($"approval {period}");
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, At)
                VALUES ({document}, {months.SheetDefId}, {period}, 1, 2, 1, 1, {At})
                """, ct);
        }

        await NewAsync("nothing");
        documents["no such document"] = documents.Values.Max() + 1_000_000;
        await CellAsync("no such document", year, CellChangeOrigins.UserEdit);

        // The month of the consumer is the number of the question here, so one statement answers them all apart.
        var questions = (
                from d in documents
                from kind in new int?[] { null, 0, -2, Anchor, Other }
                from since in new[] { At.AddMinutes(-1), At, At.AddMinutes(1), late, late.AddMinutes(1) }
                select (Name: d.Key, Kind: kind, Since: since, Document: d.Value))
            .Select((q, i) => (q.Name, Row: (P: i + 1, q.Since, q.Document, q.Kind, Anchor: q.Kind is null ? (int?)null : Anchor)))
            .ToList();

        var expected = new HashSet<int>();
        var found = new List<int>();
        foreach (var part in questions.Chunk(300))
        {
            (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows = [.. part.Select(q => (q.Row.P, q.Row.Since, q.Row.Document, q.Row.Kind, q.Row.Anchor))];
            expected.UnionWith(await db.Database.SqlQuery<int>(FirstRule(rows)).ToListAsync(ct));
            found.AddRange(await db.Database.SqlQuery<int>(SourceMonthChangeSql.For(rows)).OrderBy(p => p).Take(rows.Length).ToListAsync(ct));
        }

        string Tell(int p) => string.Create(CultureInfo.InvariantCulture, $"{questions[p - 1].Name} | {questions[p - 1].Row.Kind} | {questions[p - 1].Row.Since:HH:mm}");
        Assert.Equal(expected.Order().Select(Tell), found.Order().Select(Tell));

        // The rule itself, so that the comparison is not of two empty lists.
        string[] Kinds(string name) => [.. expected.Where(p => questions[p - 1].Name == name && questions[p - 1].Row.Since == At)
            .Select(p => questions[p - 1].Row.Kind?.ToString(CultureInfo.InvariantCulture) ?? "any").Order(StringComparer.Ordinal)];
        Assert.Equal(["-2", "0", "202601", "any"], Kinds("year column, UserEdit"));
        Assert.Equal(["-2"], Kinds("year column, Recalculation"));
        Assert.Equal(["202601", "any"], Kinds("month column, UserEdit"));
        Assert.Equal(["202601", "any"], Kinds("table without months"));
        Assert.Equal(["202601", "any"], Kinds("table with a deleted month"));
        Assert.Equal(["-2", "0"], Kinds("row"));
        Assert.Equal(["202601", "any"], Kinds("current run without an end"));
        Assert.Equal(["202602", "any"], Kinds("approval 202602"));
        Assert.Empty(Kinds("replaced run"));
        Assert.Empty(Kinds("no such document"));
        Assert.Empty(Kinds("year column, CalcError"));
    }

    /// <summary>One month woken by several documents is named once.</summary>
    [Fact]
    public async Task A_month_is_named_once()
    {
        var ct = CancellationToken.None;
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(monthColumns: 1, ct: ct);
        await using var db = sql.CreateContext();
        await CellChangesAsync(db, source.DocumentId, Anchor, [source.ColumnDefIds[1]], CellChangeOrigins.UserEdit, At, ct);

        var found = await db.Database.SqlQuery<int>(SourceMonthChangeSql.For(
            [
                (Anchor, At, source.DocumentId, Anchor, Anchor), (Anchor, At, source.DocumentId, 0, Anchor), (Anchor, At, source.DocumentId, -2, Anchor),
                (Anchor, At, source.DocumentId, null, null), (Other, At, source.DocumentId, 0, Anchor),
            ])).OrderBy(p => p).Take(5).ToListAsync(ct);

        Assert.Equal([Anchor, Other], found);
    }

    /// <summary>
    /// Changes in a table without month columns: the statement reads each change and the columns of the table a few times, not the columns
    /// of the table for every change and every month. Tables of other templates add nothing.
    /// A database of its own: green alone, it counted 4,302 pages after the classes of batch 19 had filled the shared journal. What a large
    /// journal costs is measured by <see cref="A_large_journal_of_other_documents_adds_only_the_depth_of_its_index"/>.
    /// </summary>
    [Fact]
    public async Task The_columns_of_a_table_are_not_read_for_every_change_and_month()
    {
        const int columns = 40;
        const int changes = 60;
        var ct = CancellationToken.None;
        var own = SqlServerFixture.WithOwnDatabase("_srcmonthcols");
        await own.InitializeAsync();
        try
        {
            var builder = new TestDocumentBuilder(own.ConnectionString);
            var source = await builder.BuildAsync(columnCount: columns, ct: ct);
            var other = await builder.BuildAsync(monthColumns: 12, ct: ct);
            await using var db = own.CreateContext();
            await CellChangesAsync(
                db, source.DocumentId, Anchor, [.. Enumerable.Range(0, changes).Select(i => source.ColumnDefIds[i % columns])], CellChangeOrigins.UserEdit, At, ct);
            (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows =
                [.. Enumerable.Range(1, 12).Select(m => (202600 + m, At.AddMinutes(-m), source.DocumentId, (int?)-2, (int?)Anchor))];
            await db.Database.OpenConnectionAsync(ct);

            var before = await PagesAsync(db, rows, ct);
            for (var i = 0; i < 30; i++)
            {
                await builder.AddTableAsync(other, TableLayoutKind.MonthsInColumns, monthColumns: 12, ct: ct);
            }

            var after = await PagesAsync(db, rows, ct);

            // A seek of a small table is two or three pages: a change and its column, a column of the table - each a few seeks. The journal
            // of rows is asked once per month of the consumer, in each of its partitions from that time on.
            var partitions = (await db.Database.SqlQuery<int>(
                $"SELECT f.fanout - $PARTITION.pf_AuditByMonth({At.AddMinutes(-12)}) + 1 AS Value FROM sys.partition_functions AS f WHERE f.name = N'pf_AuditByMonth'")
                .ToListAsync(ct)).Single();
            Assert.True(
                before <= (10 * (changes + columns)) + (3 * rows.Length * partitions),
                $"{before} pages for {changes} changes in a table of {columns} columns, {partitions} partitions of the journal");
            Assert.True(after <= before + 10, $"{before} pages before, {after} after 30 tables of another template");
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>
    /// Both journals get 100,000 records of other documents, spread over 18 months. The asked document is sought once in each partition of a
    /// journal, whatever the number of asked months, so all they may add are the levels of the index.
    /// </summary>
    /// <remarks>
    /// Red with the statement before (25.12): 356 pages with one record, 828 with 100,000, because the journal of rows was asked for each of
    /// the 12 months. With 200,000 records over 36 months it read 1,314 pages.
    /// </remarks>
    [Fact]
    public async Task A_large_journal_of_other_documents_adds_only_the_depth_of_its_index()
    {
        const int foreign = 100_000;
        var ct = CancellationToken.None;
        var own = SqlServerFixture.WithOwnDatabase("_srcmonthjournal");
        await own.InitializeAsync();
        try
        {
            var source = await new TestDocumentBuilder(own.ConnectionString).BuildAsync(columnCount: 40, ct: ct);
            await using var db = own.CreateContext();
            await CellChangesAsync(
                db, source.DocumentId, Anchor, [.. Enumerable.Range(0, 60).Select(i => source.ColumnDefIds[i % 40])], CellChangeOrigins.UserEdit, At, ct);
            (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows =
                [.. Enumerable.Range(1, 12).Select(m => (202600 + m, At.AddMinutes(-m), source.DocumentId, (int?)-2, (int?)Anchor))];
            await db.Database.OpenConnectionAsync(ct);

            await ForeignAsync(1);
            var one = await PagesAsync(db, rows, ct);
            await ForeignAsync(foreign);
            var many = await PagesAsync(db, rows, ct);
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS aud.RowChange; UPDATE STATISTICS aud.CellChange;", ct);
            var known = await PagesAsync(db, rows, ct);

            // Two journals, three levels at most in each partition.
            var partitions = (await db.Database.SqlQuery<int>($"SELECT f.fanout AS Value FROM sys.partition_functions AS f WHERE f.name = N'pf_AuditByMonth'")
                .ToListAsync(ct)).Single();
            Assert.True(
                Math.Max(many, known) <= one + (2 * 3 * partitions),
                $"{one} pages with 1 foreign record; {many} with {foreign}, {known} with new statistics; {partitions} partitions");

            Task<int> ForeignAsync(int records) => db.Database.ExecuteSqlAsync($"""
                SELECT TOP ({records}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;

                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                SELECT DATEADD(MONTH, N % 18, {At}), {source.DocumentId} + 1 + N % 50, {Anchor}, 1, 1, N, N'R1', 1, 1, {CellChangeOrigins.UserEdit} FROM #n;

                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                SELECT DATEADD(MONTH, N % 18, {At}), {Anchor}, {source.DocumentId} + 1 + N % 50, N, N'R1', 1, N'1', N'2', 1, {CellChangeOrigins.UserEdit} FROM #n;
                """, ct);
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>
    /// Whether a changed table has a month column is asked once per table, not once per month of the consumer, also when the server estimates
    /// by its older rules (a setting of the database, which an administrator may switch on). A database of its own because of the setting.
    /// </summary>
    /// <remarks>Red before the repair: the server put that question behind the join with the months, so each month read all columns again.</remarks>
    [Fact]
    public async Task Months_of_the_consumer_do_not_repeat_the_question_about_the_columns_of_a_table()
    {
        var ct = CancellationToken.None;
        var own = SqlServerFixture.WithOwnDatabase("_srcmonthlegacy");
        await own.InitializeAsync();
        try
        {
            var source = await new TestDocumentBuilder(own.ConnectionString).BuildAsync(columnCount: 40, ct: ct);
            await using var db = own.CreateContext();
            await CellChangesAsync(
                db, source.DocumentId, Anchor, [.. Enumerable.Range(0, 60).Select(i => source.ColumnDefIds[i % 40])], CellChangeOrigins.UserEdit, At, ct);
            await db.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = ON", ct);
            (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows =
                [.. Enumerable.Range(1, 12).Select(m => (202600 + m, At.AddMinutes(-m), source.DocumentId, (int?)-2, (int?)Anchor))];
            await db.Database.OpenConnectionAsync(ct);

            var one = await PagesAsync(db, rows[..1], ct);
            var twelve = await PagesAsync(db, rows, ct);

            // A month more is the document looked up twice, two or three pages each.
            Assert.True(twelve - one <= 6 * 11, $"{one} pages for one month, {twelve} for twelve");
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>
    /// Records of other documents add nothing, even when the server takes the tables for empty ones: then it preferred reading a whole
    /// table to a seek, once per asked month. A database of its own, because the statistics are set by hand.
    /// </summary>
    [Theory]
    [InlineData(-2, Anchor)]
    [InlineData(null, null)]
    [InlineData(Anchor, null)]
    public async Task Records_of_other_documents_add_nothing_when_the_server_takes_the_tables_for_empty(int? covering, int? anchor)
    {
        const int foreign = 20_000;
        const int months = 12;
        var ct = CancellationToken.None;
        var own = SqlServerFixture.WithOwnDatabase("_srcmonth");
        await own.InitializeAsync();
        try
        {
            var source = await new TestDocumentBuilder(own.ConnectionString).BuildAsync(columnCount: 40, ct: ct);
            await using var db = own.CreateContext();
            await db.Database.ExecuteSqlAsync($"""
                WITH n AS (SELECT TOP ({foreign}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                SELECT {At}, {source.DocumentId} + 1 + n.N % 50, {Anchor}, 1, 1, n.N, N'R1', 1, 1, {CellChangeOrigins.UserEdit} FROM n;

                WITH n AS (SELECT TOP ({foreign}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                SELECT {At}, {Anchor}, {source.DocumentId} + 1 + n.N % 50, n.N, N'R1', 1, N'1', N'2', 1, {CellChangeOrigins.UserEdit} FROM n;

                UPDATE STATISTICS aud.RowChange WITH ROWCOUNT = 1, PAGECOUNT = 1;
                UPDATE STATISTICS aud.CellChange WITH ROWCOUNT = 1, PAGECOUNT = 1;
                """, ct);
            (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows =
                [.. Enumerable.Range(1, months).Select(m => (202600 + m, At.AddMinutes(-m), source.DocumentId, covering, anchor))];
            await db.Database.OpenConnectionAsync(ct);

            // A few seeks per month, each two or three pages in every partition of the journal that has the time.
            var pages = await PagesAsync(db, rows, ct);
            Assert.True(pages <= 50 * months, $"{pages} pages for {months} months of a document without changes");
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static async Task<long> PagesAsync(
        EcrDbContext db, IReadOnlyCollection<(int P, DateTime Since, long Document, int? Covering, int? Anchor)> rows, CancellationToken ct)
    {
        async Task<long> SessionAsync()
            => (await db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").ToListAsync(ct)).Single();

        // The session is also charged for a plan, and the server may make a new one at any read when the statistics changed: a read of 151
        // pages was counted as 656. The lowest of five is what the statement itself reads.
        var lowest = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var start = await SessionAsync();
            Assert.Empty(await db.Database.SqlQuery<int>(SourceMonthChangeSql.For(rows)).OrderBy(p => p).Take(12).ToListAsync(ct));
            lowest = Math.Min(lowest, await SessionAsync() - start);
        }

        return lowest;
    }

    private static async Task CellChangesAsync(
        EcrDbContext db, long document, int period, IReadOnlyList<int> columns, string origin, DateTime at, CancellationToken ct)
    {
        foreach (var column in columns)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                VALUES ({at}, {period}, {document}, 1, N'R1', {column}, N'1', N'2', 1, {origin})
                """, ct);
        }
    }

    /// <summary>The rule as it was written first; kept here to compare with.</summary>
    private static FormattableString FirstRule(IReadOnlyCollection<(int P, DateTime Since, long Document, int? Covering, int? Anchor)> rows)
    {
        var args = new List<object?> { CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved };
        var values = new StringBuilder();
        foreach (var row in rows)
        {
            var at = args.Count;
            args.AddRange([row.P, row.Since, row.Document, row.Covering ?? -1, row.Anchor ?? -1]);
            values.Append(values.Length == 0 ? "(" : ", (")
                .Append(CultureInfo.InvariantCulture, $"{{{at}}}, {{{at + 1}}}, {{{at + 2}}}, {{{at + 3}}}, {{{at + 4}}})");
        }

        var text = $$"""
            SELECT DISTINCT m.P AS Value
              FROM (VALUES {{values}}) AS m (P, Since, D, K, A)
              JOIN doc.Document AS sd ON sd.Id = m.D
             WHERE (m.K NOT IN (0, -2)
                    AND (EXISTS (SELECT 1 FROM aud.CellChange AS c
                                  WHERE c.DocumentId = m.D AND (m.K = -1 OR c.PeriodKey = m.K) AND c.ChangedAt >= m.Since
                                    AND c.Origin NOT IN ({0}, {1}, {2}))
                         OR EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                     WHERE r.ProjectId = sd.ProjectId AND r.DocumentId = m.D AND (m.K = -1 OR r.PeriodKey = m.K)
                                       AND r.Status = N'Current' AND COALESCE(r.FinishedAt, r.StartedAt) >= m.Since)
                         OR EXISTS (SELECT 1 FROM wf.ApprovalEvent AS e
                                     WHERE e.DocumentId = m.D AND (m.K = -1 OR e.PeriodKey = m.K) AND e.At >= m.Since)))
                OR (m.K IN (0, -2)
                    AND (EXISTS (SELECT 1 FROM aud.RowChange AS rc WHERE rc.DocumentId = m.D AND rc.ChangedAt >= m.Since)
                         OR EXISTS (SELECT 1 FROM aud.CellChange AS a
                                      JOIN cfg.ColumnDef AS cd ON cd.Id = a.ColumnDefId
                                     WHERE a.DocumentId = m.D AND a.PeriodKey = m.A AND a.ChangedAt >= m.Since
                                       AND a.Origin NOT IN ({1}, {2}) AND (m.K = -2 OR a.Origin <> {0})
                                       AND cd.IsMonthColumn = 0
                                       AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc
                                                    WHERE mc.TableDefId = cd.TableDefId AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0))))
            """;
        return FormattableStringFactory.Create(text, [.. args]);
    }
}
