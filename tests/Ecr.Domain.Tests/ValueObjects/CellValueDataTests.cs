using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.ValueObjects;

/// <summary>
/// Три різні стани комірки, які **не можна зводити один до одного** (R-B4):
/// «не заповнювали», «заповнили порожнім», «є значення».
/// </summary>
public sealed class CellValueDataTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Заповнене_рівно_одним_значенням_вважається_коректним()
    {
        Assert.True(new CellValueData { ValueNumeric = 12500.000m }.IsWellFormed());
        Assert.True(new CellValueData { ValueString = "Свердловина 7" }.IsWellFormed());
        Assert.True(new CellValueData { ValueBool = false }.IsWellFormed());
        Assert.True(new CellValueData { ValueDate = new DateTime(2026, 1, 31) }.IsWellFormed());
        Assert.True(new CellValueData { ValueRegistryEntryId = 42 }.IsWellFormed());
        Assert.True(new CellValueData { ValueUnitId = 7 }.IsWellFormed());

        // ValueBool = false — це ЗНАЧЕННЯ, а не відсутність значення.
        // Якби перевірка дивилася на «істинність», а не на «наявність»,
        // будь-яке false і будь-який нуль вважалися б незаповненими.
        Assert.True(new CellValueData { ValueNumeric = 0m }.IsWellFormed());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Заповнене_двома_значеннями_одночасно_вважається_некоректним()
    {
        Assert.False(new CellValueData { ValueNumeric = 1m, ValueString = "1" }.IsWellFormed());
        Assert.False(new CellValueData { ValueNumeric = 1m, ValueUnitId = 7 }.IsWellFormed());
        Assert.False(new CellValueData { ValueRegistryEntryId = 42, ValueString = "Свердловина 7" }.IsWellFormed());

        // Порожня комірка без жодного значення теж некоректна, якщо не позначена
        // явно: «нічого не заповнено і не сказано, що порожньо» — це не стан,
        // а незбережений рядок.
        Assert.False(new CellValueData().IsWellFormed());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Явна_порожнеча_не_має_жодного_значення()
    {
        var empty = CellValueData.Empty;

        Assert.True(empty.IsEmpty);
        Assert.True(empty.IsWellFormed());
        Assert.Null(empty.ValueString);
        Assert.Null(empty.ValueNumeric);
        Assert.Null(empty.ValueDate);
        Assert.Null(empty.ValueBool);
        Assert.Null(empty.ValueRegistryEntryId);
        Assert.Null(empty.ValueUnitId);

        // «Порожньо» і «нуль» — різні наміри: IsEmpty із заповненим значенням
        // некоректне, інакше нуль перетворився б на порожнечу при збереженні.
        Assert.False((empty with { ValueNumeric = 0m }).IsWellFormed());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-3.8")]
    public void Явна_порожнеча_і_відсутність_комірки_це_різні_стани()
    {
        // «Заповнили порожнім» — комірка існує, позначена явно і КОРЕКТНА.
        var explicitlyEmpty = CellValueData.Empty;
        Assert.True(explicitlyEmpty.IsEmpty);
        Assert.True(explicitlyEmpty.IsWellFormed());

        // Об'єкт без жодного значення і без позначки — НЕ те саме: він
        // некоректний, і сховище такого прийняти не має. Саме ця пара асертів
        // не дає звести «заповнили порожнім» до «нічого не заповнено».
        var nothingSaid = new CellValueData();
        Assert.False(nothingSaid.IsEmpty);
        Assert.False(nothingSaid.IsWellFormed());
        Assert.NotEqual(explicitlyEmpty, nothingSaid);

        // Третій стан — «не заповнювали» — у типі не представлений НІЯК:
        // порожні комірки не матеріалізуються (ФВ-3.8), тому його носить
        // відсутність рядка в сховищі. Наслідок для клієнта: DefaultValue
        // колонки підставляється лише там, де комірки немає; для явної
        // порожнечі підставляти його заборонено.
        Assert.True(explicitlyEmpty.IsEmpty);
        Assert.False((explicitlyEmpty with { IsEmpty = false }).IsWellFormed());
    }

    /// <summary>
    /// A cell carries a value only in the slot of the type of its column: an empty one, or one kept in another slot, does not.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData(CellDataType.String, 0)]
    [InlineData(CellDataType.Int, 1)]
    [InlineData(CellDataType.Decimal, 1)]
    [InlineData(CellDataType.Formula, 1)]
    [InlineData(CellDataType.Calculated, 1)]
    [InlineData(CellDataType.Bool, 2)]
    [InlineData(CellDataType.Date, 3)]
    [InlineData(CellDataType.Lookup, 4)]
    [InlineData(CellDataType.Unit, 5)]
    public void A_cell_carries_a_value_only_in_the_slot_of_its_type(CellDataType type, int slot)
    {
        CellValueData[] bySlot =
        [
            new() { ValueString = "text" },
            new() { ValueNumeric = 0m },
            new() { ValueBool = false },
            new() { ValueDate = new DateTime(2026, 1, 31) },
            new() { ValueRegistryEntryId = 42 },
            new() { ValueUnitId = 7 },
        ];

        Assert.Equal(Enumerable.Range(0, bySlot.Length).Select(i => i == slot), bySlot.Select(v => v.CarriesValueOf(type)));
        Assert.False(CellValueData.Empty.CarriesValueOf(type));
    }
}
