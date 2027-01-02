using System.Text.Json;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Ecr.Worker.Child;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Worker.Tests;

/// <summary>F433: a setting that changes numbers cannot differ between the Api and the worker without anybody seeing it.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F433")]
public sealed class SharedNumberSettingsTests(SqlServerFixture sql)
{
    public static TheoryData<string, string, string> EveryKey => new()
    {
        { "Collection:MonthColumnRouting", "true", "false" },
        { "Calculations:MaxInputCellsPerBinding", "300000", "5" },
        { "Calculations:MaxRowEvaluationSteps", "20000000", "20001" },
        { "Jobs:Recalculation:LaterMonthsWithoutReadChanges", "Watch", "Off" },
        { "Jobs:Recalculation:CellChangeSkewSeconds", "3600", "61" },
    };

    [Theory]
    [MemberData(nameof(EveryKey))]
    public async Task The_worker_takes_the_value_of_the_Api_and_names_the_key(string key, string ofApi, string ofWorker)
    {
        await StoreAsync(key, ofApi);
        var worker = Configuration(key, ofWorker);

        var warnings = await ChildNumberSettings.FollowAsync(worker, CancellationToken.None);

        Assert.Equal(ofApi, worker[key]);
        Assert.Contains(key, Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EveryKey))]
    public async Task A_process_ends_before_a_job_only_when_the_stored_value_has_changed(string key, string first, string second)
    {
        await StoreAsync(key, first);
        var worker = Configuration(key, first);
        var lifetime = new Lifetime();
        await using var services = Services(lifetime);
        var mustEnd = ChildNumberSettings.EndWhenChanged(worker);

        Assert.False(await mustEnd(services, CancellationToken.None));
        Assert.False(lifetime.Stopped);

        var before = await StoreAsync(key, second);

        Assert.Equal(first, before!.Values[key]);
        Assert.True(await mustEnd(services, CancellationToken.None));
        Assert.True(lifetime.Stopped);

        // The next process takes the new value and does not end again.
        Assert.Single(await ChildNumberSettings.FollowAsync(worker, CancellationToken.None));
        Assert.False(await ChildNumberSettings.EndWhenChanged(worker)(services, CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_database_the_worker_keeps_its_values_and_works()
    {
        var worker = Configuration(SharedNumberSettings.Keys[0], "true");
        await using var services = Services(new Lifetime());
        worker["ConnectionStrings:Ecr"] = "Server=127.0.0.1,1;Database=none;User ID=none;Connect Timeout=1;ConnectRetryCount=0;TrustServerCertificate=True";

        Assert.Single(await ChildNumberSettings.FollowAsync(worker, CancellationToken.None));
        Assert.Equal("true", worker[SharedNumberSettings.Keys[0]]);
        Assert.False(await ChildNumberSettings.EndWhenChanged(worker)(services, CancellationToken.None));
    }

    private static ServiceProvider Services(IHostApplicationLifetime lifetime) => new ServiceCollection().AddSingleton(lifetime).BuildServiceProvider();

    private Task<StoredNumberSettings?> StoreAsync(string key, string value)
        => SharedNumberSettings.StoreAsync(
            sql.ConnectionString, new StoredNumberSettings("api-1", new Dictionary<string, string> { [key] = value }), CancellationToken.None);

    private ConfigurationManager Configuration(string key, string value)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString, [key] = value });
        return configuration;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stopped = true;
    }
}

/// <summary>F433: a new key of the shared sections says whether it changes a number or only the time.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Category", "LaneGuard")]
[Trait("Finding", "F433")]
public sealed class SharedNumberSettingsGuardTests
{
    /// <summary>
    /// Keys that change the time, the memory or the load only. Those of <c>Collection</c> belong to the collection of sources, which runs in one
    /// process, the Api: the worker reads them nowhere.
    /// </summary>
    private static readonly string[] TimeOnly =
    [
        "Calculations:ApprovedBindingsInMemory",
        "Calculations:FullYearWarnSeconds",
        "Calculations:MaxParallelism",
        "Calculations:SupersededPurge:BatchSize",
        "Calculations:SupersededPurge:CheckpointEveryBatches",
        "Calculations:SupersededPurge:DeleteEnabled",
        "Calculations:SupersededPurge:Enabled",
        "Calculations:SupersededPurge:IncludeTrace",
        "Calculations:SupersededPurge:LogPauseSeconds",
        "Calculations:SupersededPurge:LogPauseThresholdPercent",
        "Calculations:SupersededPurge:MaxBatchesPerRun",
        "Calculations:SupersededPurge:MaxLogPauses",
        "Calculations:SupersededPurge:NightWindow",
        "Calculations:SupersededPurge:PauseMilliseconds",
        "Calculations:SupersededPurge:RebuildAfter",
        "Collection:ChunkDays",
        "Collection:DeleteMissingOnSecondary",
        "Collection:DeleteMissingPoints",
        "Jobs:Recalculation:MaxDeferralMinutes",
        "Jobs:Recalculation:MethodologyCacheMaxBytes",
        "Jobs:Recalculation:OwnerPrefetchMaxCells",
        "Jobs:Recalculation:QueryMaxDop",
        "Jobs:Recalculation:SourceStateCacheCompactionPercent",
        "Jobs:Recalculation:SourceStateCacheLimit",
        "Jobs:Recalculation:StepBudgetMs",
        "Jobs:Recalculation:YieldToQueuedAfterMs",
        "Jobs:Recalculation:YieldToStartedAfterMs",
        "Jobs:Recalculation:YieldToSystemAfterMs",
        "Recalculation:PendingFormulaMaxCells",
    ];

    [Fact]
    public void Every_shared_key_is_known_as_changing_numbers_or_time_only()
    {
        var unknown = WorkerSharedDefaults.Read().Keys
            .Where(key => !key.Split(':').Any(part => part.StartsWith('_')))
            .Except(SharedNumberSettings.Keys, StringComparer.OrdinalIgnoreCase)
            .Except(TimeOnly, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(unknown.Count == 0, "Add to SharedNumberSettings.Keys or to TimeOnly: " + JsonSerializer.Serialize(unknown));
    }
}
