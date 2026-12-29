// src/Ecr.Application/Registries/UpsertRegistryEntryHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries;

/// <summary>Результат upsert запису довідника (RT-17a).</summary>
/// <param name="Id">Запис.</param>
/// <param name="Warnings">Порушення правил рівнів <c>Info</c>/<c>Warning</c>: запис збережено.</param>
public sealed record RegistryEntryUpsertResult(long Id, IReadOnlyList<Rules.RegistryRuleViolationDto> Warnings);

/// <summary>Створення і зміна запису довідника (ФВ-8.6, ФВ-8.7).</summary>
/// <remarks>
/// ⚠ Значення, ключі, ревізія й аудит — через <see cref="RegistryEntryWriter"/> (S6): тут лише
/// те, що належить саме інтерактивному запиту, — право, пошук чи створення запису за Id/кодом,
/// назва й батько.
/// </remarks>
public sealed class UpsertRegistryEntryHandler(
    IRegistryStore registries,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    RegistryEntryWriter writer,
    IUnitOfWork? uow = null,
    Rules.IRegistryRuleEngine? rules = null,
    IRegistryHierarchyStore? hierarchy = null,
    Nae.NaeTreeNodePolicy? nae = null,
    FlaringRegistryLock? flaring = null,
    IRegistryRowsQuery? rows = null,
    IUiStringCatalog? texts = null)
{
    // ⚠ `nae` (типи вузлів НАЕ, людина 03.11) — правила дерева НАЕ: назва en, похідні RegionCode/AreaCode, унікальність номера
    // в області. Контейнер підставляє його завжди; без нього (ручні тести) дерево НАЕ пишеться як звичайний довідник.
    // ⚠ `uow` і `rules` необов'язкові лише для тестів, що будують обробник руками (довідники без
    // правил) — той самий прийом, що `keys` у RegistryEntryWriter. Контейнер підставляє обидва
    // завжди; що правила на справжньому шляху виконуються, тримає `RegistryRulesHttpTests`.

    /// <summary>
    /// Право на зміну ДАНИХ довідника (`02-contracts.md` §9).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>Registry.EditData</c> і <c>Registry.EditDefinition</c> — різні
    /// права: змінювати значення і змінювати склад полів довідника може не
    /// той самий користувач.
    /// </remarks>
    public const string Permission = "Registry.EditData";

    /// <summary>Тип події журналу безпеки.</summary>
    /// <remarks>
    /// ⚠ Досі зміна ЗНАЧЕННЯ поля запису довідника не лишала жодного сліду —
    /// на відміну від зміни ОПИСУ довідника (<c>SaveRegistryDefinitionHandler</c>,
    /// <c>aud.StructureChange</c>) чи зміни комірки документа
    /// (<c>aud.CellChange</c>). Подія пишеться в <c>aud.SecurityEvent</c> —
    /// той самий журнал, що вже приймає довільні події через
    /// <c>EventType</c>/<c>DetailsJson</c> (<c>DocumentKeyChanged</c>,
    /// <c>UserLocked</c> тощо) — окрема таблиця історії значень не завелася б
    /// без міграції, а її тут свідомо нема (правило проєкту: одна міграція за
    /// раз, паралельно вже йде інша).
    /// </remarks>
    public const string ValueChangedEventType = RegistryEntryWriter.ValueChangedEventType;

    /// <summary>Створює або оновлює запис і повертає його ідентифікатор.</summary>
    /// <param name="dto">Опис запису.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Довідника або запису немає.</exception>
    /// <exception cref="BusinessRuleException">Код зайнятий або невалідний.</exception>
    public async Task<long> HandleAsync(RegistryEntryUpsertDto dto, CancellationToken ct)
        => (await HandleWithWarningsAsync(dto, registryCode: null, ct).ConfigureAwait(false)).Id;

    /// <summary>
    /// Створює або оновлює запис і повертає його ідентифікатор разом із порушеннями правил, що
    /// запису не зупинили (RT-17a, <c>warnings[]</c> відповіді, §7.1).
    /// </summary>
    /// <param name="dto">Опис запису.</param>
    /// <param name="registryCode">
    /// Код довідника з маршруту; <c>null</c> — без звірки (виклик не з HTTP). Не той довідник, що
    /// <c>dto.RegistryDefId</c>, — <c>404</c>, як неіснуючий (S18).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Довідника або запису немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Код зайнятий або невалідний; <c>422 ECR-REG-4221</c> — порушено правило рівня <c>Error</c>
    /// (власне правило запису або правило батька композиції), запис відкочено.
    /// </exception>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>409 ECR-REG-4093 entryFieldsChanged</c>: a field of this save was changed by somebody else after <c>dto.BaseVersion</c> was
    /// read; nothing is written. Changes of other fields stay, and this save is made on top of them.
    /// </exception>
    public async Task<RegistryEntryUpsertResult> HandleWithWarningsAsync(
        RegistryEntryUpsertDto dto, string? registryCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        // ⚠ Глобальне право АБО ресурсний грант рівня Write на ЦЕЙ довідник
        // (A7-58): dto.RegistryDefId уже відомий з запиту, тож жодного
        // додаткового походу в базу перевірка не додає.
        await RegistryAccess
            .RequireAsync(access, currentUser, Permission, GrantLevel.Write, dto.RegistryDefId, ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не змінює довідники.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var definition = await registries.FindDefinitionByIdAsync(dto.RegistryDefId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-REG-0404",
                $"Довідника {dto.RegistryDefId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0404.registryId",
                    ["registryDefId"] = dto.RegistryDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        // ⛔ S18: код у маршруті — не декорація. Доти він ігнорувався, і запис будь-якого довідника,
        // до якого є право, змінювався через адресу іншого.
        if (registryCode is not null
            && !string.Equals(definition.Code, registryCode, StringComparison.OrdinalIgnoreCase))
        {
            throw RegistryAccess.NotFound(registryCode);
        }

        // ⛔ D-211: записи External-довідника — лише синком з AF. Гард → запис → правила.
        ExternalRegistryGuard.EnsureManualEditAllowed(definition);

        // ⛔ D01: the version is read BEFORE the record is loaded for the first time and compared again under the locks: a save that
        // commits in between is never written over with what was loaded before it.
        RegistryRowsSlice? now = null;
        if (dto.Id is { } versioned && dto.BaseVersion is not null)
        {
            var query = rows ?? throw new InvalidOperationException("IRegistryRowsQuery is required to compare the version of a record.");
            now = await query.ReadRowsAsync([versioned], asOfUtc: null, ct).ConfigureAwait(false);
        }

        // ✎ DESIGN-sg-flaring §5.7 (C4): довідник факелів — GasComposition.Edit і замкнені періоди вікна запису. Upsert вікна
        // не змінює: наявний запис — зміна на всьому його вікні, новий — вставка без меж (D5: новий код дозволено).
        async Task<IReadOnlyCollection<FlaringRegistryEdit>> FlaringEditsAsync()
            => dto.Id is { } existingId && await registries.FindEntryAsync(existingId, ct).ConfigureAwait(false) is { } existing
                ? [FlaringRegistryEdit.Change(existing.Window)]
                : [FlaringRegistryEdit.Insert(null)];

        await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(definition, FlaringEditsAsync, flaring, ct).ConfigureAwait(false);

        if (now is not null)
        {
            dto = await OnTopOfOthersAsync(definition, dto, now, ct).ConfigureAwait(false);
        }

        // ⛔ L1-13: батько з тіла запиту — живий запис ЦЬОГО довідника (ієрархія). Раніше не звірявся: запис
        // чужого довідника ставав батьком, неіснуючий id — 500 на зовнішньому ключі (оракул існування id).
        if (dto.ParentEntryId is { } parentId)
        {
            var parent = await registries.FindEntryAsync(parentId, ct).ConfigureAwait(false);
            if (parent is null || parent.IsDeleted || parent.RegistryDefId != definition.Id)
            {
                throw RegistryAccess.EntryNotFound(parentId, definition.Code);
            }
        }

        // ⛔ Число текстом — за мовою користувача, до writer'а («12,5» не стає 125). Неоднозначне
        // («1,234» в en-US) — 422 з обома прочитаннями, до створення запису. Writer і синк лишаються
        // інваріантними (RegistryUserNumbers).
        var values = RegistryUserNumbers.Parse(
            definition, dto.Values, Localization.NumberCulture.ForLanguage(currentUser.Language));

        // Код валідується як EcrCode (D-89) — тим самим правилом, що коди
        // колонок і шаблонів. Окреме «майже таке саме» правило для довідників
        // розійшлося б із рештою системи на першому ж символі.
        //
        // ⛔ RT-12 (D-157): у довіднику з `CodeMode = Auto` код НОВОГО запису видає послідовність
        // — через writer, як і в CSV та пакеті. Код у запиті тоді має бути порожнім: чужа шкала
        // кодів у тому самому довіднику зробила б пошук за кодом неоднозначним. Для наявного
        // запису (`Id`) код не змінюється в жодному режимі, тож і не перевіряється тут.
        var auto = definition.CodeMode == RegistryCodeMode.Auto;
        EcrCode? code = auto ? null : EcrCode.Create(dto.Code);

        // ⛔ D14 (AU-14): новий запис без жодної непорожньої мови назви — 422 ДО створення: без назви перелік показував
        // `code`, і запис «без імені» приймався мовчки. До резервування автокоду, щоб відмова не з'їдала номер послідовності.
        if (dto.Id is null && WithoutEmpty(dto.Display).Values.Count == 0)
        {
            throw NameRequired(definition, dto.Code);
        }

        var entry = dto.Id is { } id
            ? await LoadAsync(id, definition, ct).ConfigureAwait(false)
            : await CreateAsync(
                definition.Id,
                code ?? await AutoCodeAsync(definition, dto.Code, ct).ConfigureAwait(false),
                dto,
                userId,
                ct).ConfigureAwait(false);

        // ⛔ X-03: назва ЗЛИВАЄТЬСЯ з наявною, а не заміняється. Доти
        // `Rename(dto.Display)` писав рівно те, що приїхало, — а форма правки
        // (до фіксу клієнта) везла назву лише під `en`, і кожне збереження
        // запису мовчки стирало російський і казахський переклади. Мова, якої
        // в запиті немає, лишається як була; мова з порожнім текстом —
        // свідомо прибирається (так клієнт каже «цей переклад видалено»).
        var name = dto.Id is null ? WithoutEmpty(dto.Display) : Merge(entry.DisplayL10n, dto.Display);

        // ⛔ D14: правка, що стирає ВСІ мови наявної назви, — та сама відмова. Запис, що вже лежить без назви (давні дані),
        // правкою значень без назви в запиті не блокується: назва лишається як була (X-03).
        if (name.Values.Count == 0 && WithoutEmpty(entry.DisplayL10n).Values.Count > 0)
        {
            throw NameRequired(definition, entry.Code);
        }

        entry.Rename(name);
        (IReadOnlyList<RegistryLevelDef> Levels, RegistryLevelDef Level)? placement = null;
        var naeTree = nae is not null && Nae.NaeTreeNodePolicy.IsNaeTree(definition);
        if (definition.IsHierarchical)
        {
            if (naeTree && entry.IsPersisted)
            {
                // A changed parent moves the subtree: the region/area of its NAE sources must not change (before SetParent).
                await nae!.EnsureMoveKeepsScopeAsync(definition, entry.Id, dto.ParentEntryId, ct).ConfigureAwait(false);
            }

            var oldLevelId = entry.LevelId;
            placement = await ApplyHierarchyAsync(definition, entry, dto, ct).ConfigureAwait(false);
            if (naeTree)
            {
                // Out of SRC — refused; INTO SRC — the usual SRC rules below (number required and free, derived region/area).
                if (entry.IsPersisted)
                {
                    Nae.NaeTreeNodePolicy.EnsureNotLeavingSource(placement.Value.Levels, oldLevelId, placement.Value.Level, entry.Code);
                }

                values = await nae!.PrepareAsync(definition, entry, placement.Value.Level, dto.ParentEntryId, values, ct).ConfigureAwait(false);
            }
        }
        else
        {
            entry.SetParent(dto.ParentEntryId);
        }

        var changes = await writer.ApplyValuesAsync(definition, entry, values, prefetch: null, ct).ConfigureAwait(false);

        // ⛔ Вікно дії сюди НЕ приймається, хоча воно є полем запису: його
        // зміна тягне перерахунок IsOrphaned (ФВ-8.13a), і зроблена мимохідь
        // тут вона лишила б рядки з ознакою, яку ніхто не перерахував. Для
        // цього є SetEntryValidityHandler.

        // Ревізія (завжди, навіть коли змінилася лише назва), складений ключ RT-10a у
        // транзакції збереження, і ОДНА подія аудиту на всі змінені поля — після коміту.
        if (rules is null || uow is null)
        {
            IReadOnlyList<RegistryEntryUpdate> plain = naeTree && placement is { } pl
                ? await nae!.PlanScopeCascadeAsync(definition, entry, pl.Level, values, changes, ct).ConfigureAwait(false)
                : Array.Empty<RegistryEntryUpdate>();
            await writer.SaveEntryAsync(definition, entry, changes, userId, ct).ConfigureAwait(false);
            await ApplyScopeCascadeAsync(definition, plain, ct).ConfigureAwait(false);
            return new RegistryEntryUpsertResult(entry.Id, []);
        }

        IReadOnlyList<RegistryEntryUpdate> cascade = [];

        // ⛔ RT-17a (§6): правила — ПІСЛЯ збереження, у ТІЙ САМІЙ транзакції: знімок довідників
        // бачить запис таким, яким він ляже, а порушення рівня Error відкочує і запис, і його
        // ключ, і подію аудиту. Перевіряються й правила батька композиції (Σ складу кейсу).
        var check = Rules.RegistryRuleCheck.None;
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                if (now is not null)
                {
                    await RegistryEntryVersionCheck
                        .EnsureStillAsync(rows!, registries, definition, entry, now.Versions.GetValueOrDefault(entry.Id), token)
                        .ConfigureAwait(false);
                }

                // N2: the placement was validated before the transaction; take the tree lock (the row move/retire write) and
                // validate once more on fresh data, so a concurrent move cannot slip a cycle or a wrong level past the check.
                if (placement is { } p && hierarchy is not null)
                {
                    await hierarchy.LockTreeAsync(definition.Id, token).ConfigureAwait(false);
                    await Hierarchy.RegistryHierarchyPlacement.EnsureAsync(
                        hierarchy, definition.Id, p.Levels, entry.IsPersisted ? entry.Id : null, dto.ParentEntryId, p.Level, token)
                        .ConfigureAwait(false);

                    // NAE Q3 (03.11): the number is free in its region/area — under the same tree lock, so two concurrent
                    // creates of one number cannot both pass.
                    if (naeTree)
                    {
                        await nae!.EnsureCodeFreeAsync(definition, entry, p.Level, dto.ParentEntryId, values, token).ConfigureAwait(false);

                        // Coordinator 03.11: a changed RegionCode (REGION) / AreaCode (AREA) cascades to the stored codes of the
                        // sources below — pre-checked here (409 naeCodeTaken, nothing written), written after the node.
                        cascade = await nae.PlanScopeCascadeAsync(definition, entry, p.Level, values, changes, token).ConfigureAwait(false);
                    }
                }

                await writer.SaveEntryAsync(definition, entry, changes, userId, token).ConfigureAwait(false);
                await ApplyScopeCascadeAsync(definition, cascade, token).ConfigureAwait(false);
                check = await rules.EvaluateAsync(definition, [entry.Id], [], businessDate: null, token).ConfigureAwait(false);
                check.ThrowIfErrors();
            },
            ct).ConfigureAwait(false);

        return new RegistryEntryUpsertResult(entry.Id, check.Warnings);
    }

    /// <summary>
    /// D01: what this person changed, on top of what others have saved since the form was opened. A name, parent or value the form only
    /// carries along is left out, so it does not go back over a newer one.
    /// </summary>
    /// <param name="definition">Registry.</param>
    /// <param name="dto">The save; <c>BaseVersion</c> is given.</param>
    /// <param name="now">Values and version as they are now.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException"><c>ECR-REG-4093</c>: the same fields were changed.</exception>
    private async Task<RegistryEntryUpsertDto> OnTopOfOthersAsync(
        RegistryDef definition, RegistryEntryUpsertDto dto, RegistryRowsSlice now, CancellationToken ct)
    {
        var id = dto.Id!.Value;
        if (!now.Versions.TryGetValue(id, out var current))
        {
            return dto; // No such record: the load below says so.
        }

        var readable = Rows.RegistryRowVersion.TryDecode(dto.BaseVersion, out var opened);
        if (readable && opened == current)
        {
            return dto;
        }

        var entry = await LoadAsync(id, definition, ct).ConfigureAwait(false);
        var then = readable ? await rows!.FindEntryAsOfAsync(id, opened, ct).ConfigureAwait(false) : null;
        if (then is null)
        {
            throw RegistryEntryVersionCheck.Changed(entry);
        }

        var labels = new List<string>();
        var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var renamed = false;
        foreach (var (language, text) in dto.Display?.Values ?? new Dictionary<string, string>())
        {
            var (typed, before, stored) = (NullIfBlank(text), NameIn(then.DisplayL10n, language), NameIn(entry.DisplayL10n, language));
            if (typed == before || typed == stored)
            {
                continue;
            }

            display[language] = text;
            renamed |= before != stored;
        }

        if (renamed)
        {
            labels.Add("registries.name");
        }

        var parent = dto.ParentEntryId;
        if (then.ParentEntryId != entry.ParentEntryId || then.LevelId != entry.LevelId)
        {
            if (dto.LevelCode is not null || (parent != then.ParentEntryId && parent != entry.ParentEntryId))
            {
                labels.Add("registries.parent");
            }

            parent = entry.ParentEntryId;
        }

        var valuesThen = (await rows!.ReadRowsAsync([id], opened, ct).ConfigureAwait(false)).Values.ToDictionary(v => v.RegistryFieldDefId);
        var valuesNow = now.Values.ToDictionary(v => v.RegistryFieldDefId);
        var typedValues = RegistryUserNumbers.Parse(definition, dto.Values, Localization.NumberCulture.ForLanguage(currentUser.Language));
        var fields = definition.Fields
            .Where(f => typedValues.TryGetValue(f.Code, out var typed)
                && Held(valuesNow.GetValueOrDefault(f.Id), f.DataType) is var stored
                && !Equals(Held(valuesThen.GetValueOrDefault(f.Id), f.DataType), stored)
                && !IsTyped(f, typed, stored))
            .ToList();

        if (labels.Count > 0 || fields.Count > 0)
        {
            throw await RegistryEntryVersionCheck.SameFieldsAsync(entry, labels, fields, texts, currentUser, ct).ConfigureAwait(false);
        }

        return dto with { Display = new LocalizedText(display), ParentEntryId = parent };
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string? NameIn(LocalizedText name, string language)
        => NullIfBlank(name.Values.FirstOrDefault(v => string.Equals(v.Key, language, StringComparison.OrdinalIgnoreCase)).Value);

    /// <summary>The value of a field; <c>null</c> - not filled (a cleared value keeps its row).</summary>
    private static object? Held(RegistryRowValue? value, CellDataType type)
    {
        if (value is null)
        {
            return null;
        }

        return (object?)value.Numeric ?? value.Text ?? (object?)value.Date ?? (object?)value.Bool ?? (object?)value.RefEntryId
            ?? (type == CellDataType.Unit ? value.UnitId : null);
    }

    /// <summary>Whether the typed value is the one that is stored already, compared as it would be written.</summary>
    private static bool IsTyped(RegistryFieldDef field, object? typed, object? stored)
    {
        var value = new RegistryValue(0L, field.Id);
        try
        {
            value.Set(field.DataType, Documents.CellValueReader.Normalize(typed), field.UnitId);
        }
        catch (Domain.Abstractions.DomainException)
        {
            return false; // Not a value of this field: the refusal of the conflict comes first.
        }

        return Equals(RegistryEntryWriter.RawValue(value, field.DataType), stored);
    }

    /// <summary>
    /// Writes the planned region/area updates of NAE sources through the registry writer (the same path as an upsert: value
    /// checks, composite key, data revision and one <c>RegistryValueChanged</c> audit event per source).
    /// </summary>
    private async Task ApplyScopeCascadeAsync(RegistryDef definition, IReadOnlyList<RegistryEntryUpdate> cascade, CancellationToken ct)
    {
        if (cascade.Count == 0)
        {
            return;
        }

        var result = await writer.UpdateAsync(new RegistryEntryUpdateBatch(definition.Id, cascade), ct).ConfigureAwait(false);
        if (result.Errors.Count > 0)
        {
            var first = result.Errors[0];
            throw new BusinessRuleException(
                "ECR-REG-0422",
                $"NAE scope cascade failed for entry {first.Key}: {first.MessageKey}.",
                new Dictionary<string, object?> { ["messageKey"] = first.MessageKey });
        }
    }

    /// <summary>
    /// Places an entry of a hierarchical registry (NAE plan N1): level, parent, order of levels, cycles, subtree — validated
    /// against fresh data before the entry is saved (<c>422 ECR-REG-0422</c>).
    /// </summary>
    private async Task<(IReadOnlyList<RegistryLevelDef> Levels, RegistryLevelDef Level)> ApplyHierarchyAsync(
        RegistryDef definition, RegistryEntry entry, RegistryEntryUpsertDto dto, CancellationToken ct)
    {
        var store = hierarchy
            ?? throw new InvalidOperationException("IRegistryHierarchyStore is required for hierarchical registries.");
        var levels = await store.ListLevelsAsync(definition.Id, ct).ConfigureAwait(false);

        var level = dto.LevelCode is not null
            ? Hierarchy.RegistryHierarchyPlacement.LevelByCode(levels, dto.LevelCode)
            : levels.FirstOrDefault(l => l.Id == entry.LevelId) ?? throw Hierarchy.RegistryHierarchyPlacement.LevelRequired();

        await Hierarchy.RegistryHierarchyPlacement.EnsureAsync(
            store, definition.Id, levels, entry.IsPersisted ? entry.Id : null, dto.ParentEntryId, level, ct).ConfigureAwait(false);

        entry.SetParent(dto.ParentEntryId);
        entry.SetLevel(level.Id);
        return (levels, level);
    }

    /// <summary>Наявна назва, поверх якої лягли мови з запиту (X-03).</summary>
    /// <remarks>
    /// ⚠ Порожній або пробільний текст мови в запиті — видалення цього
    /// перекладу; мова, якої в запиті немає зовсім, — без змін.
    /// </remarks>
    internal static LocalizedText Merge(LocalizedText current, LocalizedText? incoming)
    {
        var merged = new Dictionary<string, string>(current.Values, StringComparer.OrdinalIgnoreCase);

        foreach (var (language, text) in incoming?.Values ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                merged.Remove(language);
            }
            else
            {
                merged[language] = text;
            }
        }

        return new LocalizedText(merged);
    }

    /// <summary>Назва нового запису без порожніх мов.</summary>
    private static LocalizedText WithoutEmpty(LocalizedText? display)
        => Merge(new LocalizedText(), display);

    /// <summary><c>422 ECR-REG-4222 entryNameRequired</c>: у назві запису немає жодної непорожньої мови (D14).</summary>
    private static BusinessRuleException NameRequired(RegistryDef definition, string? code)
        => new(
            Domain.Errors.ErrorCodes.RegistryEntryNameRequired,
            $"Запис довідника «{definition.Code}» потребує назви хоча б однією мовою.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REG-4222.entryNameRequired",
                ["registryCode"] = definition.Code,
                ["code"] = code ?? string.Empty,
            });

    /// <summary>Код нового запису довідника з <c>CodeMode = Auto</c> (<c>D-157</c>).</summary>
    /// <exception cref="BusinessRuleException"><c>ECR-REG-0422</c>, <c>entryCodeAutomatic</c>: запит назвав свій код.</exception>
    private async Task<EcrCode> AutoCodeAsync(RegistryDef definition, string? requested, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            throw new BusinessRuleException(
                "ECR-REG-0422",
                $"Коди записів довідника «{definition.Code}» видає система: для нового запису код лишають порожнім.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.entryCodeAutomatic",
                    ["registryCode"] = definition.Code,
                    ["code"] = requested,
                });
        }

        return (await writer.ReserveAutoCodesAsync(definition, 1, ct).ConfigureAwait(false)).Dequeue();
    }

    private async Task<RegistryEntry> LoadAsync(long id, RegistryDef definition, CancellationToken ct)
    {
        var entry = await registries.FindEntryAsync(id, ct).ConfigureAwait(false);

        // Переносити запис між довідниками не можна: у комірках лежить його Id,
        // а колонка оголошує LookupRegistryDefId — після переносу значення
        // лишилося б валідним числом і невалідним посиланням.
        //
        // ⛔ S18: запис іншого довідника — та сама `404 registryEntry`, що й неіснуючий. Доти тут
        // була `422 entryWrongRegistry` з `ownerRegistryDefId`: перебором Id вона розкривала, які
        // записи є і в якому довіднику — зокрема в схованому забороною.
        //
        // ⛔ L5-15 (аудит 2026-10-09): логічно видалений запис — теж `404 registryEntry`. `FindEntryAsync`
        // видалених не фільтрує, і ручна правка за Id писала значення, назву й ревізію в запис, якого вже
        // немає в переліках: «воскресити» його не можна, а мовчки змінити — можна. Так само, як у батька
        // нижче, у GET запису, пакеті й зовнішніх ключах.
        if (entry is null || entry.IsDeleted || entry.RegistryDefId != definition.Id)
        {
            throw RegistryAccess.EntryNotFound(id, definition.Code);
        }

        return entry;
    }

    private async Task<RegistryEntry> CreateAsync(
        int registryDefId, EcrCode code, RegistryEntryUpsertDto dto, int userId, CancellationToken ct)
    {
        var duplicate = await registries.FindEntryByCodeAsync(registryDefId, code.Value, ct).ConfigureAwait(false);
        if (duplicate is not null)
        {
            // ⚠ Саме 409, а не «оновити знайдений»: тихе злиття з однойменним
            // записом підмінило б Id у нових комірках, і два різні об'єкти
            // стали б одним заднім числом.
            throw new BusinessRuleException(
                "ECR-REG-0409",
                $"Запис із кодом «{code.Value}» у цьому довіднику вже існує (Id {duplicate.Id}).",
                // ⛔ Q-30x: the generalized ExceptionHandlingMiddleware path
                // (messageKey) — без нього подробиця доїжджала клієнту сирим
                // Ukrainian sentence regardless of the UI language.
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0409.entryCodeTaken",
                    ["code"] = code.Value,
                    ["id"] = duplicate.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        return writer.AddEntry(registryDefId, code, dto.Display, userId);
    }
}
