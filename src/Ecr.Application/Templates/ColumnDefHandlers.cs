// src/Ecr.Application/Templates/ColumnDefHandlers.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates;

/// <summary>
/// Записує колонку таблиці версії-чернетки: другий вертикальний зріз
/// авторства структури шаблону через API (<c>ФВ-2.1</c>..<c>ФВ-2.5</c>), за
/// зразком <see cref="SaveSheetDefHandler"/> (<c>W5.0</c>).
/// </summary>
/// <remarks>
/// ⚠ Таблиця адресується числовим <c>Id</c>, а не парою кодів
/// (<c>sheets/{sheetCode}/tables/{tableCode}/columns/{code}</c>) — та сама
/// форма, що й <c>SaveTableRelationCommand.SourceTableDefId</c>/
/// <c>TargetTableDefId</c> у цьому ж контролері (<see
/// cref="SaveTableRelationHandler"/>). Екран колонки відкривається з рядка
/// таблиці в уже завантаженій структурі (<c>GET …/structure</c>), де
/// <c>TableDto.Id</c> вже є, — повторне кодування шляху через коди аркуша й
/// таблиці означало б розв'язувати вдруге те, що сервер розв'язав один раз.
///
/// ⛔ <c>DataType</c> незмінний після створення: домен НЕ дає сеттера для
/// нього (так само, як <c>TableDef.LayoutKind</c>/<c>RowMode</c> — властивості,
/// що визначають форму сутності, сеттерів не мають узагалі). Те, що
/// <see cref="ChangeClassifier.GuardedFields"/> уже класифікує зміну
/// <c>DataType</c> як <c>Guarded</c>, а не <c>Breaking</c>, — це готовність
/// класифікатора до МАЙБУТНЬОЇ стратегії міграції (зміна тлумачення значення
/// без втрати даних), якої в цьому зрізі ще нема. Без неї мовчки прийняти
/// нову <c>DataType</c> означало б, що вже введені значення читаються під
/// невідповідним типом — тому повторний <c>PUT</c> із іншим типом відхиляється
/// явно, а не ігнорується мовчки.
///
/// ⛔ Той самий <see cref="IMetadataCache.InvalidateAsync"/>, що й у
/// <see cref="SaveSheetDefHandler"/> — з тієї самої причини (див. коментар
/// класу там): без нього прогрітий кеш <c>GET …/structure</c> віддавав би
/// знімок без щойно доданої чи зміненої колонки.
/// </remarks>
public sealed class SaveColumnDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IUnitCatalog units,
    IRegistryStore? registries = null,
    IStyleCatalog? styles = null,
    IRegistryBindingLock? bindingLock = null)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Створює або змінює колонку.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить колонка.</param>
    /// <param name="code">Код колонки.</param>
    /// <param name="command">Налаштування колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії або таблиці немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Версія структурно заморожена (<c>ECR-TMPL-0409</c>), повторний запис
    /// змінює <c>DataType</c> наявної колонки або одиниці <c>UnitId</c> у
    /// довіднику немає (<c>ECR-TMPL-0422</c>).
    /// </exception>
    public async Task<ColumnDefDto> HandleAsync(
        int templateVersionId, int tableDefId, string code, SaveColumnDefCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                ErrorCodes.Unauthorized,
                "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        version.EnsureStructurallyMutable();
        version.TouchDraft(userId, clock.UtcNow);

        var table = FindTable(version, tableDefId);

        var ecrCode = EcrCode.Create(code);
        var header = new LocalizedText(new Dictionary<string, string>(command.HeaderL10n, StringComparer.OrdinalIgnoreCase));

        // ⛔ Не видалені (аудит 2026-09-16, §4.4). Саме тут дефект був
        // найпомітнішим: перевірка нижче кидає «тип колонки незмінний», тож
        // користувач, який видалив Decimal-колонку `LIMIT` і хоче завести нову
        // String-колонку з тим самим кодом, отримував ECR-TMPL-0422 про
        // незмінність типу МЕРТВОЇ колонки — помилку, у якій немає жодної
        // підказки, що робити.
        var existing = table.Columns.FirstOrDefault(
            c => !c.IsDeleted && string.Equals(c.Code, ecrCode.Value, StringComparison.Ordinal));


        // ⛔ Мертва сутність із тим самим кодом — ЯВНА відмова з поясненням
        // (аудит 2026-09-16, §4.4). Код — це ідентичність, і домен тримає його
        // унікальним включно з м'яко видаленими (TableDef.AddColumn), тож «оживлення»
        // тут не вигадується: операції відродження в системі немає. Але й тиха
        // гілка оновлення мертвої сутності, яка була тут доти, не годилася —
        // вона впиралася в «тип колонки незмінний» про тип МЕРТВОЇ колонки. Тепер користувач читає, що саме сталося і що з цим робити.
        if (existing is null && table.Columns.Any(c => c.IsDeleted && string.Equals(c.Code, ecrCode.Value, StringComparison.Ordinal)))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Код колонки «{code}» зайнятий видаленою колонкою цієї таблиці. " +
                "Код — це ідентичність: комірки посилаються саме на нього, тому повторно " +
                "використати його в цій версії не можна. Заведіть колонку з іншим кодом " +
                "або клонуйте версію.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.columnCodeTakenByDeleted",
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["columnCode"] = code,
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                    ["columnName"] = table.Columns.First(c => c.IsDeleted && string.Equals(c.Code, ecrCode.Value, StringComparison.Ordinal)).HeaderL10n.Labelled(code),
                });
        }

        if (existing is not null && existing.DataType != command.DataType)
        {
            // ⛔ Див. коментар класу: тип даних міняється лише створенням
            // нової колонки (або клоном версії), не повторним PUT.
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Тип колонки «{code}» незмінний після створення " +
                $"({existing.DataType} → {command.DataType}). Заведіть нову колонку або клонуйте версію.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.columnDataTypeImmutable",
                    ["columnCode"] = code,
                    ["columnName"] = existing.HeaderL10n.Labelled(code),
                    ["oldDataType"] = existing.DataType.ToString(),
                    ["newDataType"] = command.DataType.ToString(),
                });
        }

        await RequireKnownUnitAsync(units, command.UnitId, code, ct, header).ConfigureAwait(false);

        // ⛔ A1-04: `StyleId` приходить з тіла запиту, а ключа на `cfg.StyleDef` у колонки немає. Стиль ЧУЖОЇ версії
        // (чи неіснуючий) записувався мовчки: показ читав би чужий вигляд, клон версії лишав би посилання порожнім.
        // Лише при створенні або зміні стилю — наявне висяче посилання перейменування колонки не блокує.
        if (styles is not null && command.StyleId is { } styleId && existing?.StyleId != styleId)
        {
            var ofVersion = await styles.GetAsync(templateVersionId, ct).ConfigureAwait(false);
            if (!ofVersion.ContainsKey(styleId))
            {
                throw new BusinessRuleException(
                    ErrorCodes.TemplateInvalid,
                    $"Стиль {styleId} не належить версії {templateVersionId}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.presentationValueInvalid",
                        ["entityType"] = nameof(ColumnDef),
                        ["field"] = nameof(ColumnDef.StyleId),
                    });
            }
        }

        // ✎ RC16-2: ключа на довідник у ColumnDef немає - неіснуючу ціль відсікаємо тут.
        // Лише при створенні або зміні цілі: перейменування/зсув колонки на довідник, що згодом деактивували чи
        // заборонили, не блокується (висяче посилання відсіє публікація - `CheckLookupRegistries`).
        var bindsRegistry = command.DataType == CellDataType.Lookup
            && (existing is null || command.LookupRegistryDefId is null
                || existing.LookupRegistryDefId != command.LookupRegistryDefId);
        if (bindsRegistry)
        {
            await LookupRegistryGuard
                .RequireForColumnAsync(
                    registries, access, userId, command.LookupRegistryDefId, existing?.LookupRegistryDefId, code, ct, header)
                .ConfigureAwait(false);
        }

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ Класифікація йде і для СТВОРЕННЯ теж: клас пишеться в аудит
        // структурних змін незалежно від того, чи міг він щось зламати —
        // «додано» без класу виглядало б у журналі так само, як зміна, яку
        // ніхто не класифікував.
        var change = existing is null
            ? classifier.ClassifyAddition(nameof(ColumnDef))
            : classifier.Classify(nameof(ColumnDef), nameof(ColumnDef.IsRequired), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(change, code, hasDocuments, "Зміна");

        var oldJson = existing is null ? null : Describe(existing);

        // ⛔ Q-244 (той самий клас дефекту, що Q-243): «запис → аудит →
        // SaveChanges» тепер ОДНИМ замиканням `IUnitOfWork.ExecuteInTransactionAsync`
        // — коміт рівно один, наприкінці. До цієї правки проміжний
        // `SaveChangesAsync` (потрібен лише для отримання `Id` нової колонки)
        // комітився ОКРЕМО від запису аудиту й фінального збереження: збій між
        // ними лишав структурну зміну без відповідного рядка в
        // `aud.StructureChange`.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: блок рядка версії ПЕРШИМ і повторна перевірка «ще
            // чернетка» під ним — інакше колонка лягала б у версію, яку
            // опублікували між читанням вище і цим записом.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);

            // ✎ 29.11 (P-1129-REGDEL): ціль ЗНОВУ під замком проти архівування/видалення довідника — перевірка вище
            // могла бачити довідник активним до архіву, а запис нижче лягав би на вже видалений.
            if (bindsRegistry)
            {
                await LookupRegistryGuard
                    .RequireActiveUnderLockAsync(bindingLock, command.LookupRegistryDefId, code, headerField: false, innerCt, header)
                    .ConfigureAwait(false);
            }

            if (existing is null)
            {
                // ⚠ Ordinal, якщо не переданий явно, — за наявними колонками:
                // нова колонка стає ОСТАННЬОЮ в порядку показу (`SaveSheetDefHandler`).
                var ordinal = command.Ordinal
                    ?? (table.Columns.Count == 0 ? 0 : table.Columns.Max(c => c.Ordinal) + 1);

                existing = new ColumnDef(tableDefId, ecrCode, header, ordinal, command.DataType);
                ApplyOptionalFields(existing, command);

                table.AddColumn(existing);

                // ⛔ Запис ПЕРЕД аудитом, і лише для створення — так само, як
                // `SaveSheetDefHandler`. Аудит несе `EntityId`; у щойно доданої
                // сутності його ще немає до `SaveChanges`.
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
            else
            {
                existing.Rename(header);
                ApplyOptionalFields(existing, command);

                if (command.Ordinal is { } ordinal)
                {
                    existing.Reorder(ordinal);
                }
            }

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(ColumnDef), existing.Id,
                    change, oldJson is null ? "Create" : "Update",
                    oldJson, Describe(existing), ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⛔ Див. коментар класу: без цього виклику `GET …/structure`,
        // прочитаний хоч раз до цієї правки, віддавав би знімок без щойно
        // доданої чи зміненої колонки, доки версію не опублікують.
        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ `existing` завжди присвоєно всередині щойно завершеного замикання
        // (гілка створення або гілка зміни): аналіз nullable через межу
        // лямбди цього не бачить, хоч потік виконання гарантує це так само,
        // як гарантував до Q-244, коли той самий код був інлайном.
        return Map(existing!);
    }

    /// <summary>Застосовує поля, спільні для створення й зміни.</summary>
    /// <remarks>
    /// ⚠ <c>SetLookup</c>/<c>SetUnit</c> викликаються лише коли команда несе
    /// значення: обидва кидають <see cref="DomainException"/>, якщо
    /// <c>DataType</c> колонки не відповідає полю (домен, а не цей обробник,
    /// вирішує сумісність) — виклик «на всякий випадок» з <c>null</c> нічого
    /// не додав би, а виклик зі значенням на невідповідному типі має впасти.
    /// </remarks>
    internal static void ApplyOptionalFields(ColumnDef column, SaveColumnDefCommand command)
    {
        column.SetRequired(command.IsRequired);
        column.SetReadOnly(command.IsReadOnly);
        column.SetHidden(command.IsHidden);
        column.SetNumericFormat(command.Precision, command.Scale);
        column.SetPresentation(command.DefaultValue, command.DisplayFormat, command.StyleId);
        column.SetWidth(command.WidthPx);

        // ⚠ «Не прислано = не чіпати»: PUT старого клієнта чи імпорту без цих полів не стирає місяць.
        if (command.IsMonthColumn is not null || command.MonthNumber is not null)
        {
            column.SetMonth(command.IsMonthColumn ?? true, command.MonthNumber);
        }

        // Same rule: a client that does not know the setting leaves it as it is.
        if (command.ShowTotal is { } showTotal)
        {
            column.SetShowTotal(showTotal);
        }

        if (command.LookupRegistryDefId is { } lookupId)
        {
            column.SetLookup(lookupId, command.LookupFilter);
        }

        if (command.UnitId is { } unitId)
        {
            column.SetUnit(unitId);
        }
    }

    /// <summary>Відмовляє, якщо одиниці колонки в довіднику немає (HSE301 U1).</summary>
    /// <remarks>
    /// ⛔ Доти неіснуючий <c>UnitId</c> записувався мовчки: ключа на
    /// <c>uom.Unit</c> не було, і висяча одиниця виринала аж у перерахунку. Тепер
    /// ключ <c>FK_ColumnDef_Unit</c> є, і без цієї перевірки описка в номері
    /// давала б голий <c>500</c> на 547 замість <c>422</c> з ключем.
    /// </remarks>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c>, ключ <c>unknownUnit</c>.</exception>
    internal static async Task RequireKnownUnitAsync(
        IUnitCatalog units, int? unitId, string code, CancellationToken ct, LocalizedText? name = null)
    {
        if (unitId is not { } id)
        {
            return;
        }

        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        if (catalogue.Units.Values.Any(u => u.Id == id))
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Колонка «{code}»: одиниці {id.ToString(System.Globalization.CultureInfo.InvariantCulture)} у довіднику немає.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.unknownUnit",
                ["columnCode"] = code,
                ["columnName"] = (name ?? new LocalizedText()).Labelled(code),
                ["unitId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <summary>Знаходить таблицю версії за числовим ідентифікатором.</summary>
    /// <remarks>
    /// ⚠ Таблиці належать аркушам (`TableDef.SheetDefId`), а не версії
    /// напряму — обхід через усі аркуші версії той самий, що й у
    /// <c>GetTemplateStructureHandler</c>.
    /// </remarks>
    /// <exception cref="NotFoundException">Таблиці з таким Id у версії немає.</exception>
    internal static TableDef FindTable(TemplateVersion version, int tableDefId)
        => version.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == tableDefId)
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Таблиці {tableDefId} у версії {version.Id} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.table",
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["versionId"] = version.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

    /// <summary>Складає DTO колонки для відповіді.</summary>
    internal static ColumnDefDto Map(ColumnDef column)
        => new(
            column.Id, column.Code, column.HeaderL10n, column.Ordinal, column.DataType,
            column.IsRequired, column.IsReadOnly, column.IsHidden,
            column.Precision, column.Scale,
            column.DefaultValue, column.DisplayFormat, column.StyleId,
            column.LookupRegistryDefId, column.LookupFilter, column.UnitId, column.WidthPx,
            column.IsMonthColumn, column.MonthNumber, column.ShowsTotal);

    /// <summary>Стан колонки для аудиту.</summary>
    internal static string Describe(ColumnDef column)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            column.Code,
            HeaderL10n = column.HeaderL10n.Values,
            column.Ordinal,
            column.DataType,
            column.IsRequired,
            column.IsReadOnly,
            column.IsHidden,
            column.Precision,
            column.Scale,
            column.DefaultValue,
            column.DisplayFormat,
            column.StyleId,
            column.LookupRegistryDefId,
            column.LookupFilter,
            column.UnitId,
            column.WidthPx,
            column.IsMonthColumn,
            column.MonthNumber,
            ShowTotal = column.ShowsTotal,
        });
}

/// <summary>Налаштування колонки, що приходять із форми.</summary>
/// <param name="HeaderL10n">Заголовок колонки мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — нова колонка стає останньою за порядком.</param>
/// <param name="DataType">Тип даних; незмінний після створення (див. коментар класу).</param>
/// <param name="IsRequired">Обов'язковість заповнення.</param>
/// <param name="IsReadOnly">Заборона ручного вводу.</param>
/// <param name="IsHidden">Видимість колонки; презентаційне поле.</param>
/// <param name="Precision">Точність для <see cref="CellDataType.Decimal"/>.</param>
/// <param name="Scale">Масштаб для <see cref="CellDataType.Decimal"/>.</param>
/// <param name="DefaultValue">Значення за замовчуванням порожньої комірки.</param>
/// <param name="DisplayFormat">Формат відображення; презентаційне поле.</param>
/// <param name="StyleId">Стиль показу; презентаційне поле.</param>
/// <param name="LookupRegistryDefId">Довідник; лише для <see cref="CellDataType.Lookup"/>.</param>
/// <param name="LookupFilter">Звуження списку довідника.</param>
/// <param name="UnitId">Одиниця значень колонки (ФВ-16.1); не для <see cref="CellDataType.Unit"/>.</param>
/// <param name="WidthPx">Типова ширина, px, 40..800 (D-234); <c>null</c> — типова за типом; презентаційне поле.</param>
/// <param name="IsMonthColumn">Колонка прив'язана до календарного місяця; вимагає <paramref name="MonthNumber"/>; <c>null</c> разом з <c>MonthNumber = null</c> — не чіпати.</param>
/// <param name="MonthNumber">Місяць 1..12; лише разом з <paramref name="IsMonthColumn"/>.</param>
/// <param name="ShowTotal">Whether the page shows the total under the column; <c>null</c> - not sent, stays as it is; presentation.</param>
public sealed record SaveColumnDefCommand(
    IReadOnlyDictionary<string, string> HeaderL10n,
    int? Ordinal,
    CellDataType DataType,
    bool IsRequired,
    bool IsReadOnly,
    bool IsHidden,
    byte? Precision,
    byte? Scale,
    string? DefaultValue,
    string? DisplayFormat,
    int? StyleId,
    int? LookupRegistryDefId,
    string? LookupFilter,
    int? UnitId,
    int? WidthPx = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null,
    bool? ShowTotal = null);

/// <summary>Колонка у відповіді на запис/читання через цей обробник.</summary>
/// <remarks>
/// ⛔ Окремий тип від <c>TemplateColumnDto</c> (`Dto/TemplateStructureDto.cs`)
/// і від <c>ColumnDto</c> (опис колонки в зрізі документа) — той самий
/// принцип, що вже діє в цій кодовій базі для колонок і рядків (`Q-012`):
/// один DTO на одну турботу. <c>TemplateColumnDto</c> навмисно бідніший —
/// він для екрана презентаційної правки опублікованої версії і не носить
/// полів на кшталт <c>Precision</c>/<c>LookupRegistryDefId</c>, яких там
/// міняти не можна. Цей DTO — повний склад того, що приймає й повертає
/// <c>PUT …/tables/{tableId}/columns/{code}</c>.
/// </remarks>
public sealed record ColumnDefDto(
    int Id,
    string Code,
    LocalizedText HeaderL10n,
    int Ordinal,
    CellDataType DataType,
    bool IsRequired,
    bool IsReadOnly,
    bool IsHidden,
    byte? Precision,
    byte? Scale,
    string? DefaultValue,
    string? DisplayFormat,
    int? StyleId,
    int? LookupRegistryDefId,
    string? LookupFilter,
    int? UnitId,
    int? WidthPx = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null,
    bool? ShowTotal = null);

/// <summary>
/// Повний склад однієї колонки — те саме, що приймає й повертає
/// <c>PUT …/tables/{tableId}/columns/{code}</c> (X-02, четвертий раунд UX).
/// </summary>
/// <remarks>
/// ⛔ Без цього читання форма правки будувала чернетку з бідного
/// <see cref="Dto.TemplateColumnDto"/> структури (без точності, одиниці,
/// довідника, фільтра, значення за замовчуванням і стилю), а <c>PUT</c> — це
/// заміна цілком: повторне збереження колонки мовчки стирало все перелічене,
/// і форма сама попереджала «Saving will clear them». Тепер форма правки
/// відкривається з цією відповіддю, і незмінене поле їде назад незмінним.
///
/// ⚠ Право ПЕРЕГЛЯДУ, а не правки: це читання, і воно законне для будь-кого,
/// хто бачить структуру версії.
/// </remarks>
public sealed class GetColumnDefHandler(
    ITemplateVersionStore store,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser)
{
    /// <summary>Право на перегляд структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.View";

    /// <summary>Читає колонку.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="tableDefId">Таблиця, якій належить колонка.</param>
    /// <param name="code">Код колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії, таблиці або живої колонки немає.</exception>
    public async Task<ColumnDefDto> HandleAsync(
        int templateVersionId, int tableDefId, string code, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);
        var table = SaveColumnDefHandler.FindTable(version, tableDefId);

        // ⚠ Лише жива колонка: видалена в структурі не показується, і форма
        // правки для неї не відкривається.
        return SaveColumnDefHandler.Map(FindLive(table, code));
    }

    /// <summary>The column of the table that is not deleted.</summary>
    /// <param name="table">Table.</param>
    /// <param name="code">Code of the column.</param>
    /// <exception cref="NotFoundException">There is no such column.</exception>
    internal static ColumnDef FindLive(TableDef table, string code)
        => table.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, code, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Table {table.Code} has no column {code}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.columnCode",
                    ["columnCode"] = code,
                    ["tableDefId"] = table.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });
}

/// <summary>
/// Прибирає колонку з таблиці версії-чернетки — м'яко (<c>ФВ-7.6</c>).
/// </summary>
/// <remarks>
/// ⛔ Колонка не зникає фізично: на неї можуть посилатися формули й правила
/// валідації навіть у чернетці. <see cref="ColumnDef.SoftDelete"/> лишає
/// запис, щоб такі посилання лишалися видимими, а не провалювалися у
/// порожнечу — той самий підхід, що й <see cref="DeleteSheetDefHandler"/>.
/// </remarks>
public sealed class DeleteColumnDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IPermitBindingStore permitBindings,
    // ✎ D-603: прив'язки комірок до PI, чию комірку прибрало видалення, знімаються в тій самій транзакції
    // (ICellSourceBindingStore.DeactivateDetachedAsync); `null` — збирання без прив'язок (модульні тести).
    ICellSourceBindingStore? cellBindings = null)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Видаляє колонку.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить колонка.</param>
    /// <param name="code">Код колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії, таблиці або колонки немає.</exception>
    /// <exception cref="BusinessRuleException">Версія структурно заморожена.</exception>
    public async Task HandleAsync(int templateVersionId, int tableDefId, string code, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                ErrorCodes.Unauthorized,
                "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        version.EnsureStructurallyMutable();
        version.TouchDraft(userId, clock.UtcNow);

        var table = SaveColumnDefHandler.FindTable(version, tableDefId);

        var column = table.Columns.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Колонки «{code}» у таблиці {tableDefId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.columnCode",
                    ["columnCode"] = code,
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);
        var change = classifier.ClassifyDeletion(nameof(ColumnDef), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(change, code, hasDocuments, "Видалення");

        // ⛔ Q-244: аудит писався РАНІШЕ за `SoftDelete`/`SaveChanges` без
        // жодної спільної транзакції — збій між ними лишав журнал із записом
        // про видалення, якого в даних не було.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: див. SaveColumnDefHandler.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);

            // ⛔ PM-09b/PM-09b2: колонку, яку зіставляє прив'язка до дозволу, не прибирають (м'яке видалення залишило б
            // мертву ціль). Перевірка - ПІД блоком версії, в одній транзакції із записом: збереження прив'язки бере той
            // самий блок, тож між перевіркою й комітом прив'язка не з'явиться.
            await PermitSheetBindingGuard.RequireColumnFreeAsync(permitBindings, templateVersionId, column, innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(ColumnDef), column.Id,
                    change, "Delete",
                    SaveColumnDefHandler.Describe(column), NewJson: null, ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            column.SoftDelete(userId, clock.UtcNow);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // ✎ D-603: прив'язки комірок до PI на прибрану ціль знімаються, а не відмовляють (конвенція —
            // ICellSourceBindingStore.DeactivateDetachedAsync).
            if (cellBindings is not null)
            {
                await cellBindings.DeactivateDetachedAsync(templateVersionId, clock.UtcNow, innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);
    }
}
