// tests/Ecr.Api.Tests/Startup/ReportDatasetMaxColumnsConfigTests.cs

using Ecr.Api.Options;
using Ecr.Application.ReportDatasets;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests.Startup;

/// <summary>integ-rds-max-columns, AC-1: межа колонок набору — типово 1024, з конфігурації <c>ReportDatasets:MaxColumns</c> (1..4000).</summary>
[Collection("SqlServer")]
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetMaxColumnsConfigTests(SqlServerFixture sql)
{
    private static IConfiguration Config(string? value)
        => new ConfigurationBuilder().AddInMemoryCollection(value is null ? [] : [new(ReportDatasetLimits.MaxColumnsKey, value)]).Build();

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("4001")]
    [InlineData("1k")]
    public void Недійсна_межа_називає_ключ_і_зупиняє_старт(string value)
    {
        var problem = Assert.Single(EcrConfigurationValidation.Validate(Config(value)));

        Assert.StartsWith(ReportDatasetLimits.MaxColumnsKey + " = «" + value + "»", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1024")]
    [InlineData("4000")]
    public void Допустима_межа_проходить(string value)
        => Assert.Empty(EcrConfigurationValidation.Validate(Config(value)));

    [Fact]
    public void Без_налаштування_межа_типова_1024()
    {
        using var app = new EcrApiFactory(sql);

        Assert.Equal(1024, app.Services.GetRequiredService<ReportDatasetLimits>().MaxColumns);
    }

    /// <summary>Прибрати читання налаштування в <c>Program.cs</c> — число з конфігурації не доходить до перевірки набору.</summary>
    [Fact]
    public void Межа_з_конфігурації_доходить_до_перевірки_набору()
    {
        using var app = new EcrApiFactory(sql);
        using var limited = app.WithWebHostBuilder(b => b.UseSetting(ReportDatasetLimits.MaxColumnsKey, "600"));
        using var scope = limited.Services.CreateScope();

        Assert.Equal(600, scope.ServiceProvider.GetRequiredService<ReportDatasetLimits>().MaxColumns);
        Assert.Equal(600, scope.ServiceProvider.GetRequiredService<ReportDatasetChecker>().Limits.MaxColumns);
    }
}
