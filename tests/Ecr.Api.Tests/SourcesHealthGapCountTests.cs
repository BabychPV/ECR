using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>D5: прогалини health-картки джерел рахуються унікальними сутностями, без подвоєння.</summary>
public sealed class SourcesHealthGapCountTests
{
    private static readonly HealthCheckContext Context = new()
    {
        Registration = new HealthCheckRegistration("test", Substitute.For<IHealthCheck>(), null, null),
    };

    private static SourceEntityStatus Entity(int id, DateTime? oldestGap)
        => new(
            Id: id, Code: $"e{id}", DisplayName: $"e{id}", EntityPath: $"e{id}",
            Transport: "PiSqlClient", IsActive: true,
            LastRun: null, OldestGap: oldestGap,
            DataSourceId: 7, DataSourceCode: "PI",
            OnMissingInSource: RegistryMissingPolicy.MarkOrphaned,
            ValidFromAttribute: null, ValidToAttribute: null, ValidToInclusive: false);

    private static async Task<HealthCheckResult> RunAsync(params SourceEntityStatus[] entities)
    {
        var catalog = new FakeUiStringCatalog().Add("en", "health.sources.gapsCount", "GAP={count}");
        var user = Substitute.For<ICurrentUser>();
        user.Language.Returns("en");
        var store = Substitute.For<ICollectionStore>();
        store.ListSourceEntitiesAsync(Arg.Any<CancellationToken>()).Returns(entities);

        return await new SourcesHealthCheck(store, catalog, user)
            .CheckHealthAsync(Context, CancellationToken.None);
    }

    [Fact]
    public async Task Дві_активні_сутності_без_жодного_запуску_дають_2()
    {
        var result = await RunAsync(Entity(1, null), Entity(2, null));

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("GAP=2", result.Description);
        Assert.Equal(2, result.Data["sourcesWithGaps"]);
    }

    [Fact]
    public async Task Сутність_із_прогалиною_що_ще_не_запускалась_рахується_один_раз()
    {
        var result = await RunAsync(Entity(1, DateTime.UtcNow.AddDays(-3)), Entity(2, null));

        Assert.Equal("GAP=2", result.Description);
        Assert.Equal(2, result.Data["sourcesWithGaps"]);
    }

    [Fact]
    [Trait("Finding", "F359")]
    public async Task What_its_own_synchronisation_read_is_not_counted_as_never_read()
    {
        var result = await RunAsync(Entity(1, null) with { ReadElsewhereAt = DateTime.UtcNow.AddHours(-1) }, Entity(2, null));

        Assert.Equal("GAP=1", result.Description);
        var named = System.Text.Json.JsonSerializer.SerializeToElement(result.Data["problemSources"]);
        Assert.Equal(1, named.GetProperty("Total").GetInt32());
        Assert.Equal(2, Assert.Single(named.GetProperty("Items").EnumerateArray()).GetProperty("Id").GetInt32());
    }

    [Fact]
    [Trait("Finding", "F369")]
    public async Task A_failed_try_of_its_own_synchronisation_counts_as_a_failed_read()
    {
        var result = await RunAsync(
            Entity(1, null) with { ReadElsewhereAt = DateTime.UtcNow.AddHours(-1), ReadElsewhereFailed = true },
            Entity(2, null) with { ReadElsewhereAt = DateTime.UtcNow.AddHours(-1) });

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal((1, 0), (result.Data["failedSources"], result.Data["sourcesWithGaps"]));
        var named = System.Text.Json.JsonSerializer.SerializeToElement(result.Data["problemSources"]);
        var one = Assert.Single(named.GetProperty("Items").EnumerateArray());
        Assert.Equal((1, "Failed"), (one.GetProperty("Id").GetInt32(), one.GetProperty("Reason").GetString()));
    }
}
