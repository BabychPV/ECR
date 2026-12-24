using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ sync-months-outside-project (AC-P): the «out of date» reason of <c>rpt.v_FlaringResults</c> and <c>rpt.v_CalcSubjectIssue</c> is computed
/// per month (<c>rpt.fn_CalcSubjectMonthState</c>), not per row. SSRS and the export read these views in full.
/// </summary>
/// <remarks>
/// Both views start from the months. Mutation: join the state to the result rows (<c>LEFT JOIN … ON ms.CurrentRunId = run.Id</c>, the form
/// before), or take the <c>TOP</c> out of <c>v_FlaringResults</c> — SQL Server 2022 reads it again for every row, red there, green on 2019:
/// run the class on both. A
/// <c>CROSS APPLY</c> of the state per row is red on each.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CalcSubjectMonthStateCostTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Months = 12;
    private const int RowsPerMonth = 1_000;
    private const int IssuesPerRun = 100;
    private const string State = "rpt.fn_CalcSubjectMonthState()";

    /// <summary>The current runs alone, without the reason: what the views cost before the reason is asked.</summary>
    private const string RunsOnly = "(SELECT CalcSubjectId, PeriodKey, MAX(Id) AS CurrentRunId, MAX(FinishedAt) AS CurrentFinishedAt, 0 AS IsApproved, "
        + "CAST(NULL AS nvarchar(32)) AS OutdatedReason FROM calc.CalculationRun WHERE Status = N'Current' AND CalcSubjectId IS NOT NULL GROUP BY CalcSubjectId, PeriodKey)";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Причина_застарілості_рахується_на_місяць_а_не_на_рядок()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202806);
        int subject;
        await using (var db = f.Builder.CreateContext())
        {
            subject = await PurgeKit.AddSubjectAsync(db, f);
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, Seed(subject, f.VersionId, f.UnitId));

        var definition = (string)(await ScalarAsync(connection, "SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.v_FlaringResults'))"))!;
        var without = WithoutReason(definition);

        foreach (var (where, rows) in new[] { ("PeriodKey BETWEEN 209501 AND 209512", Months * RowsPerMonth), ("PeriodKey = 209506", RowsPerMonth) })
        {
            var filter = $"WHERE CalcSubjectId = {subject} AND {where}";
            var before = await ReadsAsync(connection, $"SELECT * INTO #t FROM ({without}) AS v {filter}");
            var now = await ReadsAsync(connection, $"SELECT * INTO #t FROM rpt.v_FlaringResults {filter}");
            output.WriteLine($"v_FlaringResults {where}: {before} -> {now} reads, {rows} rows");
            Assert.Equal(rows, Convert.ToInt32(await ScalarAsync(connection, $"SELECT COUNT(*) FROM rpt.v_FlaringResults {filter} AND OutdatedReason = N'LastRunFailed'"), CultureInfo.InvariantCulture));
            Assert.True(now - before < rows, $"{where}: {before} -> {now} logical reads for {rows} rows: the reason is computed per row again");
        }

        var issueFilter = $"WHERE CalcSubjectId = {subject} AND PeriodKey BETWEEN 209501 AND 209512";
        var issues = Convert.ToInt32(await ScalarAsync(connection, $"SELECT COUNT(*) FROM rpt.v_CalcSubjectIssue {issueFilter}"), CultureInfo.InvariantCulture);
        Assert.Equal(2 * Months * IssuesPerRun, issues); // the current run and the last failed one

        var perRow = await ReadsAsync(connection, $"SELECT * INTO #t FROM (SELECT i.* FROM calc.CalculationIssue AS i) AS v {issueFilter}");
        var view = await ReadsAsync(connection, $"SELECT * INTO #t FROM rpt.v_CalcSubjectIssue {issueFilter}");
        output.WriteLine($"v_CalcSubjectIssue: table {perRow}, view {view} reads, {issues} rows");
        Assert.True(view - (2 * perRow) < 2 * issues, $"{view} logical reads for {issues} issues (table alone {perRow}): the month state is computed per row again");
    }

    /// <summary>
    /// The generated view of a stream: the reason must not add reads of the run, project, sync-state or period tables per row, and the
    /// results of a month are read once, not for every source row. The spool of the month state (tempdb memory) is printed apart.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Вʼюха_потоку_не_читає_стану_місяця_на_кожен_рядок()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202807);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int subject;
        await using (var db = f.Builder.CreateContext())
        {
            LocalizedText name = new(new Dictionary<string, string> { ["en"] = "cost" });
            var source = new DataSource(EcrCode.Create("CSC_" + tag), name, ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();
            var entity = new SourceEntity(source.Id, "CSC_VIEW_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            var stream = new CalcSubject(
                "CSC_" + tag, "Cost " + tag, source.Id, string.Empty, "EventId", "Start", f.MethodologyId, CalcSubjectGrain.Event, null,
                new CalcSubjectStreamSettings(entity.Id, "EventId", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null));
            db.CalcSubjects.Add(stream);
            await db.SaveChangesAsync();
            db.CalcSubjectViewColumns.Add(new CalcSubjectViewColumn(stream.Id, 1, CalcSubjectViewColumnKind.Output, "Y", "Y_out", "Number", true));
            await db.SaveChangesAsync();
            subject = stream.Id;
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, Seed(subject, f.VersionId, f.UnitId));
        await ExecuteAsync(connection, $$$"""
            INSERT calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, SourceTime, PeriodKey, ValuesJson, ValuesHash, SyncedAt)
            SELECT {{{subject}}}, CONCAT(r.PeriodKey, N'-', r.SourceRowKey), r.SourceRowKey, SYSUTCDATETIME(), r.PeriodKey, N'{"Vol":1}', 'x', SYSUTCDATETIME()
              FROM calc.CalculationResult AS r WHERE r.CalcSubjectId = {{{subject}}};
            UPDATE STATISTICS calc.CalcSubjectSourceRow;
            EXEC rpt.usp_GenerateCalcSubjectViews @CalcSubjectId = {{{subject}}};
            """);
        var view = "rpt.[cs_CSC_" + tag + "]";
        try
        {
            var body = WithoutReason((string)(await ScalarAsync(connection, $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{view}'))"))!);
            foreach (var (where, rows) in new[] { ("_PeriodKey BETWEEN 209501 AND 209512", Months * RowsPerMonth), ("_PeriodKey = 209506", RowsPerMonth) })
            {
                Assert.Equal(rows, Convert.ToInt32(
                    await ScalarAsync(connection, $"SELECT COUNT(*) FROM {view} WHERE {where} AND _OutdatedReason = N'LastRunFailed'"), CultureInfo.InvariantCulture));
                var before = await ReadsByTableAsync(connection, $"SELECT * INTO #t FROM ({body}) AS v WHERE {where}");
                var now = await ReadsByTableAsync(connection, $"SELECT * INTO #t FROM {view} WHERE {where}");
                output.WriteLine($"cs view {where}: tables {before.Tables} -> {now.Tables} reads, spools {before.Spools} -> {now.Spools}, {rows} rows");
                Assert.True(now.Tables - before.Tables < rows, $"{where}: {before.Tables} -> {now.Tables} table reads for {rows} rows: the month state is read per row");
                Assert.True(now.Results < 2 * rows, $"{where}: {now.Results} reads of the results for {rows} rows: they are read per source row");
            }
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP VIEW IF EXISTS {view};");
        }
    }

    /// <summary>The query of the view with the current runs in place of the month state.</summary>
    private static string WithoutReason(string definition)
    {
        var text = definition.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(2, text.Split(State).Length); // the state is read in one place
        return text[(text.IndexOf("\nSELECT", StringComparison.Ordinal) + 1)..].TrimEnd().TrimEnd(';').Replace(State, RunsOnly, StringComparison.Ordinal);
    }

    /// <summary>Per month: one Current run with results and issues, then three Failed runs with a summary and issues.</summary>
    private static string Seed(int subject, int version, int unit) => $$$"""
        DECLARE @json nvarchar(max) = N'{"calcSubject":{"rowsRejected":1,"issues":[' + REPLICATE(CAST(N'{"rowKey":"EV1","reason":"x"},' AS nvarchar(max)), 99) + N'{}]}}';
        DECLARE @n TABLE (N int PRIMARY KEY);
        INSERT @n SELECT TOP ({{{RowsPerMonth}}}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects;
        INSERT calc.CalculationRun (CalcSubjectId, PeriodKey, Status, StartedAt, FinishedAt, ModulesProfileJson)
        SELECT {{{subject}}}, 209500 + m.N, s.Status, SYSUTCDATETIME(), SYSUTCDATETIME(), @json
          FROM @n AS m CROSS JOIN (VALUES (1, N'Current'), (2, N'Failed'), (3, N'Failed'), (4, N'Failed')) AS s (Nr, Status)
         WHERE m.N <= {{{Months}}} ORDER BY m.N, s.Nr;
        INSERT calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, CalcSubjectId, SourceRowKey, OutputCode, Value, UnitId, Kind)
        SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.PeriodKey, r.Id, {{{version}}}, NULL, {{{subject}}}, CONCAT(N'S-', n.N), N'Y', 1, {{{unit}}}, 0
          FROM calc.CalculationRun AS r CROSS JOIN @n AS n WHERE r.CalcSubjectId = {{{subject}}} AND r.Status = N'Current';
        INSERT calc.CalculationIssue (CalcSubjectId, PeriodKey, RowKey, RowNumber, Kind, Reason, CalculationRunId, DetectedAt)
        SELECT {{{subject}}}, r.PeriodKey, CONCAT(N'S-', n.N), n.N, N'CategoryRuleRejected', N'x', r.Id, SYSUTCDATETIME()
          FROM calc.CalculationRun AS r JOIN @n AS n ON n.N <= {{{IssuesPerRun}}} WHERE r.CalcSubjectId = {{{subject}}};
        UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS calc.CalculationResult; UPDATE STATISTICS calc.CalculationIssue;
        """;

    /// <summary>Sum of logical reads of all tables, worktables included.</summary>
    private static async Task<int> ReadsAsync(SqlConnection connection, string statement)
    {
        var (tables, spools, _) = await ReadsByTableAsync(connection, statement);
        return tables + spools;
    }

    /// <summary>Logical reads of the tables, of the worktables (spools) and, once more, of the calculation results alone.</summary>
    private static async Task<(int Tables, int Spools, int Results)> ReadsByTableAsync(SqlConnection connection, string statement)
    {
        var (tables, spools, results) = (0, 0, 0);
        void Count(object sender, SqlInfoMessageEventArgs e)
        {
            foreach (Match match in LogicalReads().Matches(e.Message))
            {
                var reads = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                if (match.Groups[1].Value is "Worktable" or "Workfile")
                {
                    spools += reads;
                }
                else
                {
                    tables += reads;
                    results += match.Groups[1].Value == "CalculationResult" ? reads : 0;
                }
            }
        }

        connection.InfoMessage += Count;
        try
        {
            await ExecuteAsync(connection, $"SET STATISTICS IO ON; {statement} OPTION (RECOMPILE); SET STATISTICS IO OFF; DROP TABLE #t;");
        }
        finally
        {
            connection.InfoMessage -= Count;
        }

        Assert.True(tables > 0, "no STATISTICS IO output");
        return (tables, spools, results);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string text)
    {
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string text)
    {
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 300 };
        return await command.ExecuteScalarAsync();
    }

    [GeneratedRegex(@"Table '([^']+)'[^,]*, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LogicalReads();
}
