// src/Ecr.Application/Recalculation/SubmittedSheetChanges.cs

namespace Ecr.Application.Recalculation;

/// <summary>
/// ✎ B79: ПОДАНІ аркуші, у яких прогін перерахунку справді змінив хоч одне збережене число, — єдина підстава для
/// позначки «перераховано після подання» (слово людини 16.11: перераховувати все, крім погодженого, «якщо вхідні дані
/// для нього змінилися»).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Позначка — не «прогін торкнувся аркуша», а «числа аркуша стали іншими». Прогін, що нічого не змінив (нічний
/// розклад над незмінними входами), у набір нічого не кладе, і позначка не ставиться: інакше кожна ніч позначала б
/// усі подані аркуші, і погоджувач перестав би їй вірити.
/// </para>
/// <para>
/// Набір наповнюють два джерела, і обидва знають про ЗМІНУ, а не про запис:
/// <list type="bullet">
/// <item>комірки формул — шлях запису <c>RecalculationService</c> (незмінене значення він не пише взагалі), параметр
/// <c>submittedWritten</c> каскаду й повного прогону;</item>
/// <item>результати методологій — порівняння нового прогону з актуальним у транзакції перемикання
/// (<c>ICalculationResultStore.ChangedResultsAsync</c>): новий прогін пише всі числа заново, тож «записано» там
/// нічого не означає.</item>
/// </list>
/// </para>
/// <para>
/// Спільна частина для всіх шляхів перерахунку (каскад формул, повний прогін документа, нічний розклад, кнопка,
/// автоперерахунок після збору й залежних; B80 бере її ж). Не потокобезпечна: один прогін — один набір.
/// </para>
/// </remarks>
public sealed class SubmittedSheetChanges
{
    private readonly HashSet<(long DocumentId, int PeriodKey, int SheetDefId, long CopyKey)> changed = [];

    /// <summary>
    /// ✎ recalc-window (план 12.12, §6 п. 4): другий вид причини того самого механізму — аркуші, чиї числа прогін змінив
    /// у місяці, ЗАКРИТОМУ ДЛЯ ВВОДУ (позначка «перераховано після закриття вводу» для чернеток).
    /// </summary>
    /// <remarks>Value: only the total of the year kept in the month changed; a number of the month itself wins over it.</remarks>
    private readonly Dictionary<(long DocumentId, int PeriodKey, int SheetDefId, long CopyKey), bool> inputClosed = [];

    /// <summary>Місяці документів, закриті для вводу, які прогін рахує (факт гейту прогону).</summary>
    private readonly HashSet<(long DocumentId, int PeriodKey)> inputClosedPeriods = [];

    /// <summary>Скільки поданих аркушів (документ × період × аркуш × копія) змінено.</summary>
    public int Count => changed.Count;

    /// <summary>Скільки аркушів змінено в місяцях, закритих для вводу.</summary>
    public int InputClosedCount => inputClosed.Count;

    /// <summary>Аркуші, змінені в місяцях, закритих для вводу (копія <c>null</c> — оригінал), за документом, періодом, аркушем і копією.</summary>
    public IEnumerable<(long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)> InputClosedItems
        => inputClosed
            .OrderBy(c => c.Key.DocumentId).ThenBy(c => c.Key.PeriodKey).ThenBy(c => c.Key.SheetDefId).ThenBy(c => c.Key.CopyKey)
            .Select(c => (c.Key.DocumentId, c.Key.PeriodKey, c.Key.SheetDefId, c.Key.CopyKey == 0L ? (long?)null : c.Key.CopyKey, c.Value));

    /// <summary>Запам'ятовує, що місяць документа закритий для вводу, а прогін його рахує.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    public void NoteInputClosed(long documentId, int periodKey) => inputClosedPeriods.Add((documentId, periodKey));

    /// <summary>Чи місяць документа закритий для вводу (<see cref="NoteInputClosed"/>).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    public bool IsInputClosed(long documentId, int periodKey) => inputClosedPeriods.Contains((documentId, periodKey));

    /// <summary>Запам'ятовує, що в аркуші змінилося хоч одне число в місяці, закритому для вводу.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="onlyYearTotal">Only the total of the year kept in this month changed, no number of the month itself.</param>
    public void AddInputClosed(long documentId, int periodKey, int sheetDefId, long? sheetCopyId, bool onlyYearTotal = false)
        => NoteInputClosedChange((documentId, periodKey, sheetDefId, sheetCopyId ?? 0L), onlyYearTotal);

    private void NoteInputClosedChange((long DocumentId, int PeriodKey, int SheetDefId, long CopyKey) key, bool onlyYearTotal)
        => inputClosed[key] = onlyYearTotal && (!inputClosed.TryGetValue(key, out var before) || before);

    /// <summary>Змінені подані аркуші (копія <c>null</c> — оригінал), за документом, періодом, аркушем і копією.</summary>
    public IEnumerable<(long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId)> Items
        => changed
            .OrderBy(c => c.DocumentId).ThenBy(c => c.PeriodKey).ThenBy(c => c.SheetDefId).ThenBy(c => c.CopyKey)
            .Select(c => (c.DocumentId, c.PeriodKey, c.SheetDefId, c.CopyKey == 0L ? (long?)null : c.CopyKey));

    /// <summary>Додає всі зміни іншого набору (злиття після коміту, див. <c>RecalculationJob</c>).</summary>
    /// <param name="other">Набір, чиї зміни вже закомічені.</param>
    public void UnionWith(SubmittedSheetChanges other)
    {
        ArgumentNullException.ThrowIfNull(other);
        changed.UnionWith(other.changed);
        foreach (var (key, onlyYearTotal) in other.inputClosed)
        {
            NoteInputClosedChange(key, onlyYearTotal);
        }

        inputClosedPeriods.UnionWith(other.inputClosedPeriods);
    }

    /// <summary>Запам'ятовує, що в поданому аркуші змінилося хоч одне число.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    public void Add(long documentId, int periodKey, int sheetDefId, long? sheetCopyId)
        => changed.Add((documentId, periodKey, sheetDefId, sheetCopyId ?? 0L));

    /// <summary>Запам'ятовує подані аркуші одного документа й періоду, у які шлях запису формул записав змінені комірки.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheets">Аркуші (аркуш × копія) з <c>submittedWritten</c>.</param>
    public void AddRange(long documentId, int periodKey, IEnumerable<(int SheetDefId, long? CopyId)> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);

        foreach (var (sheetDefId, copyId) in sheets)
        {
            Add(documentId, periodKey, sheetDefId, copyId);
        }
    }

    /// <summary>
    /// Періоди документа, у яких є змінений поданий аркуш. Потрібні тому, що не-місячне число річної розкладки
    /// змінюється прогоном ОДНОГО періоду (якоря), а позначку отримують подані місяці всього року — зокрема поза
    /// областю прогону.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <returns>Ключі періодів за зростанням; порожньо — змін немає.</returns>
    public IReadOnlyList<int> PeriodsOf(long documentId)
        => [.. changed.Where(c => c.DocumentId == documentId).Select(c => c.PeriodKey).Distinct().Order()];

    /// <summary>Чи змінилося хоч одне число поданого аркуша — тобто чи ставити позначку.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <returns><c>true</c> — змінилося.</returns>
    public bool Contains(long documentId, int periodKey, int sheetDefId, long? sheetCopyId)
        => changed.Contains((documentId, periodKey, sheetDefId, sheetCopyId ?? 0L));
}
