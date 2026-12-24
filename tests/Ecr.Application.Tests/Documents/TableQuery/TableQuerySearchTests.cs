using Ecr.Application.Documents.TableQuery;
using Xunit;

namespace Ecr.Application.Tests.Documents.TableQuery;

/// <summary>Search in the set filter list: contains, any case, by the label of a lookup value, order and counts untouched.</summary>
public sealed class TableQuerySearchTests
{
    private static readonly DistinctCount[] Values = [new("11", 5), new("12", 3), new("13", 1), new(string.Empty, 9)];

    [Theory]
    [InlineData("en", "GAS", "11,13")]
    [InlineData("en", " oil ", "12")]
    [InlineData("ru", "ГАЗ", "11,13")]
    [InlineData("kz", "ӘУЕ", "12")]
    [InlineData("en", "11", "")]            // the id is not what the reader sees
    [InlineData("en", "  ", "11,12,13,")]   // blank: no search
    [InlineData("en", null, "11,12,13,")]
    public void Lookup_values_are_searched_by_label(string locale, string? search, string expected)
    {
        var labels = locale switch
        {
            "ru" => new Dictionary<string, string> { ["11"] = "Природный газ", ["12"] = "Нефть", ["13"] = "Газ факельный" },
            "kz" => new Dictionary<string, string> { ["11"] = "Газ", ["12"] = "Таза әуе", ["13"] = "Мұнай" },
            _ => new Dictionary<string, string> { ["11"] = "Natural gas", ["12"] = "Crude oil", ["13"] = "Gas to flare" },
        };

        var found = TableQueryEngine.Search(Values, search, locale, v => labels.GetValueOrDefault(v, v));

        Assert.Equal(expected, string.Join(',', found.Select(v => v.Value)));
    }

    [Fact]
    public void Without_labels_the_value_itself_is_searched_and_counts_stay()
        => Assert.Equal([new DistinctCount("12", 3)], TableQueryEngine.Search(Values, "2", "en"));
}
