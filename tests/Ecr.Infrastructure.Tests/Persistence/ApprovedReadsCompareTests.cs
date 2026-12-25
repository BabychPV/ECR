using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The comparison behind the mark of approved months: what it names, and that its price is the one of the newest records, not of the records
/// times the approved sheets and months. A normal December has 11 approved months of 14 sheets and thousands of later records.
/// </summary>
/// <remarks>The journal can't be deleted from, so every test writes it inside a transaction that is rolled back.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-approved-month-mark")]
public sealed partial class ApprovedReadsCompareTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Months = 11;

    private const int Sheets = 14;

    private const int ColumnsPerSheet = 5;

    /// <summary>One more than are looked at in a month: the largest window there is.</summary>
    private const int RecordsPerMonth = ApprovedReadsMark.WindowRows + 100;

    private const int CommandSeconds = 300;

    /// <summary>Bit m for month m: the sheet reads every later month.</summary>
    private const int AnyLater = 0b1_1111_1111_1110;

    private static readonly DateTime Start = new(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc);

    private sealed record Target(int N, int PeriodKey, DateTime Since);

    /// <summary>As the mark sends it: sheet, column, same month, later months, rows of other months, newest row of the approved month.</summary>
    private sealed record Read(int N, int C, bool S, int L, bool R = false, long? M = null);

    private sealed record Hit(int N, DateTime Since);

    private sealed record Entry(int PeriodKey, long Row, int Column, DateTime At, string? Was, string? IsNow, string Origin = "UserEdit", long Id = 0);

    private sealed record Column(int Id, bool IsText);

    /// <summary>
    /// Every cell is written three times: 7 again, then 8, and back to 7. Approved before that nothing differs, and that has to be found out for
    /// every cell; approved after the second round everything does.
    /// </summary>
    [Fact]
    public async Task The_comparison_costs_the_window_and_not_the_window_for_each_sheet_and_month()
    {
        var (documentId, columns) = await ColumnsAsync(Sheets, [.. Enumerable.Repeat(CellDataType.Decimal, ColumnsPerSheet)]);
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await RoundsAsync(transaction, documentId, columns);
        List<Read> reads =
        [
            .. Enumerable.Range(0, Months * Sheets).SelectMany(n => columns
                .Where((_, i) => i / ColumnsPerSheet != n % Sheets)
                .Select(c => new Read(n, c.Id, true, AnyLater))
                .Prepend(new Read(n, 0, true, AnyLater))),
        ];

        var dear = new List<string>();
        foreach (var (state, from, length) in new[]
                 {
                     ("changed and put back", Start.AddDays(-1), TimeSpan.FromHours(3)),
                     ("all changed", Start.AddMinutes(80), TimeSpan.FromMinutes(30)),
                     ("approved between the changes", Start.AddMinutes(-5), TimeSpan.FromHours(3)),
                 })
        {
            foreach (var moments in new[] { 1, Sheets, Months * Sheets })
            {
                List<Target> targets =
                [
                    .. Enumerable.Range(0, Months * Sheets)
                        .Select(n => new Target(n, 202601 + (n / Sheets), from + (length / moments * (n % moments)))),
                ];
                var window = await PagesAsync(transaction, ApprovedReadsMark.ColumnsSql, documentId, targets, reads: null);
                var compare = await PagesAsync(transaction, ApprovedReadsMark.DiffersSql, documentId, targets, reads);
                output.WriteLine($"## {state}, {moments} moments: window {window.Pages}, comparison {compare.Pages} pages ({compare.Detail})");
                output.WriteLine(await PlanAsync(transaction, documentId, targets, reads));

                // Every month has more records than are looked at, so every sheet approved before them is named.
                Assert.True(window.Pages > RecordsPerMonth, "the pages were not seen");
                if (compare.Pages > window.Pages * 2)
                {
                    dear.Add($"{state}, {moments} moments: {compare.Pages} pages, the records themselves {window.Pages}");
                }
            }
        }

        Assert.True(dear.Count == 0, string.Join(Environment.NewLine, dear));
    }

    /// <summary>What is named, state by state. Each state has a column of its own in February; the sheets are approved in March.</summary>
    [Fact]
    public async Task Only_a_value_that_is_not_the_approved_one_names_the_sheet()
    {
        var (documentId, columns) = await ColumnsAsync(1, [.. Enumerable.Repeat(CellDataType.Decimal, 6)]);
        var (_, ofOtherTemplate) = await ColumnsAsync(1, [CellDataType.Decimal]);
        var (untouched, changed, putBack, again, copied, later, other) =
            (columns[0].Id, columns[1].Id, columns[2].Id, columns[3].Id, columns[4].Id, columns[5].Id, ofOtherTemplate[0].Id);
        const int original = 1;
        const int copy = 2;
        Entry[] journal =
        [
            new(202602, original, changed, Start.AddMinutes(1), "7", "8"),
            new(202602, original, putBack, Start.AddMinutes(1), "7", "8"),
            new(202602, original, putBack, Start.AddMinutes(2), "8", "7.0"),
            new(202602, original, again, Start.AddMinutes(1), "7", "8"),
            new(202602, original, again, Start.AddMinutes(5), "8", "9"),
            new(202602, copy, copied, Start.AddMinutes(1), "7", "8"),
            new(202602, original, other, Start.AddMinutes(1), "7", "8"),
            new(202603, original, changed, Start.AddMinutes(4), "1", "2"),
            new(202604, original, later, Start.AddMinutes(6), "7", "8"),
        ];
        (string State, int Column, int ApprovedAfterMinutes, bool SameMonth, int Later, DateTime? Named)[] states =
        [
            ("nothing changed", untouched, 0, true, 0, null),
            ("changed after the approval", changed, 0, false, 0, Start.AddMinutes(1)),
            ("changed and put back", putBack, 0, true, 0, null),
            ("returned after the change and approved again", changed, 3, false, 0, null),
            ("approved again and changed once more", again, 3, true, 0, Start.AddMinutes(5)),
            ("approved between the change and the way back", putBack, 1, true, 0, Start.AddMinutes(2)),
            ("a copy of a sheet was changed", copied, 0, false, 0, Start.AddMinutes(1)),
            ("a sheet of another template that reads its own column", other, 0, false, 0, Start.AddMinutes(1)),
            ("another sheet of the approved month was changed", changed, 3, true, 0, Start.AddMinutes(4)),
            ("a later month that is not read was changed", later, 0, true, 1 << 5, null),
            ("a later month that is read was changed", later, 0, false, 1 << 4, Start.AddMinutes(6)),
        ];
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await JournalAsync(transaction, documentId, journal);

        var hits = await CompareAsync(
            transaction, documentId,
            [.. states.Select((s, n) => new Target(n, 202603, Start.AddMinutes(s.ApprovedAfterMinutes)))],
            [.. states.SelectMany((s, n) => new[] { new Read(n, 0, s.SameMonth, s.Later), new Read(n, s.Column, s.SameMonth, s.Later) })],
            ApprovedReadsMark.WindowRows);

        Assert.Equal(
            states.Select(s => $"{s.State}: {s.Named:HH:mm}"),
            states.Select((s, n) => $"{s.State}: {hits.SingleOrDefault(h => h.N == n)?.Since:HH:mm}"));
    }

    /// <summary>
    /// The rule written once more in C#, against the statement, on invented journals: equal moments, errors of a calculation, texts, empty
    /// values, two years, later months, rows newer than the approval, months with more records than are looked at. The rows of the journal are
    /// gone from the document; what a row that is still there changes is proven by the marks of late rows and of rows with months.
    /// </summary>
    [Theory]
    [InlineData(1, 1_000)]
    [InlineData(2, 1_000)]
    [InlineData(3, 1_000)]
    [InlineData(4, 1_000)]
    [InlineData(5, 40)]
    [InlineData(6, 40)]
    [InlineData(7, 15)]
    [InlineData(8, 15)]
    public async Task The_statement_names_what_the_rule_names(int seed, int rows)
    {
        var (documentId, columns) = await ColumnsAsync(
            2, [CellDataType.Decimal, CellDataType.String, CellDataType.Decimal, CellDataType.Decimal]);
        var random = new Random(seed);
        int[] periods = [202511, 202512, 202601, 202602, 202603, 202604];
        string?[] values = [null, "", "7", "7.00", "8", "8.0", "text"];
        string[] origins = ["UserEdit", "Import", "Recalculation", CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved];
        List<Entry> journal =
        [
            .. Enumerable.Range(0, 400).Select(_ => new Entry(
                periods[random.Next(periods.Length)], random.Next(1, 4), columns[random.Next(columns.Count)].Id,
                Start.AddMilliseconds(random.Next(0, 200)), values[random.Next(values.Length)], values[random.Next(values.Length)],
                origins[random.Next(origins.Length)])),
        ];
        List<Target> targets =
        [
            .. Enumerable.Range(0, 60).Select(n => new Target(
                n, periods[random.Next(periods.Length)], Start.AddMilliseconds(random.Next(-5, 210)).AddTicks(random.Next(0, 3) * 2_500))),
        ];
        List<Read> reads =
        [
            .. targets.SelectMany(t => columns
                .Where(_ => random.Next(8) == 0)
                .Select(c => new Read(
                    t.N, c.Id, random.Next(2) == 0, random.Next(AnyLater + 2), random.Next(3) == 0, random.Next(2) == 0 ? null : random.Next(1, 4)))
                .Prepend(new Read(t.N, 0, random.Next(2) == 0, random.Next(AnyLater + 2), random.Next(3) == 0))),
        ];
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var stored = await JournalAsync(transaction, documentId, journal);

        var hits = await CompareAsync(transaction, documentId, targets, reads, rows);

        var expected = Rule(stored, targets, reads, columns.ToDictionary(c => c.Id, c => c.IsText), rows);
        Assert.InRange(expected.Select(h => h.N).Distinct().Count(), 1, targets.Count - 1);
        Assert.Equal(Lines(expected), Lines(hits));

        static IEnumerable<string> Lines(IEnumerable<Hit> all)
            => all.OrderBy(h => h.N).ThenBy(h => h.Since).Select(h => $"{h.N} {h.Since:HH:mm:ss.fffffff}");
    }

    private static List<Hit> Rule(List<Entry> journal, List<Target> targets, List<Read> reads, Dictionary<int, bool> isText, int rows)
    {
        var since = targets.Min(t => t.Since);
        var windows = journal
            .Where(e => e.At > since)
            .GroupBy(e => e.PeriodKey)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(rows + 1).ToList());
        var hits = new List<Hit>();
        foreach (var target in targets)
        {
            var read = reads.Where(r => r.N == target.N).ToDictionary(r => r.C);

            bool Seen(int period, Read by)
                => period / 100 == target.PeriodKey / 100
                   && (period < target.PeriodKey || ((by.S || by.R) && period == target.PeriodKey)
                       || (period > target.PeriodKey && (by.L & (1 << (period % 100))) != 0));

            var first = windows
                .SelectMany(w => w.Value)
                .Where(e => e.Origin is not (CellChangeOrigins.CalcError or CellChangeOrigins.CalcErrorResolved) && e.At > target.Since
                            && read.TryGetValue(e.Column, out var by) && Seen(e.PeriodKey, by)
                            && (by.M is not { } newest || e.Row <= newest))
                .GroupBy(e => (e.PeriodKey, e.Row, e.Column))
                .Select(g => (g.Key, Ordered: g.OrderBy(e => e.At).ThenBy(e => e.Id).ToList()))
                .Where(c => !Same(c.Ordered[0].Was, c.Ordered[^1].IsNow, isText[c.Key.Column]))
                .OrderBy(c => c.Key)
                .Select(c => (DateTime?)c.Ordered[0].At)
                .FirstOrDefault();
            if (first is { } at)
            {
                hits.Add(new Hit(target.N, at));
            }

            if (windows.Any(w => Seen(w.Key, read[0]) && w.Value.Count > rows && w.Value.Min(e => e.At) > target.Since))
            {
                hits.Add(new Hit(target.N, target.Since));
            }
        }

        return hits;
    }

    private static bool Same(string? was, string? now, bool isText)
        => (was ?? "") == (now ?? "")
           || (!isText && decimal.TryParse(was, NumberStyles.Number, CultureInfo.InvariantCulture, out var a)
                       && decimal.TryParse(now, NumberStyles.Number, CultureInfo.InvariantCulture, out var b) && a == b);

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>A document and new columns of its template, one table for each sheet.</summary>
    private async Task<(long DocumentId, List<Column> Columns)> ColumnsAsync(int sheets, CellDataType[] types)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var defs = Enumerable.Range(1, sheets)
            .Select(i => new SheetDef(document.TemplateVersionId, EcrCode.Create($"CS{i}_{tag}"), Text($"Sheet {i}"), i + 1)).ToList();
        db.SheetDefs.AddRange(defs);
        await db.SaveChangesAsync();
        var tables = defs.ConvertAll(s => new TableDef(
            s.Id, EcrCode.Create($"CT{s.Id}_{tag}"), Text("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed));
        db.TableDefs.AddRange(tables);
        await db.SaveChangesAsync();
        var columns = tables
            .SelectMany(t => types.Select((type, i) => new ColumnDef(t.Id, EcrCode.Create($"CC{i}_{tag}"), Text($"Column {i}"), i + 1, type)))
            .ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        return (document.DocumentId, columns.ConvertAll(c => new Column(c.Id, c.DataType == CellDataType.String)));
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Three records of each of 700 cells in every month, an hour between the rounds.</summary>
    private static async Task RoundsAsync(SqlTransaction transaction, long documentId, List<Column> columns)
    {
        for (var month = 1; month <= Months; month++)
        {
            await using var command = Command(transaction, """
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                SELECT DATEADD(second, n.N % @cells + 3600 * (n.N / @cells), CONVERT(datetime2(3), @start)), 202600 + @month, @document,
                       @month * 1000000 + n.N % @cells / @columnCount * 100 + CAST(c.[key] AS int) / @perSheet, N'r', CAST(c.[value] AS int),
                       CHOOSE(n.N / @cells + 1, N'7', N'7', N'8'), CHOOSE(n.N / @cells + 1, N'7', N'8', N'7'), 7, N'Import'
                  FROM (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS N
                          FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
                  JOIN OPENJSON(@columns) AS c ON CAST(c.[key] AS int) = n.N % @cells % @columnCount;
                """);
            command.Parameters.AddWithValue("@start", Start);
            command.Parameters.AddWithValue("@month", month);
            command.Parameters.AddWithValue("@document", documentId);
            command.Parameters.AddWithValue("@cells", RecordsPerMonth / 3);
            command.Parameters.AddWithValue("@count", RecordsPerMonth);
            command.Parameters.AddWithValue("@columnCount", columns.Count);
            command.Parameters.AddWithValue("@perSheet", ColumnsPerSheet);
            command.Parameters.AddWithValue("@columns", JsonSerializer.Serialize(columns.Select(c => c.Id)));
            Assert.Equal(RecordsPerMonth, await command.ExecuteNonQueryAsync());
        }
    }

    /// <returns>The records with the numbers the journal gave them.</returns>
    private static async Task<List<Entry>> JournalAsync(SqlTransaction transaction, long documentId, IReadOnlyList<Entry> journal)
    {
        await using (var command = Command(transaction, """
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT j.At, j.PeriodKey, @document, j.Row, N'r', j.[Column], j.Was, j.IsNow, 7, j.Origin
              FROM OPENJSON(@journal) WITH (PeriodKey int, Row bigint, [Column] int, At datetime2(3), Was nvarchar(100), IsNow nvarchar(100),
                                            Origin nvarchar(32)) AS j;
            """))
        {
            command.Parameters.AddWithValue("@document", documentId);
            command.Parameters.AddWithValue("@journal", JsonSerializer.Serialize(journal));
            Assert.Equal(journal.Count, await command.ExecuteNonQueryAsync());
        }

        await using var select = Command(
            transaction,
            "SELECT PeriodKey, TableRowId, ColumnDefId, ChangedAt, OldValue, NewValue, Origin, Id FROM aud.CellChange WHERE DocumentId = @document");
        select.Parameters.AddWithValue("@document", documentId);
        await using var reader = await select.ExecuteReaderAsync();
        var stored = new List<Entry>();
        while (await reader.ReadAsync())
        {
            stored.Add(new Entry(
                reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetDateTime(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.GetInt64(7)));
        }

        return stored;
    }

    private static SqlCommand Command(SqlTransaction transaction, string text)
        => new(text, transaction.Connection, transaction) { CommandTimeout = CommandSeconds };

    /// <summary>The parameters of the mark, as it gives them.</summary>
    private static SqlCommand Command(
        SqlTransaction transaction, string text, long documentId, List<Target> targets, List<Read>? reads, int rows = ApprovedReadsMark.WindowRows)
    {
        var command = Command(transaction, text);
        command.Parameters.AddWithValue("@document", documentId);
        command.Parameters.AddWithValue("@targets", JsonSerializer.Serialize(targets));
        command.Parameters.Add(new SqlParameter("@since", SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) });
        command.Parameters.AddWithValue("@rows", rows);
        command.Parameters.AddWithValue("@later", true);
        if (reads is not null)
        {
            command.Parameters.AddWithValue("@columns", JsonSerializer.Serialize(reads));
            command.Parameters.AddWithValue("@rowMonths", "[]");
        }

        return command;
    }

    private static async Task<List<Hit>> CompareAsync(
        SqlTransaction transaction, long documentId, List<Target> targets, List<Read> reads, int rows)
    {
        await using var command = Command(transaction, ApprovedReadsMark.DiffersSql, documentId, targets, reads, rows);
        await using var reader = await command.ExecuteReaderAsync();
        var hits = new List<Hit>();
        while (await reader.ReadAsync())
        {
            hits.Add(new Hit(reader.GetInt32(0), reader.GetDateTime(1)));
        }

        return hits;
    }

    private static async Task<(long Pages, string Detail)> PagesAsync(
        SqlTransaction transaction, string text, long documentId, List<Target> targets, List<Read>? reads)
    {
        var messages = new List<string>();
        void Keep(object sender, SqlInfoMessageEventArgs args) => messages.Add(args.Message);
        transaction.Connection.InfoMessage += Keep;
        try
        {
            await using var command = Command(
                transaction, $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text}\nSET STATISTICS IO OFF;", documentId, targets, reads);

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            transaction.Connection.InfoMessage -= Keep;
        }

        var tables = messages.SelectMany(m => Reads().Matches(m))
            .GroupBy(m => m.Groups[1].Value)
            .Select(g => (Table: g.Key, Pages: g.Sum(m => long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))))
            .OrderByDescending(t => t.Pages).ToList();
        return (tables.Sum(t => t.Pages), string.Join(", ", tables.Select(t => $"{t.Table} {t.Pages}")));
    }

    /// <summary>The steps of the comparison that read or carry the most, from the plan that was really used.</summary>
    private static async Task<string> PlanAsync(SqlTransaction transaction, long documentId, List<Target> targets, List<Read> reads)
    {
        await using var command = Command(
            transaction, $"SET STATISTICS XML ON;\n{ApprovedReadsMark.DiffersSql}\nSET STATISTICS XML OFF;", documentId, targets, reads);
        await using var reader = await command.ExecuteReaderAsync();
        var steps = new List<string>();
        var statement = 0;
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount != 1 || reader.GetValue(0) is not string plan || !plan.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                statement++;
                foreach (var step in XDocument.Parse(plan).Descendants().Where(e => e.Name.LocalName == "RelOp"))
                {
                    var counters = step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements().ToList();
                    long Sum(string name) => counters.Sum(c => (long?)c.Attribute(name) ?? 0);
                    var used = step.Elements().Elements().FirstOrDefault(e => e.Name.LocalName == "Object");
                    if (Sum("ActualLogicalReads") > 500 || Sum("ActualRows") > 1_000)
                    {
                        steps.Add(
                            $"  {statement}: {step.Attribute("PhysicalOp")?.Value} {used?.Attribute("Table")?.Value} {used?.Attribute("Index")?.Value} "
                            + $"rows {Sum("ActualRows")}, times {Sum("ActualExecutions")}, pages {Sum("ActualLogicalReads")}");
                    }
                }
            }
        }
        while (await reader.NextResultAsync());
        return string.Join(Environment.NewLine, steps);
    }

    [GeneratedRegex(@"Table '(#?\w+)[^']*'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reads();
}
