// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.Projects.cs
using System.Data;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Questions about one project beside the runs and results of other projects.</summary>
public sealed partial class OtherPeoplesDataCostTests
{
    /// <summary>
    /// The integrity rules asked for one project (<c>tools/check-data-integrity.ps1 -ProjectId</c>). The nightly pass asks for all projects and reads them all.
    /// </summary>
    [Theory]
    [InlineData(DataIntegrityInvariantChecks.DuplicateCurrentResultRule, "CalculationResult")]
    [InlineData(DataIntegrityInvariantChecks.DuplicateCurrentResultRule, "CalculationRun")]
    [InlineData(DataIntegrityInvariantChecks.UnmarkedInputChangeRule, "CalculationResult")]
    [InlineData(DataIntegrityInvariantChecks.UnmarkedInputChangeRule, "CalculationRun")]
    [InlineData(DataIntegrityInvariantChecks.PeriodMixedRunsRule, "CalculationRun")]
    [InlineData(DataIntegrityInvariantChecks.OrphanCurrentResultRule, "CalculationRun")]
    [InlineData(DataIntegrityInvariantChecks.CurrentRunNotSucceededRule, "CalculationRun")]
    [Trait("Finding", "G01-C6")]
    public async Task An_integrity_rule_for_one_project_does_not_cost_the_results_of_others(string rule, string table)
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var version = await OwnProjectRunAsync(w);
        await CompareAsync(
            w, "calc." + table, 100, 19_900, true,
            n => ResultsOfOthersAsync(w, version, n),
            () => Task.CompletedTask,
            count: () => PagesOfTableAsync(w.Db, table, DataIntegrityInvariantChecks.SqlOf(rule), AskedOf(w.Doc.ProjectId)),
            plan: () => PlanAsync(w.Db, DataIntegrityInvariantChecks.SqlOf(rule), AskedOf(w.Doc.ProjectId)));
        if (rule is DataIntegrityInvariantChecks.DuplicateCurrentResultRule or DataIntegrityInvariantChecks.OrphanCurrentResultRule
            or DataIntegrityInvariantChecks.CurrentRunNotSucceededRule)
        {
            // The fault of the own project is found: no join ended for want of rows.
            Assert.True(await FirstAsync(w.Db, DataIntegrityInvariantChecks.SqlOf(rule), column: 0, AskedOf(w.Doc.ProjectId)) > 0);
        }
    }

    /// <summary>
    /// These two rules join the results to the runs, and the server at times scans the results of everybody: forced to seek, they read less and
    /// answered later. So the promise is only that one project is not dearer than all of them. An ordered scan goes down each partition once more.
    /// </summary>
    [Theory]
    [InlineData(DataIntegrityInvariantChecks.PeriodMixedRunsRule, 2)]
    [InlineData(DataIntegrityInvariantChecks.OrphanCurrentResultRule, 1)]
    [Trait("Finding", "G01-C6")]
    public async Task An_integrity_rule_for_one_project_reads_no_more_results_than_for_all(string rule, int joins)
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        await ResultsOfOthersAsync(w, await OwnProjectRunAsync(w), 20_000);
        var text = DataIntegrityInvariantChecks.SqlOf(rule);
        var partitions = await w.Db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID(N'calc.CalculationResult') AND index_id = 1")
            .SingleAsync();
        var one = await PagesOfTableAsync(w.Db, "CalculationResult", text, AskedOf(w.Doc.ProjectId));
        var all = await PagesOfTableAsync(w.Db, "CalculationResult", text, AskedOf(null));
        output.WriteLine($"{rule}: one project {one}, all {all} pages");
        Assert.True(one <= all + (joins * partitions), $"one project {one}, all {all} pages\n{await PlanAsync(w.Db, text, AskedOf(w.Doc.ProjectId))}");
    }

    private static SqlParameter[] AskedOf(int? project) =>
    [
        new("@ProjectId", SqlDbType.Int) { Value = (object?)project ?? DBNull.Value }, new("@CalcSubjectId", SqlDbType.Int) { Value = DBNull.Value },
        new("@GraceBefore", SqlDbType.DateTime2) { Value = DateTime.UtcNow }, new("@Limit", SqlDbType.Int) { Value = 100 },
    ];

    /// <summary>The state of a source as v1 recorded it, asked for an approved month that carries one.</summary>
    [Theory]
    [InlineData("CalculationRun")]
    [InlineData("CalculationResult")]
    [Trait("Finding", "G01-C6")]
    public async Task The_former_state_of_a_source_does_not_cost_the_results_of_others(string table)
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var version = await OwnProjectRunAsync(w);
        await CompareAsync(
            w, "calc." + table, 100, 19_900, true,
            n => ResultsOfOthersAsync(w, version, n),
            () => Task.CompletedTask,
            count: () => PagesOfTableAsync(
                w.Db, table, DocumentSourceIssues.LegacyStatesSql, Asked()));
        var results = await FirstAsync(
            w.Db,
            """
             DECLARE @state TABLE (Period int, Kind nvarchar(10), Value nvarchar(max), Instance bigint);
             INSERT @state EXEC sys.sp_executesql @text, N'@doc bigint, @periods nvarchar(max), @tables nvarchar(max), @ftab nvarchar(max)', @doc, @periods, @tables, @ftab;
             SELECT COUNT_BIG(*) FROM @state WHERE Kind = N'F';
             """,
            column: 0,
            [.. Asked(), new SqlParameter("@text", DocumentSourceIssues.LegacyStatesSql)]);
        Assert.Equal(2, results);

        SqlParameter[] Asked() =>
        [
            new("@doc", w.Doc.DocumentId), new("@periods", Json(new[] { w.Doc.PeriodKey.Value })),
            new("@tables", Json(new[] { w.Doc.TableDefId })), new("@ftab", "[]"),
        ];
    }

    /// <summary>
    /// The month of the document is calculated by a run of the whole project, for only then the document is asked for a run of its own. The run has one fault
    /// of a kind: it is unfinished, a row has its number twice, a number belongs to a row that is not there. A row has changed since.
    /// </summary>
    /// <returns>The version of the methodology.</returns>
    private static async Task<int> OwnProjectRunAsync(World w)
    {
        var version = (await ReaderMonthMarksTests.AddMethodologyAsync(w.Db)).Id;
        await w.Db.Database.ExecuteSqlAsync($"""
            ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalculationResult NOCHECK CONSTRAINT ALL;
            DECLARE @key nvarchar(100) = (SELECT TOP (1) RowKey FROM cfg.RowDef WHERE TableDefId = {w.Doc.TableDefId} ORDER BY Id);
            UPDATE cfg.RowDef SET CalculationRole = 1 WHERE TableDefId = {w.Doc.TableDefId} AND RowKey = @key;
            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({w.Doc.ProjectId}, {w.Doc.PeriodKey.Value}, NULL, N'Current', {At}, NULL);
            DECLARE @run bigint = SCOPE_IDENTITY();
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, @run, {version}, {w.Doc.PeriodKey.Value}, {w.Doc.DocumentId}, r.K, N'OUT', 1, 1, {w.Doc.TableInstanceId}
              FROM (VALUES (@key), (@key), (N'gone')) AS r (K);
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            VALUES ({At.AddHours(1)}, {w.Doc.DocumentId}, {w.Doc.PeriodKey.Value}, {w.Doc.TableInstanceId}, {w.Doc.TableDefId}, 1, @key, 1, 1, N'UserEdit');
            """);
        return version;
    }

    /// <summary>Runs of other documents in twenty other projects in the same month, one result each.</summary>
    private static Task<int> ResultsOfOthersAsync(World w, int version, int count)
        => w.Db.Database.ExecuteSqlAsync($"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY, DocumentId bigint NOT NULL);
            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            OUTPUT inserted.Id, inserted.DocumentId INTO @new
            SELECT 1000000 + n.N % 20, {w.Doc.PeriodKey.Value}, 1000000 + CAST({count} AS bigint) * 100 + n.N, N'Current', {At}, {At}
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, x.Id, {version}, {w.Doc.PeriodKey.Value}, x.DocumentId, N'R1', N'OUT', 1, 1, 1 FROM @new AS x;
            UPDATE STATISTICS calc.CalculationRun;
            UPDATE STATISTICS calc.CalculationResult;
            """);
}
