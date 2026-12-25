// tests/Ecr.Application.Tests/Documents/RuleArgumentsTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// perf-year-issues: the arguments of the category rules of many versions and months, read together, are those of the reads of one
/// version, in the same order; the store is asked once.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "perf-year-issues")]
public sealed class RuleArgumentsTests
{
    private static readonly DateOnly[] Months = [new(2026, 1, 31), new(2026, 2, 28), new(2026, 3, 31)];

    /// <summary>The own formula <c>Shared</c> hides the library one; <c>Lib</c> comes from the library; the names repeat in another case.</summary>
    private static readonly (string Code, string Expression)[] Own =
        [("Category", "@Power + !Shared + !Lib"), ("Shared", "@Fuel"), ("Unused", "@Hidden + @POWER")];

    private static readonly (string Code, string Expression)[] Library = [("Shared", "@Wrong"), ("Lib", "@FromLibrary + @power")];

    [Theory]
    [InlineData(false, new[] { "Status", "Power", "FromLibrary", "Fuel" })]
    [InlineData(true, new[] { "Hidden", "POWER", "Fuel", "FromLibrary" })]
    public async Task Read_together_they_are_those_of_one_version(bool allFormulas, string[] expected)
    {
        var plain = new RuleArguments(OneByOne(), new RealFormulaEngine());
        var store = Together();
        var shared = new RuleArguments(store, new RealFormulaEngine());
        foreach (var month in Months)
        {
            shared.Want(1, month, allFormulas);
            shared.Want(2, month, allFormulas);
        }

        foreach (var month in Months)
        {
            foreach (var version in new[] { 1, 2 })
            {
                var before = await plain.OfAsync(version, month, allFormulas, CancellationToken.None);
                var after = await shared.OfAsync(version, month, allFormulas, CancellationToken.None);
                Assert.Equal(before.ToList(), after.ToList());
            }
        }

        var arguments = await shared.OfAsync(1, Months[0], allFormulas, CancellationToken.None);
        Assert.Equal(expected.Order(StringComparer.OrdinalIgnoreCase), arguments.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        await ((IMethodologyRuleTexts)store).Received(1).GetRuleTextsAsync(
            Arg.Any<IReadOnlyCollection<(int VersionId, DateOnly OnDate)>>(), !allFormulas, Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetFormulasAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Version 1 has a rule and a library, version 2 has formulas only.</summary>
    private static IMethodologyStore OneByOne()
    {
        var store = Substitute.For<IMethodologyStore>();
        store.GetCategoryRuleAsync(1, Arg.Any<CancellationToken>()).Returns("@Status + !Category");
        store.GetCategoryRuleAsync(2, Arg.Any<CancellationToken>()).Returns((string?)null);
        store.GetFormulasAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns(call => (IReadOnlyList<MethodologyFormula>)Formulas(call.ArgAt<int>(0), Own));
        store.GetLibraryContentsAsync(1, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
             .Returns([new MethodologyLibraryContent(new MethodologyLibrary(7, "LIB", 70, []), NumericMode.Strict, default, Formulas(70, Library), [])]);
        store.GetLibraryContentsAsync(2, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<MethodologyLibraryContent>());
        return store;
    }

    private static IMethodologyStore Together()
    {
        var store = Substitute.For<IMethodologyStore, IMethodologyRuleTexts>();
        ((IMethodologyRuleTexts)store)
            .GetRuleTextsAsync(Arg.Any<IReadOnlyCollection<(int VersionId, DateOnly OnDate)>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var categoryRules = call.ArgAt<bool>(1);
                return (IReadOnlyDictionary<(int VersionId, DateOnly OnDate), MethodologyRuleTexts>)call
                    .ArgAt<IReadOnlyCollection<(int VersionId, DateOnly OnDate)>>(0)
                    .ToDictionary(
                        pair => pair,
                        pair => pair.VersionId == 2 && categoryRules
                            ? new MethodologyRuleTexts(null, [], [])
                            : new MethodologyRuleTexts(
                                categoryRules ? "@Status + !Category" : null, Texts(Own), pair.VersionId == 1 ? Texts(Library) : []));
            });
        return store;
    }

    private static List<MethodologyFormulaText> Texts((string Code, string Expression)[] formulas)
        => [.. formulas.Select(f => new MethodologyFormulaText(f.Code, f.Expression))];

    private static List<MethodologyFormula> Formulas(int versionId, (string Code, string Expression)[] formulas)
        => [.. formulas.Select(f => new MethodologyFormula(versionId, EcrCode.Create(f.Code), f.Expression))];
}
