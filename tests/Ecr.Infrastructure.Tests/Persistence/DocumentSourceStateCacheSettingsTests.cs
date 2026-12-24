// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStateCacheSettingsTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The "no hardcode" rule (#1353): the limit and eviction share of the source-state fingerprint cache come from <c>appsettings.json</c>
/// (<c>Jobs:Recalculation:SourceStateCacheLimit</c>, <c>Jobs:Recalculation:SourceStateCacheCompactionPercent</c>), and application
/// start (<c>AddEcrInfrastructure</c>) applies exactly those. That the limit really acts on the cache - an integration test in
/// <see cref="DocumentSourceStatesQueryCountTests"/>.
/// </summary>
/// <remarks>
/// Mutations: remove the <c>ConfigureStateCache</c> call in <c>DependencyInjection</c> - red
/// <see cref="Старт_застосунку_застосовує_налаштування_кешу"/>; read a key with a different name - red
/// <see cref="Значення_appsettings_доходять_і_дорівнюють_запасним"/>.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Collection("Settings of the process")]
public sealed class DocumentSourceStateCacheSettingsTests
{
    private const string FakeConnection = "Server=(local);Database=EcrUnused;Integrated Security=true";

    [Fact]
    public void Значення_appsettings_доходять_і_дорівнюють_запасним()
    {
        var configuration = AppSettings();

        Assert.NotNull(configuration[DocumentSourceIssues.StateCacheLimitKey]);
        Assert.NotNull(configuration[DocumentSourceIssues.StateCacheCompactionPercentKey]);
        Assert.Equal(
            new DocumentSourceIssues.StateCacheSettings(
                DocumentSourceIssues.StateCacheLimitFallback, DocumentSourceIssues.StateCacheCompactionPercentFallback),
            DocumentSourceIssues.ReadStateCacheSettings(configuration));
    }

    [Theory]
    [InlineData("100", "50", 100, 50)]
    [InlineData("0", "0", DocumentSourceIssues.StateCacheLimitFallback, DocumentSourceIssues.StateCacheCompactionPercentFallback)]
    [InlineData("x", "101", DocumentSourceIssues.StateCacheLimitFallback, DocumentSourceIssues.StateCacheCompactionPercentFallback)]
    public void Накладка_перекриває_файл_а_недійсне_дає_запасне(string limit, string percent, int expectedLimit, int expectedPercent)
    {
        var configuration = AppSettings(
            (DocumentSourceIssues.StateCacheLimitKey, limit), (DocumentSourceIssues.StateCacheCompactionPercentKey, percent));

        Assert.Equal(
            new DocumentSourceIssues.StateCacheSettings(expectedLimit, expectedPercent),
            DocumentSourceIssues.ReadStateCacheSettings(configuration));
    }

    [Fact]
    public void Старт_застосунку_застосовує_налаштування_кешу()
    {
        var before = DocumentSourceIssues.CurrentStateCacheSettings;
        try
        {
            using var provider = new ServiceCollection()
                .AddEcrInfrastructure(AppSettings(
                    (DocumentSourceIssues.StateCacheLimitKey, "17"),
                    (DocumentSourceIssues.StateCacheCompactionPercentKey, "40"),
                    ("ConnectionStrings:Ecr", FakeConnection)))
                .BuildServiceProvider();

            Assert.Equal(new DocumentSourceIssues.StateCacheSettings(17, 40), DocumentSourceIssues.CurrentStateCacheSettings);
        }
        finally
        {
            DocumentSourceIssues.ConfigureStateCache(before);
        }
    }

    /// <summary>The <c>Jobs:Recalculation</c> section of the REAL <c>src/Ecr.Api/appsettings.json</c> plus overlays.</summary>
    private static IConfiguration AppSettings(params (string Key, string Value)[] overrides)
    {
        using var json = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Ecr.Api", "appsettings.json")),
            new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var file = json.RootElement.GetProperty("Jobs").GetProperty("Recalculation").EnumerateObject()
            .Select(p => new KeyValuePair<string, string?>("Jobs:Recalculation:" + p.Name, p.Value.ToString()))
            .ToList();
        return new ConfigurationBuilder()
            .AddInMemoryCollection(file)
            .AddInMemoryCollection(overrides.Select(o => new KeyValuePair<string, string?>(o.Key, o.Value)))
            .Build();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Repository root not found (the directory containing src/).");
    }
}

/// <summary>
/// Tests of a setting the whole process shares: any other test that registers the infrastructure sets it too, so nothing runs beside them.
/// </summary>
[CollectionDefinition("Settings of the process", DisableParallelization = true)]
public sealed class ProcessSettingsCollection;
