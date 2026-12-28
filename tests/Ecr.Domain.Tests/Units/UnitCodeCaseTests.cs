using System.Text.Json;
using Ecr.Domain.Services;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Units;

/// <summary>F313, M8: the case of a prefix makes another unit. The same pairs are read by the tests of the client.</summary>
public sealed class UnitCodeCaseTests
{
    [Theory]
    [InlineData("another", true)]
    [InlineData("same", false)]
    public void The_case_of_a_prefix_makes_another_unit(string list, bool differs)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(TestFixtures.Path("unit-code-case.json")));
        var pairs = fixture.RootElement.GetProperty(list).EnumerateArray().Select(p => (Written: p[0].GetString()!, Listed: p[1].GetString()!)).ToList();

        Assert.NotEmpty(pairs);
        Assert.All(pairs, p => Assert.Equal(differs, UnitCodeCase.DiffersInPrefix(p.Written, p.Listed)));
    }
}
