// tests/Ecr.Domain.Tests/Dictionaries/RegistryValueDigitsTests.cs
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Domain.Tests.Dictionaries;

/// <summary>Numbers with more digits than the column <c>decimal(34,16)</c> holds.</summary>
public sealed class RegistryValueDigitsTests
{
    /// <summary>Mutation: drop <c>Storable</c> in <c>RegistryValue.Set</c> - the database would refuse with an overflow error.</summary>
    [Fact]
    public void More_than_18_digits_before_the_point_are_refused_with_the_limits()
    {
        var value = new RegistryValue(registryEntryId: 1, registryFieldDefId: 2);
        value.Set(CellDataType.Decimal, -999_999_999_999_999_999m, unitId: null);

        var error = Assert.Throws<DomainException>(() => value.Set(CellDataType.Decimal, 1_000_000_000_000_000_000m, unitId: null));
        Assert.Equal(
            ("ECR-REG-0422", RegistryValue.NumberTooLongKey, "18", "16", "28"),
            (error.ErrorCode, error.Details!["messageKey"], error.Details["before"], error.Details["after"], error.Details["total"]));
        Assert.Null(value.ValueNumeric);
    }

    /// <summary>
    /// The text is counted, too: <c>decimal</c> itself drops digits beyond the 28th and reads 1e-30 as 0. Mutation: ask only
    /// <c>Fits(number)</c> - the last two rows are red.
    /// </summary>
    [Theory]
    [InlineData("0.1234567890123456", true)]
    [InlineData("-0012.50000000000000000000000000000", true)]
    [InlineData("0", true)]
    [InlineData("1.5e3", true)]
    [InlineData("0.12345678901234567", false)]
    [InlineData("1234567890123456789", false)]
    [InlineData("1e-17", false)]
    [InlineData("123456789012345678.1234567890123456", false)]
    [InlineData("1e-30", false)]
    public void Number_fits_only_when_nothing_would_be_rounded(string text, bool fits)
        => Assert.Equal(fits, RegistryValue.Fits(decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture), text));
}
