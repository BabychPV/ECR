// src/Ecr.Domain/Entities/Dictionaries/RegistryValue.cs
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;

namespace Ecr.Domain.Entities.Dictionaries;

/// <summary>
/// Значення одного поля запису довідника. Колонки **типізовані**, а не одне
/// текстове поле: інакше повернулася б та сама проблема, що з
/// <c>Attribute_XXXX</c> — тип відомий лише за домовленістю.
/// </summary>
/// <remarks>
/// Імена колонок — за схемою (`ValueNumeric`, `ValueRefEntryId`,
/// `ValueUnitId`), а не за скелетом: це `dic`-частина `Q-027`.
/// </remarks>
public sealed class RegistryValue : Entity<long>
{
    private RegistryValue() { }

    public RegistryValue(long registryEntryId, int registryFieldDefId)
    {
        RegistryEntryId = registryEntryId;
        RegistryFieldDefId = registryFieldDefId;
    }

    /// <summary>Значення для запису, який ще не збережений.</summary>
    /// <param name="entry">Запис-власник.</param>
    /// <param name="registryFieldDefId">Поле довідника.</param>
    /// <remarks>
    /// ⚠ Навігація, а не число: у нового запису <c>Id</c> дорівнює нулю до
    /// збереження, і <c>RegistryEntryId = entry.Id</c> зафіксувало б цей нуль
    /// назавжди. Через навігацію EF підставляє справжній ключ сам.
    /// </remarks>
    public RegistryValue(RegistryEntry entry, int registryFieldDefId)
    {
        ArgumentNullException.ThrowIfNull(entry);

        Entry = entry;
        RegistryEntryId = entry.Id;
        RegistryFieldDefId = registryFieldDefId;
    }

    /// <summary>Стеля текстового значення — ширина колонки <c>ValueString</c>.</summary>
    /// <remarks>
    /// ⛔ Аудит 2026-10-03 (L4-03 = L5-10): довшого рядка ніщо не перевіряло, і він доїжджав до
    /// <c>SaveChanges</c> обрізанням у SQL Server — 500 на запит, а в синку — падіння всього прогону.
    /// Відмова тут — помилка рядка з полем (пакет, CSV, синк) і 422 у ручній правці.
    /// </remarks>
    public const int MaxStringLength = 1000;

    public long RegistryEntryId { get; private set; }

    /// <summary>Запис-власник. Потрібна лише для вставки разом із новим записом.</summary>
    public RegistryEntry? Entry { get; private set; }
    public int RegistryFieldDefId { get; private set; }

    /// <summary>Числове значення. <c>decimal</c>, ніколи не <c>double</c> (D-30).</summary>
    public decimal? ValueNumeric { get; private set; }

    public string? ValueString { get; private set; }
    public DateTime? ValueDate { get; private set; }
    public bool? ValueBool { get; private set; }

    /// <summary>Посилання на інший запис довідника для полів типу <c>Lookup</c>.</summary>
    public long? ValueRefEntryId { get; private set; }

    /// <summary>Одиниця значення, якщо поле її має (ФВ-16.1).</summary>
    public int? ValueUnitId { get; private set; }

    /// <summary>
    /// Автор ОСТАННЬОЇ зміни значення; <c>null</c> — невідомий. Ставить
    /// <c>UnitOfWork</c> під час збереження (як і в <see cref="RegistryEntry.ChangedByUserId"/>).
    /// </summary>
    public int? ChangedByUserId { get; private set; }

    /// <summary>Фіксує автора зміни значення.</summary>
    /// <param name="userId">Автор; <c>null</c> — невідомий.</param>
    public void MarkChangedBy(int? userId) => ChangedByUserId = userId;

    /// <summary>Записує значення відповідно до типу поля.</summary>
    /// <param name="dataType">Тип поля з <c>RegistryFieldDef</c>.</param>
    /// <param name="value">Значення; <c>null</c> — очистити.</param>
    /// <param name="unitId">Одиниця; приймається лише для числових полів.</param>
    /// <exception cref="DomainException">
    /// Значення не приводиться до типу поля або одиниця вказана там, де її не
    /// може бути — <c>ECR-REG-0422</c>.
    /// </exception>
    /// <remarks>
    /// ⚠ Решта колонок **заноляється завжди**. Дві заповнені колонки означають,
    /// що тип поля колись змінили і старе значення лишилося: читач бере ту, яку
    /// очікує за типом, і мовчки отримує число, якого ніхто не вводив.
    /// </remarks>
    public void Set(CellDataType dataType, object? value, int? unitId)
    {
        Clear();

        if (unitId is not null && dataType is not (CellDataType.Decimal or CellDataType.Int))
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Одиницю вимірювання задано полю типу {dataType}: одиницю мають лише числові поля (ФВ-16.1).",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0422.unitOnNonNumeric", ["dataType"] = dataType.ToString() });
        }

        if (value is null)
        {
            return;
        }

        switch (dataType)
        {
            case CellDataType.String:
                var text = AsString(value);
                if (text.Length > MaxStringLength)
                {
                    throw new DomainException(
                        "ECR-REG-0422",
                        $"Значення довше за {MaxStringLength} символів ({text.Length}).",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REG-0422.valueTooLong",
                            ["max"] = MaxStringLength,
                            ["length"] = text.Length,
                        });
                }

                ValueString = text;
                break;

            case CellDataType.Int:
            case CellDataType.Decimal:
                // L4-04: значення в пам'яті = те, що поверне колонка decimal(34,16). Інакше число з
                // масштабом > 16 завжди «відрізняється» від збереженого й синк пише його щопрогону.
                ValueNumeric = Storable(decimal.Round(AsDecimal(value, dataType), MaxDecimals, MidpointRounding.AwayFromZero));
                ValueUnitId = unitId;
                break;

            case CellDataType.Bool:
                ValueBool = AsBool(value);
                break;

            case CellDataType.Date:
                ValueDate = ToMillisecond(AsDate(value));
                break;

            case CellDataType.Lookup:
                ValueRefEntryId = AsRef(value);
                break;

            case CellDataType.Unit:
                ValueUnitId = checked((int)AsDecimal(value, dataType));
                break;

            // ⛔ Formula і Calculated у довіднику не мають сенсу: обчислене
            // значення належить документу, а не довіднику, і збережене тут
            // застаріло б мовчки при першій зміні методології.
            case CellDataType.Formula:
            case CellDataType.Calculated:
            default:
                throw new DomainException(
                    "ECR-REG-0422",
                    $"Поле довідника не може мати тип {dataType}.",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0422.fieldTypeNotAllowed", ["dataType"] = dataType.ToString() });
        }
    }

    /// <summary>Масштаб колонки <c>ValueNumeric</c> (<c>decimal(34,16)</c>).</summary>
    public const int MaxDecimals = 16;

    /// <summary>Digits before the point the column <c>ValueNumeric</c> holds.</summary>
    public const int MaxIntegerDigits = 18;

    /// <summary>Digits <see cref="decimal"/> always keeps, wherever the point stands.</summary>
    public const int MaxDigits = 28;

    /// <summary>Key of the refusal of a number with more digits than are stored.</summary>
    public const string NumberTooLongKey = "err.ECR-REG-0422.valueNumberTooLong";

    /// <summary>Whether the column holds the number as it is, without rounding.</summary>
    /// <param name="number">The number.</param>
    public static bool Fits(decimal number)
        => Math.Abs(number) < IntegerLimit && decimal.Round(number, MaxDecimals, MidpointRounding.AwayFromZero) == number;

    /// <summary>The same for a number read from a text: reading itself drops digits beyond the 28th, and makes 0 of a very small number.</summary>
    /// <param name="number">The number as it was read.</param>
    /// <param name="text">The text it was read from.</param>
    public static bool Fits(decimal number, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var digits = string.Concat(text.TakeWhile(c => c is not ('e' or 'E')).Where(char.IsAsciiDigit)).Trim('0');
        return Fits(number) && digits.Length <= MaxDigits && (number != 0 || digits.Length == 0);
    }

    /// <summary>Values of the placeholders of <see cref="NumberTooLongKey"/>, with the key itself.</summary>
    /// <param name="value">The number as it came.</param>
    public static Dictionary<string, object?> NumberTooLongDetails(string value) => new()
    {
        ["messageKey"] = NumberTooLongKey,
        ["value"] = value,
        ["before"] = MaxIntegerDigits.ToString(CultureInfo.InvariantCulture),
        ["after"] = MaxDecimals.ToString(CultureInfo.InvariantCulture),
        ["total"] = MaxDigits.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Smallest number that has too many digits before the point.</summary>
    private const decimal IntegerLimit = 1_000_000_000_000_000_000m;

    /// <summary>The database refuses such a number with an overflow error, so it is refused here, with a text.</summary>
    private static decimal Storable(decimal number)
        => Math.Abs(number) < IntegerLimit
            ? number
            : throw new DomainException(
                "ECR-REG-0422",
                "The number has too many digits before the decimal point.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = NumberTooLongKey,
                    ["value"] = number.ToString(CultureInfo.InvariantCulture),
                    ["before"] = MaxIntegerDigits.ToString(CultureInfo.InvariantCulture),
                    ["after"] = MaxDecimals.ToString(CultureInfo.InvariantCulture),
                    ["total"] = MaxDigits.ToString(CultureInfo.InvariantCulture),
                });

    /// <summary>Округлення до 1 мс, як це робить <c>datetime2(3)</c> при записі (L4-04).</summary>
    private static DateTime ToMillisecond(DateTime value)
    {
        var ticks = (value.Ticks + (TimeSpan.TicksPerMillisecond / 2)) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond;
        return new DateTime(Math.Min(ticks, DateTime.MaxValue.Ticks), value.Kind);
    }

    /// <summary>Заноляє всі колонки значення.</summary>
    private void Clear()
    {
        ValueNumeric = null;
        ValueString = null;
        ValueDate = null;
        ValueBool = null;
        ValueRefEntryId = null;
        ValueUnitId = null;
    }

    private static string AsString(object value)
        => value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture)
           ?? throw new DomainException(
               "ECR-REG-0422",
               "Значення не приводиться до рядка.",
               new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0422.valueNotString" });

    private static decimal AsDecimal(object value, CellDataType dataType)
    {
        // ⛔ double і float не приймаються навіть тут: вони вже втратили точність
        // до виклику, і перетворення її не поверне (D-30).
        if (value is double or float)
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Значення поля типу {dataType} передано як {value.GetType().Name}: "
                + "числа зберігаються лише як decimal (D-30).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.valueNotDecimal",
                    ["dataType"] = dataType.ToString(),
                    ["valueType"] = value.GetType().Name,
                });
        }

        try
        {
            return System.Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Значення «{value}» не є числом для поля типу {dataType}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.valueNotNumber",
                    ["value"] = Convert.ToString(value, CultureInfo.InvariantCulture),
                    ["dataType"] = dataType.ToString(),
                });
        }
    }

    private static bool AsBool(object value)
    {
        try
        {
            return System.Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException)
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Значення «{value}» не є логічним.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.valueNotBoolean",
                    ["value"] = Convert.ToString(value, CultureInfo.InvariantCulture),
                });
        }
    }

    /// <remarks>
    /// ⛔ Розбір рядка — через <see cref="CellDateParser"/>, а не голий
    /// <c>DateTime.TryParse(…, InvariantCulture, …)</c> (той самий клас, що й
    /// <c>CellValueReader.Date()</c> для комірок документа, аудит 2026-09-16,
    /// §8.2): InvariantCulture читає <c>M.d.yyyy</c>, тож <c>"01.02.2026"</c>
    /// стало б 2 січня замість 1 лютого — тихо переставлені день і місяць у
    /// значенні поля довідника, без жодної відмови.
    /// </remarks>
    private static DateTime AsDate(object value)
        => value switch
        {
            DateTime dt => dt,
            DateOnly d => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            string s when CellDateParser.TryParse(s, out var parsed) => parsed,

            // ⛔ Y5-02 (аудит 7): CSV довідника, збережений в Excel, несе дату коротким
            // форматом регіону (`4/1/2024` в en-US — 1 квітня, в en-GB/uk — 4 січня).
            // Розбір відмовляє, а людині — окремий ключ із порадою писати РРРР-ММ-ДД,
            // а не «не є датою» на значенні, яке на вигляд — дата.
            // ⛔ Z3-02: так само для `4/13/2024` (M/d, яке розбір теж не вгадує) і для
            // дефісу чи двозначного року з днем спереду (Z3-01) — одне правило з комірками.
            string s when CellDateParser.IsRefusedDayMonthDate(s) => throw new DomainException(
                "ECR-REG-0422",
                $"Дата «{s}» неоднозначна: день і місяць можна переставити.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.valueAmbiguousDate",
                    ["value"] = s,
                }),
            _ => throw new DomainException(
                "ECR-REG-0422",
                $"Значення «{value}» не є датою.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.valueNotDate",
                    ["value"] = Convert.ToString(value, CultureInfo.InvariantCulture),
                }),
        };

    private static long AsRef(object value)
    {
        try
        {
            return System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Значення «{value}» не є ідентифікатором запису довідника.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.valueNotEntryId",
                    ["value"] = Convert.ToString(value, CultureInfo.InvariantCulture),
                });
        }
    }
}
