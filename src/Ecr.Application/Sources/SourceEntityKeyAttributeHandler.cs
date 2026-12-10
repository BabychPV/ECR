// src/Ecr.Application/Sources/SourceEntityKeyAttributeHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>
/// Змінює атрибут бізнес-ключа сутності збору (PI-FLOW-C2, AC-8): рядки вʼюхи / запиту за шаблоном зіставляються за
/// значенням цього атрибута, а не за <c>ID</c> AF. Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⚠ Порядок відмов: 403 → 404 сутності → 422 <c>keyAttributeInvalid</c> (тіло — після права, як у
/// <see cref="SetSourceEntityRegistryPolicyHandler"/>). <c>null</c> — зняти ключ (зіставлення за <c>ID</c>).
/// Без змін — без запису в журнал. If-Match немає з тієї ж причини, що й у сусідніх <c>PUT /sources/{id}/…</c>:
/// у <c>ext.SourceEntity</c> немає <c>RowVersion</c>; «останній запис виграє», слід — у журналі.
/// </remarks>
public sealed class SetSourceEntityKeyAttributeHandler(
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "SetSourceEntityKeyAttribute";

    /// <summary>Ключ причини в журналі (розгортає клієнт, <c>structureChangeReason.ts</c>).</summary>
    public const string ReasonKey = "integrationAudit.keyAttributeChanged";

    /// <summary>Відмова: за ключем уже є синхронізовані записи довідника чи подій.</summary>
    public const string KeyLockedKey = "err.ECR-REQ-0422.keyAttributeLocked";

    /// <summary>Задає (<paramref name="keyAttribute"/>) або знімає (<c>null</c>) атрибут ключа.</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="keyAttribute">Атрибут ключа; <c>null</c> — зіставлення за <c>ID</c> AF.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає <c>Integration.Manage</c>.</exception>
    /// <exception cref="NotFoundException">Сутності немає або вона вимкнена.</exception>
    /// <exception cref="DomainException">Порожній чи задовгий атрибут (<c>keyAttributeInvalid</c>); за ключем уже є
    /// синхронізовані записи (<c>keyAttributeLocked</c>).</exception>
    public async Task<SourceEntityDto> HandleAsync(int sourceEntityId, string? keyAttribute, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct)
            .ConfigureAwait(false);

        var entity = await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        var before = IntegrationConfigAudit.Snapshot(entity);
        entity.SetKeyAttribute(keyAttribute);
        var after = IntegrationConfigAudit.Snapshot(entity);

        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return SourceEntityDto.From(entity);
        }

        // ⛔ Самоогляд C2: ключ — це ExternalId записів довідника й ідентифікатор подій. Зміна після синку зробила б
        // усі наявні записи «зниклими» (політика OnMissingInSource) і завела б дублікати з новими ключами. Тому —
        // лише поки нічого не синхронізовано; інакше 422 і нічого не пишемо.
        if (await sources.HasSyncedKeysAsync(entity.Id, ct).ConfigureAwait(false))
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                $"Атрибут ключа сутності {entity.Code} не змінюється: за ним уже є синхронізовані записи.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = KeyLockedKey,
                    ["entity"] = entity.Code,
                });
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await sources.SaveSourceEntityAsync(entity, innerCt).ConfigureAwait(false);

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, entity.Id, AuditOperation,
                before, after,
                reason: IntegrationConfigAudit.Reason(ReasonKey, ("entity", entity.Code), ("attribute", entity.KeyAttribute ?? "ID")),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return SourceEntityDto.From(entity);
    }
}
