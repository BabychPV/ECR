// src/Ecr.Application/Documents/EditAssignments/TransferDocumentOwnerHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.EditAssignments;

/// <summary>
/// Передача власності документа (D-443, AN-130): власник (<c>Document.CreatedByUserId</c>) або менеджер проєкту
/// призначає нового власника; подія <see cref="TransferredEvent"/> у журналі безпеки з обома ідентифікаторами.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Хто:</b> той самий, хто керує учасниками (<see cref="EditAssignmentAccess.CanManage(AccessProfile, EditAssignmentDocumentRef)"/>):
/// документ видимий, рівень проєкту ≥ <c>Write</c> і (власник ∨ <c>Manage</c>), не симуляція, проєкт не в архіві.</item>
/// <item><b>Кому:</b> активний користувач, який сам зможе керувати документом — за РОЛЯМИ бачить проєкт із
/// <c>Document.View</c> і рівнем ≥ <c>Write</c>. Інакше власник, що не може керувати власним документом, — 422
/// <c>documentOwnerInvalid</c> тим самим текстом, що й для відсутнього (без розкриття існування облікового запису).</item>
/// <item><b>Locks:</b> the people who work in place of the owner (their saves end first, later ones see the new owner), the structure of the document (shared), the states of its sheets, the row of the document (<c>UPDLOCK</c>): two changes at
/// once don't overwrite each other silently. The save of a header takes the states before the document as well. A deletion of the document takes them
/// the other way round, but it holds the structure alone, so the two meet there. Any other order is a deadlock.</item>
/// <item><b>✎ BL-3 (аудит, fail-closed):</b> поки хоч один аркуш документа ПОДАНО, власника не змінюють — 409
/// <c>documentOwnerTransferSubmitted</c>. У режимі власника затверджує власник без маршруту (P-1129-ACCESS-QZ), тож передача
/// поданого документа собі чи автору подання давала затвердження в обхід того, хто мав погоджувати. Спершу завершити
/// погодження або відкликати подання. Режим власника не перепроєктовано — лише закрито цей перехід.</item>
/// </list>
/// </remarks>
public sealed class TransferDocumentOwnerHandler(
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock,
    ISheetEditGate structureGate,
    IOwnerStandInStore standIns)
{
    /// <summary>✎ BL-3: ключ відмови передачі власника документа з поданими аркушами.</summary>
    public const string SubmittedMessageKey = "err.ECR-DOC-0409.documentOwnerTransferSubmitted";

    /// <summary>Тип події журналу безпеки: власника документа змінено.</summary>
    public const string TransferredEvent = "DocumentOwnerTransferred";

    /// <summary>Передає власність; повертає нового власника.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="request">Тіло.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Документ невидимий.</exception>
    /// <exception cref="AccessDeniedException">Викликач не власник і не менеджер проєкту.</exception>
    /// <exception cref="BusinessRuleException">Новий власник недопустимий.</exception>
    public async Task<DocumentOwnerDto> HandleAsync(long documentId, TransferDocumentOwnerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        RequireOwnerOrManager(profile, document);

        var newOwnerId = request.NewOwnerUserId;
        if (newOwnerId <= 0 || newOwnerId == document.CreatedByUserId)
        {
            throw OwnerInvalid();
        }

        var users = await store.GetUsersAsync([newOwnerId], ct).ConfigureAwait(false);
        if (!users.TryGetValue(newOwnerId, out var newOwner) || !newOwner.IsActive)
        {
            throw OwnerInvalid();
        }

        // Новий власник мусить сам керувати документом (та сама умова, що в CanManage для власника).
        var candidate = await EditAssignmentAccess.TryBuildProfileAsync(access, newOwnerId, ct).ConfigureAwait(false);
        if (candidate is null
            // ✎ P-1129-ACCESS: новий власник бачитиме документ як ВЛАСНИЙ — умова «роль на проєкт», не «бачить усі».
            || !candidate.MayOwnDocumentsIn(document.ProjectId)
            || !PermissionCheck.IsGrantedIn(candidate, ListDocumentsHandler.Permission, document.ProjectId)
            // ✎ P-1129-ACCESS (3b): рівень ролі — за правилом власника (новий власник — власник документа).
            || candidate.ProjectLevelForDocument(document.ProjectId, newOwnerId) < GrantLevel.Write)
        {
            throw OwnerInvalid();
        }

        var now = clock.UtcNow;
        var previousOwnerId = 0;

        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await standIns.EnterAsync(document.ProjectId, document.CreatedByUserId, innerCt).ConfigureAwait(false);
            if (await structureGate.EnterStructureAsync(documentId, exclusive: false, innerCt).ConfigureAwait(false) is null)
            {
                throw EditAssignmentAccess.NotFound(documentId);
            }

            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            // ✎ BL-3: під блокуванням станів аркушів — подання не проскочить між перевіркою і зміною власника.
            var submitted = await store.CountSubmittedSheetsForOwnerChangeAsync(documentId, innerCt).ConfigureAwait(false);
            var tracked = await store.FindDocumentForOwnerChangeAsync(documentId, innerCt).ConfigureAwait(false)
                          ?? throw EditAssignmentAccess.NotFound(documentId);

            // Власника змінили між перевіркою прав і блокуванням — рішення приймалося про іншого власника.
            if (tracked.CreatedByUserId != document.CreatedByUserId)
            {
                throw EditAssignmentAccess.Stale(string.Empty);
            }

            if (submitted > 0)
            {
                throw new ConcurrencyConflictException(
                    Domain.Errors.ErrorCodes.DocumentSubmitted,
                    $"Документ має поданих аркушів: {submitted}; власника не змінено — спершу завершіть погодження або відкличте подання.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = SubmittedMessageKey,
                        ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                        ["count"] = submitted.ToString(CultureInfo.InvariantCulture),
                    });
            }

            previousOwnerId = tracked.TransferOwnership(newOwnerId, userId, now);

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, TransferredEvent, newOwnerId, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        documentId,
                        previousOwnerUserId = previousOwnerId,
                        newOwnerUserId = newOwnerId,
                    }),
                    userId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return new DocumentOwnerDto(documentId, newOwnerId, newOwner.DisplayName, previousOwnerId);
    }

    /// <summary>Чи може викликач передати власність документа (P-1129-ACCESS: та сама умова — на екрані й у дії).</summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="document">Документ.</param>
    internal static bool CanTransfer(AccessProfile profile, EditAssignmentDocumentRef document)
    {
        if (EditAssignmentAccess.CanManage(profile, document))
        {
            return true;
        }

        // ✎ P-1129-ACCESS (10-v2.15, R5): у режимі власника передачі видає лише власник; коли власник недоступний,
        // адміністратор (Document.ViewAll ∧ Manage проєкту) передає власність.
        return profile.IsOwnerScoped(document.ProjectId)
            && !profile.IsSimulation
            && document.ProjectStatus != Domain.Enums.ProjectStatus.Archived
            && !document.IsArchiving
            && PermissionCheck.IsGrantedIn(profile, AccessProfile.ViewAllPermission, document.ProjectId)
            && profile.ProjectLevelForDocument(document.ProjectId, document.CreatedByUserId) >= GrantLevel.Manage;
    }

    /// <summary>Вимагає права керування документом або 403 <c>documentOwnerTransferForbidden</c>.</summary>
    private static void RequireOwnerOrManager(AccessProfile profile, EditAssignmentDocumentRef document)
    {
        if (CanTransfer(profile, document))
        {
            return;
        }

        throw new AccessDeniedException(
            Domain.Errors.ErrorCodes.AccessDenied, "Document ownership can be transferred by the document owner or the project manager.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.documentOwnerTransferForbidden",
                ["documentId"] = document.Id.ToString(CultureInfo.InvariantCulture),
            });
    }

    private static BusinessRuleException OwnerInvalid()
        => EditAssignmentAccess.Invalid(
            "err.ECR-REQ-0422.documentOwnerInvalid", "Цього користувача не можна призначити власником документа.");
}
