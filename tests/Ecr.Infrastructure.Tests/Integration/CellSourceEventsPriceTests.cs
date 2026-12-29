// tests/Ecr.Infrastructure.Tests/Integration/CellSourceEventsPriceTests.cs
using System.Data;
using Ecr.Application.Integration.RawData;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>
/// F54: the panel "where does the number come from" over a source whose journal has very many events of one month, all of other tags. Reading
/// the JSON of each of them cost about a second of the server for one opened cell.
/// </summary>
[Collection("SqlServer")]
public sealed class CellSourceEventsPriceTests(SqlServerFixture sql, ITestOutputHelper output) : IAsyncLifetime
{
    private const int Period = 202603;
    private const int Map = 42;
    private const int Many = 20_000;
    private static readonly DateTime Now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Every event is read as JSON: how the panel asked before. The measure of the test, on the same server and rows.</summary>
    private const string EveryEventAsJson = """
        SELECT TOP (@take) c.Id, c.[Status], c.Details, c.CoveredFrom
        FROM itg.CollectionCoverage AS c
        CROSS APPLY (SELECT CASE WHEN ISJSON(c.Details) = 1 THEN c.Details END AS Envelope) AS d
        WHERE c.SourceEntityId = @entity AND c.PeriodKey = @period
          AND c.[Status] IS NOT NULL AND c.PeriodKey IS NOT NULL
          AND c.[Status] IN ('PartialCoverage', 'SkippedNoData', 'SkippedPointCeiling')
          AND (JSON_VALUE(d.Envelope, '$.p.mapId') = CONVERT(nvarchar(20), @map)
               OR JSON_VALUE(d.Envelope, '$.p.field') COLLATE Latin1_General_100_CI_AS = @path)
        ORDER BY c.Id DESC;
        """;

    private readonly List<int> _sources = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => SharedDataCleanup.DeleteRawPointsAndCoverageAsync(sql.ConnectionString, _sources);

    /// <summary>
    /// The processor time, not the clock, and not a number of its own: half of what the old way costs here. The number of commands does not
    /// depend on the number of events either.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Events_of_other_tags_are_passed_over_without_reading_their_JSON()
    {
        const string path = @"\\AF\Site\Unit 9999|Flow";
        var few = await SourceAsync();
        var many = await SourceAsync();
        await OtherTagsAsync(few, 10);
        await OtherTagsAsync(many, Many);
        await StatisticsAsync();

        await using var db = Context();
        await db.Database.OpenConnectionAsync();
        var store = new CellSourceStore(db, Substitute.For<IUnitCatalog>());
        var connection = (SqlConnection)db.Database.GetDbConnection();

        async Task<int> CommandsAsync(int source)
        {
            using var counter = new SqlClientCommandCounter(
                new CommandTally(),
                command => command.CommandText.Contains("itg.CollectionCoverage", StringComparison.Ordinal)
                           && command.Parameters.Contains("@entity") && Equals(command.Parameters["@entity"].Value, source));
            Assert.Empty(await store.PeriodEventsAsync(MapOf(source, path), Period, 51, CancellationToken.None));
            return counter.Tally.Snapshot().Total;
        }

        Assert.Equal(1, await CommandsAsync(few));
        Assert.Equal(1, await CommandsAsync(many));

        var asked = await CheapestAsync(connection, () => store.PeriodEventsAsync(MapOf(many, path), Period, 51, CancellationToken.None));
        var asJson = await CheapestAsync(connection, async () =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = EveryEventAsJson;
            command.Parameters.Add("@take", SqlDbType.Int).Value = 51;
            command.Parameters.Add("@entity", SqlDbType.Int).Value = many;
            command.Parameters.Add("@period", SqlDbType.Int).Value = Period;
            command.Parameters.Add("@map", SqlDbType.Int).Value = Map;
            command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = path;
            await using var reader = await command.ExecuteReaderAsync();
            Assert.False(await reader.ReadAsync());
        });

        output.WriteLine($"{Many} events of other tags: the panel {asked} ms, every event as JSON {asJson} ms");
        Assert.True(asJson >= 40, $"The old way costs {asJson} ms here, too little to compare with.");
        Assert.True(
            asked * 2 <= asJson,
            $"The panel costs {asked} ms of the processor for {Many} events of other tags; reading each as JSON costs {asJson} ms.");
    }

    /// <summary>What was found before is found now: by the number of the mapping, and by the tag in any letter case, with any signs in it.</summary>
    [Theory]
    [InlineData(@"\\AF\Site\Unit 1|Flow", @"\\af\site\unit 1|FLOW")]
    [InlineData(@"\\AF\Цех 1\Лінія|Витрата", @"\\af\цех 1\лінія|ВИТРАТА")]
    [InlineData("\\\\AF\\Unit \"A\" & 100%_[x]\t|Flow", "\\\\AF\\unit \"a\" & 100%_[X]\t|Flow")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Events_of_the_tag_are_found_by_its_mapping_and_by_its_path(string path, string written)
    {
        var source = await SourceAsync();
        await using var db = Context();
        void Event(string status, string details) => db.CollectionCoverages.Add(CollectionCoverage.Skipped(source, Period, status, details, Now));

        Event(CollectionCoverage.SkippedPointCeiling, Details(("field", written), ("limit", "5")));
        Event(CollectionCoverage.PartialCoverage, Details(("field", "another"), ("mapId", "42"), ("min", "90")));
        Event(CollectionCoverage.SkippedNoData, Details(("rowKey", "ROW-1"), ("mapId", "42"), ("status", "NoData")));

        // Not of this tag: another mapping whose number begins alike, its number in a text, a longer path, a plain text, another status.
        Event(CollectionCoverage.SkippedNoData, Details(("field", "another"), ("mapId", "421")));
        Event(CollectionCoverage.SkippedNoData, Details(("rowKey", "\"mapId\":\"42\""), ("mapId", "7")));
        Event(CollectionCoverage.SkippedNoData, Details(("field", path + " 2"), ("mapId", "7")));
        Event(CollectionCoverage.SkippedNoData, "a text with \"mapId\":\"42\"");
        Event(CollectionCoverage.SkippedWriteConflict, Details(("field", path), ("mapId", "42")));
        await db.SaveChangesAsync();

        var found = await new CellSourceStore(db, Substitute.For<IUnitCatalog>())
            .PeriodEventsAsync(MapOf(source, path), Period, 51, CancellationToken.None);

        Assert.Equal(
            [CollectionCoverage.SkippedNoData, CollectionCoverage.PartialCoverage, CollectionCoverage.SkippedPointCeiling],
            found.Select(e => e.Status));
    }

    private static string Details(params (string Name, string Value)[] values)
        => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.coverage.test", values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal)));

    private static CellSourceMap MapOf(int source, string path) => new(Map, source, "S", null, path, null, null, null, true);

    private EcrDbContext Context() => sql.CreateContext();

    private async Task<int> SourceAsync()
    {
        await using var db = Context();
        var tag = $"{Guid.NewGuid():N}"[..8];
        var dataSource = new DataSource(
            EcrCode.Create($"Evt{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "events" }),
            ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync();
        var source = new SourceEntity(dataSource.Id, $"E{tag}", RegistrySourceKind.External);
        source.Deactivate();
        db.SourceEntities.Add(source);
        await db.SaveChangesAsync();
        _sources.Add(source.Id);
        return source.Id;
    }

    /// <summary>Missed windows of 500 other mappings, half by a row and half by a tag, in the form the codec writes.</summary>
    private Task OtherTagsAsync(int source, int count) => ExecuteAsync(
        """
        INSERT itg.CollectionCoverage (SourceEntityId, CoveredFrom, CoveredTo, PeriodKey, [Status], Details)
        SELECT @source, @now, @now, @period, N'SkippedNoData',
               CASE WHEN x.n % 2 = 0
                    THEN CONCAT(N'{"k":"jobs.coverage.rowWindowStale","p":{"rowKey":"ROW-', x.n, N'","mapId":"', 1000 + x.n % 500, N'","status":"NoData"}}')
                    ELSE CONCAT(N'{"k":"jobs.coverage.noData","p":{"field":"\\\\AF\\Site\\Unit ', x.n % 500, N'|Flow","mapId":"', 1000 + x.n % 500, N'"}}')
               END
        FROM (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n
              FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS x;
        """, source, count);

    private Task StatisticsAsync() => ExecuteAsync("UPDATE STATISTICS itg.CollectionCoverage;", 0, 0);

    private async Task ExecuteAsync(string text, int source, int count)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 120;
        command.Parameters.Add("@source", SqlDbType.Int).Value = source;
        command.Parameters.Add("@count", SqlDbType.Int).Value = count;
        command.Parameters.Add("@period", SqlDbType.Int).Value = Period;
        command.Parameters.Add("@now", SqlDbType.DateTime2).Value = Now;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Processor time of the server for the session, the cheapest of five: what else runs on the machine only adds.</summary>
    private static async Task<int> CheapestAsync(SqlConnection connection, Func<Task> ask)
    {
        async Task<int> SpentAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT cpu_time FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
            return (int)(await command.ExecuteScalarAsync())!;
        }

        var cheapest = int.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            var before = await SpentAsync();
            await ask();
            cheapest = Math.Min(cheapest, await SpentAsync() - before);
        }

        return cheapest;
    }
}
