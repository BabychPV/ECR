// src/Ecr.Domain/ValueObjects/CellValueData.cs

using Ecr.Domain.Enums;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Типізоване значення комірки. Рівно одне з полів <c>Value*</c> заповнене,
/// або жодне — тоді <c>IsEmpty = true</c> (явна порожнеча, R-B4).
/// </summary>
public sealed record CellValueData
{
    public string? ValueString { get; init; }
    public decimal? ValueNumeric { get; init; }
    public DateTime? ValueDate { get; init; }
    public bool? ValueBool { get; init; }
    public long? ValueRegistryEntryId { get; init; }

    /// <summary>Одиниця вимірювання; лише для <see cref="CellDataType.Unit"/> (R-A4).</summary>
    public int? ValueUnitId { get; init; }

    /// <summary>Значення обчислене формулою шаблону, а не введене користувачем.</summary>
    public bool IsCalculated { get; init; }

    /// <summary>Явна порожнеча: користувач свідомо лишив комірку порожньою.</summary>
    public bool IsEmpty { get; init; }

    /// <summary>Порожня комірка як явний стан.</summary>
    public static CellValueData Empty { get; } = new() { IsEmpty = true };

    /// <summary>
    /// ✎ fx-issues-counters-1215: ОДНЕ правило «значення немає» для сервера і клієнта (<c>isFilledValue</c> сітки): явна
    /// порожнеча АБО текст із самих пробілів без іншого значення. Живий дефект: <c>''</c> з <c>IsEmpty = 0</c> сервер
    /// рахував заповненим (обов'язкову комірку не показано ні в Issues, ні при поданні), а сітка — порожнім.
    /// </summary>
    /// <remarks>⚠ Метод, а не властивість: <c>CellValueData</c> серіалізується, і зайве поле змінило б форму JSON.</remarks>
    public bool IsEmptyOrBlank() => IsEmpty || IsBlankText();

    /// <summary>
    /// ✎ fx-issues-counters-1215: значення для ЗАПИСУ — текст із самих пробілів стає явною порожнечею (той самий стан, що
    /// бачить людина), решта без змін. Сховище кличе його на кожному записі, тож такий стан не з'являється знову.
    /// </summary>
    public CellValueData Normalized() => !IsEmpty && IsBlankText() ? new CellValueData { IsEmpty = true, IsCalculated = IsCalculated } : this;

    /// <summary>
    /// The one rule "the cell carries a value of the type of its column", the same as COALESCE over the typed slots in the report views: a
    /// calculated cell without it (empty, or an error kept in another slot) does not hide what was entered in the owner month.
    /// </summary>
    /// <param name="type">Type of the column.</param>
    public bool CarriesValueOf(CellDataType type) => type switch
    {
        CellDataType.String => ValueString is not null,
        CellDataType.Bool => ValueBool is not null,
        CellDataType.Date => ValueDate is not null,
        CellDataType.Lookup => ValueRegistryEntryId is not null,
        CellDataType.Unit => ValueUnitId is not null,
        _ => ValueNumeric is not null,
    };

    private bool IsBlankText()
        => ValueString is { } text && string.IsNullOrWhiteSpace(text)
           && ValueNumeric is null && ValueDate is null && ValueBool is null && ValueRegistryEntryId is null && ValueUnitId is null;

    /// <summary>Перевіряє, що заповнене рівно одне поле значення (або жодного при <c>IsEmpty</c>).</summary>
    public bool IsWellFormed()
    {
        var filled = 0;
        if (ValueString is not null)
        {
            filled++;
        }
        if (ValueNumeric is not null)
        {
            filled++;
        }
        if (ValueDate is not null)
        {
            filled++;
        }
        if (ValueBool is not null)
        {
            filled++;
        }
        if (ValueRegistryEntryId is not null)
        {
            filled++;
        }
        if (ValueUnitId is not null)
        {
            filled++;
        }
        return IsEmpty ? filled == 0 : filled == 1;
    }
}
