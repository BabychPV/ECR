using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents;

/// <summary>
/// Зміна бізнес-ключа документа (ФВ-3.9): «контрольована операція з аудитом, не
/// редагування поля». Право <c>Document.ChangeKey</c> + грант Write на проєкт.
/// </summary>
/// <remarks>
/// Посилання на документ у схемі — за <c>Id</c>, тож ключ оновлюється в одному місці;
/// історія старих ключів — у <c>aud.SecurityEvent</c> (<c>DocumentKeyChanged</c>).
/// Конкурентність — через очікуваний старий ключ у тілі: <c>DocumentSummary</c>
/// не несе <c>rowVersion</c>, а ключ і є тим, що бачила людина.
/// </remarks>
public sealed class ChangeDocumentKeyHandler(
    IDocumentKeyStore keys,
    IDocumentDeletionStore workflowFacts,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    IDocumentStore? documents = null)
{
    /// <summary>Право на зміну ключа.</summary>
    public const string Permission = "Document.ChangeKey";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string EventType = "DocumentKeyChanged";

    /// <summary>Довжина колонки <c>doc.Document.BusinessKey</c>.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>Найдовша причина.</summary>
    public const int MaxReasonLength = 1000;

    /// <summary>Змінює ключ, якщо чинний ключ досі <paramref name="expectedKey"/>.</summary>
    /// <exception cref="BusinessRuleException"><c>ECR-DOC-0422</c> — немає причини чи ключ невалідний.</exception>
    /// <exception cref="ConcurrencyConflictException"><c>ECR-DOC-0409</c> — ключ зайнятий або застарів.</exception>
    /// <exception cref="DomainException"><c>ECR-DOC-0409</c> — аркуш поданий чи погоджений.</exception>
    public async Task HandleAsync(
        long documentId, string? newKey, string? expectedKey, string? reason, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var key = newKey?.Trim() ?? string.Empty;
        var why = reason?.Trim() ?? string.Empty;
        if (why.Length == 0 || why.Length > MaxReasonLength)
        {
            throw Invalid("A key change needs a reason.", "err.ECR-DOC-0422.rekeyReasonRequired");
        }

        if (key.Length == 0 || key.Length > MaxKeyLength)
        {
            throw Invalid($"The new key must be 1 to {MaxKeyLength} characters.", "err.ECR-DOC-0422.rekeyKeyInvalid");
        }

        string oldKey = string.Empty;
        int projectId = 0;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ Порядок блокувань — ЄДИНИЙ з правкою шапки й видаленням: спершу
            // стани аркушів (UPDLOCK, HOLDLOCK), потім рядок документа. Зворотний
            // давав дедлок із поданням і видаленням (DocumentLockOrderDeadlockTests):
            // зміна ключа тримала U на документі й чекала на стан, а власник стану
            // чекав на документ. Стан для документа, якого немає чи не видно, — просто
            // порожній діапазон; відмови нижче від порядку не залежать.
            var facts = await workflowFacts.LockWorkflowFactsAsync(documentId, innerCt).ConfigureAwait(false);
            var document = await keys.FindForUpdateAsync(documentId, innerCt).ConfigureAwait(false);
            // ✎ P-1129-ACCESS (3b, AC-14): рівень ролі — за правилом власника (режим власника: лише власний документ або
            // ViewAll; Legacy — рівень проєкту, як було).
            if (document is null
                || profile.ProjectLevelForDocument(document.ProjectId, document.CreatedByUserId) < GrantLevel.Read)
            {
                throw new NotFoundException(
                    "ECR-DOC-0404", $"Document {documentId} not found.",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["messageKey"] = "err.ECR-DOC-0404.document",
                        ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            // ⛔ ФВ-6.14: право — у проєкті ЦЬОГО документа.
            PermissionCheck.RequireIn(profile, Permission, document.ProjectId);

            if (profile.ProjectLevelForDocument(document.ProjectId, document.CreatedByUserId) < GrantLevel.Write)
            {
                throw new AccessDeniedException(
                    "ECR-AUTH-0403", $"No write grant on project {document.ProjectId}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                        ["projectId"] = document.ProjectId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            if (!string.Equals(document.BusinessKey, expectedKey, StringComparison.Ordinal))
            {
                throw Conflict(
                    $"The key of document {documentId} was changed after it was read.",
                    "err.ECR-DOC-0409.rekeyStale", document.BusinessKey);
            }

            if (string.Equals(document.BusinessKey, key, StringComparison.Ordinal))
            {
                throw Invalid("The new key equals the current one.", "err.ECR-DOC-0422.rekeyKeyInvalid");
            }

            // ⛔ Відмова не називає код і стан схованого від читача аркуша (власний ключ повідомлення без
            // sheetDefId/reason); видимий заблокований аркуш відмовляє як і досі.
            var hidden = await DocumentSheetVisibility
                .HiddenStatesAsync(access, profile, documentId, facts.SheetStates, innerCt).ConfigureAwait(false);
            var visible = facts.SheetStates.Except(hidden).ToList();
            var name = documents is not null && DocumentKeyChange.Blocking(visible) is { } locked
                ? await RefusedSheet.OfAsync(documents, documentId, locked.SheetDefId, locked.SheetCopyId, innerCt).ConfigureAwait(false)
                : null;
            DocumentKeyChange.EnsureChangeable(visible, name);
            if (hidden.Any(s => s.Status is DocumentStatus.Submitted or DocumentStatus.Approved))
            {
                throw new DomainException(
                    ErrorCodes.DocumentSubmitted,
                    "Ключ не змінюється: у документі є поданий або погоджений аркуш.",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.rekeyLockedHidden" });
            }

            if (await keys.IsKeyTakenAsync(document.ProjectId, key, documentId, innerCt).ConfigureAwait(false))
            {
                throw Conflict($"Key '{key}' already belongs to another document of the project.", "err.ECR-DOC-0409.rekeyDuplicate", key);
            }

            oldKey = document.BusinessKey;
            projectId = document.ProjectId;
            document.ChangeBusinessKey(key, profile.UserId, clock.UtcNow);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // ⛔ F2-03 (аудит R11): журнал — В ТІЙ САМІЙ транзакції (`AuditWriter` бере поточну
            // транзакцію контексту): зміну бізнес-ключа не можна закомітити без сліду «хто, з якого
            // ключа на який і чому». Доти запис ішов після коміту й міг загубитися.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new { documentId, projectId, oldKey, newKey = key, reason = why }),
                    profile.UserId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static BusinessRuleException Invalid(string message, string messageKey)
        => new(ErrorCodes.DocumentCompositionInvalid, message,
               new Dictionary<string, object?> { ["messageKey"] = messageKey, ["maxLength"] = MaxKeyLength });

    private static ConcurrencyConflictException Conflict(string message, string messageKey, string businessKey)
        => new(ErrorCodes.DocumentSubmitted, message,
               new Dictionary<string, object?> { ["messageKey"] = messageKey, ["businessKey"] = businessKey });
}
