// src/Ecr.Application/Templates/LookupRegistryGuard.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates;

/// <summary>
/// RC16-2: ціль <c>Lookup</c>-колонки й <c>Lookup</c>-поля шапки мусить бути живим активним довідником.
/// </summary>
/// <remarks>
/// ⛔ У <c>cfg.ColumnDef.LookupRegistryDefId</c> зовнішнього ключа немає, тож колонка на неіснуючий довідник
/// зберігалась і публікувалась мовчки (потім - порожній випадний список і відмова на кожному введенні); у
/// <c>cfg.HeaderFieldDef</c> ключ є, і описка давала голий <c>500</c> на 547. Тепер - <c>422</c> з ключем.
///
/// ⚠ Довідник, на який у автора є заборона (<c>RegistryAccess.IsDenied</c>), відповідає ТАК САМО, як неіснуючий:
/// інакше автор шаблону з забороною на X перебором <c>Id</c> дізнавався б, які довідники існують
/// (та сама політика, що в <c>RegistryDefinitionHandlers.RequireUsableTargetAsync</c>).
/// </remarks>
internal static class LookupRegistryGuard
{
    /// <summary>Відмовляє збереження колонки, якщо довідника немає, він неактивний або заборонений автору.</summary>
    /// <param name="registries">Сховище довідників; <c>null</c> - перевірка не виконується (збирання без довідників).</param>
    /// <param name="access">Рішення доступу.</param>
    /// <param name="userId">Автор правки.</param>
    /// <param name="registryDefId">Довідник із команди.</param>
    /// <param name="currentRegistryDefId">Довідник наявної колонки (<c>null</c> - колонка нова чи без довідника).</param>
    /// <param name="columnCode">Код колонки - для тексту відмови.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="columnName">Header of the column: the refusal names the column by it.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c>, ключ <c>lookupRegistryUnknown</c>.</exception>
    internal static async Task RequireForColumnAsync(
        IRegistryStore? registries, IAccessDecisionService access, int userId, int? registryDefId,
        int? currentRegistryDefId, string columnCode, CancellationToken ct, LocalizedText? columnName = null)
    {
        // R16-1 (RC17): Lookup без довідника - 422, а не 500 на CK_ColumnDef_Lookup. Тіло без довідника при
        // наявній цілі - «не прислано = не чіпати» (ApplyOptionalFields), це не відмова.
        if (registryDefId is null)
        {
            if (currentRegistryDefId is not null)
            {
                return;
            }

            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Колонка «{columnCode}» типу Lookup потребує довідника.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.lookupRegistryRequired",
                    ["columnCode"] = columnCode,
                    ["columnName"] = (columnName ?? new LocalizedText()).Labelled(columnCode),
                });
        }

        var id = registryDefId.Value;
        if (await IsUsableAsync(registries, access, userId, id, ct).ConfigureAwait(false))
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Колонка «{columnCode}»: довідника {id.ToString(CultureInfo.InvariantCulture)} немає або він неактивний.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.lookupRegistryUnknown",
                ["columnCode"] = columnCode,
                ["columnName"] = (columnName ?? new LocalizedText()).Labelled(columnCode),
                ["registryDefId"] = id.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>Те саме для поля шапки.</summary>
    /// <param name="registries">Сховище довідників; <c>null</c> - перевірка не виконується.</param>
    /// <param name="access">Рішення доступу.</param>
    /// <param name="userId">Автор правки.</param>
    /// <param name="registryDefId">Довідник із команди.</param>
    /// <param name="currentRegistryDefId">Довідник наявного поля (<c>null</c> - поле нове чи без довідника).</param>
    /// <param name="fieldCode">Код поля - для тексту відмови.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c>, ключ <c>headerFieldLookupRegistryUnknown</c>.</exception>
    internal static async Task RequireForHeaderFieldAsync(
        IRegistryStore? registries, IAccessDecisionService access, int userId, int? registryDefId,
        int? currentRegistryDefId, string fieldCode, CancellationToken ct)
    {
        if (registryDefId is null)
        {
            if (currentRegistryDefId is not null)
            {
                return;
            }

            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Поле шапки «{fieldCode}» типу Lookup потребує довідника.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.headerFieldLookupRegistryRequired",
                    ["headerFieldCode"] = fieldCode,
                });
        }

        var id = registryDefId.Value;
        if (await IsUsableAsync(registries, access, userId, id, ct).ConfigureAwait(false))
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Поле шапки «{fieldCode}»: довідника {id.ToString(CultureInfo.InvariantCulture)} немає або він неактивний.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.headerFieldLookupRegistryUnknown",
                ["headerFieldCode"] = fieldCode,
                ["registryDefId"] = id.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>
    /// ✎ 29.11 (P-1129-REGDEL): у транзакції запису — спільний замок проти архівування/видалення довідника і повторна
    /// перевірка «довідник є й активний» уже під ним (<see cref="IRegistryBindingLock"/>).
    /// </summary>
    /// <param name="bindingLock">Замок; <c>null</c> — збирання без бази (модульні тести обробника).</param>
    /// <param name="registryDefId">Ціль прив'язки (<c>null</c> — прив'язка не змінюється).</param>
    /// <param name="code">Код колонки чи поля шапки — для тексту відмови.</param>
    /// <param name="headerField"><c>true</c> — поле шапки (свій ключ відмови).</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="name">Header of the column: the refusal names the column by it.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c>, ключ <c>lookupRegistryUnknown</c> /
    /// <c>headerFieldLookupRegistryUnknown</c> — та сама відповідь, що й без гонки.</exception>
    internal static async Task RequireActiveUnderLockAsync(
        IRegistryBindingLock? bindingLock, int? registryDefId, string code, bool headerField, CancellationToken ct,
        LocalizedText? name = null)
    {
        if (bindingLock is null || registryDefId is not { } id)
        {
            return;
        }

        if (await bindingLock.EnterBindAsync(id, ct).ConfigureAwait(false))
        {
            return;
        }

        var registry = id.ToString(CultureInfo.InvariantCulture);
        throw headerField
            ? new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Поле шапки «{code}»: довідника {registry} немає або він неактивний.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.headerFieldLookupRegistryUnknown",
                    ["headerFieldCode"] = code,
                    ["registryDefId"] = registry,
                })
            : new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Колонка «{code}»: довідника {registry} немає або він неактивний.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.lookupRegistryUnknown",
                    ["columnCode"] = code,
                    ["columnName"] = (name ?? new LocalizedText()).Labelled(code),
                    ["registryDefId"] = registry,
                });
    }

    private static async Task<bool> IsUsableAsync(
        IRegistryStore? registries, IAccessDecisionService access, int userId, int registryDefId, CancellationToken ct)
    {
        if (registries is null)
        {
            return true;
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        if (RegistryAccess.IsDenied(profile, registryDefId))
        {
            return false;
        }

        var definition = await registries.FindDefinitionByIdAsync(registryDefId, ct).ConfigureAwait(false);

        return definition is { IsActive: true };
    }
}
