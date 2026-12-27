// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.Projects.cs
using System.Data;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
                w.Db, table, DocumentSourceIssues.LegacyStatesSql, AskedOfFormer(w)));
        var results = await FirstAsync(
            w.Db,
            """
             DECLARE @state TABLE (Period int, Kind nvarchar(10), Value nvarchar(max), Instance bigint);
             INSERT @state EXEC sys.sp_executesql @text, N'@doc bigint, @periods nvarchar(max), @tables nvarchar(max), @ftab nvarchar(max)', @doc, @periods, @tables, @ftab;
             SELECT COUNT_BIG(*) FROM @state WHERE Kind = N'F';
             """,
            column: 0,
            [.. AskedOfFormer(w), new SqlParameter("@text", DocumentSourceIssues.LegacyStatesSql)]);
        Assert.Equal(2, results);
    }

    /// <summary>
    /// Both forms of the state of a source among 5,000 other documents of the SAME project, each with a page, a run and a result in the month. The ceiling
    /// is a number of pages and holds for old statistics as for new ones: every seek is named, so the server has nothing to choose.
    /// </summary>
    /// <param name="former">The form that v1 recorded, not the one of today.</param>
    /// <param name="ownMonth">The result names the page of its month; else a page of another month, which has to be looked for.</param>
    /// <param name="freshStatistics">The server knows of the other documents.</param>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [Trait("Finding", "G01-C6")]
    public async Task The_state_of_a_source_reads_its_own_pages_among_those_of_its_project(bool former, bool ownMonth, bool freshStatistics)
    {
        const int ceiling = 60;
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var version = await OwnProjectRunAsync(w);
        var period = w.Doc.PeriodKey.Value;
        var another = period % 100 == 12 ? period - 1 : period + 1;
        await PeriodAsync(w, another);
        await w.Db.Database.ExecuteSqlAsync($"""
            DECLARE @page bigint = NEXT VALUE FOR doc.TableInstanceSeq;
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({another}, @page, {w.Doc.DocumentId}, {w.Doc.TableDefId}, {At}, {At});
            IF {ownMonth} = 0
            UPDATE calc.CalculationResult SET TableInstanceId = @page WHERE PeriodKey = {period} AND DocumentId = {w.Doc.DocumentId};
            """);
        await DocumentsOfProjectAsync(w, version, 5_000, freshStatistics);

        var text = former ? DocumentSourceIssues.LegacyStatesSql : DocumentSourceIssues.SourceFingerprintSql;
        foreach (var table in new[] { "CalculationRun", "CalculationResult", "TableInstance", "TableRow" })
        {
            await PagesOfTableAsync(w.Db, table, text, Asked()); // The first call makes the plan.
            var pages = await PagesOfTableAsync(w.Db, table, text, Asked());
            output.WriteLine($"{table}: {pages} pages");
            Assert.True(pages <= ceiling, $"{table}: {pages} pages\n{await PlanAsync(w.Db, text, Asked())}");
        }

        SqlParameter[] Asked() => former
            ? AskedOfFormer(w)
            :
            [
                new("@src", Json(new[] { new { d = w.Doc.DocumentId, p = period } })), new("@tab", Json(new[] { new { d = w.Doc.DocumentId, t = w.Doc.TableDefId } })),
                new("@ftab", "[]"),
            ];
    }

    /// <summary>
    /// What v1 recorded for a month is compared letter by letter, so the statement gives what it always gave: the rows of the original page, the results of
    /// its calculated rows, also of one that names a page of another month, none of a copy and none of a table that is not read.
    /// </summary>
    /// <remarks>The former text is frozen here: never edit it together with the product.</remarks>
    [Fact]
    [Trait("Finding", "G01-C6")]
    public async Task The_former_state_of_a_source_stays_what_it_was()
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var version = await OwnProjectRunAsync(w);
        var (period, document) = (w.Doc.PeriodKey.Value, w.Doc.DocumentId);
        var another = period % 100 == 12 ? period - 1 : period + 1;
        await PeriodAsync(w, another);
        await w.Db.Database.ExecuteSqlAsync($"""
            DECLARE @key nvarchar(100) = (SELECT TOP (1) RowKey FROM cfg.RowDef WHERE TableDefId = {w.Doc.TableDefId} ORDER BY Id);
            DECLARE @run bigint = (SELECT Id FROM calc.CalculationRun WHERE ProjectId = {w.Doc.ProjectId} AND PeriodKey = {period} AND Status = N'Current');
            DECLARE @page bigint = NEXT VALUE FOR doc.TableInstanceSeq;
            DECLARE @copy bigint = NEXT VALUE FOR doc.TableInstanceSeq;
            INSERT doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal) VALUES ({document}, {w.Doc.SheetDefId}, 1, 1);
            INSERT doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal, CopyOfId) VALUES ({document}, {w.Doc.SheetDefId}, 1, 2, SCOPE_IDENTITY());
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            VALUES ({another}, @page, {document}, {w.Doc.TableDefId}, {At}, {At}, NULL), ({period}, @copy, {document}, {w.Doc.TableDefId}, {At}, {At}, SCOPE_IDENTITY());
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            VALUES ({period}, NEXT VALUE FOR doc.TableRowSeq, @copy, N'C1', 1, {At});
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, @run, {version}, {period}, {document}, @key, r.O, r.V, 1, r.I
              FROM (VALUES (N'OTHER_MONTH', 2, @page), (N'COPY', 3, @copy), (N'GONE', 4, CAST(9000000000000000000 AS bigint)), (N'NOWHERE', 5, NULL)) AS r (O, V, I);
            """);

        var now = await RowsOfAsync(DocumentSourceIssues.LegacyStatesSql);
        var before = await RowsOfAsync(FormerStatesSql);

        // Of a copy the application took nothing from what the former text gave: the pages it asked for were those of originals.
        var copied = Assert.Single(before, r => r.Contains("|COPY|", StringComparison.Ordinal));
        Assert.Equal(before.Where(r => r != copied), now);
        Assert.Contains(now, r => r.Contains("|OTHER_MONTH|", StringComparison.Ordinal));
        Assert.Equal(3, now.Count(r => r.StartsWith("F:", StringComparison.Ordinal)));

        async Task<List<string>> RowsOfAsync(string text)
        {
            await using var command = (SqlCommand)w.Db.Database.GetDbConnection().CreateCommand();
            command.Transaction = (SqlTransaction)w.Db.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = text;
            command.Parameters.AddRange(AskedOfFormer(w));
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                rows.Add($"{reader.GetString(1)}:{reader.GetInt32(0)}:{reader.GetString(2)}");
            }

            return [.. rows.Order(StringComparer.Ordinal)];
        }
    }

    private const string FormerStatesSql =
        """
        WITH s AS (SELECT @doc AS D, CAST(j.[value] AS int) AS P FROM OPENJSON(@periods) AS j),
             ft AS (SELECT j.D, j.T FROM OPENJSON(@ftab) WITH (D bigint '$.d', T int '$.t') AS j)
        SELECT p.Period AS Period, N'R' AS Kind, CONCAT(rs.Cnt, ':', rs.Sm) AS Value, CAST(0 AS bigint) AS Instance
          FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
         OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                        FROM doc.TableRow AS r
                       WHERE r.IsDeleted = 0 AND r.PeriodKey = p.Period
                         AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                                    WHERE i.DocumentId = @doc AND i.SheetCopyId IS NULL
                                                      AND i.TableDefId IN (SELECT CAST(t.[value] AS int) FROM OPENJSON(@tables) AS t))) AS rs
        UNION ALL
        SELECT s.P, N'I', CONCAT(N'',
        (SELECT CONCAT(N'|I:', SUM(CAST(CAST(i.RowVersion AS bigint) AS decimal(38, 0))))
           FROM ft
           JOIN doc.TableInstance AS i ON i.PeriodKey = s.P AND i.DocumentId = s.D AND i.TableDefId = ft.T AND i.SheetCopyId IS NULL
          WHERE ft.D = s.D
         HAVING COUNT(*) > 0)), CAST(0 AS bigint) FROM s
        UNION ALL
        SELECT res.PeriodKey, N'F',
               CONCAT(res.TableInstanceId, N'|', res.SourceRowKey, N'|', res.OutputCode, N'|', CONVERT(nvarchar(80), res.[Value])),
               res.TableInstanceId
          FROM calc.CalculationRun AS cr
          JOIN calc.CalculationResult AS res ON res.CalculationRunId = cr.Id
         WHERE cr.Status = N'Current'
           AND res.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
           AND (cr.DocumentId = @doc
                OR (cr.DocumentId IS NULL
                    AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)
                    AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                                     WHERE own.Status = N'Current' AND own.ProjectId = cr.ProjectId
                                       AND own.DocumentId = @doc AND own.PeriodKey = res.PeriodKey)))
           AND res.DocumentId = @doc
           AND EXISTS (SELECT 1 FROM doc.TableInstance AS i
                         JOIN cfg.RowDef AS rd WITH (FORCESEEK) ON rd.TableDefId = i.TableDefId AND rd.RowKey = res.SourceRowKey
                                              AND rd.IsDeleted = 0 AND rd.CalculationRole <> 0
                        WHERE i.DocumentId = @doc AND i.Id = res.TableInstanceId)
        """;

    private static SqlParameter[] AskedOfFormer(World w) =>
    [
        new("@doc", w.Doc.DocumentId), new("@periods", Json(new[] { w.Doc.PeriodKey.Value })),
        new("@tables", Json(new[] { w.Doc.TableDefId })), new("@ftab", "[]"),
    ];

    /// <summary>One more month of the project.</summary>
    private static Task<int> PeriodAsync(World w, int another)
        => w.Db.Database.ExecuteSqlAsync($"""
            IF NOT EXISTS (SELECT 1 FROM doc.Period WHERE ProjectId = {w.Doc.ProjectId} AND PeriodKey = {another})
            INSERT doc.Period (ProjectId, PeriodKey, PeriodStart, PeriodEnd, Sequence, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            SELECT ProjectId, {another}, PeriodStart, PeriodEnd, {another % 100}, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt
              FROM doc.Period WHERE ProjectId = {w.Doc.ProjectId} AND PeriodKey = {w.Doc.PeriodKey.Value};
            """);

    /// <summary>Other documents of the project in the same month: a page with one row, a run and a result of each.</summary>
    private static async Task DocumentsOfProjectAsync(World w, int version, int count, bool freshStatistics)
    {
        await w.Db.Database.ExecuteSqlAsync($"""
            ALTER TABLE doc.TableInstance NOCHECK CONSTRAINT ALL;
            DECLARE @new TABLE (N int NOT NULL PRIMARY KEY, Page bigint NOT NULL);
            INSERT @new (N, Page)
            SELECT n.N, NEXT VALUE FOR doc.TableInstanceSeq
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {w.Doc.PeriodKey.Value}, x.Page, 2000000 + x.N, {w.Doc.TableDefId}, {At}, {At} FROM @new AS x;
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT {w.Doc.PeriodKey.Value}, NEXT VALUE FOR doc.TableRowSeq, x.Page, N'R1', 1, {At} FROM @new AS x;
            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT {w.Doc.ProjectId}, {w.Doc.PeriodKey.Value}, 2000000 + x.N, N'Current', {At}, {At} FROM @new AS x;
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.Id, {version}, r.PeriodKey, r.DocumentId, N'R1', N'OUT', 1, 1, x.Page
              FROM @new AS x
              JOIN calc.CalculationRun AS r ON r.ProjectId = {w.Doc.ProjectId} AND r.PeriodKey = {w.Doc.PeriodKey.Value} AND r.DocumentId = 2000000 + x.N;
            """);
        if (freshStatistics)
        {
            await w.Db.Database.ExecuteSqlRawAsync(
                "UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS calc.CalculationResult;");
        }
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
