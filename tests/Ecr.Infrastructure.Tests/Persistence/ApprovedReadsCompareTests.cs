using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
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

    /// <summary>The database is shared: a row with a smaller id may exist.</summary>
    private const long GoneRow = 900_000_000_000;

    private const int CommandSeconds = 300;

    /// <summary>What it costs to hand over that a sheet reads a column, and to look at it: the same for any number of records.</summary>
    private const int PagesPerRead = 5;

    /// <summary>Bit m for month m: the sheet reads every later month.</summary>
    private const int AnyLater = 0b1_1111_1111_1110;

    private static readonly DateTime Start = new(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>As the mark sends it. The numbers of the approval are those of the calculation that started at <paramref name="Since"/>.</summary>
    private sealed record Target(int N, int PeriodKey, DateTime Since, DateTime CalculationsSince)
    {
        public Target(int n, int periodKey, DateTime since)
            : this(n, periodKey, since, since)
        {
        }

        public string Month => CalculationMark.MonthOf(PeriodKey);

        public string RunFrom => CalculationMark.StartOf(Since, -1);

        public string RunTo => CalculationMark.StartOf(Since, 1);
    }

    /// <summary>As the mark sends it: sheet, column, same month, later months, rows of other months, newest row of the approved month.</summary>
    private sealed record Read(int N, int C, bool S, int L, bool R = false, long? M = null, int T = 0);

    /// <summary>The same for a formula: sheet, column, months, copy of the sheet, names of rows, newest row, table, only typed over a total.</summary>
    private sealed record FormulaRead(int N, int C, int M, long Y = 0, int? S = null, long? R = null, int T = 0, bool E = false);

    private sealed record Hit(int N, DateTime Since);

    private sealed record Entry(int PeriodKey, long Row, int Column, DateTime At, string? Was, string? IsNow, string Origin = "UserEdit", long Id = 0, string? Mark = null);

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
        var reads = ReadsOf(columns, Months * Sheets);
        List<FormulaRead> formulas = [.. reads.Select(r => new FormulaRead(r.N, r.C, AnyLater))];

        var dear = new List<string>();
        foreach (var (state, from, length, moments) in new[]
                 {
                     ("changed and put back", Start.AddDays(-1), TimeSpan.FromHours(3), 1),
                     ("changed and put back", Start.AddDays(-1), TimeSpan.FromHours(3), Sheets),
                     ("changed and put back", Start.AddDays(-1), TimeSpan.FromHours(3), Months * Sheets),
                     ("approved between the changes", Start.AddMinutes(-5), TimeSpan.FromHours(3), Sheets),
                     ("approved between the changes", Start.AddMinutes(-5), TimeSpan.FromHours(3), Months * Sheets),
                     ("all changed", Start.AddMinutes(80), TimeSpan.FromMinutes(30), Sheets),
                 })
        {
            List<Target> targets =
            [
                .. Enumerable.Range(0, Months * Sheets)
                    .Select(n => new Target(n, 202601 + (n / Sheets), from + (length / moments * (n % moments)))),
            ];
            await MeasureAsync(transaction, documentId, state, targets, reads, [], dear);
            if (moments == Sheets)
            {
                await MeasureAsync(transaction, documentId, state + ", formulas", targets, reads, formulas, dear);
            }
        }

        Assert.True(dear.Count == 0, string.Join(Environment.NewLine, dear));
    }

    /// <summary>
    /// The last round is written by the calculation that the approvals stand for: its records are compared with what they wrote. They are found by
    /// its start, not looked for in the window again for each cell and sheet.
    /// </summary>
    [Fact]
    public async Task The_records_of_the_calculation_of_the_approved_numbers_cost_the_window_too()
    {
        var (documentId, columns) = await ColumnsAsync(Sheets, [.. Enumerable.Repeat(CellDataType.Decimal, ColumnsPerSheet)]);
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var started = Start.AddDays(-1);
        await RoundsAsync(transaction, documentId, columns, CalculationMark.Of(202601, started));
        List<Target> targets = [.. Enumerable.Range(0, Sheets).Select(n => new Target(n, 202600 + Months, started))];

        var dear = new List<string>();
        await MeasureAsync(transaction, documentId, "written by the calculation itself", targets, ReadsOf(columns, Sheets), [], dear);

        Assert.True(dear.Count == 0, string.Join(Environment.NewLine, dear));
    }

    /// <summary>Every sheet reads the columns of all others, in every month.</summary>
    private static List<Read> ReadsOf(List<Column> columns, int targets)
        =>
        [
            .. Enumerable.Range(0, targets).SelectMany(n => columns
                .Where((_, i) => i / ColumnsPerSheet != n % Sheets)
                .Select(c => new Read(n, c.Id, true, AnyLater))
                .Prepend(new Read(n, 0, true, AnyLater))),
        ];

    private async Task MeasureAsync(
        SqlTransaction transaction, long documentId, string state, List<Target> targets, List<Read> reads, List<FormulaRead> formulas, List<string> dear)
    {
        var moments = targets.Select(t => t.Since).Distinct().Count();
        var window = await PagesAsync(transaction, ApprovedReadsMark.ColumnsSql, documentId, targets, reads: null, formulas);
        var compare = await PagesAsync(
            transaction, formulas.Count == 0 ? ApprovedReadsMark.DiffersSql : ApprovedReadsMark.DiffersWithFormulasSql, documentId, targets, reads, formulas);
        output.WriteLine($"## {state}, {moments} moments: window {window.Pages}, comparison {compare.Pages} pages ({compare.Detail})");

        Assert.True(window.Pages > RecordsPerMonth, "the pages were not seen");
        if (compare.Pages > (window.Pages * 2) + ((reads.Count + formulas.Count) * PagesPerRead))
        {
            dear.Add($"{state}, {moments} moments: {compare.Pages} pages, the records themselves {window.Pages}");
        }
    }

    /// <summary>
    /// The joins of the statement are named, so on some tables the server may have no plan for it at all (error 8622), and only a run tells that. Every form
    /// the mark sends is run, over records that let each of its parts run: of a person, typed over a total and taken away, of the approved calculation.
    /// </summary>
    [Fact]
    public async Task The_server_has_a_plan_for_every_form_of_the_statement()
    {
        const int noPlan = 8622;
        var (documentId, columns) = await ColumnsAsync(1, [CellDataType.Decimal, CellDataType.Decimal]);
        var (column, ofOtherVersion) = (columns[0].Id, columns[1].Id);
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Entry[] journal =
        [
            new(202602, 1, column, Start.AddMinutes(1), "7", "8"),
            new(202602, 1, column, Start.AddMinutes(2), "8", "9", CellChangeOrigins.FormulaOverride),
            new(202602, 2, column, Start.AddMinutes(3), "8", "9", CellChangeOrigins.FormulaRestored),
            new(202602, 3, ofOtherVersion, Start.AddMinutes(4), "3", "5", CellChangeOrigins.Recalculation, Mark: CalculationMark.Of(202603, Start)),
        ];
        await JournalAsync(transaction, documentId, journal);
        string[] texts = ["columns", "methodologies", "formulas"];
        bool[] both = [false, true];
        var forms =
            from text in texts
            from later in both
            from typed in both
            from versions in both
            from full in both // A month with more records than are looked at.
            from late in both // The rows of the approved month are told from later ones.
            select (Text: text, Later: later, Typed: typed, Versions: versions, Full: full, Late: late);

        foreach (var form in forms)
        {
            long? newestRow = form.Late ? 1 : null;
            var months = form.Later ? AnyLater : 1 << 2;
            List<Read>? reads = form.Text == "columns" ? null : [new Read(0, 0, true, months, true), new Read(0, column, true, months, true, newestRow)];
            List<FormulaRead> formulas = form.Text == "formulas" ? [new FormulaRead(0, column, months, S: 1, R: newestRow, E: form.Typed)] : [];
            var text = form.Text switch
            {
                "columns" => ApprovedReadsMark.ColumnsSql,
                "formulas" => ApprovedReadsMark.DiffersWithFormulasSql,
                _ => ApprovedReadsMark.DiffersSql,
            };
            await using var command = Command(
                transaction, text, documentId, [new Target(0, 202603, Start)], reads, formulas, form.Full ? 1 : ApprovedReadsMark.WindowRows);
            command.Parameters["@later"].Value = form.Later;
            command.Parameters["@typed"].Value = form.Typed ? months : 0;
            command.Parameters["@common"].Value = form.Versions ? JsonSerializer.Serialize(new[] { new { C = ofOtherVersion, K = column } }) : "[]";
            try
            {
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) when (ex.Number == noPlan)
            {
                Assert.Fail($"no plan for {form}"); // The error ends the transaction too: the other forms can't be asked any more.
            }
        }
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
    /// The calculation the approval stands for wrote its records after the moment the numbers are of: what it WROTE is what was approved, not what was
    /// there before it. A calculation of another start, and one of a later month in the same go, is a change like any other.
    /// </summary>
    [Fact]
    public async Task What_the_calculation_of_the_approved_numbers_wrote_itself_is_no_change()
    {
        var (documentId, columns) = await ColumnsAsync(1, [.. Enumerable.Repeat(CellDataType.Decimal, 5)]);
        var (own, ownAndEdited, ofLaterMonth, ofOther, editedBefore) = (columns[0].Id, columns[1].Id, columns[2].Id, columns[3].Id, columns[4].Id);
        const string origin = CellChangeOrigins.Recalculation;
        var mark = CalculationMark.Of(202603, Start);
        Entry[] journal =
        [
            new(202602, 1, own, Start.AddMinutes(1), "3", "5", origin, Mark: mark),
            new(202602, 1, ownAndEdited, Start.AddMinutes(1), "3", "5", origin, Mark: mark),
            new(202602, 1, ownAndEdited, Start.AddMinutes(2), "5", "3"),
            new(202602, 1, ofLaterMonth, Start.AddMinutes(1), "3", "5", origin, Mark: CalculationMark.Of(202604, Start)),
            new(202602, 1, ofOther, Start.AddMinutes(1), "3", "5", origin, Mark: CalculationMark.Of(202603, Start.AddMilliseconds(2))),
            new(202602, 1, editedBefore, Start.AddSeconds(30), "3", "4"),
            new(202602, 1, editedBefore, Start.AddMinutes(1), "4", "5", origin, Mark: mark),
        ];
        (string State, int Column, DateTime? Named)[] states =
        [
            ("written by the calculation itself", own, null),
            ("changed back to the value before it", ownAndEdited, Start.AddMinutes(2)),
            ("written by the calculation of a later month", ofLaterMonth, Start.AddMinutes(1)),
            ("written by another calculation", ofOther, Start.AddMinutes(1)),
            ("changed by a person before the calculation wrote it", editedBefore, null),
        ];
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await JournalAsync(transaction, documentId, journal);
        List<Target> targets = [.. states.Select((_, n) => new Target(n, 202603, Start))];

        var byMethodology = await CompareAsync(
            transaction, documentId, targets, [.. states.Select((s, n) => new Read(n, s.Column, false, 0))], ApprovedReadsMark.WindowRows);
        var byFormula = await CompareAsync(
            transaction, documentId, targets, [], ApprovedReadsMark.WindowRows, [.. states.Select((s, n) => new FormulaRead(n, s.Column, 1 << 2))]);

        var expected = states.Select(s => $"{s.State}: {s.Named:HH:mm}").ToList();
        Assert.Equal(expected, states.Select((s, n) => $"{s.State}: {byMethodology.SingleOrDefault(h => h.N == n)?.Since:HH:mm}"));
        Assert.Equal(expected, states.Select((s, n) => $"{s.State}: {byFormula.SingleOrDefault(h => h.N == n)?.Since:HH:mm}"));
    }

    /// <summary>
    /// The rule written once more in C#, against the statement, on invented journals: equal moments, errors of a calculation, texts, empty
    /// values, two years, calculations that an approval stands for, later months, rows newer than the approval, months with more records than are looked at. The rows of the journal are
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
        DateTime[] starts = [.. Enumerable.Range(0, 5).Select(_ => Start.AddMilliseconds(random.Next(0, 150)))];
        List<Entry> journal = [.. Enumerable.Range(0, 400).Select(_ => Any())];
        List<Target> targets = [.. Enumerable.Range(0, 60).Select(AnyTarget)];
        List<Read> reads =
        [
            .. targets.SelectMany(t => columns
                .Where(_ => random.Next(8) == 0)
                .Select(c => new Read(
                    t.N, c.Id, random.Next(2) == 0, random.Next(AnyLater + 2), random.Next(3) == 0, random.Next(2) == 0 ? null : GoneRow + random.Next(1, 4)))
                .Prepend(new Read(t.N, 0, random.Next(2) == 0, random.Next(AnyLater + 2), random.Next(3) == 0))),
        ];
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var stored = await JournalAsync(transaction, documentId, journal);

        var hits = await CompareAsync(transaction, documentId, targets, reads, rows);

        var expected = Rule(stored, targets, reads, columns.ToDictionary(c => c.Id, c => c.IsText), rows);
        var byN = hits.ToLookup(h => h.N, h => h.Since);
        Assert.InRange(expected.Count(e => e.Cells.Count > 0 || e.Window), 1, targets.Count - 1);

        // Of the changed cells the earliest: the person is told since when the numbers are old.
        Assert.Equal(
            expected.Select(e => Moments(
                e.Target.N, [.. e.Cells.Count > 0 ? new[] { e.Cells.Min() } : [], .. e.Window ? new[] { e.Target.Since } : []])),
            expected.Select(e => Moments(e.Target.N, [.. byN[e.Target.N]])));

        static string Moments(int sheet, DateTime[] moments) => $"{sheet}: {string.Join(", ", moments.Order().Select(m => $"{m:HH:mm:ss.fffffff}"))}";

        Entry Any()
        {
            var origin = origins[random.Next(origins.Length)];
            var at = Start.AddMilliseconds(random.Next(0, 200));
            var mark = origin == CellChangeOrigins.Recalculation && random.Next(4) != 0
                ? CalculationMark.Of(periods[random.Next(periods.Length)], starts[random.Next(starts.Length)])
                : null;
            return new Entry(
                periods[random.Next(periods.Length)], GoneRow + random.Next(1, 4), columns[random.Next(columns.Count)].Id, at,
                values[random.Next(values.Length)], values[random.Next(values.Length)], origin, Mark: mark);
        }

        Target AnyTarget(int n)
        {
            var since = random.Next(2) == 0
                ? starts[random.Next(starts.Length)]
                : Start.AddMilliseconds(random.Next(-5, 210)).AddTicks(random.Next(0, 3) * 2_500);
            return new Target(n, periods[random.Next(periods.Length)], since, random.Next(2) == 0 ? since : since.AddMilliseconds(random.Next(0, 60)));
        }
    }

    private static List<(Target Target, HashSet<DateTime> Cells, bool Window)> Rule(List<Entry> journal, List<Target> targets, List<Read> reads, Dictionary<int, bool> isText, int rows)
    {
        var since = targets.Min(t => t.Since);
        var calculationsSince = targets.Min(t => t.CalculationsSince);
        var windows = journal
            .Where(e => e.At > since && (e.At > calculationsSince || !IsCalculated(e.Origin)))
            .GroupBy(e => e.PeriodKey)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(rows + 1).ToList());
        var hits = new List<(Target, HashSet<DateTime>, bool)>();
        foreach (var target in targets)
        {
            var read = reads.Where(r => r.N == target.N).ToDictionary(r => r.C);

            bool Seen(int period, Read by)
                => period / 100 == target.PeriodKey / 100
                   && (period < target.PeriodKey || ((by.S || by.R) && period == target.PeriodKey)
                       || (period > target.PeriodKey && (by.L & (1 << (period % 100))) != 0));

            var cells = new HashSet<DateTime>();
            foreach (var cell in windows
                         .SelectMany(w => w.Value)
                         .Where(e => e.Origin is not (CellChangeOrigins.CalcError or CellChangeOrigins.CalcErrorResolved)
                                     && read.TryGetValue(e.Column, out var by) && Seen(e.PeriodKey, by) && (by.M is not { } newest || e.Row <= newest))
                         .GroupBy(e => (e.PeriodKey, e.Row, e.Column)))
            {
                var ordered = cell.OrderBy(e => e.At).ThenBy(e => e.Id).ToList();
                var last = ordered[^1];
                var after = ordered.FindAll(e => e.At > (e.Origin == CellChangeOrigins.Recalculation ? target.CalculationsSince : target.Since));
                if (last.At <= target.Since || after.Count == 0)
                {
                    continue;
                }

                var own = after.Where(e => IsOwn(e, target)).MaxBy(e => e.Id);
                if (!Same(own is null ? after[0].Was : own.IsNow, last.IsNow, isText[cell.Key.Column]))
                {
                    cells.Add(own is null ? after[0].At : last.At);
                }
            }

            hits.Add((target, cells, windows.Any(w => Seen(w.Key, read[0]) && w.Value.Count > rows && w.Value.Min(e => e.At) > target.CalculationsSince)));
        }

        return hits;
    }

    private static bool IsCalculated(string origin)
        => origin is CellChangeOrigins.Recalculation or CellChangeOrigins.CalcError or CellChangeOrigins.CalcErrorResolved;

    /// <summary>The calculation that the approval stands for wrote it, for its month or an earlier one.</summary>
    private static bool IsOwn(Entry entry, Target target)
        => entry.Mark is { } mark
           && string.CompareOrdinal(mark[1..2], target.Month) <= 0
           && string.CompareOrdinal(mark[2..], target.RunFrom) >= 0
           && string.CompareOrdinal(mark[2..], target.RunTo) <= 0;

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
    private static async Task RoundsAsync(SqlTransaction transaction, long documentId, List<Column> columns, string? lastRoundMark = null)
    {
        for (var month = 1; month <= Months; month++)
        {
            await using var command = Command(transaction, """
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, CorrelationId)
                SELECT DATEADD(second, n.N % @cells + 3600 * (n.N / @cells), CONVERT(datetime2(3), @start)), 202600 + @month, @document,
                       @month * 1000000 + n.N % @cells / @columnCount * 100 + CAST(c.[key] AS int) / @perSheet, N'r', CAST(c.[value] AS int),
                       CHOOSE(n.N / @cells + 1, N'7', N'7', N'8'), CHOOSE(n.N / @cells + 1, N'7', N'8', N'7'), 7,
                       CASE WHEN n.N / @cells = 2 AND @mark IS NOT NULL THEN @recalculation ELSE N'Import' END, CASE WHEN n.N / @cells = 2 THEN @mark END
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
            command.Parameters.AddWithValue("@recalculation", CellChangeOrigins.Recalculation);
            command.Parameters.Add(new SqlParameter("@mark", SqlDbType.NVarChar, 64) { Value = (object?)lastRoundMark ?? DBNull.Value });
            command.Parameters.AddWithValue("@columns", JsonSerializer.Serialize(columns.Select(c => c.Id)));
            Assert.Equal(RecordsPerMonth, await command.ExecuteNonQueryAsync());
        }
    }

    /// <returns>The records with the numbers the journal gave them.</returns>
    private static async Task<List<Entry>> JournalAsync(SqlTransaction transaction, long documentId, IReadOnlyList<Entry> journal)
    {
        await using (var command = Command(transaction, """
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, CorrelationId)
            SELECT j.At, j.PeriodKey, @document, j.Row, N'r', j.[Column], j.Was, j.IsNow, 7, j.Origin, j.Mark
              FROM OPENJSON(@journal) WITH (PeriodKey int, Row bigint, [Column] int, At datetime2(3), Was nvarchar(100), IsNow nvarchar(100),
                                            Origin nvarchar(32), Mark nvarchar(64)) AS j;
            """))
        {
            command.Parameters.AddWithValue("@document", documentId);
            command.Parameters.AddWithValue("@journal", JsonSerializer.Serialize(journal));
            Assert.Equal(journal.Count, await command.ExecuteNonQueryAsync());
        }

        await using var select = Command(
            transaction,
            "SELECT PeriodKey, TableRowId, ColumnDefId, ChangedAt, OldValue, NewValue, Origin, Id, CorrelationId FROM aud.CellChange WHERE DocumentId = @document");
        select.Parameters.AddWithValue("@document", documentId);
        await using var reader = await select.ExecuteReaderAsync();
        var stored = new List<Entry>();
        while (await reader.ReadAsync())
        {
            stored.Add(new Entry(
                reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetDateTime(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return stored;
    }

    private static SqlCommand Command(SqlTransaction transaction, string text)
        => new(text, transaction.Connection, transaction) { CommandTimeout = CommandSeconds };

    /// <summary>The parameters of the mark, as it gives them.</summary>
    private static SqlCommand Command(
        SqlTransaction transaction, string text, long documentId, List<Target> targets, List<Read>? reads, List<FormulaRead> formulas,
        int rows = ApprovedReadsMark.WindowRows)
    {
        var command = Command(transaction, text);
        command.Parameters.AddWithValue("@document", documentId);
        command.Parameters.AddWithValue("@targets", JsonSerializer.Serialize(targets));
        command.Parameters.Add(new SqlParameter("@since", SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) });
        command.Parameters.Add(new SqlParameter("@calculationsSince", SqlDbType.DateTime2) { Value = targets.Min(t => t.CalculationsSince) });
        command.Parameters.AddWithValue("@common", "[]");
        command.Parameters.AddWithValue("@rows", rows);
        command.Parameters.AddWithValue("@later", true);
        command.Parameters.AddWithValue("@typed", formulas.Where(f => f.E).Aggregate(0, (months, f) => months | f.M));
        if (reads is not null)
        {
            command.Parameters.AddWithValue("@columns", JsonSerializer.Serialize(reads));
            command.Parameters.AddWithValue("@rowMonths", "[]");
        }

        if (formulas.Count > 0)
        {
            command.Parameters.AddWithValue("@formulas", JsonSerializer.Serialize(formulas));
            command.Parameters.AddWithValue("@formulaRows", "[]");
        }

        return command;
    }

    private static async Task<List<Hit>> CompareAsync(
        SqlTransaction transaction, long documentId, List<Target> targets, List<Read> reads, int rows, List<FormulaRead>? formulas = null)
    {
        await using var command = Command(
            transaction, formulas is null ? ApprovedReadsMark.DiffersSql : ApprovedReadsMark.DiffersWithFormulasSql, documentId, targets, reads,
            formulas ?? [], rows);
        await using var reader = await command.ExecuteReaderAsync();
        var hits = new List<Hit>();
        while (await reader.ReadAsync())
        {
            hits.Add(new Hit(reader.GetInt32(0), reader.GetDateTime(1)));
        }

        return hits;
    }

    private static async Task<(long Pages, string Detail)> PagesAsync(
        SqlTransaction transaction, string text, long documentId, List<Target> targets, List<Read>? reads,
        List<FormulaRead> formulas)
    {
        var messages = new List<string>();
        void Keep(object sender, SqlInfoMessageEventArgs args) => messages.Add(args.Message);
        transaction.Connection.InfoMessage += Keep;
        try
        {
            await using var command = Command(
                transaction, $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text}\nSET STATISTICS IO OFF;", documentId, targets, reads, formulas);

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

    [GeneratedRegex(@"Table '(#?\w+)[^']*'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reads();
}
