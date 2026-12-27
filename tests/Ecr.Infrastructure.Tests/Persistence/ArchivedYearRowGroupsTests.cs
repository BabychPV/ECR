// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedYearRowGroupsTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F182: a year of the calculation results in an archive that holds other years too.</summary>
/// <remarks>A database of its own: row groups of three years take more of the log than a test may take of the shared one.</remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed partial class ArchivedYearRowGroupsTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    /// <summary>The year read; the archive holds the one before and the one after it too.</summary>
    private const int MiddleYear = 2096;

    /// <summary>A command with this many rows writes a compressed row group itself.</summary>
    private const int RowsOfAYear = 102_400;

    /// <summary>
    /// The archive holds all years in one columnstore. The months come from a small table, not from the text, and the server must still skip
    /// the row groups of the other years: each year here has a row group of its own.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task An_archived_year_is_read_without_the_row_groups_of_the_other_years()
    {
        const int from = (MiddleYear - 1) * 100;
        const int to = (MiddleYear + 2) * 100;
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 0);
        int unit;
        await using (var db = sql.CreateContext())
        {
            unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        }

        try
        {
            for (var year = MiddleYear - 1; year <= MiddleYear + 1; year++)
            {
                // The month is the id of its run and of its table. The first rows belong to the document, ten for each month.
                await ExecuteAsync($"""
                    INSERT INTO arc.CalculationResult WITH (TABLOCK)
                        (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, Kind, TableInstanceId)
                    SELECT p.PeriodKey, p.PeriodKey * CAST(1000000 AS bigint) + n.N, p.PeriodKey, 1, IIF(n.N < 120, {doc.DocumentId}, 0),
                           CONCAT(N'R', n.N / 12), N'OUT_A', n.N, {unit}, 0, p.PeriodKey
                      FROM (SELECT TOP ({RowsOfAYear}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) - 1 AS N
                              FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                     CROSS APPLY (SELECT {year * 100} + 1 + (n.N % 12) AS PeriodKey) AS p
                    OPTION (MAXDOP 1);
                    INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                    SELECT {year * 100} + v.M, {year * 100} + v.M, {doc.DocumentId}, {doc.TableDefId}, '2020-01-01', '2020-01-01'
                      FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS v (M);
                    INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
                    SELECT PeriodKey, Id, {doc.ProjectId}, {doc.DocumentId}, N'Current' FROM arc.TableInstance WHERE PeriodKey / 100 = {year};
                    INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt)
                    SELECT PeriodKey, 0, '2020-01-01' FROM arc.TableInstance WHERE PeriodKey / 100 = {year};
                    CHECKPOINT;
                    """);
            }

            var tables = Enumerable.Range(1, 12).Select(m => (long)((MiddleYear * 100) + m)).ToList();
            foreach (var (aggregate, slice) in new[] { (true, false), (false, false), (false, true) })
            {
                var recorder = new YearCommands();
                var facts = await YearCommands.ReadAsync(sql.ConnectionString, doc.DocumentId, MiddleYear, tables, aggregate, slice, recorder);
                Assert.Equal(12, facts.Runs.Count);
                Assert.Equal(aggregate ? 10 : 120, aggregate ? facts.ResultMonths.Count : facts.Results.Count);
                Assert.All(facts.ResultMonths, r => Assert.Equal(4095, r.Months));

                // The keys, the lines and the numbers without a table; or the keys and the numbers.
                var reads = await recorder.ReplayAsync(sql.ConnectionString, "arc.CalculationResult AS r");
                Assert.Equal(aggregate ? 3 : 2, reads.Count);
                foreach (var (text, messages) in reads)
                {
                    var groups = RowGroups().Matches(messages).Select(m => (
                        Read: int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                        Skipped: int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))).ToList();
                    var (read, skipped) = (groups.Sum(g => g.Read), groups.Sum(g => g.Skipped));
                    Assert.True(skipped >= 2 && skipped >= 2 * read, $"{read} row groups read, {skipped} skipped\n{messages}\n{text}");
                }
            }
        }
        finally
        {
            await ExecuteAsync($"""
                DELETE arc.CalcSnapshotPeriod WHERE PeriodKey > {from} AND PeriodKey < {to};
                DELETE arc.CalcSnapshotRun WHERE PeriodKey > {from} AND PeriodKey < {to};
                DELETE arc.TableInstance WHERE PeriodKey > {from} AND PeriodKey < {to};
                DELETE arc.CalculationResult WHERE PeriodKey > {from} AND PeriodKey < {to};
                """);
        }
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    [GeneratedRegex(@"Table 'CalculationResult'\. Segment reads (\d+), segment skipped (\d+)")]
    private static partial Regex RowGroups();
}

/// <summary>The commands that reading a year of the calculation results sends.</summary>
internal sealed class YearCommands : DbCommandInterceptor
{
    private List<(string Text, List<SqlParameter> Parameters)> Commands { get; } = [];

    public static async Task<CalculationYearFacts> ReadAsync(
        string connectionString, long documentId, int year, IReadOnlyList<long> instances, bool aggregate, bool slice, YearCommands? recorder = null)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).AddInterceptors(recorder ?? new YearCommands()).Options);
        return await new CalculationResultStore(db, new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))).ReadYearAsync(
            new CalculationYearReadRequest(
                documentId, [.. Enumerable.Range(1, 12).Select(m => (year * 100) + m)], instances, [],
                IncludeRows: false, SliceResults: slice, Aggregate: aggregate),
            default);
    }

    /// <summary>Sends the recorded commands that hold <paramref name="part"/> again, each with the messages of what it read.</summary>
    public async Task<List<(string Text, string Messages)>> ReplayAsync(string connectionString, string part)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        var replayed = new List<(string, string)>();
        foreach (var (text, parameters) in Commands.Where(c => c.Text.Contains(part, StringComparison.Ordinal)))
        {
            messages.Clear();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text};\nSET STATISTICS IO OFF;";
            command.Parameters.AddRange([.. parameters]);

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await command.ExecuteNonQueryAsync();
            replayed.Add((text, string.Join('\n', messages)));
        }

        return replayed;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}
