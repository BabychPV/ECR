using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>R4: approved sheets without stored bindings are seen on the health page, with the number and what to run.</summary>
/// <remarks>Mutations: always healthy; no registration of <see cref="IApprovedContentStore"/> - red.</remarks>
[Collection("SqlServer")]
public sealed class ApprovedContentHealthTests(SqlServerFixture sql)
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(0, HealthStatus.Healthy, "keeps the result bindings")]
    [InlineData(7, HealthStatus.Degraded, "without stored result bindings: 7. ")]
    public async Task The_card_is_yellow_while_a_sheet_has_none(int missing, HealthStatus status, string text)
    {
        var content = Substitute.For<IApprovedContentStore>();
        content.CountMissingAsync(Arg.Any<CancellationToken>()).Returns(missing);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var check = new ApprovedContentHealthCheck(content, memory, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>());

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
        await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(status, result.Status);
        Assert.Contains(text, result.Description, StringComparison.Ordinal);
        if (missing > 0)
        {
            Assert.Contains("Freeze-ApprovedBindings.sql", result.Description, StringComparison.Ordinal);
        }

        // The page is open to anonymous callers: a second look does not count again.
        await content.Received(1).CountMissingAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>The handler takes the store as an optional parameter: without a registration approvals would store nothing, silently.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public void The_product_registers_the_store()
    {
        using var app = new EcrApiFactory(sql);
        using var scope = app.Services.CreateScope();

        Assert.IsType<ApprovedContentStore>(scope.ServiceProvider.GetRequiredService<IApprovedContentStore>());
    }
}
