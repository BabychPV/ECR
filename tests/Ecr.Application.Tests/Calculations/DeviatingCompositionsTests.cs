// tests/Ecr.Application.Tests/Calculations/DeviatingCompositionsTests.cs
using Ecr.Application.Calculations;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>Which wrong compositions a calculation has read; the codes of the registries are data, so the test takes its own.</summary>
public sealed class DeviatingCompositionsTests
{
    private const string Cases = "TEST_CASE";
    private const string Rows = "TEST_SHARE";
    private const long Right = 1;
    private const long Low = 2;
    private const long Empty = 3;
    private const long Unused = 4;
    private const long Component = 50;
    private const long RightRow = 101;
    private const long LowRow = 201;

    private readonly List<(long Case, decimal Sum)> _noted = [];

    [Fact]
    public void Only_a_wrong_composition_that_was_read_is_noted()
    {
        var watched = Watch(0.5m);

        Assert.Equal([RightRow], watched.FindReferencing(Rows, "CASE", Right));
        watched.GetField(RightRow, "MOL_PCT");
        watched.FindReferencing(Rows, "CASE", Low);
        watched.FindReferencing(Rows, "CASE", Empty);

        Assert.Equal([(Low, 95m), (Empty, 0m)], _noted);
    }

    [Fact]
    public void Composition_found_by_its_component_or_by_a_scan_is_noted_when_its_share_is_read()
    {
        var watched = Watch(0.5m);

        foreach (var row in watched.FindReferencing(Rows, "COMPONENT", Component)!)
        {
            if (row == LowRow)
            {
                Assert.Empty(_noted); // Found, its share not read yet.
                Assert.Equal(95m, watched.GetField(row, "MOL_PCT").AsNumber());
            }
        }

        Assert.Equal([(Low, 95m)], _noted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lookup_by_case_and_component_notes_the_case_in_either_order(bool caseFirst)
    {
        var watched = Watch(0.5m);

        _ = caseFirst
            ? watched.FindReferencingBoth(Rows, "CASE", Low, "COMPONENT", Component)
            : watched.FindReferencingBoth(Rows, "COMPONENT", Component, "CASE", Low);

        Assert.Equal([(Low, 95m)], _noted);
    }

    [Fact]
    public void Without_a_tolerance_only_an_empty_composition_is_noted()
    {
        var watched = Watch(null);

        watched.FindReferencing(Rows, "CASE", Low);
        watched.FindReferencing(Rows, "CASE", Empty);

        Assert.Equal([(Empty, 0m)], _noted);
    }

    [Fact]
    public void Nothing_is_watched_when_every_composition_is_right_or_there_is_none()
    {
        Assert.Null(DeviatingCompositions.Of(Registries(onlyRight: true), Cases, Rows, 0.5m));
        Assert.Null(DeviatingCompositions.Of(new InMemoryRegistrySnapshot(), Cases, Rows, 0.5m));
    }

    private IRegistrySnapshot Watch(decimal? tolerance)
    {
        var registries = Registries();
        var found = DeviatingCompositions.Of(registries, Cases, Rows, tolerance);

        Assert.NotNull(found);
        return found.Watch(registries, (id, sum) => _noted.Add((id, sum)));
    }

    private static InMemoryRegistrySnapshot Registries(bool onlyRight = false)
    {
        var registries = new InMemoryRegistrySnapshot()
            .AddRegistry(Cases, ["CASE_NAME"])
            .AddRegistry(Rows, ["CASE", "COMPONENT", "MOL_PCT"], ["CASE", "COMPONENT"], ["CASE", "COMPONENT"])
            .AddEntry(Cases, Right, "C1");
        Share(RightRow, Right, 100m);
        if (!onlyRight)
        {
            registries.AddEntry(Cases, Low, "C2").AddEntry(Cases, Empty, "C3").AddEntry(Cases, Unused, "C4");
            Share(LowRow, Low, 95m);
            Share(401, Unused, 60m);
        }

        return registries;

        void Share(long id, long ofCase, decimal share)
            => registries.AddEntry(Rows, id, "R" + id, new Dictionary<string, ExpressionValue>
            {
                ["CASE"] = ExpressionValue.Number(ofCase),
                ["COMPONENT"] = ExpressionValue.Number(Component),
                ["MOL_PCT"] = ExpressionValue.Number(share),
            });
    }
}
