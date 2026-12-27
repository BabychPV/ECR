using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>Deleting a draft document (right <c>Document.Delete</c>).</summary>
/// <remarks>
/// A separate port, not two methods in <see cref="IDocumentStore"/>: that one has about a dozen
/// test fakes, and each would have to implement a deletion it does not touch.
/// All methods are called inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.
/// </remarks>
public interface IDocumentDeletionStore
{
    /// <summary>
    /// Читає стани аркушів документа під блокуванням діапазону до кінця транзакції,
    /// щоб паралельне подання не встигло між перевіркою «чернетка» і видаленням.
    /// </summary>
    public Task<DocumentWorkflowFacts> LockWorkflowFactsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Стан проєкту документа і періоди, у яких документ має дані (комірки чи значення PI за
    /// вікном рядка), — періоди під <c>UPDLOCK</c> до кінця транзакції.
    /// </summary>
    /// <remarks>
    /// ⛔ R9-F3 / F3-01: видалення стирає дані за ВСІМА періодами документа, тож «закритий період
    /// блокує всіх» (02c A7) і архів проєкту діють і тут. Блокування — той самий <c>UPDLOCK</c>,
    /// що бере <c>ClosedPeriodGuard</c>: паралельне закриття періоду не проскочить між
    /// перевіркою й видаленням. Кличеться ДО <see cref="LockWorkflowFactsAsync"/> — порядок
    /// «період → стан аркуша», як у <c>Recall</c>/<c>Reopen</c>.
    /// </remarks>
    public Task<DocumentFreezeFacts> LockFreezeFactsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, AC-5): the same for owner mode — the period's "data" is only HUMAN (the <c>aud</c> ∪ <c>arc</c>
    /// edit log, including what was carried over by migration); recalculation and collection are reproducible and do not block deletion.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування (транзакції).</param>
    public Task<DocumentFreezeFacts> LockHumanFreezeFactsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, R1): людські правки документа, зроблені НЕ <paramref name="exceptUserId"/>, — чиї дані втратяться
    /// (людина × аркуш × таблиця × період), за всі періоди.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="exceptUserId">Хто видаляє (власні правки не рахуються).</param>
    /// <param name="ct">Токен скасування (транзакції).</param>
    public Task<DocumentLostData> FindLostDataAsync(long documentId, int exceptUserId, CancellationToken ct);

    /// <summary>Видаляє документ і всі його робочі дані.</summary>
    /// <returns>Скільки комірок видалено — для сліду в журналі безпеки.</returns>
    public Task<int> DeleteAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ PSS-15 (огляд L-new-1, D-562): якщо документ — ДЖЕРЕЛО прямого посилання (✎ P4: шаблон-джерело <c>DOCVALUE</c>; зв'язку
    /// <c>cfg.DocumentSourceBinding</c> знято), торкається документів-споживачів (<c>doc.Document.ModifiedAt</c>): після видалення джерела
    /// нічний перерахунок інакше не бачить зміни входу споживача (документа-джерела вже немає, щоб у ньому шукати зміни).
    /// </summary>
    /// <param name="documentId">Документ, що видаляється (кличеться ДО <see cref="DeleteAsync"/>: шаблон — за екземплярами).</param>
    /// <param name="userId">Хто видаляє.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Токен скасування (транзакції).</param>
    /// <returns>Скільки споживачів позначено; 0 — документ не джерело.</returns>
    public Task<int> TouchSourceConsumersAsync(long documentId, int userId, DateTime utcNow, CancellationToken ct);
}

/// <summary>✎ 3c (R1): дані інших людей, що зникнуть із документом.</summary>
/// <param name="TotalEdits">Скільки правок усього.</param>
/// <param name="Rows">Рядки (не більше <see cref="MaxRows"/>).</param>
/// <param name="Truncated">Рядків більше, ніж віддано.</param>
public sealed record DocumentLostData(long TotalEdits, IReadOnlyList<DocumentLostDataRow> Rows, bool Truncated)
{
    /// <summary>Row ceiling in the refusal.</summary>
    public const int MaxRows = 50;

    /// <summary>No one else's data.</summary>
    public static readonly DocumentLostData None = new(0, [], false);

    /// <summary>What one reader is told: the first <see cref="MaxRows"/> rows he sees, and the edits of all the others he does not.</summary>
    /// <param name="sees">Whether the reader sees the table of the row in its month.</param>
    /// <returns>The total stays that of the document: all of it is lost.</returns>
    public (DocumentLostData Seen, long HiddenEdits) For(Func<DocumentLostDataRow, bool> sees)
    {
        var seen = Rows.Where(sees).ToList();
        return (
            this with { Rows = [.. seen.Take(MaxRows)], Truncated = Truncated || seen.Count > MaxRows },
            Rows.Sum(r => r.Edits) - seen.Sum(r => r.Edits));
    }
}

/// <summary>Правки однієї людини в таблиці за період.</summary>
/// <param name="UserId">Хто вносив.</param>
/// <param name="DisplayName">Ім'я; <c>null</c> — користувача немає.</param>
/// <param name="SheetCode">Аркуш; <c>null</c> — рядка таблиці вже немає.</param>
/// <param name="TableCode">Таблиця; <c>null</c> — рядка таблиці вже немає.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Edits">Скільки правок.</param>
public sealed record DocumentLostDataRow(
    int UserId, string? DisplayName, string? SheetCode, string? TableCode, int PeriodKey, long Edits);

/// <summary>Усе, з чого домен вирішує, чи документ — чернетка.</summary>
/// <param name="SheetStates">Стани аркуш × період.</param>
/// <param name="HasWorkflowHistory">Є події погодження або зрізи подання.</param>
public sealed record DocumentWorkflowFacts(
    IReadOnlyCollection<ApprovalState> SheetStates, bool HasWorkflowHistory);

/// <summary>Усе, з чого обробник вирішує, чи дані документа ще не заморожено.</summary>
/// <param name="ProjectStatus">Стан проєкту документа.</param>
/// <param name="IsArchiving">Чи триває архівація проєкту.</param>
/// <param name="PeriodsWithData">Періоди проєкту, у яких документ має дані.</param>
public sealed record DocumentFreezeFacts(
    ProjectStatus ProjectStatus, bool IsArchiving, IReadOnlyList<Period> PeriodsWithData);
