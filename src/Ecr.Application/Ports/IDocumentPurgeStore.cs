using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ 29.11 (картка document-purge, людина про doc 100 «TEST b12 flow (delete after)»: «Так якщо він тобі не треба»):
/// видалення ОДНОГО документа будь-якого стану з усіма даними — факти для попереднього перегляду й саме видалення.
/// Дзеркало <see cref="IProjectPurgeStore"/> для документа: проєкт і сусідні документи лишаються.
/// </summary>
/// <remarks>
/// Окремий порт, а не методи <see cref="IDocumentDeletionStore"/>: видалення чернетки має десяток тестових підробок,
/// і кожна мусила б реалізувати видалення, якого не торкається.
/// </remarks>
public interface IDocumentPurgeStore
{
    /// <summary>Що буде видалено і що цьому заважає. <c>null</c> — документа немає.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="lockForDelete">
    /// <c>true</c> — у транзакції видалення: рядки проєкту й документа під <c>UPDLOCK</c>, щоб паралельна
    /// архівація чи нова мапа подій не проскочили між перевіркою і видаленням.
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
