// src/Ecr.Application/Ports/IApprovalQueueStore.cs
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання для черги «До погодження» (ФВ-12.5): кандидати — подані аркуші; рішення, чи може їх затвердити
/// поточний користувач, приймає обробник правилом <c>EditRules.CanApprove</c> (те саме, що в затвердженні).
/// </summary>
public interface IApprovalQueueStore
{
    /// <summary>
    /// Проєкти, у яких взагалі можливе затвердження (не архівні й не в архівації), з кодом шаблону.
    /// Таблиця мала: один запит, без звернень на проєкт.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ApprovalQueueProject>> ListProjectsAsync(CancellationToken ct);

    /// <summary>Усі чинні маршрути погодження з кроками й кодами ролей кроків — одним зверненням.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<ApprovalQueueRoutes> ListActiveRoutesAsync(CancellationToken ct);

    /// <summary>
    /// Подані аркуші проєктів <paramref name="projectIds"/> за давністю подання (від найдавнішого), після
    /// <paramref name="after"/>, не більше <paramref name="take"/>.
    /// </summary>
    /// <param name="projectIds">Проєкти, документи яких бачить викликач.</param>
    /// <param name="requireIncludedSheet">
    /// Аркуш має бути у складі документа (<c>IsIncluded</c>) — лише для читача з обмеженнями нижче проєкту
    /// (як <c>RequireSheetVisibleAsync</c>); без обмежень — не перевіряється, як і в затвердженні.
    /// </param>
    /// <param name="after">Курсор (виключно); <c>null</c> — з початку.</param>
    /// <param name="take">Розмір порції.</param>
    /// <param name="participatedDocumentIds">
    /// D-444 (AN-131): документи, відкриті викликачеві наданням учасника, — кандидати ДОДАТКОВО до проєктів
    /// <paramref name="projectIds"/>; порожньо — лише проєкти (попередній предикат).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3a, AC-12): те саме плюс ВЛАСНІ документи викликача в проєктах режиму власника, де він бачить
    /// лише свої (<paramref name="owned"/>), — тим самим запитом. Legacy кличе перевантаження без них.
    /// </summary>
    /// <param name="projectIds">«Повні» проєкти викликача.</param>
    /// <param name="requireIncludedSheet">Аркуш у складі документа (див. перевантаження без <paramref name="owned"/>).</param>
    /// <param name="after">Курсор (виключно); <c>null</c> — з початку.</param>
    /// <param name="take">Розмір порції.</param>
    /// <param name="participatedDocumentIds">Документи-надання (D-444).</param>
    /// <param name="owned">Проєкти «лише власні документи» і власник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, OwnedDocumentsScope owned, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, AC-17): передачі, у яких <paramref name="userId"/> — виконавець (рівень ≥ <c>Write</c>; і прострочені
    /// чи з недійсним делегатором), у документах сторінки: його власну роботу черга йому не пропонує.
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="documentIds">Документи кандидатів.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<Security.ParticipationGrant>>> ListOwnWorkAsync(
        int userId, IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>
    /// ✎ B79 (Q13): які з поданих рядків стану сторінки черги мають позначку «перераховано після подання» — те саме
    /// правило, що <c>sheets[].recalculatedAfterSubmission</c> картки документа (запис журналу
    /// <c>SheetRecalc / RecalculatedAfterSubmission</c>, пізніший за останнє подання). ОДИН запит на сторінку.
    /// </summary>
    /// <param name="stateIds">Ключі стану (<see cref="ApprovalQueueCandidate.StateId"/>) рядків сторінки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Підмножина <paramref name="stateIds"/> з позначкою.</returns>
    public Task<IReadOnlySet<long>> ListRecalculatedAfterSubmissionAsync(
        IReadOnlyCollection<long> stateIds, CancellationToken ct);

    /// <summary>
    /// ✎ D-449 («Повернуто на доопрацювання» у «My tasks»): аркуші, повернені на доопрацювання — відхилені погоджувачем
    /// (<c>Rejected</c>) або повернені в роботу (<c>Draft</c>, остання подія журналу — <c>Reopen</c>; відкликання автором — ні),
    /// документів, де <paramref name="userId"/> — власник чи останній подавач аркуша (у проєктах
    /// <paramref name="ownedProjectIds"/>), або документів <paramref name="participatedDocumentIds"/>; від найдавнішого
    /// повернення, після <paramref name="after"/>, не більше <paramref name="take"/>.
    /// </summary>
    /// <remarks>
    /// Окремого порту немає навмисно: та сама пара «аркуш × період» з <c>wf.ApprovalState</c>, ті самі проєкти
    /// (<see cref="ListProjectsAsync"/> — архівний проєкт повторно не подається) і той самий keyset. Чия це задача й чи
    /// видно аркуш — вирішує обробник (<c>ListMyReturnedSheetsHandler</c>), сховище лише звужує кандидатів.
    /// </remarks>
    /// <param name="userId">Викликач (власник — <c>Document.CreatedByUserId</c>, D-443: власника можна передати).</param>
    /// <param name="ownedProjectIds">Проєкти, документи яких викликач бачить за ролями.</param>
    /// <param name="requireIncludedSheet">
    /// Аркуш має бути у складі документа (<c>IsIncluded</c>) — для читача з обмеженнями нижче проєкту, як у черзі.
    /// </param>
    /// <param name="after">Курсор (виключно); <c>null</c> — з початку.</param>
    /// <param name="take">Розмір порції.</param>
    /// <param name="participatedDocumentIds">Документи, де викликач має діюче надання учасника.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ReturnedSheetCandidate>> ListReturnedAsync(
        int userId,
        IReadOnlyCollection<int> ownedProjectIds,
        bool requireIncludedSheet,
        ReturnedSheetsCursor? after,
        int take,
        IReadOnlyCollection<long> participatedDocumentIds,
        CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): версія шаблону документа іншого (не основного) шаблону проєкту за період —
    /// <c>doc.fn_TemplateVersionOf</c>; черга бере знімок і маршрут цієї версії, а не версії основного шаблону.
    /// </summary>
    public Task<int?> TemplateVersionOfAsync(int projectId, int templateId, int periodKey, CancellationToken ct)
        => throw new NotSupportedException("Версія пари проєкт × шаблон (B74) не реалізована цим сховищем.");
}

/// <summary>Проєкт для черги.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="TemplateVersionId">Версія шаблону проєкту.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="Status">Статус проєкту.</param>
/// <param name="IsArchiving">Іде архівація.</param>
/// <param name="MultiVersion">RPT-STABLE B2: частина періодів проєкту на іншій версії шаблону (шкала версій).</param>
/// <param name="PrimaryTemplateId">✎ B74 P3 (D-576): основний шаблон проєкту (шаблон <paramref name="TemplateVersionId"/>).</param>
public sealed record ApprovalQueueProject(
    int ProjectId, string ProjectCode, int TemplateVersionId, string TemplateCode, ProjectStatus Status, bool IsArchiving,
    bool MultiVersion = false, int? PrimaryTemplateId = null);

/// <summary>Чинні маршрути з кроками й кодами ролей.</summary>
/// <param name="Routes">Маршрути з кроками.</param>
/// <param name="RoleCodes">Код ролі за її ідентифікатором (ролі кроків).</param>
public sealed record ApprovalQueueRoutes(
    IReadOnlyList<ApprovalRoute> Routes, IReadOnlyDictionary<int, string> RoleCodes)
{
    /// <summary>✎ B155: шаблон версії — для маршрутів шаблону (лише версії, на які посилаються проєкти й документи).</summary>
    public IReadOnlyDictionary<int, int> VersionTemplates { get; init; } = new Dictionary<int, int>();

    /// <summary>✎ B155: вбудована загальна роль <c>Approver</c>; <c>null</c> — її немає.</summary>
    public int? GeneralApproverRoleId { get; init; }
}

/// <summary>Подана пара «аркуш × період» документа.</summary>
/// <param name="StateId">Ключ стану (тай-брейк порядку).</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="SubmittedAt">Момент подання (UTC); порядок і курсор.</param>
/// <param name="SubmittedByUserId">Хто подав.</param>
/// <param name="SubmittedByDisplayName">Ім'я того, хто подав; <c>null</c> — користувача немає.</param>
/// <param name="CurrentStepId">Збережений крок маршруту.</param>
public sealed record ApprovalQueueCandidate(
    long StateId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    int SheetDefId,
    int PeriodKey,
    DateTime SubmittedAt,
    int? SubmittedByUserId,
    string? SubmittedByDisplayName,
    int? CurrentStepId)
{
    /// <summary>Копія аркуша (RS); <c>null</c> — оригінал.</summary>
    public long? SheetCopyId { get; init; }

    /// <summary>✎ B74 P3 (D-576): шаблон документа (<c>Document.TemplateId</c>); <c>null</c> — основний шаблон проєкту.</summary>
    public int? DocumentTemplateId { get; init; }

    /// <summary>
    /// ✎ P-1129-ACCESS (3a): власник документа (<c>Document.CreatedByUserId</c>); <c>null</c> — невідомий (у режимі
    /// власника — закрито).
    /// </summary>
    public int? DocumentOwnerUserId { get; init; }

    /// <summary>✎ fx-live-leftovers-2 (AC-3): назва документа (<c>Document.NameL10n</c>); <c>null</c> — назви немає.</summary>
    public Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n { get; init; }
}

/// <summary>✎ P-1129-ACCESS (3a): власні документи користувача в проєктах режиму власника (без ViewAll).</summary>
/// <param name="UserId">Власник (<c>Document.CreatedByUserId</c>).</param>
/// <param name="ProjectIds">Проєкти «лише власні документи».</param>
public sealed record OwnedDocumentsScope(int UserId, IReadOnlyCollection<int> ProjectIds);

/// <summary>Позиція в порядку черги: момент подання (тики UTC) і ключ стану.</summary>
/// <param name="SubmittedAtTicks">Тики моменту подання.</param>
/// <param name="StateId">Ключ стану.</param>
public sealed record ApprovalQueueCursor(long SubmittedAtTicks, long StateId);

/// <summary>Відхилена пара «аркуш × період» документа.</summary>
/// <param name="StateId">Ключ стану (тай-брейк порядку).</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="DocumentNameL10n">Назва документа; <c>null</c> — не задана.</param>
/// <param name="OwnerUserId">Власник документа.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="ReturnedAt">Коли повернуто (UTC); порядок і курсор.</param>
/// <param name="ReturnedByDisplayName">Хто повернув; <c>null</c> — користувача немає.</param>
/// <param name="Reason">Причина повернення.</param>
public sealed record ReturnedSheetCandidate(
    long StateId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    LocalizedText? DocumentNameL10n,
    int OwnerUserId,
    int SheetDefId,
    int PeriodKey,
    DateTime ReturnedAt,
    string? ReturnedByDisplayName,
    string Reason)
{
    /// <summary>Останній подавач аркуша за період (<c>ApprovalState.SubmittedByUserId</c>; ставить лише подання).</summary>
    public int? SubmittedByUserId { get; init; }

    /// <summary>Хто повернув; <c>null</c> — невідомо.</summary>
    public int? ReturnedByUserId { get; init; }

    /// <summary>Вид повернення.</summary>
    public ReturnKind Kind { get; init; } = ReturnKind.Rejected;

    /// <summary>Копія аркуша (RS); <c>null</c> — оригінал.</summary>
    public long? SheetCopyId { get; init; }

    /// <summary>✎ B74 P3 (D-576): шаблон документа (<c>Document.TemplateId</c>); <c>null</c> — основний шаблон проєкту.</summary>
    public int? DocumentTemplateId { get; init; }
}

/// <summary>✎ D-449: вид повернення на доопрацювання.</summary>
public enum ReturnKind
{
    /// <summary>Відхилення погоджувачем (<c>Rejected</c>).</summary>
    Rejected = 1,

    /// <summary>Повернення в роботу правом <c>Document.Reopen</c> (<c>Draft</c>, остання подія — <c>Reopen</c>).</summary>
    Reopened = 2,
}

/// <summary>Позиція в порядку блоку: момент повернення (тики UTC) і ключ стану.</summary>
/// <param name="ReturnedAtTicks">Тики моменту повернення.</param>
/// <param name="StateId">Ключ стану.</param>
public sealed record ReturnedSheetsCursor(long ReturnedAtTicks, long StateId);
