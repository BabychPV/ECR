// tests/Ecr.Infrastructure.Tests/Jobs/CellChangeSkewSettingTests.cs
using System.Text.Json;
using Ecr.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// S1 review (MED): the clock skew bound of the "written after the previous run" check comes from
/// <c>Jobs:Recalculation:CellChangeSkewSeconds</c>; the code fallback equals the shipped appsettings value.
/// </summary>
/// <remarks>MUTATION: change <see cref="RecalculationJob.DefaultCellChangeSkewSeconds"/> — the first test is red.</remarks>
public sealed class CellChangeSkewSettingTests
{
    [Fact]
    public void Запас_годинника_у_коді_дорівнює_appsettings()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(AppSettingsPath()));
        var shipped = json.RootElement.GetProperty("Jobs").GetProperty("Recalculation").GetProperty("CellChangeSkewSeconds").GetInt32();

        Assert.Equal(RecalculationJob.DefaultCellChangeSkewSeconds, shipped);
    }

    /// <summary>One source of truth: the default is the project's D-562 allowance, the same as the planner's margins.</summary>
    [Fact]
    public void Запас_годинника_дорівнює_запасу_D562()
    {
        Assert.Equal(RecalculationJob.DefaultCellChangeSkewSeconds, RecalculationJob.NightlyInputsSkew.TotalSeconds);
        Assert.Equal(RecalculationJob.DefaultCellChangeSkewSeconds, NightlyInputChangeQuery.SubmitRecalculationMargin.TotalSeconds);
    }

    [Fact]
    public void Запас_нижче_мінімуму_відхиляється()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [RecalculationJob.CellChangeSkewSecondsKey] =
                    (RecalculationJob.MinCellChangeSkewSeconds - 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            })
            .Build();

        Assert.Throws<ArgumentOutOfRangeException>(() => RecalculationJob.ConfigureCellChangeSkew(config));
    }

    private static string AppSettingsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Ecr.Api", "appsettings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("src/Ecr.Api/appsettings.json not found above the test output folder.");
    }
}
