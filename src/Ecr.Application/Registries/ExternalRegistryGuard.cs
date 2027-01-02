// src/Ecr.Application/Registries/ExternalRegistryGuard.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Registries;

/// <summary>
/// Записи довідника з master-джерелом <see cref="RegistrySourceKind.External"/> вручну не
/// змінюються (<c>D-211</c>): master — AF (<c>D-49</c>), дані приходять синком.
/// </summary>
/// <remarks>
/// ⛔ Виклик — у КОЖНОМУ користувацькому писачі записів (upsert, видалення, вікно чинності,
/// імпорт CSV — і прев'ю, і застосування, пакет RT-14 — і <c>dryRun</c>), до будь-якої зміни.
/// Сторож <c>ExternalRegistryManualEditGuardTests</c> (Architecture) тримає це за IL.
/// <para>
/// ⚠ <see cref="RegistrySourceKind.Hybrid"/> і <see cref="RegistrySourceKind.Local"/> — дозволено.
/// Синк (<c>RegistrySyncJob</c> → <see cref="RegistryEntryWriter"/>) гарду не кличе: це і є
/// шлях master-даних у довідник.
/// </para>
/// <para>
/// ⚠ Код — наявний <c>ECR-REG-0409</c> (конфлікт стану, 409): повторювати запит марно, правка
/// робиться в AF. Нового коду не заведено.
/// </para>
/// </remarks>
public static class ExternalRegistryGuard
{
    /// <summary>Ключ каталогу відмови.</summary>
    public const string MessageKey = "err.ECR-REG-0409.externalSource";

    /// <summary>✎ 29.11 (P-1129-REGDEL): ключ відмови «довідник в архіві» для ручної правки записів.</summary>
    public const string ArchivedMessageKey = "err.ECR-REG-0409.registryArchived";

    /// <summary>
    /// Ключ каталогу відмови для довідників складу газу (D-610): «змінюйте на сторінці Склад газу». Замінив
    /// <c>externalSourceFlert</c> («змінюйте у FLERT», <c>D-476</c>): власник складу тепер ECR.
    /// </summary>
    public const string GasCompositionMessageKey = "err.ECR-REG-0409.managedByGasComposition";

    /// <summary>
    /// Чи довідник — склад газу (<c>STREAM</c>, <c>STREAM_CASE</c>, <c>GAS_COMPOSITION</c>), який пише лише сторінка «Склад газу»
    /// (шкала версій, замкнені періоди, Σ) — загальні редактори довідників ці правила обійшли б.
    /// </summary>
    /// <remarks>✎ no-hardcode-templates PR7: за системною роллю довідника (дані), а не за кодом.</remarks>
    /// <param name="definition">Довідник.</param>
    public static bool IsGasCompositionRegistry(RegistryDef definition)
        => definition?.SystemRole is { } role && Flert.FlertCompositionSchema.PageOwnedRoles.Contains(role, StringComparer.Ordinal);

    /// <summary>
    /// ✎ DESIGN-sg-flaring §5.7 (C4): запобіжник довідників факелів (<see cref="FlaringRegistryLock.Roles"/>) —
    /// право <c>GasComposition.Edit</c> і замкнені періоди старого/нового вікна кожного зачепленого запису. Для решти
    /// довідників — нічого (і зміни навіть не обчислюються).
    /// </summary>
    /// <param name="definition">Довідник, записи якого змінює запит.</param>
    /// <param name="edits">Як дістати зміни записів (викликається лише для довідника факелів).</param>
    /// <param name="flaring">Запобіжник із контейнера.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="willWrite"><c>false</c> - only a check (dryRun): refused like the write, but waits for nobody.</param>
    /// <remarks>
    /// ⛔ Виклик — у КОЖНОМУ загальному писачі записів, що кличе <see cref="EnsureManualEditAllowed"/> (upsert, пакет, CSV,
    /// видалення, вікно чинності, перенесення, виведення/відновлення, очищення) — сторож
    /// <c>FlaringRegistryLockGuardTests</c> (Architecture, D6). Обробник, зібраний руками без запобіжника, для довідника
    /// факелів відмовляє (fail closed), а не пропускає.
    /// </remarks>
    public static async Task EnsureFlaringEditAllowedAsync(
        RegistryDef definition,
        Func<Task<IReadOnlyCollection<FlaringRegistryEdit>>> edits,
        FlaringRegistryLock? flaring,
        CancellationToken ct,
        bool willWrite = true)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(edits);

        if (!FlaringRegistryLock.Applies(definition))
        {
            return;
        }

        if (flaring is null)
        {
            throw new InvalidOperationException(
                $"Довідник «{definition.Code}» під запобіжником факелів, а обробник зібрано без FlaringRegistryLock.");
        }

        await flaring.EnsureEditAllowedAsync(definition, await edits().ConfigureAwait(false), ct, willWrite).ConfigureAwait(false);
    }

    /// <summary>
    /// The refusal of a save whose registry has changed since it was read: archived in the meantime, or its definition is another one.
    /// </summary>
    /// <param name="registries">Registries.</param>
    /// <param name="definition">Registry as it was read.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<Exception> ChangedMeanwhileAsync(IRegistryStore registries, RegistryDef definition, CancellationToken ct)
        => await registries.IsArchivedNowAsync(definition.Id, ct).ConfigureAwait(false)
            ? Archived(definition)
            : SaveRegistryDefinitionHandler.DefinitionChanged(definition);

    private static BusinessRuleException Archived(RegistryDef definition)
        => new(
            ErrorCodes.RegistryEntryInUse,
            $"Довідник «{definition.Code}» в архіві: спершу поверніть його з архіву.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ArchivedMessageKey,
                ["registryCode"] = definition.Code,
            });

    /// <summary>Відмовляє, якщо записи довідника синхронізуються з AF.</summary>
    /// <param name="definition">Довідник, записи якого змінює запит.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REG-0409</c>, <see cref="MessageKey"/>.</exception>
    public static void EnsureManualEditAllowed(RegistryDef definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        // PRMG: єдина точка ручної зміни записів (upsert, пакет, CSV, видалення, вікно чинності): прихований реєстр групи
        // типів дозволів записів не має й не матиме.
        Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(definition.Code);

        // ✎ 29.11 (P-1129-REGDEL): архівований довідник поза обігом — записи читаються, але не правляться, доки
        // адміністратор не поверне його з архіву. (Неактивний реєстр групи дозволів відмовив рядком вище.)
        if (!definition.IsActive)
        {
            throw Archived(definition);
        }

        // D-610: склад газу — власність ECR, але писати його можна лише сторінкою «Склад газу» (незалежно від SourceKind:
        // і колишнє дзеркало External, і Local): там шкала версій без перетинів, замкнені періоди й перевірка Σ.
        if (IsGasCompositionRegistry(definition))
        {
            throw new BusinessRuleException(
                ErrorCodes.RegistryEntryInUse,
                $"Записи довідника «{definition.Code}» — склад газу: змінюйте їх на сторінці «Склад газу» (D-610).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = GasCompositionMessageKey,
                    ["registryCode"] = definition.Code,
                });
        }

        if (definition.SourceKind != RegistrySourceKind.External)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.RegistryEntryInUse,
            $"Записи довідника «{definition.Code}» синхронізуються з AF: змінюйте їх в AF (D-211).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = MessageKey,
                ["registryCode"] = definition.Code,
            });
    }
}
