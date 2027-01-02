// src/Ecr.Application/Registries/SetEntryValidityHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries;

/// <summary>
/// Зміна вікна чинності запису довідника — і **негайний** перерахунок
/// <c>IsOrphaned</c> на рядках, що на нього посилаються (ФВ-8.13a, D-98).
/// </summary>
/// <remarks>
/// Перерахунок тут, а не вночі, з однієї причини: той, хто звузив вікно, має
/// одразу побачити наслідок. Нічна перевірка лишається — вона ловить те, що
/// змінилося іншими шляхами.
/// </remarks>
public sealed class SetEntryValidityHandler(
    IRegistryStore registries,
    IOrphanScanner scanner,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    Keys.RegistryKeyService? keys = null,
    FlaringRegistryLock? flaring = null,
    IRegistryRowsQuery? rows = null,
    IUiStringCatalog? texts = null)
{
    // ⚠ `keys` необов'язковий лише для тестів, що будують обробник руками (як в
    // `UpsertRegistryEntryHandler`); контейнер підставляє `RegistryKeyService` завжди. Що
    // на справжньому шляху вікно перевіряється, тримає `RegistryKeyLifecycleHttpTests`.

    /// <summary>Право на зміну даних довідника (`02-contracts.md` §9).</summary>
    public const string Permission = "Registry.EditData";

    /// <summary>Змінює вікно і перераховує ознаку.</summary>
    /// <param name="registryCode">Код довідника з маршруту.</param>
    /// <param name="registryEntryId">Запис довідника.</param>
    /// <param name="from">Початок вікна; <c>null</c> — без обмеження.</param>
    /// <param name="to">Кінець вікна; <c>null</c> — без обмеження.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="baseVersion">
    /// Version of the record the dates were shown with (D01); <c>null</c> - not compared. A date this person did not change stays as it is now.
    /// </param>
    /// <returns>Скільки рядків змінили ознаку — у той чи інший бік.</returns>
    /// <exception cref="NotFoundException">
    /// Довідника немає чи він схований забороною, запису немає чи він іншого довідника — <c>ECR-REG-0404</c>.
    /// </exception>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>409 ECR-REG-4093</c>: a date this person changes was changed by somebody else after <paramref name="baseVersion"/>.
    /// </exception>
    public async Task<int> HandleAsync(
        string registryCode, long registryEntryId, DateOnly? from, DateOnly? to, CancellationToken ct, string? baseVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryCode);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не змінює довідники.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        // ⛔ S18: спершу довідник ЗА КОДОМ з маршруту і право на нього (глобальне право АБО ресурсний
        // грант Write, A7-58), лише потім запис. Доти код з маршруту ігнорувався: право питалось на
        // довідник ЗАПИСУ, тож запис схованого довідника відповідав `404 registryId` з його
        // `registryDefId`, без гранта — `403`, а неіснуючий — `404 registryEntry`; і запис будь-якого
        // довідника змінювався через чужий код у шляху.
        var lookup = new RegistryLookup(registries, registryCode);
        await RegistryAccess
            .RequireAsync(access, currentUser, Permission, GrantLevel.Write, lookup, ct)
            .ConfigureAwait(false);

        var definition = await lookup.RequireAsync(ct).ConfigureAwait(false);

        // ⛔ D01: the version before the record itself, and once more under the locks (see UpsertRegistryEntryHandler).
        RegistryRowStamp? seen = null;
        if (baseVersion is not null)
        {
            var query = rows ?? throw new InvalidOperationException("IRegistryRowsQuery is required to compare the version of a record.");
            seen = (await query.ReadVersionsAsync([registryEntryId], ct).ConfigureAwait(false)).GetValueOrDefault(registryEntryId);
        }

        var entry = await registries.FindEntryAsync(registryEntryId, ct).ConfigureAwait(false);

        // ⛔ L5-15: видалений запис — та сама `404`, що й неіснуючий (`FindEntryAsync` видалених не фільтрує):
        // інакше вікно чинності видаленого запису змінювалось би з перерахунком IsOrphaned і ревізією довідника.
        if (entry is null || entry.IsDeleted || entry.RegistryDefId != definition.Id)
        {
            throw RegistryAccess.EntryNotFound(registryEntryId, registryCode);
        }

        if (seen is { } current)
        {
            (from, to) = await OnTopOfOthersAsync(entry, from, to, baseVersion, current, ct).ConfigureAwait(false);
        }

        var previousFrom = entry.ValidFrom;
        var previousTo = entry.ValidTo;

        // ⛔ D-211: вікно чинності запису External-довідника — теж дані AF (опис — ДО зміни вікна).
        ExternalRegistryGuard.EnsureManualEditAllowed(definition);

        // ✎ DESIGN-sg-flaring §5.7 (C4): довідник факелів — і старе, і нове вікно не перетинають замкнених періодів.
        var oldWindow = entry.Window;
        await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(
                definition,
                () => Task.FromResult<IReadOnlyCollection<FlaringRegistryEdit>>(
                    [new FlaringRegistryEdit(oldWindow, new ValidityWindow(from, to))]),
                flaring,
                ct)
            .ConfigureAwait(false);

        // F432: only the window is changed here, so an earlier actual end isn't moved without a word: the person clears or moves it first.
        if (ActualEndRule.FieldOf(definition) is { } endField
            && ActualEndRule.Of(endField, await registries.ListValuesAsync(entry.Id, ct).ConfigureAwait(false)) is { } actualEnd
            && ActualEndRule.Limit(new ValidityWindow(from, to), actualEnd).ToExclusive != to)
        {
            throw new BusinessRuleException(
                "ECR-REG-0422",
                $"The record has the actual end {actualEnd:yyyy-MM-dd}, it can't be valid after it.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.validAfterActualEnd",
                    ["actualEnd"] = actualEnd.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // Порожнє вікно відхиляє сутність (ECR-REG-0422) — до будь-яких змін
        // у документах.
        entry.SetValidity(from, to);

        definition.BumpDataRevision();

        int affected = 0;

        // ⛔ Q-244 (той самий клас дефекту, що Q-243): коментар нижче
        // стверджував «У ТІЙ САМІЙ транзакції», хоч жодної спільної
        // транзакції не було — `scanner.RescanForEntryAsync` (`ExecuteUpdateAsync`)
        // автокомітився окремо від аудиту (сирий SQL без відкритої
        // транзакції) і від фінального `SaveChangesAsync`. Тепер усе троє —
        // одним замиканням `IUnitOfWork.ExecuteInTransactionAsync`.
        //
        // ⚠ У ТІЙ САМІЙ транзакції, що й сама зміна вікна. Інакше між двома
        // комітами існує стан, у якому запис уже нечинний, а рядки ще не
        // позначені: Submit у цю мить проходить і створює зріз, який нічна
        // перевірка потім оголосить осиротілим.
        //
        // Сканер працює В ОБИДВА боки: звуження ставить ознаку, розширення —
        // знімає (ФВ-8.13a).
        //
        // ⛔ Integration-pending фікс (finding 4, другий дефект у тому самому
        // обробнику — окремий від необробленого `InvalidOperationException`
        // в `OrphanScanner`). Нове вікно ЗБЕРІГАЄТЬСЯ тут ПЕРШИМ, а не
        // востаннє: `entry.SetValidity`/`definition.BumpDataRevision` вище —
        // це зміни в трекері EF, які нікуди не пишуться, доки не
        // викликати `SaveChangesAsync`. `scanner.RescanForEntryAsync`
        // читає `dic.RegistryEntry` НОВИМ запитом через `AsNoTracking()` —
        // тобто буквальним `SELECT`, який до збереження бачить СТАРЕ вікно.
        // Порядок «спершу сканувати, тоді зберегти» (був тут) означав, що
        // перерахунок `IsOrphaned` завжди дивився на вікно, яке щойно
        // замінили, — і на звуження, і на розширення рахував НУЛЬ
        // зачеплених рядків, хоча сама зміна вікна проходила й лягала в
        // базу коректно.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            if (seen is { } still)
            {
                await RegistryEntryVersionCheck.EnsureStillAsync(rows!, registries, definition, entry, still, innerCt).ConfigureAwait(false);
            }

            // ⛔ RT-10b (§4.4): рядки ключів ДЗЕРКАЛЯТЬ вікно запису, тож перераховуються тут,
            // у тій самій транзакції, — інакше в `dic.RegistryEntryKey` лишилося б старе вікно.
            // І перевіряються: нове вікно може перетнутися з дублем ключа, якого старе не
            // зачіпало, — тоді 409 `keyWindowOverlap`, і вікно не змінюється.
            if (keys is not null)
            {
                await keys.ApplyAsync(definition, entry, innerCt).ConfigureAwait(false);
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            affected = await scanner.RescanForEntryAsync(registryEntryId, innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "dic.RegistryEntry",
                    EntityId: checked((int)registryEntryId),
                    ChangeClass: Domain.Enums.ChangeClass.Breaking,
                    Operation: "SetValidity",
                    OldJson: Window(previousFrom, previousTo),
                    NewJson: Window(from, to),
                    // ⛔ FP-7 (прохід «від першого обличчя» 2026-10-11): готова українська фраза в англійському
                    // інтерфейсі. Причина пишеться КОНВЕРТОМ `{"k","p"}` (той самий механізм, що й
                    // `integrationAudit.*`): клієнт розгортає ключ каталогу мовою читача
                    // (`structureChangeReason.ts`). Старі записи лишаються готовою фразою.
                    ChangeReason: System.Text.Json.JsonSerializer.Serialize(new
                    {
                        k = "registryAudit.entryValidityRescanned",
                        p = new { count = affected.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    }),
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // Повертається масштаб наслідку, а не «ок»: той, хто звузив вікно, має
        // бачити, скільки рядків щойно заблокував.
        return affected;
    }

    /// <summary>The dates this person changed, the others as they are now.</summary>
    private async Task<(DateOnly? From, DateOnly? To)> OnTopOfOthersAsync(
        Domain.Entities.Dictionaries.RegistryEntry entry, DateOnly? from, DateOnly? to, string? baseVersion, RegistryRowStamp current, CancellationToken ct)
    {
        var readable = Rows.RegistryRowVersion.TryDecode(baseVersion, out var opened);
        if (readable && opened == current)
        {
            return (from, to);
        }

        var past = readable ? await rows!.ReadRowsAsync([entry.Id], opened.SinceUtc, ct).ConfigureAwait(false) : null;
        if (past?.AtVersion(entry.Id, opened) is not { } then)
        {
            throw RegistryEntryVersionCheck.Changed(entry);
        }

        var labels = new List<string>();
        var first = Merged(from, then.ValidFrom, entry.ValidFrom, "registries.validFrom");
        var last = Merged(to, then.ValidTo, entry.ValidTo, "registries.validTo");
        return labels.Count == 0
            ? (first, last)
            : throw await RegistryEntryVersionCheck.SameFieldsAsync(entry, labels, [], texts, currentUser, ct).ConfigureAwait(false);

        DateOnly? Merged(DateOnly? typed, DateOnly? before, DateOnly? stored, string label)
        {
            if (typed == before)
            {
                return stored;
            }

            if (typed != stored && before != stored)
            {
                labels.Add(label);
            }

            return typed;
        }
    }

    private static string Window(DateOnly? from, DateOnly? to)
        => $"{{\"validFrom\":{Iso(from)},\"validTo\":{Iso(to)}}}";

    private static string Iso(DateOnly? value)
        => value is { } date ? $"\"{date:yyyy-MM-dd}\"" : "null";
}
