// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.Projects.cs
using System.Data;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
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
    [InlineData(DataIntegrityInvariantChecks.PeriodMixedRunsRule, "CalculationResult")]
    [InlineData(DataIntegrityInvariantChecks.PeriodMixedRunsRule, "CalculationRun")]
    [InlineData(DataIntegrityInvariantChecks.OrphanCurrentResultRule, "CalculationResult")]
    [InlineData(DataIntegrityInvariantChecks.OrphanCurrentResultRule, "CalculationRun")]
    [InlineData(DataIntegrityInvariantChecks.CurrentRunNotSucceededRule, "CalculationRun")]
    [Trait("Finding", "G01-C6")]
    public async Task An_integrity_rule_for_one_project_does_not_cost_the_results_of_others(string rule, string table)
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        await OwnProjectRunAsync(w);
        await CompareAsync(
            w, "calc." + table, 100, 19_900, true,
            n => ResultsOfOthersAsync(w, n),
            () => Task.CompletedTask,
            count: () => PagesOfTableAsync(
                w.Db, table, DataIntegrityInvariantChecks.SqlOf(rule),
                [
                    new("@ProjectId", w.Doc.ProjectId), new("@CalcSubjectId", SqlDbType.Int) { Value = DBNull.Value },
                    new("@GraceBefore", SqlDbType.DateTime2) { Value = DateTime.UtcNow }, new("@Limit", SqlDbType.Int) { Value = 100 },
                ]));
    }

    /// <summary>The state of a source as v1 recorded it, asked for an approved month that carries one.</summary>
    [Theory]
    [InlineData("CalculationRun")]
    [InlineData("CalculationResult")]
    [Trait("Finding", "G01-C6")]
    public async Task The_former_state_of_a_source_does_not_cost_the_results_of_others(string table)
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        await OwnProjectRunAsync(w);
        await CompareAsync(
            w, "calc." + table, 100, 19_900, true,
            n => ResultsOfOthersAsync(w, n),
            () => Task.CompletedTask,
            count: () => PagesOfTableAsync(
                w.Db, table, DocumentSourceIssues.LegacyStatesSql,
                [
                    new("@doc", w.Doc.DocumentId), new("@periods", Json(new[] { w.Doc.PeriodKey.Value })),
                    new("@tables", Json(new[] { w.Doc.TableDefId })), new("@ftab", "[]"),
                ]));
    }

    /// <summary>The month of the document is calculated by a run of the whole project: only then the document is asked for a run of its own.</summary>
    private static Task<int> OwnProjectRunAsync(World w)
        => w.Db.Database.ExecuteSqlAsync($"""
            ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalculationResult NOCHECK CONSTRAINT ALL;
            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({w.Doc.ProjectId}, {w.Doc.PeriodKey.Value}, NULL, N'Current', {At}, {At});
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, SCOPE_IDENTITY(), 1, {w.Doc.PeriodKey.Value}, {w.Doc.DocumentId}, N'R1', N'OUT', 1, 1, {w.Doc.TableInstanceId});
            """);

    /// <summary>Runs of other documents in twenty other projects in the same month, one result each.</summary>
    private static Task<int> ResultsOfOthersAsync(World w, int count)
        => w.Db.Database.ExecuteSqlAsync($"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY, DocumentId bigint NOT NULL);
            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            OUTPUT inserted.Id, inserted.DocumentId INTO @new
            SELECT 1000000 + n.N % 20, {w.Doc.PeriodKey.Value}, 1000000 + CAST({count} AS bigint) * 100 + n.N, N'Current', {At}, {At}
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, x.Id, 1, {w.Doc.PeriodKey.Value}, x.DocumentId, N'R1', N'OUT', 1, 1, 1 FROM @new AS x;
            UPDATE STATISTICS calc.CalculationRun;
            UPDATE STATISTICS calc.CalculationResult;
            """);
}
