// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedUsageCostTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Common;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Units;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The archive has no index by unit or entry: the question reads one compressed column once, whatever the answer, stops at the first use, and
/// the number of commands is the same for an empty archive and a full one.
/// </summary>
/// <remarks>The cells are put straight into <c>arc.CellValue</c>, into a month no other test uses: a real transfer empties a shared partition.</remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed partial class ArchivedUsageCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int Period = 209805;
    private const int TableDefId = 932;
    private const int Cells = 1_000_000;
    private const int Columns = 20;
    private const int Entries = 500;
    private const int SetUpSeconds = 600;

    /// <summary>Cells per transaction. All at once took the log of the shared test database to 824 MB; its limit is 192 (TestDatabaseSizeTests).</summary>
    private const int Portion = 50_000;

    /// <summary>Pages of the question to the archive.</summary>
    private const int MaxPages = 2_000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_question_to_the_archive_reads_one_column_once()
    {
        var (units, registries, ids) = await ArrangeAsync();
        (string Name, bool Used, Func<EcrDbContext, Task<UsageResponse>> Ask)[] questions =
        [
            ("unit used", true, db => new UnitStore(db).FindUnitUsageAsync(units[0], 20, CancellationToken.None)),
            ("unit not used", false, db => new UnitStore(db).FindUnitUsageAsync(units[1], 20, CancellationToken.None)),
            ("registry used", true, db => new RegistryStore(db).FindDefinitionUsageAsync(registries[0], 20, CancellationToken.None)),
            ("registry not used", false, db => new RegistryStore(db).FindDefinitionUsageAsync(registries[1], 20, CancellationToken.None)),
        ];

        var empty = new List<Cost>();
        foreach (var question in questions)
        {
            empty.Add(await MeasureAsync(question.Ask, used: false));
        }

        try
        {
            await ArchiveCellsAsync(units, ids);
            for (var i = 0; i < questions.Length; i++)
            {
                await MeasureAsync(questions[i].Ask, questions[i].Used); // The first run after a mass insert pays for the statistics.
                var full = await MeasureAsync(questions[i].Ask, questions[i].Used);
                output.WriteLine($"{questions[i].Name}: empty archive {empty[i]}; {Cells} archived cells {full}");
                Assert.Equal(empty[i].Commands, full.Commands);
                Assert.True(full.ArchivePages <= MaxPages, $"{questions[i].Name}: {full}");
            }
        }
        finally
        {
            await ExecuteAsync($"""
                WHILE 1 = 1
                BEGIN
                    DELETE TOP ({Portion}) arc.CellValue WHERE PeriodKey = {Period} AND TableDefId = {TableDefId};
                    IF @@ROWCOUNT = 0 BREAK;
                    CHECKPOINT;
                END;
                """);
        }
    }

    /// <summary>What is not used has its ids between those that are: the lowest and highest value of a segment do not rule it out.</summary>
    private async Task<(int[] Units, int[] Registries, long[] Entries)> ArrangeAsync()
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var dimension = await db.Dimensions.OrderBy(d => d.Id).FirstAsync();
        var units = new List<int>();
        foreach (var code in new[] { "CA", "CB", "CC" })
        {
            var unit = new Unit(EcrCode.Create(code + tag), Text(code), Text(code), dimension.Id, isBase: false, factorToBase: 2m, offsetToBase: 0m);
            db.Units.Add(unit);
            await db.SaveChangesAsync();
            units.Add(unit.Id);
        }

        RegistryDef[] registries =
        [
            new(EcrCode.Create($"CST_U{tag}"), Text("Used"), isTemporal: false), new(EcrCode.Create($"CST_N{tag}"), Text("Not used"), isTemporal: false),
        ];
        db.RegistryDefs.AddRange(registries);
        await db.SaveChangesAsync();
        var ids = new List<long>();
        foreach (var (registry, count, code) in new[] { (registries[0], 1, "A"), (registries[1], Entries, "N"), (registries[0], 1, "Z") })
        {
            RegistryEntry[] entries = [.. Enumerable.Range(0, count).Select(n => new RegistryEntry(registry.Id, EcrCode.Create($"{code}{n}"), Text(code)))];
            db.RegistryEntries.AddRange(entries);
            await db.SaveChangesAsync();
            if (count == 1)
            {
                ids.Add(entries[0].Id);
            }
        }

        return ([.. units], [.. registries.Select(r => r.Id)], [.. ids]);
    }

    /// <summary>Rows of twenty cells: one names an entry, two a unit, the others hold a number. Compressed, as after the transfer of a year.</summary>
    private Task ArchiveCellsAsync(int[] units, long[] entries)
        => ExecuteAsync($"""
            DECLARE @from bigint = 0;
            WHILE @from < {Cells}
            BEGIN
            INSERT INTO arc.CellValue
                   (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            SELECT {Period}, -1 - n.N / {Columns}, n.N % {Columns} + 1, {TableDefId}, IIF(n.N % {Columns} = 0, NULL, n.N % 9973),
                   IIF(n.N % {Columns} = 0, IIF(n.N / {Columns} % 2 = 0, {entries[0]}, {entries[1]}), NULL),
                   IIF(n.N % {Columns} IN (1, 2), IIF(n.N / {Columns} % 2 = 0, {units[0]}, {units[2]}), NULL), 0, 0
              FROM (SELECT TOP ({Portion}) @from + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) - 1 AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            SET @from += {Portion};
            CHECKPOINT;
            END;
            ALTER INDEX CCI_arc_CellValue ON arc.CellValue REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
            UPDATE STATISTICS arc.CellValue;
            """);

    /// <summary>Asks, then sends the recorded commands again to see what they cost.</summary>
    private async Task<Cost> MeasureAsync(Func<EcrDbContext, Task<UsageResponse>> ask, bool used)
    {
        var recorder = new Recorder();
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            Assert.Equal(used ? 1 : 0, (await ask(db)).Items.Count(i => i.Kind == UsageKinds.Data));
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        long live = 0, archive = 0, cpu = 0;
        foreach (var (text, parameters) in recorder.Commands)
        {
            messages.Clear();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO, TIME ON;\n{text};\nSET STATISTICS IO, TIME OFF;";
            command.Parameters.AddRange([.. parameters]);

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await command.ExecuteNonQueryAsync();
            var pages = messages.SelectMany(m => Reads().Matches(m)).Sum(m => Number(m, 1) + Number(m, 2));
            if (text.Contains("arc.CellValue", StringComparison.Ordinal))
            {
                archive += pages;
                cpu += messages.SelectMany(m => Cpu().Matches(m)).Sum(m => Number(m, 1));
            }
            else
            {
                live += pages;
            }
        }

        return new Cost(recorder.Commands.Count, live, archive, cpu);
    }

    private static long Number(Match match, int group) => long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = SetUpSeconds;
        await command.ExecuteNonQueryAsync();
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    [GeneratedRegex(@"Table '[^']+'\. Scan count \d+, logical reads (\d+).*?lob logical reads (\d+)")]
    private static partial Regex Reads();

    [GeneratedRegex(@"Execution Times:\s+CPU time = (\d+) ms")]
    private static partial Regex Cpu();

    private sealed record Cost(int Commands, long OtherPages, long ArchivePages, long ArchiveCpuMs)
    {
        public override string ToString()
            => $"{Commands} commands, archived cells {ArchivePages} pages and {ArchiveCpuMs} ms CPU, all other questions {OtherPages} pages";
    }

    private sealed class Recorder : DbCommandInterceptor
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
