// src/Ecr.Application/Registries/RegistryDefinitionDraftHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Registries;

/// <summary>Спільне для чернетки опису довідника (<c>BE-24</c> крок 2).</summary>
internal static class RegistryDraft
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static RegistryDefinitionDraftDto ToDto(RegistryDefinitionDraft draft)
    {
        var content = JsonSerializer.Deserialize<RegistryDefinitionDraftContent>(draft.ContentJson, Json)
                      ?? new RegistryDefinitionDraftContent([], []);

        // ⚠ Чернетка, збережена до RT-11, ключів і режиму коду не має — і це `null` («без змін»),
        // а не порожній перелік: інакше її публікація вимкнула б усі ключі довідника.
        return new RegistryDefinitionDraftDto(
            draft.BaseDefinitionVersion, content.Fields, content.Rules, draft.Reason,
            draft.UpdatedAt, draft.UpdatedByUserId, Convert.ToBase64String(draft.RowVersion),
            content.Keys, content.CodeMode);
    }

    internal static NotFoundException NotFound(string code)
        => new(
            "ECR-REG-0404",
            $"У довідника «{code}» немає чернетки опису.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REG-0404.definitionDraft",
                ["registryCode"] = code,
            });

    /// <summary>
    /// ⛔ Версію перевіряємо самі, а не токеном EF: токен ловить лише збіг між
    /// читанням і записом цього запиту, а правку втрачають між двома вкладками.
    /// </summary>
    internal static void RequireVersion(RegistryDefinitionDraft? draft, string? expected, string code)
    {
        var actual = draft is null ? null : Convert.ToBase64String(draft.RowVersion);

        if (!string.Equals(actual, string.IsNullOrEmpty(expected) ? null : expected, StringComparison.Ordinal))
        {
            throw new ConcurrencyConflictException(
                "ECR-REG-0409",
                $"Чернетку опису довідника «{code}» змінили або опублікували після того, як її прочитали.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0409.definitionDraftChanged",
                    ["registryCode"] = code,
                    ["rowVersion"] = actual,
                });
        }
    }
}

/// <summary>Вміст чернетки: те саме, що приймає пряме збереження опису.</summary>
internal sealed record RegistryDefinitionDraftContent(
    IReadOnlyList<RegistryFieldSaveDto> Fields,
    IReadOnlyList<RegistryRuleSaveDto> Rules,
    IReadOnlyList<RegistryKeySaveDto>? Keys = null,
    Domain.Enums.RegistryCodeMode? CodeMode = null);

/// <summary>Чернетка опису довідника, якщо вона є. Право <c>Registry.View</c>.</summary>
public sealed class GetRegistryDefinitionDraftHandler(
    IRegistryStore registries, IRegistryDraftStore drafts,
    Security.IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право на читання довідників.</summary>
    public const string Permission = "Registry.View";

    /// <summary>Читає чернетку; <c>Draft = null</c> — чернетки немає.</summary>
    public async Task<RegistryDefinitionDraftStateResponse> HandleAsync(string code, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false)
            ?? throw SaveRegistryDefinitionHandler.RegistryNotFound(code);

        // ⛔ S18: заборона на довідник перекриває глобальне Registry.View — 404, як неіснуючий.
        RegistryAccess.EnsureNotDenied(profile, definition.Id, code);

        var draft = await drafts.FindAsync(definition.Id, ct).ConfigureAwait(false);

        return new RegistryDefinitionDraftStateResponse(
            definition.DefinitionVersion, draft is null ? null : RegistryDraft.ToDto(draft));
    }
}

/// <summary>
/// Зберігає чернетку опису. Право <c>Registry.EditDefinition</c>. Опублікований
/// опис не змінюється.
/// </summary>
public sealed class SaveRegistryDefinitionDraftHandler(
    IRegistryStore registries,
    IRegistryDraftStore drafts,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право на зміну опису довідника.</summary>
    public const string Permission = "Registry.EditDefinition";

    /// <summary>Створює або замінює чернетку.</summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="request">Повний стан опису, причина, версія чернетки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="ifMatch">
    /// Заголовок <c>If-Match</c> із <c>definitionVersion</c> опису, з якого людина будувала форму (L5-02).
    /// Обов'язковий: немає — <c>422 ECR-REQ-0422</c>; чужа версія — <c>409 ECR-REG-0409</c>.
    /// </param>
    /// <exception cref="ConcurrencyConflictException">Версія чернетки чи опису чужа — <c>409 ECR-REG-0409</c>.</exception>
    public async Task<RegistryDefinitionDraftDto> HandleAsync(
        string code, SaveRegistryDefinitionDraftRequest request, CancellationToken ct, string? ifMatch = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await Security.PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = SaveRegistryDefinitionHandler.RequireUser(currentUser);
        SaveRegistryDefinitionHandler.RequireReason(request.Reason);
        SaveRegistryDefinitionHandler.RequireNoEmptyItems(request.Fields, request.Rules, request.Keys);

        // A4-03: довжина виразу правила — одразу, а не на публікації (колонка 4000).
        foreach (var rule in request.Rules ?? [])
        {
            Ecr.Application.Expressions.ExpressionLengthGuard.Require(rule.Expression, RegistryRuleDef.MaxExpressionLength);
        }

        var definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false)
            ?? throw SaveRegistryDefinitionHandler.RegistryNotFound(code);

        // ⛔ S18: заборона на довідник виграє і над правом на опис — 404, як неіснуючий.
        RegistryAccess.EnsureNotDenied(profile, definition.Id, code);

        // PRMG: прихований реєстр групи типів дозволів не має опису, що редагується.
        Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(definition.Code);

        // ⛔ L5-02: збереження перебазовує чернетку на ПОТОЧНУ версію опису (`Replace(definition.DefinitionVersion…)`),
        // а клієнт будував форму з якоїсь давнішої. Без звірки версії пряма публікація сусіда між читанням
        // і збереженням лишалась непоміченою, і подальша публікація чернетки мовчки вимикала його правила/ключі.
        SaveRegistryDefinitionHandler.RequireCurrentVersion(definition, ifMatch);

        var draft = await drafts.FindAsync(definition.Id, ct).ConfigureAwait(false);
        RegistryDraft.RequireVersion(draft, request.RowVersion, definition.Code);

        var content = JsonSerializer.Serialize(
            new RegistryDefinitionDraftContent(
                request.Fields ?? [], request.Rules ?? [], request.Keys, request.CodeMode),
            RegistryDraft.Json);

        // Збереження чернетки перебазовує її на поточну версію: клієнт надсилає
        // ПОВНИЙ стан, прочитаний разом з опублікованим описом.
        var isNew = draft is null;
        if (draft is null)
        {
            draft = new RegistryDefinitionDraft(
                definition.Id, definition.DefinitionVersion, content, request.Reason, userId, clock.UtcNow);
            drafts.Add(draft);
        }
        else
        {
            draft.Replace(definition.DefinitionVersion, content, request.Reason, userId, clock.UtcNow);
        }

        try
        {
            await SaveAsync(definition, content, request.Reason, userId, ct).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException) when (isNew)
        {
            // ⛔ B158 d5. Перша чернетка: «чернетки немає» прочитано без блокування, тож два одночасні перші збереження
            // проходять перевірку обидва, і другого відбиває `PK_RegistryDefinitionDraft` (арм `DuplicateRefusalsAdmin` —
            // загальний 409). `{rowVersion}` переможця база не каже: відчіплюємо свою невдалу вставку, перечитуємо чернетку
            // тією самою перевіркою версії — і клієнт бачить ту саму відмову, що й послідовний повтор.
            drafts.Remove(draft);
            RegistryDraft.RequireVersion(
                await drafts.FindAsync(definition.Id, ct).ConfigureAwait(false), request.RowVersion, definition.Code);
            throw;
        }

        return RegistryDraft.ToDto(draft);
    }

    private async Task SaveAsync(RegistryDef definition, string content, string reason, int userId, CancellationToken ct)
    {
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "cfg.RegistryDefinitionDraft",
                    EntityId: definition.Id,
                    ChangeClass: Domain.Enums.ChangeClass.Guarded,
                    Operation: "SaveDefinitionDraft",
                    OldJson: null,
                    NewJson: content,
                    ChangeReason: reason,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Скасовує чернетку опису без публікації. Право <c>Registry.EditDefinition</c>.
/// Опублікований опис не змінюється.
/// </summary>
public sealed class DiscardRegistryDefinitionDraftHandler(
    IRegistryStore registries,
    IRegistryDraftStore drafts,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право на зміну опису довідника.</summary>
    public const string Permission = "Registry.EditDefinition";

    /// <summary>Видаляє чернетку.</summary>
    /// <exception cref="NotFoundException">Чернетки немає — <c>ECR-REG-0404</c>.</exception>
    /// <exception cref="ConcurrencyConflictException">Версія чернетки чужа — <c>409 ECR-REG-0409</c>.</exception>
    public async Task HandleAsync(string code, string? rowVersion, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = SaveRegistryDefinitionHandler.RequireUser(currentUser);

        var definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false)
            ?? throw SaveRegistryDefinitionHandler.RegistryNotFound(code);

        // ⛔ S18: заборона на довідник виграє і над правом на опис — 404, як неіснуючий.
        RegistryAccess.EnsureNotDenied(profile, definition.Id, code);

        // PRMG: прихований реєстр групи типів дозволів не має опису, що редагується.
        Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(definition.Code);

        var draft = await drafts.FindAsync(definition.Id, ct).ConfigureAwait(false)
            ?? throw RegistryDraft.NotFound(definition.Code);

        // Без версії скасування мовчки знищило б правку, збережену з іншої вкладки.
        RegistryDraft.RequireVersion(draft, rowVersion, definition.Code);

        drafts.Remove(draft);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "cfg.RegistryDefinitionDraft",
                    EntityId: definition.Id,
                    ChangeClass: Domain.Enums.ChangeClass.Guarded,
                    Operation: "DiscardDefinitionDraft",
                    OldJson: draft.ContentJson,
                    NewJson: null,
                    ChangeReason: draft.Reason,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Публікує чернетку опису: застосовує її до довідника тим самим кодом, що й
/// пряме збереження, і прибирає чернетку. Право <c>Registry.Publish</c>.
/// </summary>
public sealed class PublishRegistryDefinitionHandler(
    IRegistryStore registries,
    IRegistryDraftStore drafts,
    SaveRegistryDefinitionHandler apply,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на публікацію опису довідника.</summary>
    public const string Permission = "Registry.Publish";

    /// <summary>Публікує чернетку.</summary>
    /// <returns>Нова версія опублікованого опису.</returns>
    /// <exception cref="NotFoundException">Чернетки немає — <c>ECR-REG-0404</c>.</exception>
    /// <exception cref="ConcurrencyConflictException">
    /// Чернетку змінили, або опис опублікували повз неї — <c>409 ECR-REG-0409</c>.
    /// </exception>
    public async Task<int> HandleAsync(string code, PublishRegistryDefinitionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await Security.PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = SaveRegistryDefinitionHandler.RequireUser(currentUser);

        var definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false)
            ?? throw SaveRegistryDefinitionHandler.RegistryNotFound(code);

        // ⛔ S18: заборона на довідник виграє і над правом на опис — 404, як неіснуючий.
        RegistryAccess.EnsureNotDenied(profile, definition.Id, code);

        // PRMG: прихований реєстр групи типів дозволів не має опису, що редагується.
        Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(definition.Code);

        var draft = await drafts.FindAsync(definition.Id, ct).ConfigureAwait(false)
            ?? throw RegistryDraft.NotFound(definition.Code);

        RegistryDraft.RequireVersion(draft, request.RowVersion, definition.Code);

        // ⛔ Опис змінили повз чернетку після її останнього збереження:
        // публікація мовчки затерла б ту зміну повним станом чернетки.
        if (draft.BaseDefinitionVersion != definition.DefinitionVersion)
        {
            throw new ConcurrencyConflictException(
                "ECR-REG-0409",
                $"Опис довідника «{definition.Code}» змінився після останнього збереження чернетки.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0409.definitionDraftStale",
                    ["registryCode"] = definition.Code,
                    ["baseVersion"] = draft.BaseDefinitionVersion.ToString(CultureInfo.InvariantCulture),
                    ["currentVersion"] = definition.DefinitionVersion.ToString(CultureInfo.InvariantCulture),
                });
        }

        var content = RegistryDraft.ToDto(draft);

        // Видалення — у тій самій транзакції, що й застосування: відмова
        // валідації (422) кидається до SaveChanges і лишає чернетку цілою.
        drafts.Remove(draft);

        return await apply
            .ApplyAsync(
                definition,
                new SaveRegistryDefinitionDto(
                    content.Fields, content.Rules, draft.Reason, content.Keys, content.CodeMode),
                "PublishDefinition",
                userId,
                profile,
                keepsMessages: true,
                ct)
            .ConfigureAwait(false);
    }
}
