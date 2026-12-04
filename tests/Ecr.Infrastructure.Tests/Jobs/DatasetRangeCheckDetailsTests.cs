// tests/Ecr.Infrastructure.Tests/Jobs/DatasetRangeCheckDetailsTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed class DatasetRangeCheckDetailsTests
{
    private static readonly DateTime At = new(2026, 12, 4, 1, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void Підсумок_переживає_журнал_і_обрізається_стелею()
    {
        var many = Enumerable.Range(0, DatasetRangeCheckDetails.MaxRowsPerDataset + 5)
            .Select(i => new DatasetOutOfRangeRows(1, "v_T", 202601 + i, 2))
            .ToList();
        var json = new DatasetRangeCheckDetails(
            [DatasetRangeCheckDetails.DatasetEntry.From(7, many), DatasetRangeCheckDetails.DatasetEntry.From(8, [])],
            [9]).ToJson();

        var cut = DatasetRangeCheckDetails.ForDataset(json, At, 7);
        Assert.True(cut.Truncated);
        Assert.Equal(DatasetRangeCheckDetails.MaxRowsPerDataset, cut.Rows.Count);
        Assert.Equal(DateTimeKind.Utc, cut.CheckedAt!.Value.Kind);

        var clean = DatasetRangeCheckDetails.ForDataset(json, At, 8);
        Assert.NotNull(clean.CheckedAt);
        Assert.Empty(clean.Rows);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{не json")]
    [InlineData("{\"datasets\":null}")]
    public void Порожній_чи_зіпсований_журнал_означає_ще_не_перевірявся(string? json)
        => Assert.Null(DatasetRangeCheckDetails.ForDataset(json, At, 7).CheckedAt);

    [Fact]
    public void Набір_якого_не_було_в_прогоні_ще_не_перевірявся()
    {
        var json = new DatasetRangeCheckDetails([DatasetRangeCheckDetails.DatasetEntry.From(8, [])], [9]).ToJson();

        Assert.Null(DatasetRangeCheckDetails.ForDataset(json, At, 9).CheckedAt);
        Assert.Null(DatasetRangeCheckDetails.ForDataset(json, null, 8).CheckedAt);
    }
}
