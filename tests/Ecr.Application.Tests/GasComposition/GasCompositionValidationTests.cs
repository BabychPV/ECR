// tests/Ecr.Application.Tests/GasComposition/GasCompositionValidationTests.cs
using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Xunit;

namespace Ecr.Application.Tests.GasComposition;

/// <summary>
/// Checks of the values of a version (D-NEW): ranges, duplicates, unknown components; a zero means there is no row. The sum refuses nothing.
/// </summary>
/// <remarks>
/// Mutations: refuse when the sum is not 100 - <c>A_sum_off_100_is_not_refused</c> is red; without the check of duplicates -
/// <c>Дубль_компонента_відмова</c> is red.
/// </remarks>
public sealed class GasCompositionValidationTests
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase) { "Methane", "Ethane", "H2S", "CO2" };

    [Fact]
    [Trait("Requirement", "D-476")]
    public void Σ_рівно_100_приймається_а_нулі_відкидаються()
    {
        var result = GasCompositionValidation.Validate(Values(("Methane", 97m), ("ethane", 3m), ("H2S", 0m)), Known);

        Assert.Equal(100m, result.Sum);
        Assert.False(result.NoComposition);
        Assert.Equal(2, result.Components.Count);
        Assert.Equal(3m, result.Components["Ethane"]); // регістр — як у довідника
    }

    /// <summary>A sum that is not 100 % and a version without components are findings: nothing is refused here.</summary>
    [Theory]
    [Trait("Requirement", "D-476")]
    [InlineData(90.0)]
    [InlineData(99.4)]
    [InlineData(0.0)]
    public void A_sum_off_100_is_not_refused(double methane)
    {
        var result = GasCompositionValidation.Validate(Values(("Methane", (decimal)methane)), Known);

        Assert.Equal((decimal)methane, result.Sum);
        Assert.Equal(methane == 0, result.NoComposition);
    }

    [Fact]
    [Trait("Requirement", "D-476")]
    public void Дубль_компонента_відмова()
    {
        var ex = Assert.Throws<BusinessRuleException>(() =>
            GasCompositionValidation.Validate(Values(("Methane", 50m), ("METHANE", 50m)), Known));
        Assert.Equal(GasCompositionValidation.ComponentDuplicateKey, ex.Details!["messageKey"]);
    }

    [Theory]
    [Trait("Requirement", "D-476")]
    [InlineData(-0.1)]
    [InlineData(100.1)]
    public void Мол_відсоток_поза_0_100_відмова(double value)
    {
        var ex = Assert.Throws<BusinessRuleException>(() =>
            GasCompositionValidation.Validate(Values(("Methane", (decimal)value)), Known));
        Assert.Equal(GasCompositionValidation.ComponentRangeKey, ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", "D-476")]
    public void Невідомий_компонент_відмова()
    {
        var ex = Assert.Throws<BusinessRuleException>(() => GasCompositionValidation.Validate(Values(("Helium", 100m)), Known));
        Assert.Equal(GasCompositionValidation.ComponentUnknownKey, ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", "D-476")]
    public void Температура_нижче_абсолютного_нуля_і_відємна_густина_відмова()
    {
        var cold = new GasVersionValues(-273.15m, null, null, null, [new("Methane", 100m)]);
        Assert.Equal(GasCompositionValidation.PropertyRangeKey,
            Assert.Throws<BusinessRuleException>(() => GasCompositionValidation.Validate(cold, Known)).Details!["messageKey"]);

        var dense = new GasVersionValues(20m, -1m, null, null, [new("Methane", 100m)]);
        Assert.Equal(GasCompositionValidation.PropertyRangeKey,
            Assert.Throws<BusinessRuleException>(() => GasCompositionValidation.Validate(dense, Known)).Details!["messageKey"]);
    }

    private static GasVersionValues Values(params (string Code, decimal Value)[] components)
        => new(20m, null, null, null, [.. components.Select(c => new GasComponentValue(c.Code, c.Value))]);
}
