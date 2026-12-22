// tests/Ecr.Application.Tests/Documents/SeenCellValueTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The value a user saw against the stored one: by type, not by text, so that a scale, a date form or an own typed value
/// is never a conflict, and a different value always is.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
public sealed class SeenCellValueTests
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ru-RU");

    [Theory]
    [InlineData("\"5.0000000000000000\"", true)]
    [InlineData("\"5\"", true)]
    [InlineData("5", true)]
    [InlineData("5.00", true)]
    [InlineData("\"5,0\"", true)]
    [InlineData("\"5.0000000000000001\"", false)]
    [InlineData("\"n/a\"", false)]
    [InlineData("true", false)]
    [InlineData("null", false)]
    public void Numbers(string seen, bool same)
        => Assert.Equal(same, Matches(CellDataType.Decimal, seen, new CellValueData { ValueNumeric = 5m }));

    /// <summary>A display rounding would have shown 0.33: only the raw value matches.</summary>
    [Fact]
    public void A_rounded_number_is_another_number()
    {
        var stored = new CellValueData { ValueNumeric = 0.3333333333333333m };
        Assert.True(Matches(CellDataType.Decimal, "\"0.3333333333333333\"", stored));
        Assert.False(Matches(CellDataType.Decimal, "\"0.33\"", stored));
    }

    [Theory]
    [InlineData("\"2026-09-15T00:00:00\"", true)]
    [InlineData("\"2026-09-15\"", true)]
    [InlineData("\"15.09.2026\"", true)]
    [InlineData("\"2026-09-16\"", false)]
    public void Dates(string seen, bool same)
        => Assert.Equal(same, Matches(CellDataType.Date, seen, new CellValueData { ValueDate = new DateTime(2026, 9, 15) }));

    [Theory]
    [InlineData(CellDataType.Lookup, "7", true)]
    [InlineData(CellDataType.Lookup, "\"7\"", true)]
    [InlineData(CellDataType.Lookup, "8", false)]
    [InlineData(CellDataType.Unit, "7", true)]
    [InlineData(CellDataType.Unit, "8", false)]
    public void Identifiers(CellDataType type, string seen, bool same)
        => Assert.Equal(same, Matches(type, seen, type == CellDataType.Unit
            ? new CellValueData { ValueUnitId = 7 }
            : new CellValueData { ValueRegistryEntryId = 7 }));

    [Theory]
    [InlineData("\"0012\"", true)]
    [InlineData("\"12\"", false)]
    [InlineData("\"0012 \"", false)]
    public void Text_is_compared_letter_by_letter(string seen, bool same)
        => Assert.Equal(same, Matches(CellDataType.String, seen, new CellValueData { ValueString = "0012" }));

    [Theory]
    [InlineData("true", true)]
    [InlineData("\"true\"", true)]
    [InlineData("false", false)]
    public void Flags(string seen, bool same)
        => Assert.Equal(same, Matches(CellDataType.Bool, seen, new CellValueData { ValueBool = true }));

    [Fact]
    public void Empty_is_one_thing_however_it_is_stored()
    {
        foreach (var empty in new[] { null, CellValueData.Empty, new CellValueData { ValueString = " " } })
        {
            Assert.True(Matches(CellDataType.String, "null", empty));
            Assert.True(Matches(CellDataType.String, "\"\"", empty));
            Assert.False(Matches(CellDataType.String, "\"x\"", empty));
        }

        Assert.False(Matches(CellDataType.Decimal, "0", null));
    }

    /// <summary>A formula column may hold a text result or a manual number.</summary>
    [Fact]
    public void Formula_columns_hold_numbers_and_text()
    {
        Assert.True(Matches(CellDataType.Formula, "\"Gas A\"", new CellValueData { ValueString = "Gas A", IsCalculated = true }));
        Assert.True(Matches(CellDataType.Formula, "\"2.50\"", new CellValueData { ValueNumeric = 2.5m }));
        Assert.False(Matches(CellDataType.Formula, "\"Gas A\"", new CellValueData { ValueNumeric = 2.5m }));
    }

    private static bool Matches(CellDataType type, string seenJson, CellValueData? stored)
        => SeenCellValue.Matches(
            JsonDocument.Parse(seenJson).RootElement, stored,
            new ColumnDef(1, EcrCode.Create("C"), new LocalizedText(new Dictionary<string, string> { ["en"] = "c" }), 1, type), Culture);
}
