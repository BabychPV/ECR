// src/Ecr.Infrastructure/Jobs/RecalculationDocumentLock.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Сесійний <c>sp_getapplock</c> «документ перераховується» — спільний для
/// повного (<see cref="RecalculationJob"/>) і інкрементного
/// (<see cref="FormulaRecalculationJob"/>) перерахунку.
/// </summary>
/// <remarks>
/// ⛔ Обидві задачі пишуть обчислені комірки того самого документа
/// (<c>doc.CellValue</c>, <c>IsCalculated = 1</c>), рахуючи їх ПОЗА транзакцією
/// запису. Без спільного лока повний перерахунок, що прочитав входи до PATCH,
/// перезаписував свіже число інкрементного старішим
/// (<c>FormulaRecalculationDocumentLockTests</c>). Лок на окремому з'єднанні
/// (<see cref="SqlDistributedLock"/>): задача живе кількома транзакціями, і
/// транзакційний лок не накрив би її цілком.
/// </remarks>
public static class RecalculationDocumentLock
{
    /// <summary>
    /// Спостерігач взяття лока для тестів (L2: «N періодів — одне взяття»); задається в async-контексті тесту, тож
    /// паралельні тести його не бачать. У виробничому коді не задається ніколи.
    /// </summary>
    internal static readonly AsyncLocal<Action<long>?> AcquireObserver = new();

    /// <summary>Ресурс <c>sp_getapplock</c> для перерахунку документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <returns>Ім'я ресурсу.</returns>
    public static string Resource(long documentId)
        => string.Create(CultureInfo.InvariantCulture, $"ecr:recalc:doc:{documentId}");

    /// <summary>Скільки задача чекає лок, перш ніж відкластися (O1, I2 ФВ-9.8).</summary>
    /// <remarks>
    /// ⛔ Секунда, а не хвилини. Задача, що чекає лок, ТРИМАЄ СЛОТ виконавця: у
    /// замірі I2 всі 10 потоків Quartz стояли за локом гарячого документа, і
    /// перерахунок проєкту простояв 630 с, не почавшись. Коротке очікування
    /// покриває звичайний випадок (сусідня інкрементна задача пише кілька сотень
    /// мілісекунд), а довгий власник лока (повний перерахунок) — привід звільнити
    /// слот, а не чекати його.
    /// </remarks>
    public static readonly TimeSpan BusyWait = TimeSpan.FromSeconds(1);

    /// <summary>Через скільки відкладена задача пробує знову.</summary>
    /// <remarks>
    /// ✎ integ-recalc-coalesce: для задачі, що не взяла лок документа, це вже не очікування, а запобіжник виконавця без
    /// розбудження (черга в базі); Quartz паркує її до звільнення лока (<see cref="DocumentRecalcWaiters"/>) з
    /// запобіжником <see cref="ParkBackstop"/>.
    /// </remarks>
    public static readonly TimeSpan DeferDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// ✎ integ-recalc-coalesce: запобіжник запаркованої задачі — якщо її не розбудило звільнення лока (власник лока — інший
    /// процес, збій розбудження).
    /// </summary>
    /// <remarks>
    /// ⚠ Довший за <see cref="DeferDelay"/>: у процесі задачу будить звільнення лока, тож запобіжник спрацьовує лише тоді,
    /// коли прогін іде деінде чи довгий — і кожне спрацювання — зайва спроба лока, що тримає потік до <see cref="BusyWait"/>.
    /// </remarks>
    public static readonly TimeSpan ParkBackstop = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Базова пауза перед повтором після вичерпаного очікування блокування даних (<c>ECR-DOC-4091</c>,
    /// <c>lockTimeout</c>); F1 (WW-02).
    /// </summary>
    /// <remarks>
    /// ⚠ Довша за <see cref="DeferDelay"/>: запис комірок уже чекав <c>LockWaitGuard.LockTimeoutMs</c> (15 с), і
    /// повтор за 5 с вдарив би в ту саму зайняту таблицю. Стеля сумарного очікування — <c>JobDeferral.MaxDeferral</c>
    /// (30 хв), тож ~60 повторів замість трьох ретраїв 30/60/120 с.
    /// </remarks>
    public static readonly TimeSpan LockWaitDeferBase = TimeSpan.FromSeconds(20);

    /// <summary>Верхня межа «розсіювання» повтору між документами, с (<see cref="LockWaitDeferDelay"/>).</summary>
    private const int LockWaitJitterSeconds = 10;

    /// <summary>Пауза перед повтором задачі документа, що не дочекалася блокування.</summary>
    /// <param name="documentId">Документ.</param>
    /// <returns><see cref="LockWaitDeferBase"/> + детерміноване розсіювання 0–9 с за номером документа.</returns>
    /// <remarks>
    /// ⚠ Розсіювання за документом, а не <c>Random</c>: десятки задач, що впали в один момент, інакше
    /// вернулися б до тієї самої таблиці в одну секунду; детермінізм — щоб тест міг його перевірити.
    /// </remarks>
    public static TimeSpan LockWaitDeferDelay(long documentId)
        => LockWaitDeferBase + TimeSpan.FromSeconds(Math.Abs(documentId % LockWaitJitterSeconds));

    /// <summary>
    /// Чи виняток — вичерпане очікування блокування даних запису (<c>ECR-DOC-4091</c> з ключем
    /// <c>lockTimeout</c> або сирий <c>SqlException 1222</c> у ланцюжку).
    /// </summary>
    /// <param name="ex">Виняток задачі.</param>
    /// <returns><c>true</c> — зайнятість, що минає.</returns>
    /// <remarks>
    /// ⚠ За кодом і ключем каталогу, не за текстом: той самий <c>ECR-DOC-4091</c> несе й «аркуш подається»
    /// та «структуру змінено» — їх розбирають окремо (<c>FormulaRecalculationJob.IsSheetBeingSubmitted</c>).
    /// </remarks>
    public static bool IsLockWaitTimeout(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var tagged = ex is Ecr.Application.Errors.ConcurrencyConflictException busy
                     && busy.ErrorCode == Ecr.Domain.Errors.ErrorCodes.SheetBusy
                     && busy.Details?.GetValueOrDefault("messageKey") is LockWaitGuard.MessageKey;

        return tagged || LockWaitGuard.FindLockWaitTimeout(ex) is not null;
    }

    /// <summary>Бере ексклюзивний лок документа, чекаючи не довше за <paramref name="timeout"/>.</summary>
    /// <param name="db">Контекст задачі — джерело рядка з'єднання.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="timeout">Скільки чекати (задачі — <see cref="BusyWait"/>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="periods">
    /// ✎ integ-recalc-coalesce: періоди, які рахує задача, — для довговічної позначки (<see cref="DocumentRecalcMarks"/>);
    /// <c>null</c> чи порожньо — без позначки (річний прогін, перелік періодів невідомий до старту).
    /// </param>
    /// <returns><c>null</c> — лок не потрібен (документа немає, не SQL Server).</returns>
    /// <exception cref="JobDeferredException">
    /// Не дочекалися: документ рахує інша задача. Виконавець (<c>JobWorker</c>,
    /// <c>QuartzJobAdapter</c>) повертає задачу в чергу БЕЗ спроби ретраю і звільняє слот — перерахунок не пропускається
    /// мовчки й не вичерпує ретраїв, скільки б не тривав чужий прогін. ✎ integ-recalc-coalesce: виняток несе документ і
    /// номер звільнення (<see cref="JobDeferredException.DocumentId"/>) — Quartz паркує задачу до звільнення лока
    /// (<see cref="DocumentRecalcWaiters"/>), а не на фіксовані <see cref="DeferDelay"/>; позначку «змінено під час
    /// прогону» піднято в базі ДО винятку.
    /// </exception>
    public static async Task<DocumentRecalcLease?> AcquireAsync(
        EcrDbContext db, long documentId, TimeSpan timeout, CancellationToken ct, IReadOnlyCollection<int>? periods = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (documentId <= 0 || !db.Database.IsSqlServer())
        {
            return null;
        }

        // ⛔ Лише ПОЗА транзакцією — лок «зовнішній», береться першим. Він живе на
        // ОКРЕМОМУ з'єднанні, тож очікування «applock ↔ рядкові блокування»
        // SQL Server дедлоком не бачить: сесія, що вже тримає блокування даних
        // документа й стала в чергу за цим локом, поки власник лока на робочому
        // з'єднанні чекає ті самі рядки, висіла б до таймауту (15 хв). Тому брати
        // його дозволено лише до першої транзакції задачі; PATCH, імпорт,
        // подання й публікація версії шаблону його не беруть узагалі
        // (`RecalculationDocumentLockCallersTests`, `FormulaRecalculationDocumentLockTests`).
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException(
                "Лок перерахунку документа береться лише поза транзакцією: усередині вона могла б тримати блокування, яких чекає власник лока.");
        }

        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("Немає рядка з'єднання для лока документа.");

        AcquireObserver.Value?.Invoke(documentId);

        // ⚠ Номер звільнення — ДО спроби: звільнення між невдалою спробою і паркуванням будить задачу одразу.
        var generation = DocumentRecalcWaiters.Generation(documentId);
        var held = await SqlDistributedLock
            .AcquireAsync(connectionString, Resource(documentId), timeout, ct)
            .ConfigureAwait(false);

        var marked = periods is { Count: > 0 };
        if (held is null)
        {
            // ⛔ Позначка «змінено під час прогону» — у базі, ДО відкладення: процес, що зникне разом із запаркованою
            // задачею, не забере правку з собою (DocumentRecalcMarkSweeper).
            if (marked)
            {
                await DocumentRecalcMarks.MarkAsync(connectionString, documentId, periods!, ct).ConfigureAwait(false);
            }

            throw new JobDeferredException(
                DeferDelay,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Документ {documentId} перераховує інша задача; задача чекає звільнення лока."),
                Resource(documentId))
            {
                DocumentId = documentId,
                ReleaseGeneration = generation,
            };
        }

        try
        {
            // Позначка прогону: процес, що зникне посеред прогону, лишить її — прибиральник поставить перерахунок знову.
            var own = marked
                ? await DocumentRecalcMarks.MarkAsync(connectionString, documentId, periods!, ct).ConfigureAwait(false)
                : null;
            return new DocumentRecalcLease(held, connectionString, documentId, own);
        }
        catch
        {
            await held.DisposeAsync().ConfigureAwait(false);
            DocumentRecalcWaiters.Release(documentId);
            throw;
        }
    }
}

/// <summary>
/// ✎ integ-recalc-coalesce: взятий лок перерахунку документа. Звільнення: (1) знімає позначки, поставлені цим прогоном
/// (піднята під час прогону — лишається наступному), (2) звільняє <c>sp_getapplock</c>, (3) будить задачі документа, що
/// чекали лок у цьому процесі (<see cref="DocumentRecalcWaiters"/>).
/// </summary>
public sealed class DocumentRecalcLease : IAsyncDisposable
{
    private readonly SqlDistributedLock held;
    private readonly string connectionString;
    private readonly IReadOnlyDictionary<int, long>? own;
    private bool released;

    internal DocumentRecalcLease(
        SqlDistributedLock held, string connectionString, long documentId, IReadOnlyDictionary<int, long>? own)
    {
        this.held = held;
        this.connectionString = connectionString;
        DocumentId = documentId;
        this.own = own;
    }

    /// <summary>Документ.</summary>
    public long DocumentId { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (released)
        {
            return;
        }

        released = true;
        try
        {
            if (own is { Count: > 0 })
            {
                try
                {
                    await DocumentRecalcMarks.ClearOwnAsync(connectionString, DocumentId, own, CancellationToken.None)
                        .ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Незнята позначка — лише зайвий перерахунок прибиральника (SkipIfFresh), не втрата.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
        finally
        {
            await held.DisposeAsync().ConfigureAwait(false);
            DocumentRecalcWaiters.Release(DocumentId);
        }
    }
}

/// <summary>
/// Задача не може виконуватися ЗАРАЗ (ресурс зайнятий) і просить виконавця
/// повернути її в чергу через <see cref="Delay"/>, звільнивши слот.
/// </summary>
/// <remarks>
/// ⛔ Не провал і не ретрай: спроба (<c>Attempt</c>, <c>RetryAttemptKey</c>) не
/// збільшується, <c>JobRetryPolicy</c> цей виняток не бачить. Інакше задача, що
/// чесно чекає довгий повний перерахунок, вичерпала б ретраї й упала б <c>Failed</c>.
/// Межа відкладень — окрема: <see cref="JobDeferral.MaxDeferral"/> від першого.
/// </remarks>
/// <param name="delay">Через скільки повторити.</param>
/// <param name="message">Причина — для журналу.</param>
/// <param name="resource">Зайнятий ресурс (ім'я лока) — у конверт <see cref="JobDeferral.ExhaustedKey"/>.</param>
public sealed class JobDeferredException(TimeSpan delay, string message, string? resource = null) : Exception(message)
{
    /// <summary>Через скільки задачу варто спробувати знову.</summary>
    public TimeSpan Delay { get; } = delay;

    /// <summary>Зайнятий ресурс; <c>null</c> — не названо.</summary>
    public string? Resource { get; } = resource;

    /// <summary>
    /// ✎ integ-recalc-coalesce: задача не взяла лок ЦЬОГО документа — виконавець може запаркувати її до звільнення лока
    /// (<see cref="DocumentRecalcWaiters"/>); <c>null</c> — інший ресурс, лише <see cref="Delay"/>.
    /// </summary>
    public long? DocumentId { get; init; }

    /// <summary>Номер звільнення лока, прочитаний ДО спроби (<see cref="DocumentRecalcWaiters.Generation"/>).</summary>
    public long ReleaseGeneration { get; init; }
}

/// <summary>
/// ✎ PSS-04 (<c>D-561</c>): крок задачі зроблено і закомічено, задача продовжується НАСТУПНИМ кроком — той самий рядок
/// черги знову стає <c>Queued</c> з <see cref="PayloadJson"/> (<see cref="Ecr.Application.Ports.IJobQueue.ContinueAsync"/>).
/// </summary>
/// <remarks>
/// ⛔ Не провал і не відкладення: спроба не рахується, відлік стелі відкладень починається з нуля, межа тривалості
/// (<c>Jobs:Workers:MaxDuration</c>) діє на КРОК. Між кроками лок документа й місце виконавця вільні — інші задачі
/// документа (правка комірки) ідуть між місяцями. Кидає лише задача, якій черга дала оренду
/// (<see cref="Ecr.Application.Ports.IJobQueue.SupportsContinuation"/>); Quartz її не бачить.
/// </remarks>
/// <param name="payloadJson">Тіло наступного кроку.</param>
/// <param name="delay">Відкласти наступний крок (поступитися задачам документа, що чекають).</param>
/// <param name="settleThrough">Останній зроблений період: запарковані задачею до нього включно — зроблено.</param>
public sealed class JobContinuedException(string payloadJson, TimeSpan delay, int settleThrough)
    : Exception("Крок задачі зроблено; задача продовжується наступним кроком.")
{
    /// <summary>Тіло наступного кроку.</summary>
    public string PayloadJson { get; } = payloadJson;

    /// <summary>Відкласти наступний крок.</summary>
    public TimeSpan Delay { get; } = delay;

    /// <summary>Останній зроблений період ланцюжка.</summary>
    public int SettleThrough { get; } = settleThrough;
}
