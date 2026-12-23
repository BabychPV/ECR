// tests/Ecr.Api.Tests/MonthColumnCodeConfigurationTests.cs
using Ecr.Api.Options;
using Ecr.Application.Calculations;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>ms-bindings-month-metadata: a broken naming of month columns stops the start instead of losing results without a word.</summary>
public sealed class MonthColumnCodeConfigurationTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(null, false)]
    [InlineData("{code}_{month}", false)]
    [InlineData("{code}", true)]
    [InlineData("{code}{month}", true)]
    public void The_pattern_is_checked_at_the_start(string? pattern, bool refused)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [MonthColumnCodes.Key] = pattern })
            .Build();

        var problems = EcrConfigurationValidation.Validate(configuration);

        Assert.Equal(MonthColumnCodes.Key, EcrConfigurationValidation.MonthColumnCodeKey);
        Assert.Equal(refused ? 1 : 0, problems.Count(p => p.Contains(MonthColumnCodes.Key, StringComparison.Ordinal)));
    }
}
