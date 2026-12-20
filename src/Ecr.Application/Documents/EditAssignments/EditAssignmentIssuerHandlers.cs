// src/Ecr.Application/Documents/EditAssignments/EditAssignmentIssuerHandlers.cs
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Documents.EditAssignments;

/// <summary>
/// ✎ access-gaps AC-19 (17.12, R3): передача, чий видавець вимкнений, за R7 не діє (виконавець не бачить і не пише).
/// Рішення — явна переприв'язка видавця, а не мовчазна «спадковість»: вимкнення людини має гасити її повноваження
/// (R7 лишається), але передача не зникає тихо — її видно в панелі («видавець вимкнений») і в «Стані системи»
/// (лічильник), а власник чи адміністратор однією дією, з подією аудиту, переприв'язує її.
/// </summary>
/// <remarks>
/// Новий видавець: режим власника — власник документа (R5: передачі видає лише власник; вимкнений власник — спершу
/// передача власності, 409 <c>OwnerInactive</c>); Legacy — сам викликач (менеджер передач документа, його права й
/// обмежують передачу, як при видачі). Видавець активний — 409 <c>IssuerActive</c> (переприв'язувати нічого).
/// </remarks>
public sealed class ReassignEditAssignmentIssuerHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Подія аудиту переприв'язки.</summary>
    public const string ReassignedEvent = "EditAssignmentIssuerReassigned";

    /// <summary>Переприв'язує видавця однієї передачі документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="assignmentId">Передача.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<EditAssignmentDto> HandleAsync(long documentId, long assignmentId, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireManager(profile, document);
        var scope = await EditAssignmentAccess.ReadScopeAsync(access, profile, documentId, ct).ConfigureAwait(false);
        var issuer = TargetIssuer(profile, document, userId);

        EditAssignment? result = null;
        var now = clock.UtcNow;
        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);
            var assignment = await assignments.FindForUpdateAsync(documentId, assignmentId, innerCt).ConfigureAwait(false)
                ?? throw EditAssignmentAccess.AssignmentNotFound(documentId);
            EditAssignmentAccess.RequireSheetVisible(scope, assignment, documentId);

            var users = await store.GetUsersAsync([assignment.DelegatedByUserId, issuer], innerCt).ConfigureAwait(false);
            EnsureReassignable(assignment.DelegatedByUserId, issuer, users);

            var from = assignment.DelegatedByUserId;
            assignment.ReanchorIssuer(issuer, userId, now);
            await audit.WriteSecurityEventAsync(
                Event(now, documentId, assignmentId, from, issuer, "document", userId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            result = assignment;
        }, ct).ConfigureAwait(false);

        var ids = new HashSet<int> { result!.DelegatedByUserId };
        ids.UnionWith(result.Recipients.Select(r => r.UserId));
        var names = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);
        return EditAssignmentMapper.ToDto(result, names);
    }

    /// <summary>Новий видавець: режим власника — власник документа (R5), Legacy — викликач (менеджер передач).</summary>
    internal static int TargetIssuer(AccessProfile profile, EditAssignmentDocumentRef document, int callerUserId)
        => profile.IsOwnerScoped(document.ProjectId) ? document.CreatedByUserId : callerUserId;

    /// <summary>
    /// <c>null</c> — переприв'язати можна; <c>IssuerActive</c> — не потрібно (видавець активний); <c>OwnerInactive</c> —
    /// неможливо (новий видавець вимкнений). Одне правило для дії над документом і масової дії.
    /// </summary>
    internal static string? Reassignability(int currentIssuer, int newIssuer, IReadOnlyDictionary<int, EditAssignmentUserRef> users)
    {
        if (users.TryGetValue(currentIssuer, out var current) && current.IsActive)
        {
            return "IssuerActive";
        }

        return !users.TryGetValue(newIssuer, out var next) || !next.IsActive ? "OwnerInactive" : null;
    }

    /// <summary>409, коли переприв'язка не потрібна (видавець активний) чи неможлива (новий видавець вимкнений).</summary>
    internal static void EnsureReassignable(int currentIssuer, int newIssuer, IReadOnlyDictionary<int, EditAssignmentUserRef> users)
    {
        if (Reassignability(currentIssuer, newIssuer, users) is { } state)
        {
            throw EditAssignmentAccess.WrongState(state);
        }
    }

    internal static SecurityEventRecord Event(
        DateTime now, long documentId, long assignmentId, int from, int to, string via, int byUserId, string? correlationId)
        => new(
            now, ReassignedEvent, to, TargetRoleId: null,
            JsonSerializer.Serialize(new { documentId, assignmentId, fromIssuerUserId = from, toIssuerUserId = to, via }),
            byUserId, correlationId);
}

/// <summary>
/// ✎ access-gaps AC-19: «Стан системи» — передачі з вимкненим видавцем (лічильник і перелік до 200). Право
/// <c>System.ViewHealth</c>.
/// </summary>
public sealed class ListOrphanedEditAssignmentsHandler(
    IOrphanedEditAssignmentStore orphans,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Стеля переліку.</summary>
    public const int MaxItems = 200;

    /// <summary>Лічильник і перелік.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<OrphanedEditAssignmentsDto> HandleAsync(CancellationToken ct)
    {
        await Templates.ListTemplatesHandler
            .RequireAsync(access, currentUser, Health.GetSystemFactsHandler.Permission, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var count = await orphans.CountAsync(now, ct).ConfigureAwait(false);
        var items = count == 0 ? [] : await orphans.ListAsync(now, MaxItems, ct).ConfigureAwait(false);
        return new OrphanedEditAssignmentsDto(
            count,
            [.. items.Select(i => new OrphanedEditAssignmentDto(
                i.AssignmentId, i.DocumentId, i.ProjectId, i.IssuerUserId, i.OwnerUserId, i.OwnerActive))]);
    }
}

/// <summary>
/// ✎ access-gaps AC-19: адміністратор (<c>Document.AdministerAll</c>) однією дією переприв'язує ВСІ передачі з вимкненим
/// видавцем: режим власника — до власника документа (вимкнений власник — пропуск із причиною, спершу передача власності),
/// Legacy — до самого адміністратора (як і дія над документом). Стан кожної передачі перевіряється під її блоком.
/// Кожна переприв'язка — подія <see cref="ReassignEditAssignmentIssuerHandler.ReassignedEvent"/> (<c>via = "admin"</c>).
/// </summary>
public sealed class ReassignOrphanedEditAssignmentsHandler(
    IOrphanedEditAssignmentStore orphans,
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Переприв'язує до власників (порція до <see cref="ListOrphanedEditAssignmentsHandler.MaxItems"/>).</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<OrphanedReassignResultDto> HandleAsync(CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        if (!profile.AdministersAll)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {AccessProfile.AdministerAllPermission} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = AccessProfile.AdministerAllPermission,
                });
        }

        var now = clock.UtcNow;

        // Перелік — лише кандидати: стан кожного перевіряється знову в транзакції під блоком передачі (огляд L, LOW-1).
        var items = await orphans.ListAsync(now, ListOrphanedEditAssignmentsHandler.MaxItems, ct).ConfigureAwait(false);
        var reassigned = 0;
        var skippedOwnerInactive = 0;
        var skippedChanged = 0;
        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);
            var events = new List<SecurityEventRecord>();
            foreach (var item in items)
            {
                var assignment = await assignments.FindForUpdateAsync(item.DocumentId, item.AssignmentId, innerCt).ConfigureAwait(false);
                var document = assignment is null
                    ? null
                    : await store.FindDocumentAsync(item.DocumentId, innerCt).ConfigureAwait(false);
                if (assignment is null || document is null)
                {
                    skippedChanged++;
                    continue;
                }

                // Той самий новий видавець, що й у дії над документом (LOW-2): режим власника — власник документа (R5),
                // Legacy — сам викликач (носій Document.AdministerAll — менеджер передач будь-якого документа).
                var issuer = ReassignEditAssignmentIssuerHandler.TargetIssuer(profile, document, userId);
                var users = await store.GetUsersAsync([assignment.DelegatedByUserId, issuer], innerCt).ConfigureAwait(false);
                switch (ReassignEditAssignmentIssuerHandler.Reassignability(assignment.DelegatedByUserId, issuer, users))
                {
                    case "IssuerActive":
                        skippedChanged++;
                        continue;
                    case "OwnerInactive":
                        skippedOwnerInactive++;
                        continue;
                }

                var from = assignment.DelegatedByUserId;
                assignment.ReanchorIssuer(issuer, userId, now);
                events.Add(ReassignEditAssignmentIssuerHandler.Event(
                    now, item.DocumentId, item.AssignmentId, from, issuer, "admin", userId, currentUser.CorrelationId));
                reassigned++;
            }

            if (events.Count > 0)
            {
                await audit.WriteSecurityEventsAsync(events, innerCt).ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        var remaining = await orphans.CountAsync(clock.UtcNow, ct).ConfigureAwait(false);
        return new OrphanedReassignResultDto(reassigned, skippedOwnerInactive, remaining, skippedChanged);
    }
}

/// <summary>Передачі з вимкненим видавцем.</summary>
/// <param name="Count">Усього.</param>
/// <param name="Items">Перші <see cref="ListOrphanedEditAssignmentsHandler.MaxItems"/>.</param>
public sealed record OrphanedEditAssignmentsDto(int Count, IReadOnlyList<OrphanedEditAssignmentDto> Items);

/// <summary>Рядок переліку.</summary>
/// <param name="AssignmentId">Передача.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="IssuerUserId">Вимкнений видавець.</param>
/// <param name="OwnerUserId">Власник документа.</param>
/// <param name="OwnerActive">Власник активний.</param>
public sealed record OrphanedEditAssignmentDto(
    long AssignmentId, long DocumentId, int ProjectId, int IssuerUserId, int OwnerUserId, bool OwnerActive);

/// <summary>Підсумок масової переприв'язки.</summary>
/// <param name="Reassigned">Переприв'язано.</param>
/// <param name="SkippedOwnerInactive">Пропущено: власник документа вимкнений.</param>
/// <param name="Remaining">Лишилось після дії.</param>
/// <param name="SkippedChanged">Пропущено: стан змінився між переліком і блокуванням (видавця ввімкнули, передачу чи
/// документ видалено) — перевіряється під блоком передачі.</param>
public sealed record OrphanedReassignResultDto(int Reassigned, int SkippedOwnerInactive, int Remaining, int SkippedChanged);
