// tests/Ecr.Infrastructure.Tests/Jobs/MonthReadKindTests.cs
using System.Reflection;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// perf-chain-only-months-that-read-changes: a new kind of read must not be forgotten when deciding which later months follow a change.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "perf-chain-only-months-that-read-changes")]
public sealed class MonthReadKindTests
{
    /// <summary>Every kind the extractor writes to <c>cfg.FormulaDependency</c> is classified; one that is not would recalculate too much, but silently.</summary>
    [Fact]
    public void Every_kind_of_dependency_the_extractor_writes_is_classified()
    {
        var kinds = typeof(DependencyExtractor)
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(byte) && f.Name.StartsWith("Kind", StringComparison.Ordinal))
            .ToDictionary(f => f.Name, f => (byte)f.GetRawConstantValue()!);

        Assert.True(kinds.Count >= 6, "the kinds are no longer constants of DependencyExtractor: point this test at their new place");
        Assert.Empty(kinds.Where(k => RecalculationJob.MonthReadOf(k.Value) == RecalculationJob.MonthRead.Unknown).Select(k => k.Key));
    }

    [Fact]
    public void A_kind_nobody_knows_reads_every_month()
    {
        const byte nobody = 200;
        Assert.Equal(RecalculationJob.MonthRead.Unknown, RecalculationJob.MonthReadOf(nobody));
        Assert.True(RecalculationJob.ReadsMonth(new RecalculationJob.ColumnRead(nobody, null, 7), 202601, 202603));
    }

    /// <summary>Which month a dependency takes its number from; owner and reader are months of 2026.</summary>
    [Theory]
    [InlineData(DependencyExtractor.KindCell, null, 1, 1, 3, true)] // the column of January
    [InlineData(DependencyExtractor.KindCell, null, 2, 1, 3, false)] // the column of February
    [InlineData(DependencyExtractor.KindCell, null, null, 1, 3, true)] // no month named: may be any
    [InlineData(DependencyExtractor.KindCrossPeriod, -1, null, 2, 3, true)]
    [InlineData(DependencyExtractor.KindCrossPeriod, -1, null, 1, 3, false)]
    [InlineData(DependencyExtractor.KindCell, -2, null, 1, 3, true)]
    [InlineData(DependencyExtractor.KindCrossPeriodAbsolute, 1, null, 1, 3, true)]
    [InlineData(DependencyExtractor.KindCrossPeriodAbsolute, 2, null, 1, 3, false)]
    [InlineData(DependencyExtractor.KindHeader, null, null, 1, 3, false)]
    [InlineData(DependencyExtractor.KindRegistry, null, null, 1, 3, false)]
    [InlineData(DependencyExtractor.KindSourceDocument, null, null, 1, 3, false)]
    public void The_month_a_dependency_reads(byte kind, int? offset, int? column, int owner, int reader, bool reads)
        => Assert.Equal(reads, RecalculationJob.ReadsMonth(
            new RecalculationJob.ColumnRead(kind, (short?)offset, (byte?)column), 202600 + owner, 202600 + reader));

    [Fact]
    public void The_setting_watches_by_default_and_refuses_a_misspelt_value()
    {
        static IConfiguration With(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [RecalculationJob.LaterMonthsKey] = value }).Build();

        var before = RecalculationJob.ConfiguredLaterMonths;
        try
        {
            RecalculationJob.ConfigureLaterMonths(With("skip"));
            Assert.Equal(RecalculationJob.UnreadChanges.Skip, RecalculationJob.ConfiguredLaterMonths);
            RecalculationJob.ConfigureLaterMonths(With(null));
            Assert.Equal(RecalculationJob.UnreadChanges.Watch, RecalculationJob.ConfiguredLaterMonths);
            Assert.Throws<ArgumentException>(() => RecalculationJob.ConfigureLaterMonths(With("Skipp")));
        }
        finally
        {
            RecalculationJob.ConfigureLaterMonths(With(before.ToString()));
        }
    }
}
