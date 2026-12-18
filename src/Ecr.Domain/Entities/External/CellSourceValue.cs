// src/Ecr.Domain/Entities/External/CellSourceValue.cs
namespace Ecr.Domain.Entities.External;

/// <summary>
/// Останнє згорнуте значення PI комірки документа за прив'язкою (<c>ext.CellSourceValue</c>, <c>D-603</c>).
/// </summary>
/// <remarks>
/// ⚠ Зберігається ЗАВЖДИ, навіть коли комірку тримає ручне значення (позначка <c>doc.CellFormulaOverride</c> з видом
/// PI): саме звідси «Повернути значення PI» і підказка «PI: x». Один рядок на (прив'язка, екземпляр, період);
/// новий згорток переписує попередній.
///
/// ⛔ Зовнішнього ключа на <c>doc.TableInstance</c> НЕМАЄ навмисно — той самий прийом, що <c>doc.CellFormulaOverride</c> і
/// <c>ext.RowWindowValue</c>: архівація звільняє партиції <c>doc.TableInstance</c> через
/// <c>TRUNCATE … WITH (PARTITIONS)</c>, а посилання ключем його забороняє. Чистку тримають явні дії: видалення документа,
/// видалення копії аркуша, перенос версії (екземпляри таблиць, яких немає в новій версії). Значення не копіюються —
/// синк згортає їх наново. В архів не переносяться (план <c>D-603</c> §1).
/// </remarks>
public sealed class CellSourceValue
{
    private CellSourceValue() { }

    /// <summary>Нове значення.</summary>
    /// <param name="bindingId">Прив'язка.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці документа.</param>
    /// <param name="periodKey">Період екземпляра.</param>
    /// <param name="value">Згорнуте значення; <c>null</c> — у вікні немає придатних точок.</param>
    /// <param name="percentGood">Покриття, %; <c>null</c> — невідоме.</param>
    /// <param name="pointCount">Скільки точок увійшло.</param>
    /// <param name="windowStartUtc">Початок вікна (UTC, включно).</param>
    /// <param name="windowEndUtc">Кінець вікна (UTC, виключно).</param>
    /// <param name="foldedAt">Коли згорнуто (UTC).</param>
    public CellSourceValue(
        int bindingId,
        long tableInstanceId,
        int periodKey,
        decimal? value,
        decimal? percentGood,
        int pointCount,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        DateTime foldedAt)
    {
        BindingId = bindingId;
        TableInstanceId = tableInstanceId;
        PeriodKey = periodKey;
        Refold(value, percentGood, pointCount, windowStartUtc, windowEndUtc, foldedAt);
    }

    /// <summary>Прив'язка.</summary>
    public int BindingId { get; private set; }

    /// <summary>Екземпляр таблиці документа.</summary>
    public long TableInstanceId { get; private set; }

    /// <summary>Період екземпляра.</summary>
    public int PeriodKey { get; private set; }

    /// <summary>Згорнуте значення; <c>null</c> — придатних точок немає.</summary>
    public decimal? Value { get; private set; }

    /// <summary>Покриття вікна, %.</summary>
    public decimal? PercentGood { get; private set; }

    /// <summary>Скільки точок увійшло в згортку.</summary>
    public int PointCount { get; private set; }

    /// <summary>Початок вікна (UTC, включно).</summary>
    public DateTime WindowStartUtc { get; private set; }

    /// <summary>Кінець вікна (UTC, виключно).</summary>
    public DateTime WindowEndUtc { get; private set; }

    /// <summary>Коли згорнуто (UTC).</summary>
    public DateTime FoldedAt { get; private set; }

    /// <summary>Переписує значення новим згортком.</summary>
    /// <param name="value">Згорнуте значення.</param>
    /// <param name="percentGood">Покриття, %.</param>
    /// <param name="pointCount">Скільки точок увійшло.</param>
    /// <param name="windowStartUtc">Початок вікна (UTC).</param>
    /// <param name="windowEndUtc">Кінець вікна (UTC, виключно).</param>
    /// <param name="foldedAt">Коли згорнуто (UTC).</param>
    public void Refold(
        decimal? value,
        decimal? percentGood,
        int pointCount,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        DateTime foldedAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pointCount);
        if (windowEndUtc <= windowStartUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(windowEndUtc), "Кінець вікна має бути пізніше за початок.");
        }

        Value = value;
        PercentGood = percentGood;
        PointCount = pointCount;
        WindowStartUtc = windowStartUtc;
        WindowEndUtc = windowEndUtc;
        FoldedAt = foldedAt;
    }
}
