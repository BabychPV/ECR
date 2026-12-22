using System.Globalization;
using System.Text.RegularExpressions;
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
/// Mutation: in <c>rpt.v_FlaringResults</c> join the function on the month (<c>CalcSubjectId</c>, <c>PeriodKey</c>) instead of the run, or
/// make it a <c>CROSS APPLY</c> per row — two extra reads of a spool per result row, red.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CalcSubjectMonthStateCostTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Months = 12;
    private const int RowsPerMonth = 1_000;
    private const int IssuesPerRun = 100;
    private const string Join = "LEFT JOIN rpt.fn_CalcSubjectMonthState() AS ms ON ms.CurrentRunId = run.Id AND ms.PeriodKey = cr.PeriodKey";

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
        Assert.Contains(Join, definition, StringComparison.Ordinal);
        var body = definition[(definition.IndexOf("\nSELECT", StringComparison.Ordinal) + 1)..].TrimEnd().TrimEnd(';');
        var without = body.Replace(Join, string.Empty, StringComparison.Ordinal).Replace("ms.OutdatedReason", "NULL AS OutdatedReason", StringComparison.Ordinal);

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
        var total = 0;
        void Count(object sender, SqlInfoMessageEventArgs e)
        {
            foreach (Match match in LogicalReads().Matches(e.Message))
            {
                total += int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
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

        Assert.True(total > 0, "no STATISTICS IO output");
        return total;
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

    [GeneratedRegex(@", logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LogicalReads();
}
