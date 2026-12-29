using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F313: what the note about an archived month and the results of a file cost beside a large archive. The archive keeps the results in
/// compressed columns without an index, so a month is read as a whole; the other months must stay unread.
/// </summary>
public sealed partial class SourceEmptyMonthsTests
{
    /// <summary>Months of the crowd that no other test uses; the crowd of the asked month comes besides.</summary>
    private const int FirstCrowdMonth = 208701;
    private const int CrowdMonths = 4;
    private const int CrowdDocuments = 100;

    /// <summary>
    /// Results of a document in a month. All documents of a month are over 102,400 rows, so one command writes them as a compressed part of
    /// their own. They are not reorganized: that would put the months of this small archive together into one part.
    /// </summary>
    private const int CrowdResults = 1_030;

    /// <summary>Results one command deletes: a transaction cannot give its log back before it ends.</summary>
    private const int DeletedPerPortion = 20_000;
    private const int CrowdTables = 20;
    private const long FirstCrowdId = 8_000_000_000;

    /// <summary>What the crowd of other months may add to one call: their parts are left out by the least and the greatest month alone.</summary>
    private const int PagesForOtherMonths = 60;

    /// <summary>The same for the results of one file: 3 or 4 pages were measured, a part that is read has about 150.</summary>
    private const int PagesForOtherMonthsOfFile = 10;

    /// <remarks>
    /// Pages of the note beside the month's crowd, then with 4 other months: 5,761 and 22,084 before the repair (CI run 52332619435, red by
    /// the limit of pages), 1,407 and 1,398 after it (52332628109). The growth was a worktable of the server. The parts of the results were
    /// left out before the repair too, so the count of parts does not tell the two texts apart; it guards that they stay left out. For this one
    /// month the lookup of the tables saves it all; what the read apart from the live results saves is in
    /// <see cref="Many_archived_months_are_read_without_a_copy_of_the_archive"/>.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task An_archived_month_is_read_without_the_other_months_of_the_archive()
    {
        var w = await ArrangeAsync();
        await WhileArchivedAsync(w, async () =>
        {
            try
            {
                var alone = await NoteCostAsync(w);
                await AddCrowdAsync(March, 1);
                await AddOwnResultsAsync(w);
                var month = await NoteCostAsync(w);
                var (one, many) = (await ResultsCostAsync(w, 1), await ResultsCostAsync(w, 20));
                await AddCrowdAsync(FirstCrowdMonth, CrowdMonths);
                var archive = await NoteCostAsync(w);
                var (oneOfAll, manyOfAll) = (await ResultsCostAsync(w, 1), await ResultsCostAsync(w, 20));

                var measured = $"""
                    the note, alone in the archive: {alone}
                    beside {CrowdDocuments} documents of the month: {month}
                    and {CrowdMonths} other months: {archive}
                    results in the file of 1 document: {one}
                    and other months: {oneOfAll}
                    results of 20 files: {many}
                    and other months: {manyOfAll}
                    """;
                Assert.True(alone.Pages > 0 && one.Pages > 0, "nothing was counted\n" + measured);
                Assert.True(new[] { month, archive, one, oneOfAll, many, manyOfAll }.All(c => c.Segments + c.SkippedSegments > 0), "no part was named\n" + measured);
                Assert.True(archive.Pages <= month.Pages + PagesForOtherMonths, measured);
                Assert.True(archive.Segments <= month.Segments, measured);
                Assert.True(archive.Commands == month.Commands && month.Commands <= alone.Commands, measured);
                Assert.True(oneOfAll.Segments <= one.Segments && manyOfAll.Segments <= many.Segments, measured);
                Assert.True(oneOfAll.Pages <= one.Pages + PagesForOtherMonthsOfFile, measured);
                Assert.True(manyOfAll.Pages <= many.Pages + (20 * PagesForOtherMonthsOfFile), measured);
            }
            finally
            {
                await RemoveCrowdAsync();
            }
        });
    }

    private async Task<ArchiveCost> NoteCostAsync(EmptyWorld w)
    {
        // The graph of the templates is kept by the application; here it is read beforehand and by a connection of its own.
        await using var graphDb = sql.CreateContext();
        var graph = w.Graph(graphDb);
        _ = await graph.GetAsync(CancellationToken.None);

        var recorder = new CommandRecorder();
        await using (var db = Recorded(recorder))
        {
            var gate = new DocumentSourceMonthGate(db, graph, new SourceEmptyMonths(db, graph, Results(), cache: null));
            Assert.Single(await gate.ListEmptyMonthsAsync(w.World.Land.DocumentId, [March], CancellationToken.None));
        }

        return await CostOfAsync(recorder);
    }

    /// <summary>What the files of so many documents read for their archived results: each document asks for its own.</summary>
    private async Task<ArchiveCost> ResultsCostAsync(EmptyWorld w, int documents)
    {
        var recorder = new CommandRecorder();
        await using (var db = Recorded(recorder))
        {
            var store = new ArchivedCalculationSnapshotStore(db);
            for (var i = 0; i < documents; i++)
            {
                var rows = await store.ReadCurrentAsync(w.World.Land.DocumentId, March, filter: null, CancellationToken.None);
                Assert.True(rows.Count > CrowdResults, $"{rows.Count} results");
            }
        }

        return await CostOfAsync(recorder);
    }

    private EcrDbContext Recorded(CommandRecorder recorder)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options);

    /// <summary>Whole months of other documents, straight into the archive: a real transfer of so many would take minutes.</summary>
    private Task AddCrowdAsync(int firstMonth, int months)
        => ExecuteLongAsync($"""
            SELECT TOP ({CrowdDocuments * CrowdResults}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) - 1 AS N
              INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            DECLARE @month int = {firstMonth};
            WHILE @month < {firstMonth + months}
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod WHERE PeriodKey = @month)
                    INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt) VALUES (@month, -1, '2020-01-01');
                INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
                SELECT @month, {FirstCrowdId} + N, -1, {FirstCrowdId} + N, N'Current' FROM #n WHERE N < {CrowdDocuments};
                INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                SELECT @month, {FirstCrowdId} + N, {FirstCrowdId} + N / {CrowdTables}, N % {CrowdTables}, '2020-01-01', '2020-01-01'
                  FROM #n WHERE N < {CrowdDocuments * CrowdTables};
                INSERT INTO arc.CalculationResult WITH (TABLOCK)
                       (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                SELECT @month, {FirstCrowdId} + N, {FirstCrowdId} + N % {CrowdDocuments}, 1, {FirstCrowdId} + N % {CrowdDocuments},
                       CONCAT(N'R', N / {CrowdDocuments}), N'OUT', N, 1, {FirstCrowdId} + N % {CrowdDocuments} * {CrowdTables} + N % {CrowdTables}
                  FROM #n OPTION (MAXDOP 1);
                SET @month += 1;
                CHECKPOINT;
            END;
            UPDATE STATISTICS arc.CalculationResult; UPDATE STATISTICS arc.CalcSnapshotRun; UPDATE STATISTICS arc.TableInstance;
            """);

    /// <summary>As many results for the measured document as the others have; without a table, so the note does not change.</summary>
    private Task AddOwnResultsAsync(EmptyWorld w)
        => ExecuteLongAsync($"""
            INSERT INTO arc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT TOP ({CrowdResults}) {March}, {FirstCrowdId} + {CrowdDocuments * CrowdResults} + n.N, x.CalculationRunId, x.MethodologyVersionId, x.DocumentId,
                   CONCAT(N'OWN', n.N), N'OWN', n.N, x.UnitId
              FROM (SELECT TOP (1) * FROM arc.CalculationResult WHERE PeriodKey = {March} AND DocumentId = {w.World.Land.DocumentId}) AS x
             CROSS JOIN (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns) AS n;
            """);

    private Task RemoveCrowdAsync()
        => ExecuteLongAsync($"""
            DECLARE @deleted int = 1;
            WHILE @deleted > 0
            BEGIN
                DELETE TOP ({DeletedPerPortion}) arc.CalculationResult WHERE Id >= {FirstCrowdId};
                SET @deleted = @@ROWCOUNT;
                CHECKPOINT;
            END;
            DELETE arc.CalcSnapshotRun WHERE Id >= {FirstCrowdId};
            DELETE arc.TableInstance WHERE Id >= {FirstCrowdId};
            DELETE arc.CalcSnapshotPeriod WHERE ArchiveRunId = -1;
            """);

    private async Task ExecuteLongAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Sends the recorded commands again, the second time to be counted: the pages are in memory then and the plans are made.</summary>
    private async Task<ArchiveCost> CostOfAsync(CommandRecorder recorder)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        for (var pass = 0; pass < 2; pass++)
        {
            if (pass == 1)
            {
                connection.InfoMessage += (_, args) => messages.Add(args.Message);
            }

            foreach (var (text, parameters) in recorder.Commands)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO, TIME ON;\n{text};\nSET STATISTICS IO, TIME OFF;";
                command.Parameters.AddRange([.. parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);

                // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
                await command.ExecuteNonQueryAsync();
            }
        }

        var reads = messages.SelectMany(m => PagesRead().Matches(m))
            .Select(m => (Table: m.Groups[1].Value, Pages: NumberOf(m, 2) + NumberOf(m, 3))).Where(r => r.Pages > 0)
            .GroupBy(r => r.Table).Select(g => (Table: g.Key, Pages: g.Sum(r => r.Pages))).ToList();
        var segments = messages.SelectMany(m => SegmentsRead().Matches(m)).Where(m => m.Groups[1].Value == "CalculationResult").ToList();
        var times = messages.SelectMany(m => Times().Matches(m)).ToList();
        return new ArchiveCost(
            recorder.Commands.Count, reads.Sum(r => r.Pages), segments.Sum(m => NumberOf(m, 2)), segments.Sum(m => NumberOf(m, 3)),
            times.Sum(m => NumberOf(m, 1)), times.Sum(m => NumberOf(m, 2)),
            string.Join(", ", reads.OrderByDescending(r => r.Pages).Take(8).Select(r => $"{r.Table} {r.Pages}")));
    }

    private static long NumberOf(Match match, int group) => long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"Table '([^']+)'\. Scan count \d+, logical reads (\d+).*?lob logical reads (\d+)")]
    private static partial Regex PagesRead();

    [GeneratedRegex(@"Table '([^']+)'\. Segment reads (\d+), segment skipped (\d+)")]
    private static partial Regex SegmentsRead();

    [GeneratedRegex(@"Execution Times:\s+CPU time = (\d+) ms,\s+elapsed time = (\d+) ms")]
    private static partial Regex Times();

    // Segments: parts of the archived results that were read; SkippedSegments: those the server left out.
    private sealed record ArchiveCost(int Commands, long Pages, long Segments, long SkippedSegments, long CpuMs, long ElapsedMs, string Detail)
    {
        public override string ToString() => $"{Commands} commands, {Pages} pages, {Segments} segments and {SkippedSegments} left out, CPU {CpuMs} ms, {ElapsedMs} ms ({Detail})";
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<(string Text, List<SqlParameter> Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
