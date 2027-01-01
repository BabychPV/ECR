// src/Ecr.Application/Ports/IMaterializationScheduler.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Постановка перенесення зібраних точок PI у комірки (<c>D-118</c>) з місця
/// ПЕРЕХОДУ періоду — див. <see cref="PeriodMaterializationTrigger"/>.
/// </summary>
/// <remarks>
/// ⛔ Навіщо окремий шлях, коли матеріалізацію й так ставить збір. Для
/// <c>Scheduled</c> матеріалізація законно нічого не пише — точки чекають
/// відкриття. Якщо ж розклад збору вимкнено або він ходить рідше, ніж період
/// проходить <c>Open → Closed</c>, відкриття збір не побачить НІКОЛИ: точки,
/// зібрані до відкриття, лишаються сирими назавжди, а журнал покриття мовчить.
/// Сам перехід — єдина мить, яка про відкриття знає напевно.
/// <para>
/// ⛔ Викликати лише ПІСЛЯ коміту переходу. Черга не транзакційна (Quartz у
/// пам'яті, <c>D-66</c>): задача, поставлена до коміту, могла б стартувати,
/// поки період ще <c>Scheduled</c> (і нічого не записати), або пережити відкат
/// переходу. Реалізація відмовляє, якщо транзакція на контексті ще відкрита.
/// Виняток — <see cref="EnlistsInCallerTransaction"/> (MI-02 (в)).
/// </para>
/// </remarks>
public interface IMaterializationScheduler
{
    /// <summary>
    /// Чи постановка йде в ТУ САМУ транзакцію викликача (черга в базі, MI-02 (в)):
    /// тоді її ставлять усередині транзакції переходу, атомарно з ним.
    /// </summary>
    /// <remarks>
    /// ⚠ L2-06 (аудит 2026-10-03): постановка ПІСЛЯ коміту, що впала, губилась
    /// назавжди — повтор задачі станів переходу вже не бачить. Типово <c>false</c>.
    /// </remarks>
    public bool EnlistsInCallerTransaction => false;

    /// <summary>
    /// Ставить задачу матеріалізації кожній парі «сутність джерела + екземпляр
    /// таблиці» заданих періодів, де сутність має матеріалізований мапінг на
    /// колонку таблиці екземпляра.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKeys">
    /// Ключі періодів, чий перехід щойно закомічено і для яких
    /// <see cref="PeriodMaterializationTrigger.Requires"/> — так; порожньо — нічого не робить.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task EnqueueAfterTransitionAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// D-462: аркуш повернуто на доопрацювання / відкликано / перевідкрито (знову редагований) — ставить
    /// матеріалізацію його екземплярам таблиць за період, де є матеріалізовані мапінги збору, на ВЕСЬ період.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Поки аркуш подано, запис інтеграції відхиляється (<c>SkippedWriteConflict</c>/<c>cellRejected</c>), а
    /// наступний збір перечитує лише своє вікно (<c>LookbackDays</c>): виправлення, видалення й очищення,
    /// пропущені за поданим аркушем, раніше не доходили до комірок НІКОЛИ. Ті самі правила виклику, що й у
    /// <see cref="EnqueueAfterTransitionAsync"/>: після коміту або всередині транзакції (<see cref="EnlistsInCallerTransaction"/>) —
    /// див. <see cref="SheetMaterializationTrigger"/>. Тіло за замовчуванням нічого не робить (підробки порту).
    /// </remarks>
    public Task EnqueueAfterSheetReturnAsync(long documentId, int sheetDefId, int periodKey, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// F425: the month of the document is a draft again: starts what the button "Get the newest values of the source" starts
    /// (<see cref="ISourceRefreshJob"/>), or joins it. Until the values are in the sheet and calculated, it cannot be submitted. A document
    /// without sources gets nothing. Called as <see cref="EnqueueAfterTransitionAsync"/>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task EnqueueNewestValuesAsync(long documentId, int periodKey, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// F425: a closed month was opened for one document: asks for everything its sources could not write while the month was closed - events, row
    /// windows and collected points, then the newest values. Called as <see cref="EnqueueAfterTransitionAsync"/>; the other documents of the month get nothing.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month, already open for the document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task EnqueueAfterDocumentOpenedAsync(long documentId, int periodKey, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// fx-permit-rows-approved-month: creates the rows of the permit in the tables of the returned sheet that did not get them,
    /// because the month was approved when they appeared. Called after the return is committed, whatever the queue.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Month of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task CreatePermitRowsAfterSheetReturnAsync(long documentId, int sheetDefId, int periodKey, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// Cell bindings of one table were set up, or their fold or window changed: puts the fold of every open month they have a window in
    /// into the queue, over the points that are collected already. Closed months stay.
    /// </summary>
    /// <param name="bindingIds">Bindings, already saved.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The next collection folds only the months of its own interval; an older one would keep the number of the old setting. Called as
    /// <see cref="EnqueueAfterTransitionAsync"/>: after the commit, or last in the transaction (<see cref="EnlistsInCallerTransaction"/>).
    /// </remarks>
    public Task EnqueueAfterBindingChangeAsync(IReadOnlyCollection<int> bindingIds, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// A person declared another unit of the source for a field mapping: the same for every open month it writes into, by itself or
    /// through its cell bindings.
    /// </summary>
    /// <param name="fieldMapId">Mapping, already saved.</param>
    /// <param name="collectedInItOnly">
    /// The collection noticed the unit: only the months whose points are in it. Before a real change of the source the points are in the old
    /// unit, and so are the numbers.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task EnqueueAfterUnitDeclaredAsync(int fieldMapId, bool collectedInItOnly, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// D-462: єдине місце правила «аркуш знову редагований → матеріалізація» для обробників повернення
/// (відхилення погоджувачем, відкликання, перевідкриття документа).
/// </summary>
/// <remarks>
/// ⛔ Порядок як у переходах періоду (<c>ReopenPeriodHandler</c>): черга в базі — постановка всередині транзакції
/// переходу, останнім оператором; черга поза базою — лише після коміту.
/// </remarks>
public static class SheetMaterializationTrigger
{
    /// <summary>Виклик усередині транзакції переходу: ставить, лише якщо черга приєднується до транзакції.</summary>
    public static Task InsideTransactionAsync(
        IMaterializationScheduler? scheduler, long documentId, int sheetDefId, int periodKey, CancellationToken ct)
        => scheduler is { EnlistsInCallerTransaction: true }
            ? EnqueueAsync(scheduler, documentId, sheetDefId, periodKey, ct)
            : Task.CompletedTask;

    /// <summary>Виклик після коміту переходу: ставить, лише якщо черга НЕ приєднується до транзакції.</summary>
    /// <remarks>The rows of a permit are created here for every kind of queue: they need the locks of the document in their own order.</remarks>
    public static async Task AfterCommitAsync(
        IMaterializationScheduler? scheduler, long documentId, int sheetDefId, int periodKey, CancellationToken ct)
    {
        if (scheduler is null)
        {
            return;
        }

        if (!scheduler.EnlistsInCallerTransaction)
        {
            await EnqueueAsync(scheduler, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);
        }

        await scheduler.CreatePermitRowsAfterSheetReturnAsync(documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);
    }

    // First what is here already, then the sources: they may take minutes, or not answer at all.
    private static async Task EnqueueAsync(IMaterializationScheduler scheduler, long documentId, int sheetDefId, int periodKey, CancellationToken ct)
    {
        await scheduler.EnqueueAfterSheetReturnAsync(documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);
        await scheduler.EnqueueNewestValuesAsync(documentId, periodKey, ct).ConfigureAwait(false);
    }
}

/// <summary>Які переходи періоду потребують задачі матеріалізації.</summary>
/// <remarks>
/// ⛔ Одне правило на всі місця переходу (<c>PeriodStateJob</c>, активація
/// проєкту, перевідкриття періоду): копія в кожному розійшлася б першою ж
/// правкою, і одне місце ставило б задачі, яких інше не ставить.
/// </remarks>
public static class PeriodMaterializationTrigger
{
    /// <summary>
    /// Чи перехід <paramref name="before"/> → <paramref name="after"/> потребує задачі матеріалізації.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>Scheduled → Open/Grace</c> — відкриття: точки, зібрані до нього,
    /// записуються. ⚠ <c>Grace</c> — теж відкриття: після простою задача
    /// станів проходить <c>Scheduled → Open → Grace</c> за один прогін.</item>
    /// <item><c>Scheduled → … → Closed</c> — період закрився, так і не побувши
    /// відкритим між прогонами. Задача нічого не запише, але лишить
    /// <c>SkippedPeriodClosed</c> у журналі покриття — пропуск видно
    /// адміністратору, а не мовчки.</item>
    /// <item><c>Closed → Grace/Open</c> — перевідкриття: підхоплює точки,
    /// раніше пропущені як <c>SkippedPeriodClosed</c>.</item>
    /// </list>
    /// Решта (<c>Open → Grace</c>, <c>Open/Grace → Closed</c>) — ні: період
    /// побував відкритим, і збір уже матеріалізував точки за перетином вікна.
    /// </remarks>
    public static bool Requires(PeriodState before, PeriodState after)
        => (before == PeriodState.Scheduled && after is PeriodState.Open or PeriodState.Grace or PeriodState.Closed)
           || (before == PeriodState.Closed && after is PeriodState.Open or PeriodState.Grace);
}
