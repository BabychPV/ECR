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
        var periods = stamped.Select(s => s.PeriodKey ?? periodKey).Distinct().Order().ToList();
        var closed = periods.Where(uow.BypassedClosedPeriod).ToList();

        // ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-1): кожен період правки людини — позначка HumanEditMarker; лише за нею
        // автоперерахунок після правки вважає період «правку закомічено, отже дозволено» (і в закритому місяці).
        return new List<object>(
        [
            .. stamped,
            // ✎ огляд 7b: позначка — на (період, ЕКЗЕМПЛЯР таблиці), а не на весь період: системне насіння іншого аркуша, злите в ту саму
            // задачу формул, «правкою людини» не стає.
            .. stamped.Select(s => (Period: s.PeriodKey ?? periodKey, s.TableInstanceId)).Distinct()
                .OrderBy(x => x.Period).ThenBy(x => x.TableInstanceId)
                .Select(x => new HumanEditMarker(x.Period, x.TableInstanceId)),
            .. closed.Select(p => new Marker(p)),
        ]);
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-1): позначка «у цей період закомітила правку ЛЮДИНА»; читає <c>DirtyCell.HumanEdit</c>.
    /// Ставлять її лише шляхи правки людини через <see cref="Cells"/> (PATCH, імпорт, видалення рядка; сторож
    /// <c>HumanEditSeedSitesTests</c>); системний запис при читанні (матеріалізація рядків дозволів, SHEETNAME) — без неї.
    /// </summary>
    /// <param name="PeriodKey">Період правки.</param>
    /// <param name="TableInstanceId">Екземпляр таблиці правки (огляд 7b); <c>null</c> — екземпляр тіла задачі.</param>
    /// <param name="HumanEdit">Завжди <c>true</c>.</param>
    public sealed record HumanEditMarker(
        int PeriodKey,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        long? TableInstanceId = null,
        bool HumanEdit = true);
}
