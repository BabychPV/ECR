using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents;

/// <summary>
/// Видалення документа-чернетки. Право <c>Document.Delete</c> + грант на запис у проєкт.
/// </summary>
/// <remarks>
/// Рішення людини 2026-09-21: «лише чернетки». Що таке чернетка — вирішує домен
/// (<see cref="DraftDocumentDeletion"/>), обробник лише збирає факти під блокуванням.
/// <para>
/// ⛔ R9-F3 / F3-01. «Лише чернетки» визначає, ЩО можна видалити, але не звільняє від
/// замороження: видалення стирає комірки, рядки й результати за ВСІМА періодами документа.
/// Доти чернетка з даними в закритому періоді (закриття стани аркушів не міняє) чи в
/// архівованому проєкті видалялась безповоротно — тобто зникали дані, які <c>EditRules</c> не
/// дає змінити навіть рівню <c>Manage</c> («закритий період блокує ВСІХ», 02c A7). Тепер:
/// архів чи архівація → 409 <c>deleteProjectArchived</c>; дані в ЕФЕКТИВНО закритому періоді →
/// 409 <c>deleteClosedPeriod</c> (спершу відкрийте період, <c>Period.Reopen</c>).
/// </para>
/// <para>
/// ✎ AC-5 (access-delete-empty): «дані» закритого періоду — ВВЕДЕНЕ: ручні/імпортовані/інтеграційні значення, сліди людини в
/// журналі, коментарі й передачі інших людей, а не значення, створені автоматично (перерахунок, дозвіл). У Legacy період
/// без введеного (лише обчислені значення зі слідом перерахунку) видалення не блокує; невідомого походження — блокує.
/// </para>
/// </remarks>
public sealed class DeleteDocumentHandler(
    IDocumentStore documents,
    IDocumentDeletionStore deletion,
    IWorkflowStore workflow,
    ISheetEditGate structureGate,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    // ✎ B80 (N2a, T-C): видалення документа-джерела — перерахунок залежних (лише за ApprovedOnly), ПІСЛЯ коміту.
    ISourceApprovalChangeTrigger? sourceTrigger = null,
    // The documents that read this one in any state: their recalculation is asked for in the transaction of the deletion.
    IRecalcOutbox? outbox = null)
{
    /// <summary>Право на видалення документа.</summary>
    public const string Permission = "Document.Delete";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string DeletedEventType = "DocumentDeleted";

    /// <summary>Видаляє документ-чернетку.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — немає або не видно.</exception>
    /// <exception cref="DomainException">
    /// <c>ECR-DOC-0409</c> — документ не чернетка, проєкт архівовано або документ має дані в закритому періоді.
    /// </exception>
    public Task HandleAsync(long documentId, CancellationToken ct)
        => HandleAsync(documentId, confirmLostData: false, ct);

    /// <summary>Видаляє документ-чернетку; у режимі власника — з підтвердженням утрати чужих даних (R1).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="confirmLostData">
    /// ✎ P-1129-ACCESS (3c, R1): людина підтвердила втрату правок інших людей. Legacy — не діє.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public async Task HandleAsync(long documentId, bool confirmLostData, CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // ✎ P-1129-ACCESS (3b, AC-6, дизайн §4): у режимі власника власник видаляє ВЛАСНУ чернетку з правом
        // `Document.Create` (окремого `Document.Delete` не треба, людина п.3); вхід — бодай одне з двох прав. Legacy —
        // рівно як було: лише `Document.Delete` (того самого тексту відмова).
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        if (!profile.HasInAnyProject(Permission) && !OwnerMayDeleteSomewhere(profile))
        {
            throw PermissionCheck.Denied(Permission);
        }

        // Чужий документ = неіснуючий: 403 сам по собі видав би, що такий документ є.
        // ✎ P-1129-ACCESS (3b, AC-14): рівень ролі — за правилом власника (режим власника: лише власний документ або
        // ViewAll; Legacy — рівень проєкту, як було).
        var document = await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false);
        if (document is null || profile.ProjectLevelForDocument(document.ProjectId, document.OwnerUserId) < GrantLevel.Read)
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
        // ✎ P-1129-ACCESS (3b): режим власника — власник з Document.Delete або Document.Create; не-власник — лише
        // Document.Delete разом із Document.ViewAll (рівень вище вже закритий без ViewAll). Legacy — як було.
        if (!(OwnerDeletesOwn(profile, document.ProjectId, document.OwnerUserId)
              && PermissionCheck.IsGrantedIn(profile, CreatePermission, document.ProjectId)))
        {
            PermissionCheck.RequireIn(profile, Permission, document.ProjectId);
        }

        if (profile.ProjectLevelForDocument(document.ProjectId, document.OwnerUserId) < GrantLevel.Write)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No write grant on project {document.ProjectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                    ["projectId"] = document.ProjectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ✎ B80 (T-C): роки документа-джерела — ДО видалення (після нього екземплярів таблиць уже немає); поза
        // транзакцією, лише читання, збій — null (тригер не кидає).
        var sourceDeletion = sourceTrigger is null
            ? null
            : await sourceTrigger.PrepareDocumentDeletionAsync(documentId, ct).ConfigureAwait(false);

        // Read before the transaction that holds the document: what the refusals below may name.
        var scope = DocumentSheetVisibility.HasRestrictions(profile)
            ? await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)
            : null;

        var cells = 0;
        var lost = DocumentLostData.None;
        var ownerMode = profile.IsOwnerScoped(document.ProjectId);
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ X8-05 (R6): структура документа — ВИНЯТКОВО й першою дією, як у переносу версії
            // (`MigrateDocumentVersionHandler`); той самий порядок `doc-structure` → решта, що в усіх
            // писарів. Доти видалення брало лише `wf.ApprovalState`, а правка комірок, рядок, шапка
            // його не беруть: видалення йшло паралельно із записом, а запис, що ввійшов у транзакцію
            // вже після коміту видалення, падав на FK 547 → 500. Тепер запис у транзакції або
            // завершується до видалення (і видалення забирає його дані разом із рештою), або чекає
            // й бачить, що документа немає (`SheetEditGate` → 404).
            if (await structureGate.EnterStructureAsync(documentId, exclusive: true, innerCt).ConfigureAwait(false) is null)
            {
                // Паралельне видалення того самого документа вже зафіксувалося.
                throw new NotFoundException(
                    "ECR-DOC-0404", $"Document {documentId} not found.",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["messageKey"] = "err.ECR-DOC-0404.document",
                        ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            // ⛔ R9-F3 / F3-01: архів і закриті періоди — ДО станів аркушів (порядок блокувань
            // «період → стан аркуша», як у Recall/Reopen).
            await EnsureNotFrozenAsync(documentId, ownerMode, profile, document.ProjectId, scope, document.IncludedSheetCodes, innerCt).ConfigureAwait(false);

            var facts = await deletion.LockWorkflowFactsAsync(documentId, innerCt).ConfigureAwait(false);
            // ⛔ Відмова не називає код і стан аркуша, якого читач не бачить: схований непорожній аркуш
            // зводиться до загальної причини «документ уже проходив погодження» (без sheetDefId/reason).
            var hidden = DocumentSheetVisibility.HiddenStates(scope, facts.SheetStates);
            var visible = facts.SheetStates.Except(hidden).ToList();
            var name = DraftDocumentDeletion.Blocking(visible) is { } blocking
                ? await RefusedSheet.OfAsync(documents, documentId, blocking.SheetDefId, blocking.SheetCopyId, innerCt).ConfigureAwait(false)
                : null;
            DraftDocumentDeletion.EnsureDraft(
                visible, facts.HasWorkflowHistory || hidden.Any(s => s.Status != DocumentStatus.Draft), name);
            // ⛔ R1 (3c, людина: «так, з попередженням»): у режимі власника правки ІНШИХ людей не зникають без явного
            // підтвердження. Під винятковим блоком структури: запис, що встиг раніше, тут уже видно.
            if (ownerMode)
            {
                lost = await deletion.FindLostDataAsync(documentId, userId, innerCt).ConfigureAwait(false);
                if (lost.TotalEdits > 0 && !confirmLostData)
                {
                    throw LostDataConflict(documentId, lost, scope);
                }
            }

            // ✎ PSS-15 (огляд L-new-1, D-562): споживачі документа-джерела B179 — дотик (вхід нічного перерахунку) ДО
            // видалення (шаблон джерела — за його екземплярами), у тій самій транзакції.
            await deletion.TouchSourceConsumersAsync(documentId, userId, clock.UtcNow, innerCt).ConfigureAwait(false);

            // Read before the deletion, because after it nobody can tell who read this document. A failed read stops the deletion like
            // any other statement of it, and the person gets the usual sentence about the failure.
            var readers = sourceTrigger is null || outbox is null
                ? []
                : await sourceTrigger.ListReadersInAnyStateAsync(documentId, document.ProjectId, innerCt).ConfigureAwait(false);
            cells = await deletion.DeleteAsync(documentId, innerCt).ConfigureAwait(false);

            // ⛔ F2-03 (аудит R11): журнал — В ТІЙ САМІЙ транзакції. `AuditWriter` бере поточну
            // транзакцію контексту (`CreateCommand`), тож запис відкочується разом із видаленням.
            // Доти він ішов ПІСЛЯ коміту: kill чи збій між ними лишав видалення БЕЗ сліду в
            // журналі безпеки — а це єдиний доказ, хто стер дані за всіма періодами.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DeletedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    lost.TotalEdits == 0
                        ? JsonSerializer.Serialize(new
                        {
                            documentId,
                            projectId = document.ProjectId,
                            businessKey = document.BusinessKey,
                            cells,
                        })
                        : JsonSerializer.Serialize(new
                        {
                            documentId,
                            projectId = document.ProjectId,
                            businessKey = document.BusinessKey,
                            cells,
                            lostEdits = lost.TotalEdits,

                            // All users on purpose: the security log is the whole record of the deletion. The answer to the person follows
                            // the months of the role.
                            lostUsers = lost.Rows.Select(r => r.UserId).Distinct().Order().ToList(),
                        }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            if (readers.Count > 0)
            {
                await outbox!.AddDocumentsAsync(readers, innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        if (sourceDeletion is not null)
        {
            await sourceTrigger!.OnSourceDocumentDeletedAsync(sourceDeletion, userId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Право створення документів — у режимі власника дає власникові видалити ВЛАСНУ чернетку (AC-6).</summary>
    public const string CreatePermission = "Document.Create";

    /// <summary>R1: 409 з переліком «чиї дані втратяться» (межа — документ, який викликач уже має право видалити).</summary>
    private static DomainException LostDataConflict(long documentId, DocumentLostData all, DocumentReadScope? scope)
    {
        var (lost, hiddenEdits) = all.For(r => scope is null || Sees(scope, r));
        return new(
            Domain.Errors.ErrorCodes.DocumentSubmitted,
            $"Документ {documentId} містить дані інших людей ({lost.TotalEdits}): потрібне підтвердження.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.deleteHasAssigneeData",
                ["reason"] = "HasAssigneeData",
                ["totalEdits"] = lost.TotalEdits.ToString(CultureInfo.InvariantCulture),
                ["truncated"] = lost.Truncated,
                ["lostData"] = lost.Rows
                    .Select(r => new
                    {
                        userId = r.UserId,
                        displayName = r.DisplayName,
                        sheetCode = r.SheetCode,
                        tableCode = r.TableCode,
                        periodKey = r.PeriodKey,
                        edits = r.Edits,
                    })
                    .ToList(),

                // Edits the list does not show the reader; the total above has them.
                ["hiddenEdits"] = hiddenEdits,
            });
    }

    /// <summary>The table of the row in its month; a row whose table is gone is that of the month.</summary>
    private static bool Sees(DocumentReadScope scope, DocumentLostDataRow row)
    {
        if (row.SheetCode is null || row.TableCode is null)
        {
            return NamedMonths.Month(scope, row.PeriodKey, sheetCodes: null);
        }

        var month = new Domain.ValueObjects.PeriodKey(row.PeriodKey);
        return month.IsValid && scope.InPeriod(month).CanReadTableCode(row.TableCode, row.SheetCode);
    }

    /// <summary>Режим власника, і видаляє сам власник документа.</summary>
    private static bool OwnerDeletesOwn(AccessProfile profile, int projectId, int? ownerUserId)
        => profile.IsOwnerScoped(projectId) && ownerUserId is { } owner && owner == profile.UserId;

    /// <summary>Вхід режиму власника: бодай в одному проєкті режиму власника є право створення (і роль на проєкт).</summary>
    private static bool OwnerMayDeleteSomewhere(AccessProfile profile)
        => profile.OwnerScopedProjectIds.Any(p => profile.MayOwnDocumentsIn(p) && PermissionCheck.IsGrantedIn(profile, CreatePermission, p));

    /// <summary>Відмовляє, якщо проєкт архівовано або документ має дані в закритому періоді.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ownerMode">✎ 3c (AC-5): у режимі власника «дані» закритого періоду — лише людські.</param>
    /// <param name="profile">✎ AC-45: адміністратора всього закритий період не зупиняє (архів — так), зі слідом.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="scope">Limits of the reader; <c>null</c> - none. A closed period he does not see is not named.</param>
    /// <param name="sheetCodes">Sheets of the document.</param>
    /// <param name="ct">Токен скасування (транзакції).</param>
    private async Task EnsureNotFrozenAsync(
        long documentId, bool ownerMode, AccessProfile profile, int projectId, DocumentReadScope? scope,
        IReadOnlyList<string>? sheetCodes, CancellationToken ct)
    {
        var freeze = await (ownerMode
            ? deletion.LockHumanFreezeFactsAsync(documentId, ct)
            : deletion.LockFreezeFactsAsync(documentId, ct)).ConfigureAwait(false);

        if (freeze.ProjectStatus == ProjectStatus.Archived || freeze.IsArchiving)
        {
            throw new DomainException(
                Domain.Errors.ErrorCodes.DocumentSubmitted,
                $"Документ {documentId} належить архівованому проєкту: видаляти в ньому нічого не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0409.deleteProjectArchived",
                    ["reason"] = "ProjectArchived",
                });
        }

        var utcNow = clock.UtcNow;
        var closedHidden = false;
        foreach (var period in freeze.PeriodsWithData)
        {
            // ⚠ Ефективний стан, а не збережений (W1-04): після межі чи `ReopenedUntil` період
            // уже закритий, навіть якщо годинна задача станів ще не відпрацювала.
            var state = period.State == PeriodState.Closed
                ? PeriodState.Closed
                : await workflow.EffectivePeriodStateAsync(period, utcNow, ct).ConfigureAwait(false);

            if (state == PeriodState.Closed
                && !profile.Bypasses(
                    AdminBypassKind.ClosedPeriod, projectId, periodKey: new Domain.ValueObjects.PeriodKey(period.PeriodKeyValue)))
            {
                // Another closed period may be one the reader sees, and that one is named.
                if (!NamedMonths.Month(scope, period.PeriodKeyValue, sheetCodes))
                {
                    closedHidden = true;
                    continue;
                }

                // ⚠ Та сама родина відмов, що «не чернетка» (409 ECR-DOC-0409 з причиною): клієнт
                // видалення вже розбирає саме її, і контракт маршруту інших статусів не обіцяє.
                throw new DomainException(
                    Domain.Errors.ErrorCodes.DocumentSubmitted,
                    $"Документ {documentId} має дані в закритому періоді {period.PeriodKeyValue}: спершу відкрийте період.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-DOC-0409.deleteClosedPeriod",
                        ["reason"] = "PeriodClosed",
                        ["periodKey"] = period.PeriodKeyValue.ToString(CultureInfo.InvariantCulture),
                        ["periodState"] = state.ToString(),
                        ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                    });
            }
        }

        if (closedHidden)
        {
            throw new DomainException(
                Domain.Errors.ErrorCodes.DocumentSubmitted,
                $"Document {documentId} has data in a closed period the person does not see.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0409.deleteClosedPeriodHidden",
                    ["reason"] = "PeriodClosed",
                });
        }
    }
}
