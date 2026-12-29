using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F313: what the results of many archived months cost when they are asked for at once.</summary>
public sealed partial class SourceEmptyMonthsTests
{
    private const long OwnRunId = FirstCrowdId + 500_000_000;
    private const int AskedMonths = 40;
    private const int OwnRowsOfMonth = 3;

    /// <summary>The read apart took 744 to 849 pages, one statement with the live results 77,077.</summary>
    private const int PagesForAskedMonths = 2_000;

    /// <remarks>
    /// Measured on SQL 2025 beside 5 months of the archive, with statistics from before and new ones: 744 and 849 pages, joined into one
    /// statement 77,082 and 77,077, nearly all of them a worktable. For one month both forms cost the same, so one month does not guard this.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task Many_archived_months_are_read_without_a_copy_of_the_archive()
    {
        var w = await ArrangeAsync();
        await WhileArchivedAsync(w, async () =>
        {
            var document = w.World.Land.DocumentId;

            // They lie below and above the months of the crowd: the least and the greatest month alone leave nothing out.
            var others = Enumerable.Range(0, AskedMonths - 1).Select(i => i % 2 == 0 ? 200001 + i : 210001 + i).ToList();
            try
            {
                await AddOwnMonthsAsync(document, others);
                await AddCrowdOnBothSidesAsync();
                await AddCrowdRunsAsync(others);

                var recorder = new CommandRecorder();
                IReadOnlyList<SourceEmptyMonths.ResultRow> rows;
                await using (var db = Recorded(recorder))
                {
                    rows = await new SourceEmptyMonths(db, w.Graph(db), Results(), cache: null)
                        .CurrentResultsAsync([.. others.Prepend(March).Select(m => (document, m))], CancellationToken.None);
                }

                // The run of the document itself, else the one of the whole project; never both.
                Assert.Contains(rows, r => r.PeriodKey == March);
                Assert.Equal(
                    others.SelectMany((m, i) => Enumerable.Range(1, OwnRowsOfMonth).Select(n => (m, string.Create(CultureInfo.InvariantCulture, $"OWN{(i % 3 == 1 ? 1 : 0)}-{n}")))).Order(),
                    rows.Where(r => r.PeriodKey != March).Select(r => (r.PeriodKey, r.RowKey)).Order());
                var cost = await CostOfAsync(recorder);
                Assert.True(cost.Segments + cost.SkippedSegments > 0, $"no part was named\n{cost}");
                Assert.True(cost.Pages is > 0 and <= PagesForAskedMonths, cost.ToString());
            }
            finally
            {
                await ExecuteLongAsync($"DELETE arc.CalcSnapshotRun WHERE ABS(Id) >= {FirstCrowdId};");
                await RemoveCrowdAsync();
            }
        });
    }

    /// <summary>Results of the document in each month by a run of its own, by one of the whole project, or by both.</summary>
    private Task AddOwnMonthsAsync(long document, List<int> months)
        => ExecuteLongAsync($"""
            DECLARE @project int = (SELECT ProjectId FROM doc.Document WHERE Id = {document});
            DECLARE @instance bigint, @version int, @unit int;
            SELECT TOP (1) @instance = TableInstanceId, @version = MethodologyVersionId, @unit = UnitId
              FROM arc.CalculationResult WHERE PeriodKey = {March} AND DocumentId = {document} AND TableInstanceId IS NOT NULL;
            SELECT CAST(j.[key] AS int) AS N, CAST(j.[value] AS int) AS P INTO #m FROM OPENJSON(N'[{string.Join(',', months)}]') AS j;
            INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt)
            SELECT P, -1, '2020-01-01' FROM #m WHERE NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS x WHERE x.PeriodKey = P);
            SELECT m.P, k.Kind, {OwnRunId} + m.N * 10 + k.Kind AS RunId INTO #r
              FROM #m AS m CROSS JOIN (VALUES (0), (1)) AS k (Kind) WHERE m.N % 3 = 2 OR m.N % 3 = k.Kind;
            INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
            SELECT P, RunId, @project, CASE WHEN Kind = 0 THEN {document} END, N'Current' FROM #r;
            INSERT INTO arc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT r.P, r.RunId + v.V * 100000, r.RunId, @version, {document}, CONCAT(N'OWN', r.Kind, N'-', v.V), N'OWN', 1, @unit, @instance
              FROM #r AS r CROSS JOIN (SELECT TOP ({OwnRowsOfMonth}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS V FROM sys.all_columns) AS v;
            """);

    /// <summary>As the crowd of the cost test, but the numbers of its documents and runs lie on both sides of the measured ones.</summary>
    private Task AddCrowdOnBothSidesAsync()
        => ExecuteLongAsync($"""
            SELECT TOP ({CrowdDocuments * CrowdResults}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) - 1 AS N
              INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            DECLARE @i int = 0, @month int;
            WHILE @i <= {CrowdMonths}
            BEGIN
                SET @month = CASE @i WHEN 0 THEN {March} ELSE {FirstCrowdMonth} + @i - 1 END;
                IF NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod WHERE PeriodKey = @month)
                    INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt) VALUES (@month, -1, '2020-01-01');
                INSERT INTO arc.CalculationResult WITH (TABLOCK)
                       (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                SELECT @month, {FirstCrowdId} + N, s.S * ({FirstCrowdId} + N % {CrowdDocuments}), 1, s.S * ({FirstCrowdId} + N % {CrowdDocuments}),
                       CONCAT(N'R', N / {CrowdDocuments}), N'OUT', N, 1, {FirstCrowdId} + N % {CrowdDocuments}
                  FROM #n CROSS APPLY (SELECT CASE WHEN N % 2 = 0 THEN 1 ELSE -1 END AS S) AS s OPTION (MAXDOP 1);
                SET @i += 1;
                CHECKPOINT;
            END;
            """);

    /// <summary>The runs of the crowd's documents, in every month of the archive.</summary>
    private Task AddCrowdRunsAsync(List<int> months)
        => ExecuteLongAsync($"""
            SELECT TOP ({CrowdDocuments}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) - 1 AS N INTO #n FROM sys.all_columns;
            INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
            SELECT m.P, s.S * ({FirstCrowdId} + N), -1, s.S * ({FirstCrowdId} + N), N'Current'
              FROM (SELECT CAST([value] AS int) AS P FROM OPENJSON(N'[{string.Join(',', months.Append(March).Concat(Enumerable.Range(FirstCrowdMonth, CrowdMonths)))}]')) AS m
             CROSS JOIN #n CROSS APPLY (SELECT CASE WHEN N % 2 = 0 THEN 1 ELSE -1 END AS S) AS s;
            UPDATE STATISTICS arc.CalculationResult; UPDATE STATISTICS arc.CalcSnapshotRun;
            """);
}
