// src/Ecr.Application/Permits/CreatePermitTypeHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits;

/// <summary>
/// Заводить тип дозволу в стані чернетки: реєстр шапки (порожній, темпоральний) і рядок типу з чернеткою складу.
/// Право <c>Permit.EditType</c> (Permits, PM-03).
/// </summary>
/// <remarks>
/// ⚠ Поля шапки й таблиці з'являються в реєстрах лише при публікації (одна транзакція): до того реєстр шапки порожній
/// і з переліку «Довідники» прихований (<see cref="IPermitTypeStore.ListHiddenRegistryIdsAsync"/>).
/// </remarks>
public sealed class CreatePermitTypeHandler(
    IPermitTypeStore permits,
    IRegistryStore registries,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право на зміну типів дозволів.</summary>
    public const string Permission = "Permit.EditType";

    /// <summary>Заводить тип.</summary>
    /// <param name="request">Код, назва, категорія, за потреби — тип, склад якого копіюється.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRM-4091</c> код зайнятий; <c>ECR-PRM-0422</c> назва, категорія, довжина коду.</exception>
    /// <exception cref="NotFoundException"><c>ECR-PRM-0404</c>: типу-джерела копії немає.</exception>
    public async Task<PermitTypeDto> HandleAsync(CreatePermitTypeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await Security.PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var userId = SaveRegistryDefinitionHandler.RequireUser(currentUser);
        return await ApplyAsync(request, new PermitTypeActor(userId, profile, currentUser.CorrelationId), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ AIRSYS01: те саме без перевірки прав — для автора, якого вже перевірив викликач (запит) або який є системою
    /// (<see cref="PermitTypeActor.System"/>, лише крок старту). Доменні перевірки — ті самі.
    /// </summary>
    internal async Task<PermitTypeDto> ApplyAsync(CreatePermitTypeRequest request, PermitTypeActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var profile = actor.Profile;
        var userId = actor.UserId;

        var code = EcrCode.Create(request.Code);
        var category = PermitTypeDefinitionValidator.ValidateDetails(request.NameL10n, request.Category);
        PermitTypeDefinitionValidator.ValidateTypeCode(code.Value);

        if (await permits.FindByCodeAsync(code.Value, ct).ConfigureAwait(false) is not null)
        {
            throw PermitTypeErrors.Duplicate(code.Value);
        }

        var headerCode = PermitHeaderFields.HeaderRegistryCode(code.Value);
        if (await registries.FindDefinitionAsync(headerCode, ct).ConfigureAwait(false) is not null)
        {
            throw await TakenAsync(code.Value, headerCode, ct).ConfigureAwait(false);
        }

        var content = await CopiedOrEmptyAsync(request, profile, ct).ConfigureAwait(false);
        var name = new LocalizedText(new Dictionary<string, string>(request.NameL10n, StringComparer.OrdinalIgnoreCase));
        PermitTypeDef? type = null;

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // Шапка існує з першого дня: на неї посилається рядок типу. Поля — при публікації.
            var header = new RegistryDef(EcrCode.Create(headerCode), name, isTemporal: true);
            registries.AddDefinition(header);
            try
            {
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
            catch (BusinessRuleException ex) when (ex.ErrorCode == Ecr.Domain.Errors.ErrorCodes.PermitTypeDuplicate)
            {
                throw await TakenAsync(code.Value, headerCode, innerCt).ConfigureAwait(false);
            }

            type = new PermitTypeDef(code, name, category, header.Id);
            type.SaveDraft(PermitTypeCodec.Serialize(content with { NameL10n = request.NameL10n, Category = request.Category }), userId, clock.UtcNow);
            permits.Add(type);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "cfg.PermitTypeDef",
                    EntityId: type.Id,
                    ChangeClass: ChangeClass.Safe,
                    Operation: "CreatePermitType",
                    OldJson: null,
                    NewJson: type.DraftJson,
                    ChangeReason: null,
                    ChangedByUserId: actor.AuditUserId,
                    CorrelationId: actor.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return PermitTypeAssembler.ToDto(type!, PermitTypeCodec.Parse(type!.DraftJson!), header: null);
    }

    /// <summary>The registry of the header exists: somebody created the same type since it was looked for, or the registry is another one.</summary>
    private async Task<BusinessRuleException> TakenAsync(string code, string headerCode, CancellationToken ct)
        => await permits.FindByCodeAsync(code, ct).ConfigureAwait(false) is null
            ? PermitTypeErrors.RegistryCodeTaken(headerCode)
            : PermitTypeErrors.Duplicate(code);

    /// <summary>Склад копії іншого типу (без прихованих реєстрів його списків) або порожній.</summary>
    private async Task<PermitTypeContent> CopiedOrEmptyAsync(
        CreatePermitTypeRequest request, Security.AccessProfile profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.CopyFromCode))
        {
            return new PermitTypeContent(request.NameL10n, request.Category, [], [], PermitHeaderFields.Initial);
        }

        var source = await permits.FindByCodeAsync(request.CopyFromCode, ct).ConfigureAwait(false);
        if (source is null || RegistryAccess.IsDenied(profile, source.HeaderRegistryDefId))
        {
            throw PermitTypeErrors.NotFound(request.CopyFromCode);
        }

        var reader = new PermitTypeReader(registries, permits);
        var shown = await PermitTypeAssembler.WithHeaderAsync(
            source,
            await PermitTypeAssembler.ShownAsync(source, reader, ct).ConfigureAwait(false),
            await registries.FindDefinitionByIdAsync(source.HeaderRegistryDefId, ct).ConfigureAwait(false),
            reader,
            ct).ConfigureAwait(false);

        // ⚠ Список «лише для типу» копіюється значеннями, а не посиланням на прихований реєстр джерела:
        // у копії він свій, код реєстру дасть публікація.
        var tables = shown.Tables.Select(t => t with
        {
            Columns = [.. t.Columns.Select(c => c.ListScope == nameof(PermitListScope.TypeOnly) ? c with { ListRegistryCode = null } : c)],
        }).ToList();

        return new PermitTypeContent(request.NameL10n, request.Category, tables, shown.Rules, shown.HeaderFields);
    }
}
