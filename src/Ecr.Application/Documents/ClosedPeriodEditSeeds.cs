// src/Ecr.Application/Documents/ClosedPeriodEditSeeds.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ P-1201-LIMITS (рішення людини 01.12): насіння задачі формул (<c>cells</c>) правки, зробленої АДМІНІСТРАТОРОМ у закритому
/// періоді, несе ще один елемент-позначку — період, який автоперерахунок методологій рахує попри закриття.
/// </summary>
/// <remarks>
/// ⚠ Елемент МАСИВУ, а не поле тіла: злиття постановок об'єднує саме <c>cells</c> (тіло лишає перше), тож позначка не губиться
/// в задачі, що чекає, і не поширюється на інші її періоди. Без обходу — те саме насіння, що доти.
/// </remarks>
public static class ClosedPeriodEditSeeds
{
    /// <summary>Елемент-позначка; читає <c>DirtyCell.AdminClosed</c> (адреси комірки в ньому немає).</summary>
    /// <param name="PeriodKey">Закритий період правки.</param>
    /// <param name="AdminClosed">Завжди <c>true</c>.</param>
    public sealed record Marker(int PeriodKey, bool AdminClosed = true);

    /// <summary>Масив <c>cells</c> постановки: насіння з періодом і екземпляром і, якщо період обійдено, позначка.</summary>
    /// <param name="seeds">Насіння правки.</param>
    /// <param name="periodKey">Період насіння.</param>
    /// <param name="tableInstanceId">Екземпляр насіння.</param>
    /// <param name="uow">Одиниця роботи правки.</param>
    /// <returns>Масив для payload (тип <see cref="object"/> — серіалізується за фактичним типом елементів).</returns>
    public static object Cells(IEnumerable<RecalculationSeed> seeds, int periodKey, long tableInstanceId, IUnitOfWork uow)
    {
        ArgumentNullException.ThrowIfNull(uow);

        var stamped = RecalculationSeed.Stamp(seeds, periodKey, tableInstanceId);
        var closed = stamped
            .Select(s => s.PeriodKey ?? periodKey)
            .Distinct()
            .Where(uow.BypassedClosedPeriod)
            .Order()
            .ToList();

        return closed.Count == 0
            ? stamped
            : new List<object>([.. stamped, .. closed.Select(p => new Marker(p))]);
    }
}
