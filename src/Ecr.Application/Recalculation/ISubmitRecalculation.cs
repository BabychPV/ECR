using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Перерахунок формул шаблону одного аркуша всередині транзакції подання,
/// ДО побудови зрізу.
/// </summary>
/// <remarks>
/// ⛔ Навіщо. Правка входу ставить каскадний перерахунок у ЧЕРГУ
/// (<c>FormulaRecalculationJob</c>) і виконується після коміту правки. Подання,
/// що прийшло раніше за задачу, заморожувало в <c>calc.SubmissionSnapshot</c>
/// свіжий вхід і ЗАСТАРІЛЕ обчислене число, а сама задача після подання поданий
/// аркуш уже законно пропускає (ФВ-9.17). Тепер подання рахує формули свого
/// аркуша саме — під своїм винятковим блокуванням, тож зріз, жива комірка й
/// формула завжди узгоджені (<c>SubmitRecalculationRaceTests</c>).
///
/// ⚠ Окремий інтерфейс, а не пряма залежність від
/// <see cref="RecalculationService"/>: обробник подання тестується з підставками,
/// а сервіс перерахунку тягне дванадцять залежностей.
///
/// ⛔ Лише ВСЕРЕДИНІ транзакції, у якій викликач уже тримає ВИНЯТКОВЕ
/// блокування цього аркуша (<c>ISheetEditGate.EnterSubmitAsync</c>): спільного
/// блокування цього аркуша прогін не бере.
/// </remarks>
public interface ISubmitRecalculation
{
    /// <summary>Перераховує формули шаблону аркуша за період і записує результати.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш, який подається.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">
    /// RS: копія аркуша, яку подають; <c>null</c> — оригінал. Рахується лише цей «вид»: оригінал не пише комірок
    /// копій, а копія — комірок оригіналу (їхнього блокування викликач не тримає).
    /// </param>
    /// <returns>Скільки комірок записано.</returns>
    public Task<int> RecalculateSheetUnderSubmitLockAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct, long? sheetCopyId = null);

    /// <summary>
    /// ✎ C-1 (D-475): те саме, що <see cref="RecalculateSheetUnderSubmitLockAsync"/>, і повертає комірки аркуша з
    /// помилкою формули чи «не оновлені через помилку» — вони блокують подання.
    /// </summary>
    /// <remarks>Реалізація за замовчуванням (підміни в тестах) помилок не повертає.</remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш, який подається.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    public async Task<IReadOnlyList<FormulaErrorCell>> RecalculateSheetForSubmitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct, long? sheetCopyId = null)
    {
        await RecalculateSheetUnderSubmitLockAsync(documentId, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false);
        return [];
    }

    /// <summary>
    /// Whether numbers of the year, kept in the first month, are made of the submitted month and do not match it. Nothing is written.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">The submitted sheet.</param>
    /// <param name="periodKey">The submitted month.</param>
    /// <param name="templateVersionId">Version of the template of that month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What has to be calculated again; <c>null</c> - nothing.</returns>
    public Task<OldYearNumbers?> FindOldYearNumbersAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int templateVersionId, CancellationToken ct)
        => Task.FromResult<OldYearNumbers?>(null);
}
