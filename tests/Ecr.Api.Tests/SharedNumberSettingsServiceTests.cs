using Ecr.Api.Startup;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F433: the Api stores the settings that change numbers, and a value another server had stored does not go unseen.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F433")]
public sealed class SharedNumberSettingsServiceTests(SqlServerFixture sql)
{
    private const string Key = "Calculations:MaxRowEvaluationSteps";

    [Fact]
    public async Task The_server_that_starts_last_counts_and_names_the_key_and_the_other_server()
    {
        await SharedNumberSettings.StoreAsync(
            sql.ConnectionString, new StoredNumberSettings("other-server", new Dictionary<string, string> { [Key] = "20001" }), CancellationToken.None);

        var first = await StartAsync("20002");
        var line = Assert.Single(first.Records);
        Assert.Contains(Key, line.Message, StringComparison.Ordinal);
        Assert.Contains("other-server", line.Message, StringComparison.Ordinal);
        Assert.Equal("20002", (await SharedNumberSettings.ReadAsync(sql.ConnectionString, CancellationToken.None))!.Values[Key]);

        Assert.Empty((await StartAsync("20002")).Records);

        // The same server, changed by its administrator.
        var changed = Assert.Single((await StartAsync("20003")).Records);
        Assert.DoesNotContain("other-server", changed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_application_starts_without_the_database()
    {
        var log = await StartAsync("20002", "Server=127.0.0.1,1;Database=none;User ID=none;Connect Timeout=1;ConnectRetryCount=0;TrustServerCertificate=True");

        Assert.Single(log.Records);
    }

    private async Task<RecordingLogger<SharedNumberSettingsService>> StartAsync(string value, string? connection = null)
    {
        var log = new RecordingLogger<SharedNumberSettingsService>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = connection ?? sql.ConnectionString, [Key] = value })
            .Build();
        await new SharedNumberSettingsService(configuration, log).StartAsync(CancellationToken.None);
        return log;
    }
}
