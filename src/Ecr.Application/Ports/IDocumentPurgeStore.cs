using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ 29.11 (document-purge card, human about doc 100 "TEST b12 flow (delete after)": "Yes if you don't need it"):
/// deleting ONE document of any state with all its data — facts for the preview and the deletion itself.
/// A mirror of <see cref="IProjectPurgeStore"/> for a document: the project and neighboring documents stay.
/// </summary>
/// <remarks>
/// A separate port, not methods of <see cref="IDocumentDeletionStore"/>: draft deletion has about a dozen test fakes,
/// and each would have to implement a deletion it does not touch.
/// </remarks>
public interface IDocumentPurgeStore
{
    /// <summary>Locks the project of the document (<c>UPDLOCK</c>) to the end of the transaction: the first lock of a deletion.</summary>
    /// <param name="documentId">Document; one that is gone locks nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A move of the project to another version takes its row and then the structure of its documents. A deletion that has the structure and only
    /// then asks for the project is a deadlock with it.
    /// </remarks>
    public Task LockProjectOfAsync(long documentId, CancellationToken ct);

    /// <summary>Що буде видалено і що цьому заважає. <c>null</c> — документа немає.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="lockForDelete">
    /// <c>true</c> — in the deletion transaction: project and document rows under <c>UPDLOCK</c>, so that a parallel
    /// archiving or a new event map does not slip in between the check and the deletion.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentPurgeFacts?> ReadFactsAsync(long documentId, bool lockForDelete, CancellationToken ct);

    /// <summary>
    /// Видаляє документ з усіма даними: задачі документа скасовуються, історія погодження (події, зрізи подання), далі
    /// робочі дані тим самим <see cref="IDocumentDeletionStore.DeleteAsync"/>, що й видалення чернетки, — і рядок
    /// документа. Кличеться всередині транзакції викликача.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки комірок видалено і скільки задач документа скасовано.</returns>
    /// <exception cref="Errors.ConcurrencyConflictException">
    /// 409 <c>purgeConcurrentChange</c>: паралельно з'явився рядок, якого немає у фактах (FK 547), — транзакція
    /// відкочується, нічого не видалено.
    /// </exception>
    public Task<ProjectPurgeResult> PurgeAsync(long documentId, CancellationToken ct);
}

/// <summary>Кількості рядків, що зникнуть разом із документом.</summary>
/// <param name="Cells">Комірки.</param>
/// <param name="CalculationResults">Результати розрахунків документа (і прогонів документа).</param>
/// <param name="CalculationRuns">Прогони САМЕ документа (прогони проєкту лишаються).</param>
/// <param name="CalculationIssues">Проблеми розрахунків документа.</param>
/// <param name="ApprovalEvents">Події погодження.</param>
/// <param name="ApprovalStates">Стани аркуш × період.</param>
/// <param name="SubmissionSnapshots">Зрізи подання.</param>
/// <param name="ChatMessages">Повідомлення чату таблиць.</param>
public sealed record DocumentPurgeCounts(
    long Cells,
    long CalculationResults,
    long CalculationRuns,
    long CalculationIssues,
    long ApprovalEvents,
    long ApprovalStates,
    long SubmissionSnapshots,
    long ChatMessages);

/// <summary>Усе, з чого обробник вирішує, чи документ можна видалити з даними, і що показати людині.</summary>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="ProjectStatus">Стан проєкту.</param>
/// <param name="ProjectIsArchiving">Триває архівація проєкту.</param>
/// <param name="Code">Ключ документа (людина набирає його для підтвердження).</param>
/// <param name="TemplateCode">Код шаблону (може бути <c>null</c> для документів до B74).</param>
/// <param name="Counts">Кількості.</param>
/// <param name="DataMonths">Ключі періодів (<c>yyyyMM</c>) з екземплярами таблиць документа.</param>
/// <param name="ArchivedPeriodKeys">Ключі періодів, дані яких перенесено в архів (<c>arc.*</c>, B69).</param>
/// <param name="Dependants">Інші документи (будь-якого проєкту), що читають цей (B80).</param>
/// <param name="EventMaps">Мапи подій джерела на цей документ (<c>ext.SourceEventMap</c>) — прибрати в Sources.</param>
/// <param name="ApprovedMonths">Ключі періодів із затвердженими аркушами (видаляються без повернення — у журнал).</param>
public sealed record DocumentPurgeFacts(
    int ProjectId,
    string ProjectCode,
    ProjectStatus ProjectStatus,
    bool ProjectIsArchiving,
    string Code,
    string? TemplateCode,
    DocumentPurgeCounts Counts,
    IReadOnlyList<int> DataMonths,
    IReadOnlyList<int> ArchivedPeriodKeys,
    IReadOnlyList<ProjectPurgeDependant> Dependants,
    IReadOnlyList<ProjectPurgeDependant> EventMaps,
    IReadOnlyList<int> ApprovedMonths);
