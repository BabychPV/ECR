// src/Ecr.Application/Ports/IEditAssignmentManagementStore.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Store for managing month handovers (EA-C): reading and changing <c>doc.EditAssignment</c> with
/// a row lock for state transitions.
/// </summary>
/// <remarks>
/// ⚠ NOT what the cell-write decision reads (<c>AccessDecisionService</c>, EA-2): this is a port
/// HUMAN actions (hand over, fill, validate, return, withdraw).
/// ⛔ All "ForUpdate" methods — only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>:
/// the <c>UPDLOCK</c> lock is held until commit, and it is what makes "checked the state — changed it"
/// atomic (and serializes "Filled" with the re-check of the write under the gate, EA-2).
/// </remarks>
public interface IEditAssignmentManagementStore
{
    /// <summary>Документ як посилання для авторизації; <c>null</c> — документа немає.</summary>
    public Task<EditAssignmentDocumentRef?> FindDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// D-443: рядок документа (відстежуваний) під <c>UPDLOCK, ROWLOCK</c> — для передачі власника. Викликається
    /// ВСЕРЕДИНІ транзакції; немає — <c>null</c>.
    /// </summary>
    public Task<Document?> FindDocumentForOwnerChangeAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ BL-3: скільки аркушів документа (за будь-який період, копії включно) зараз ПОДАНО (<c>Submitted</c>). Викликається
    /// ВСЕРЕДИНІ транзакції передачі власника: стани документа читаються під <c>UPDLOCK, HOLDLOCK</c> до коміту, тож
    /// подання, що прийде одночасно з передачею, чекатиме її коміту й не проскочить між перевіркою і зміною власника.
    /// </summary>
    public Task<int> CountSubmittedSheetsForOwnerChangeAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Блокує рядок документа (<c>UPDLOCK</c>) до коміту транзакції; <c>false</c> — документа вже немає.
    /// Створення/зміна передачі йде під цим блокуванням: видалення документа (воно бере те саме)
    /// не може проскочити між перевіркою і вставкою (аудит P2).
    /// </summary>
    public Task<bool> LockDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Locks the handover assignee rows (<c>UPDLOCK</c>) until commit. Called right after taking the handover
    /// row: lock order structure → header → sheet-edit → assignment → recipients (EA-B).
    /// </summary>
    public Task LockRecipientsAsync(long assignmentId, CancellationToken ct);

    /// <summary>
    /// Limits waiting for locks in the current transaction (<c>SET LOCK_TIMEOUT</c>): an exhausted wait is
    /// translated by <c>UnitOfWork</c> into <c>409 ECR-DOC-4091</c> instead of hanging until <c>CommandTimeout</c>.
    /// </summary>
    public Task LimitLockWaitAsync(CancellationToken ct);

    /// <summary>Чи є передача цього зрізу (читання без блокування).</summary>
    public Task<bool> SliceExistsAsync(long documentId, string sliceKey, CancellationToken ct);

    /// <summary>Document handover by slice key — with a lock, tracked; <c>null</c> if none.</summary>
    public Task<EditAssignment?> FindBySliceKeyForUpdateAsync(long documentId, string sliceKey, CancellationToken ct);

    /// <summary>Users by identifiers (not deleted and disabled); those absent are not returned in the result.</summary>
    public Task<IReadOnlyDictionary<int, EditAssignmentUserRef>> GetUsersAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>Search of active users by part of name/login; without email and SID.</summary>
    public Task<IReadOnlyList<EditAssignmentUserRef>> SearchCandidatesAsync(string query, int skip, int take, CancellationToken ct);

    /// <summary>
    /// Handovers related to a user: as an assignee (assignee rows) and as an owner
    /// (delegator or document author). Only rows that concern the user themselves.
    /// </summary>
    public Task<IReadOnlyList<MyEditAssignmentRow>> ListMineAsync(
        int userId, long? documentId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (AC-12): те саме плюс передачі, що ЧЕКАЮТЬ погодження (усі виконавці надіслали), у проєктах
    /// <paramref name="reviewedProjectIds"/> — для суперкористувача погодження; рядки з <c>IsOwnerOf = false</c>.
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="documentId">Документ; <c>null</c> — усі.</param>
    /// <param name="reviewedProjectIds">Проєкти режиму власника, де користувач погоджує будь-що.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<MyEditAssignmentRow>> ListMineAsync(
        int userId, long? documentId, IReadOnlyCollection<int> reviewedProjectIds, CancellationToken ct)
        => ListMineAsync(userId, documentId, ct);

    /// <summary>The same with the handovers that wait for acceptance in single documents, where the person accepts in place of the owner.</summary>
    /// <param name="userId">The person.</param>
    /// <param name="documentId">Document; <c>null</c> - all.</param>
    /// <param name="reviewedProjectIds">Projects where the person accepts in every document.</param>
    /// <param name="reviewedDocumentIds">Documents where the person accepts in place of the owner.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<MyEditAssignmentRow>> ListMineAsync(
        int userId, long? documentId, IReadOnlyCollection<int> reviewedProjectIds, IReadOnlyCollection<long> reviewedDocumentIds,
        CancellationToken ct);
}

/// <summary>Документ для перевірки прав керування передачами.</summary>
/// <param name="Id">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="BusinessKey">Бізнес-ключ (для листів і «Моїх задач»).</param>
/// <param name="CreatedByUserId">Автор документа («власник»).</param>
/// <param name="ProjectStatus">Стан проєкту (архів — лише читання).</param>
/// <param name="IsArchiving">Проєкт архівується.</param>
/// <param name="PeriodKind">Kind of the periods of the project: 202602 is a month, a quarter or a year.</param>
public sealed record EditAssignmentDocumentRef(
    long Id, int ProjectId, string BusinessKey, int CreatedByUserId, ProjectStatus ProjectStatus, bool IsArchiving,
    PeriodKind PeriodKind = PeriodKind.Monthly);

/// <summary>Користувач для відображення в передачі (без SID і без даних автентифікації).</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="DisplayName">Відображуване ім'я.</param>
/// <param name="Email">Адреса для листа; може бракувати.</param>
/// <param name="IsActive">Не вимкнений.</param>
/// <param name="IsWindowsAccount">
/// Domain (AD) account: its groups from the session token are unknown, so "does not see the document" by a profile without
/// groups for it is only "unknown" (P-02).
/// </param>
public sealed record EditAssignmentUserRef(
    int Id, string DisplayName, string? Email, bool IsActive, bool IsWindowsAccount = false);

/// <summary>Рядок «Моїх задач»: передача з позиції користувача.</summary>
/// <param name="AssignmentId">Передача.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт (для перевірки видимості).</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="SheetCode">Код аркуша зрізу.</param>
/// <param name="TableCode">Код таблиці зрізу.</param>
/// <param name="MonthNumber">Місяць зрізу.</param>
/// <param name="PeriodKey">Період зрізу.</param>
/// <param name="IsExclusive">Ексклюзивна.</param>
/// <param name="Note">Інструкція виконавцям.</param>
/// <param name="DelegatedByUserId">Хто передав.</param>
/// <param name="DelegatedByDisplayName">Ім'я того, хто передав.</param>
/// <param name="ValidationStatus">Валідація зрізу.</param>
/// <param name="MyStatus">Стан самого користувача як виконавця; <c>null</c> — не виконавець.</param>
/// <param name="MyReturnReason">Причина повернення (лише для себе).</param>
/// <param name="MyStatusChangedAt">Коли змінився власний стан.</param>
/// <param name="IsOwnerOf">Користувач — делегатор або автор документа.</param>
/// <param name="RecipientCount">Кількість виконавців (без імен).</param>
/// <param name="FilledCount">Скільки виконавців заповнили.</param>
/// <param name="Version">Версія передачі (для <c>baseVersion</c>).</param>
/// <param name="Level">Рівень учасника (D-443): «мені на заповнення» й «очікує валідації» — лише <c>Write</c>.</param>
public sealed record MyEditAssignmentRow(
    long AssignmentId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    string? SheetCode,
    string? TableCode,
    byte? MonthNumber,
    int? PeriodKey,
    bool IsExclusive,
    string? Note,
    int DelegatedByUserId,
    string DelegatedByDisplayName,
    EditAssignmentValidationStatus ValidationStatus,
    EditAssignmentRecipientStatus? MyStatus,
    string? MyReturnReason,
    DateTime? MyStatusChangedAt,
    bool IsOwnerOf,
    int RecipientCount,
    int FilledCount,
    byte[] Version,
    GrantLevel Level = GrantLevel.Write)
{
    /// <summary>
    /// ✎ P-1129-ACCESS (3a): власник документа (<c>Document.CreatedByUserId</c>) — видимість рядка в режимі власника;
    /// <c>null</c> — невідомий (у режимі власника — закрито).
    /// </summary>
    public int? DocumentOwnerUserId { get; init; }

    /// <summary>✎ P-1129-ACCESS (AC-12): строк дії передачі (UTC); <c>null</c> — безстроково.</summary>
    public DateTime? ExpiresAt { get; init; }
}
