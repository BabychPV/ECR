// src/Ecr.Application/Templates/RowDefHandlers.cs
using Ecr.Application.Errors;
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
/// Записує рядок фіксованої таблиці версії-чернетки: третій вертикальний
/// зріз авторства структури шаблону через API (<c>ФВ-2.1</c>..<c>ФВ-2.5</c>),
/// за зразком <see cref="SaveSheetDefHandler"/> (<c>W5.0</c>) і
/// <see cref="SaveColumnDefHandler"/> (<c>W5.2</c>).
/// </summary>
/// <remarks>
/// ⚠ Таблиця адресується числовим <c>Id</c> — та сама причина, що й у
/// <see cref="SaveColumnDefHandler"/>: рядок і колонка — сиблінги під тією
/// самою таблицею, і адресація мусить бути ОДНАКОВОЮ, інакше клієнтський
/// екран мав би дві різні форми побудови шляху для двох сусідніх кнопок.
///
/// ⛔ <c>RowKind</c> незмінний після створення — тим самим міркуванням, що й
/// <c>DataType</c> у <see cref="SaveColumnDefHandler"/>: домен НЕ дає сеттера
/// (лише конструктор), і зміна ролі рядка (наприклад, <c>Item</c> →
/// <c>Balance</c>) переосмислює вже наявні дані, а не просто змінює вигляд.
///
/// ⛔ Той самий <see cref="IMetadataCache.InvalidateAsync"/>, що й у
/// <see cref="SaveSheetDefHandler"/> — з тієї самої причини.
/// </remarks>
public sealed class SaveRowDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IStyleCatalog? styles = null,
    IRegistryStore? registries = null,
    IUnitCatalog? units = null)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Створює або змінює рядок.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить рядок.</param>
    /// <param name="code">Ключ рядка (<see cref="RowKey"/>).</param>
    /// <param name="command">Налаштування рядка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії або таблиці немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Версія структурно заморожена, таблиця динамічна (<c>ECR-TMPL-0422</c>,
    /// рядки заводить не шаблон), повторний запис змінює <c>RowKind</c>
    /// наявного рядка, або <c>ParentRowKey</c> не знайдено в цій таблиці.
    /// </exception>
    public async Task<RowDefDto> HandleAsync(
        int templateVersionId, int tableDefId, string code, SaveRowDefCommand command, CancellationToken ct)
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

        var table = SaveColumnDefHandler.FindTable(version, tableDefId);

        var rowKey = RowKey.Create(code);
        RowExportRules.Validate(rowKey.Value, command.ExportName, command.ExportAliases, command.CalculationTarget);
        RowExportRules.ValidateMonth(table, rowKey.Value, command.MonthNumber);
        var label = new LocalizedText(new Dictionary<string, string>(command.LabelL10n, StringComparer.OrdinalIgnoreCase));

        // ⛔ Не видалені (аудит 2026-09-16, §4.4) — і з тією самою причиною, що
        // в колонці: перевірка нижче кидає «вид рядка незмінний», тобто
        // повторне використання ключа видаленого рядка впиралося в незмінність
        // МЕРТВОЇ сутності.
        var existing = table.Rows.FirstOrDefault(
            r => !r.IsDeleted && string.Equals(r.RowKeyValue, rowKey.Value, StringComparison.Ordinal));


        // ⛔ Мертва сутність із тим самим кодом — ЯВНА відмова з поясненням
        // (аудит 2026-09-16, §4.4). Код — це ідентичність, і домен тримає його
        // унікальним включно з м'яко видаленими (TableDef.AddRow), тож «оживлення»
        // тут не вигадується: операції відродження в системі немає. Але й тиха
        // гілка оновлення мертвої сутності, яка була тут доти, не годилася —
        // вона впиралася в «вид рядка незмінний» про вид МЕРТВОГО рядка. Тепер користувач читає, що саме сталося і що з цим робити.
        if (existing is null && table.Rows.Any(r => r.IsDeleted && string.Equals(r.RowKeyValue, rowKey.Value, StringComparison.Ordinal)))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Ключ рядка «{code}» зайнятий видаленим рядком цієї таблиці. " +
                "Ключ — це ідентичність: комірки посилаються саме на нього, тому повторно " +
                "використати його в цій версії не можна. Заведіть рядок з іншим ключем " +
                "або клонуйте версію.",
                new Dictionary<string, object?>
                {
                    // Той самий факт, що .columnCodeTakenByDeleted/.tableCodeTakenByDeleted.
                    ["messageKey"] = "err.ECR-TMPL-0422.rowKeyTakenByDeleted",
                    ["rowKey"] = code,
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });
        }

        if (existing is not null && existing.RowKind != command.RowKind)
        {
            // ⛔ Див. коментар класу: роль рядка міняється лише створенням
            // нового рядка (або клоном версії), не повторним PUT.
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Вид рядка «{code}» незмінний після створення " +
                $"({existing.RowKind} → {command.RowKind}). Заведіть новий рядок або клонуйте версію.",
                new Dictionary<string, object?>
                {
                    // Дзеркало до .columnDataTypeImmutable: RowKind — та сама
                    // незмінна роль сутності, що DataType у колонки.
                    ["messageKey"] = "err.ECR-TMPL-0422.rowKindImmutable",
                    ["rowKey"] = code,
                    ["oldRowKind"] = existing.RowKind.ToString(),
                    ["newRowKind"] = command.RowKind.ToString(),
                });
        }

        var parentRowDefId = ResolveParent(table, code, command.ParentRowKey);

        // ✎ B175: дефолти комірок рядка — лише в чернетці (EnsureStructurallyMutable вище) і лише придатні.
        if (command.CellDefaults is { Count: > 0 } cellDefaults)
        {
            await ValidateCellDefaultsAsync(table, code, cellDefaults, registries, ct).ConfigureAwait(false);
        }

        // ⛔ CELL-STYLE L2 (за зразком A1-04 у SaveColumnDefHandler): `StyleId` приходить з тіла запиту, а ключа
        // на `cfg.StyleDef` у рядка немає. Стиль ЧУЖОЇ версії (чи неіснуючий) записувався б мовчки: показ читав би
        // чужий вигляд, клон версії лишав би посилання порожнім. Лише при створенні або зміні стилю.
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
                        ["entityType"] = nameof(RowDef),
                        ["field"] = nameof(RowDef.StyleId),
                    });
            }
        }

        if (units is not null && command.UnitId is { } unitId and not 0 && existing?.UnitId != unitId)
        {
            await RequireKnownUnitAsync(units, unitId, label.Labelled(code), code, ct).ConfigureAwait(false);
        }

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ Класифікація йде і для СТВОРЕННЯ теж — той самий підхід, що й у
        // `SaveSheetDefHandler`/`SaveColumnDefHandler`.
        var change = existing is null
            ? classifier.ClassifyAddition(nameof(RowDef))
            : classifier.Classify(nameof(RowDef), nameof(RowDef.IsReadOnly), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(change, code, hasDocuments, "Зміна");

        var oldJson = existing is null ? null : Describe(existing);

        // ⛔ Q-244: «запис → аудит → SaveChanges» — одним замиканням
        // `IUnitOfWork.ExecuteInTransactionAsync`, коміт рівно один,
        // наприкінці (той самий клас дефекту, що Q-243).
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: блок рядка версії першим, «ще чернетка» — під ним.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);

            if (existing is null)
            {
                // ⚠ Ordinal, якщо не переданий явно, — за наявними рядками: новий
                // рядок стає ОСТАННІМ у порядку показу (`SaveSheetDefHandler`).
                var ordinal = command.Ordinal
                    ?? (table.Rows.Count == 0 ? 0 : table.Rows.Max(r => r.Ordinal) + 1);

                existing = new RowDef(tableDefId, rowKey, ordinal, label, command.RowKind);
                existing.SetReadOnly(command.IsReadOnly);
                existing.SetParent(parentRowDefId);
                existing.SetStyle(command.StyleId);
                existing.SetCellDefaults(command.CellDefaults);
                ApplyExport(existing, command);

                table.AddRow(existing);

                // ⛔ Запис ПЕРЕД аудитом, і лише для створення — так само, як
                // `SaveSheetDefHandler`. Аудит несе `EntityId`; у щойно доданої
                // сутності його ще немає до `SaveChanges`.
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
            else
            {
                existing.Rename(label);
                existing.SetReadOnly(command.IsReadOnly);
                existing.SetParent(parentRowDefId);

                // ⚠ На відміну від колонки (повний PUT), `null`/відсутній `styleId` стиль рядка НЕ чіпає: клієнтський
                // `rowBody()` і білдер Land стилю не несуть, і кожне збереження підпису скидало б його. Скидання —
                // `PATCH …/presentation` `RowDef.StyleId = null`.
                if (command.StyleId is { } rowStyle)
                {
                    existing.SetStyle(rowStyle);
                }

                if (command.Ordinal is { } ordinal)
                {
                    existing.Reorder(ordinal);
                }

                // ✎ B175: як стиль — `null`/відсутній НЕ чіпає (клієнтський rowBody їх не несе); `{}` — прибрати.
                if (command.CellDefaults is { } defaults)
                {
                    existing.SetCellDefaults(defaults);
                }

                ApplyExport(existing, command);
            }

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(RowDef), existing.Id,
                    change, oldJson is null ? "Create" : "Update",
                    oldJson, Describe(existing), ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⛔ Див. коментар класу: без цього виклику `GET …/structure`,
        // прочитаний хоч раз до цієї правки, віддавав би знімок без щойно
        // доданого чи зміненого рядка, доки версію не опублікують.
        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ `existing` завжди присвоєно всередині щойно завершеного замикання
        // — той самий довід, що в `SaveColumnDefHandler`.
        return Map(existing!, table);
    }

    /// <summary>Розв'язує ключ батьківського рядка в межах ТІЄЇ САМОЇ таблиці.</summary>
    /// <remarks>
    /// ⚠ Батько адресується КЛЮЧЕМ, а не Id — так само, як
    /// <c>GetTemplateStructureHandler</c> віддає його клієнту (`TemplateRowDto.ParentRowKey`):
    /// ключі переживають клон версії, Id — ні.
    /// </remarks>
    /// <exception cref="BusinessRuleException">
    /// Батька з таким ключем у таблиці немає, або рядок посилається сам на себе.
    /// </exception>
    private static int? ResolveParent(TableDef table, string ownCode, string? parentRowKey)
    {
        if (parentRowKey is null)
        {
            return null;
        }

        if (string.Equals(parentRowKey, ownCode, StringComparison.Ordinal))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Рядок «{ownCode}» не може бути батьком самому собі.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.rowSelfParent",
                    ["rowKey"] = ownCode,
                });
        }

        var parent = table.Rows.FirstOrDefault(r => string.Equals(r.RowKeyValue, parentRowKey, StringComparison.Ordinal))
            ?? throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Батьківського рядка «{parentRowKey}» у таблиці {table.Id} немає.",
                new Dictionary<string, object?>
                {
                    // ⚠ 0422, а не 0404: домен трактує це як помилку ВВЕДЕННЯ
                    // (посилання на батька, якого нема), а не «ресурсу не
                    // знайдено» — код лишається незмінним, лише заведено ключ.
                    ["messageKey"] = "err.ECR-TMPL-0422.parentRowNotFound",
                    ["parentRowKey"] = parentRowKey,
                    ["tableDefId"] = table.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });

        return parent.Id;
    }

    /// <summary>
    /// ✎ B175: дефолти комірок рядка — код живої колонки ЦІЄЇ таблиці, вхідної (не Formula/Calculated, не Unit),
    /// значення придатне для типу (той самий розбір, що в <see cref="Recalculation.ColumnDefaultValues"/>), Lookup —
    /// код наявного запису довідника колонки. <c>""</c> — «прибрати дефолт колонки», завжди дозволено.
    /// </summary>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c> з окремим <c>messageKey</c> на кожен випадок.</exception>
    internal static async Task ValidateCellDefaultsAsync(
        TableDef table, string rowKey, IReadOnlyDictionary<string, string> defaults,
        IRegistryStore? registries, CancellationToken ct)
    {
        foreach (var (columnCode, raw) in defaults)
        {
            var column = table.Columns.FirstOrDefault(
                c => !c.IsDeleted && string.Equals(c.Code, columnCode, StringComparison.Ordinal))
                ?? throw RowDefaultRejected(
                    $"Дефолт рядка «{rowKey}»: колонки «{columnCode}» у таблиці {table.Code} немає.",
                    "err.ECR-TMPL-0422.rowDefaultUnknownColumn", rowKey, columnCode, value: null);

            if (column.IsComputed || column.DataType == CellDataType.Unit)
            {
                throw RowDefaultRejected(
                    $"Дефолт рядка «{rowKey}»: колонка «{columnCode}» ({column.DataType}) не приймає значення за "
                    + "замовчуванням — вона обчислювана або тримає одиницю виміру.",
                    "err.ECR-TMPL-0422.rowDefaultColumnNotInput", rowKey, columnCode, value: null, column.HeaderL10n);
            }

            var text = (raw ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (column.DataType == CellDataType.Lookup)
            {
                var entries = column.LookupRegistryDefId is { } registry && registries is not null
                    ? await registries.FindEntriesByCodesAsync(registry, [text], ct).ConfigureAwait(false) ?? []
                    : [];
                if (!entries.Any(e => !e.IsDeleted && string.Equals(e.Code.ToString(), text, StringComparison.Ordinal)))
                {
                    throw RowDefaultRejected(
                        $"Дефолт рядка «{rowKey}»: у довіднику колонки «{columnCode}» немає запису з кодом «{text}».",
                        "err.ECR-TMPL-0422.rowDefaultLookupCodeUnknown", rowKey, columnCode, text, column.HeaderL10n);
                }

                continue;
            }

            if (Recalculation.ColumnDefaultValues.Parse(column, text) is null)
            {
                throw RowDefaultRejected(
                    $"Дефолт рядка «{rowKey}»: «{text}» не є значенням типу {column.DataType} колонки «{columnCode}».",
                    "err.ECR-TMPL-0422.rowDefaultValueInvalid", rowKey, columnCode, text, column.HeaderL10n);
            }
        }
    }

    private static BusinessRuleException RowDefaultRejected(
        string message, string messageKey, string rowKey, string columnCode, string? value, LocalizedText? columnName = null)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = messageKey,
            ["rowKey"] = rowKey,
            ["columnCode"] = columnCode,
            ["columnName"] = (columnName ?? new LocalizedText()).Labelled(columnCode),
        };
        if (value is not null)
        {
            details["value"] = value;
        }

        return new BusinessRuleException(ErrorCodes.TemplateInvalid, message, details);
    }

    /// <summary>
    /// ✎ no-hardcode-templates: назва для розрахунків і запасні імена — як стиль: <c>null</c> не чіпає; назва, що збігається з
    /// ключем, зберігається як <c>null</c> (назва за замовчуванням).
    /// </summary>
    private static void ApplyExport(RowDef row, SaveRowDefCommand command)
    {
        if (command.ExportName is { } name)
        {
            row.SetExportName(string.Equals(name, row.RowKeyValue, StringComparison.Ordinal) ? null : name);
        }

        if (command.ExportAliases is { } aliases)
        {
            row.SetExportAliases(aliases);
        }

        // ✎ no-hardcode PR11 (огляд L #1286): роль у розрахунку місячних колонок — так само, null не чіпає.
        if (command.CalculationRole is { } role)
        {
            row.SetCalculationRole(role);
        }

        // integ-source-doc-reader-generic: the short formula target - data of the row, null keeps it.
        if (command.CalculationTarget is { } target)
        {
            row.SetCalculationTarget(target);
        }

        // The month: 0 removes it, null keeps it.
        if (command.MonthNumber is { } month)
        {
            row.SetMonthNumber(month == 0 ? null : month);
        }

        // The unit: 0 removes it, null keeps it.
        if (command.UnitId is { } unit)
        {
            row.SetUnit(unit == 0 ? null : unit);
        }
    }

    /// <summary>F82: the unit of a row comes from the body of the request; a wrong id is refused in words, not by the foreign key.</summary>
    private static async Task RequireKnownUnitAsync(
        IUnitCatalog units, int unitId, LocalizedText rowName, string code, CancellationToken ct)
    {
        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        if (catalogue.Units.Values.Any(u => u.Id == unitId))
        {
            return;
        }

        var id = unitId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Row {code}: the catalogue has no unit {id}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.unknownRowUnit",
                ["rowKey"] = code,
                ["rowName"] = rowName,
                ["unitId"] = id,
            });
    }

    /// <summary>Складає DTO рядка для відповіді.</summary>
    internal static RowDefDto Map(RowDef row, TableDef table)
    {
        var parentKey = row.ParentRowDefId is { } parentId
            ? table.Rows.FirstOrDefault(r => r.Id == parentId)?.RowKeyValue
            : null;

        return new RowDefDto(
            row.Id, row.RowKeyValue, row.LabelL10n, row.Ordinal, row.RowKind, parentKey, row.IsReadOnly, row.StyleId,
            row.CellDefaults.Count == 0 ? null : row.CellDefaults,
            row.ExportName,
            row.ExportAliases.Count == 0 ? null : row.ExportAliases,
            row.CalculationRole,
            row.CalculationTarget,
            row.MonthNumber,
            row.UnitId);
    }

    /// <summary>Стан рядка для аудиту.</summary>
    internal static string Describe(RowDef row)
    {
        var state = new Dictionary<string, object?>
        {
            ["RowKey"] = row.RowKeyValue,
            ["LabelL10n"] = row.LabelL10n.Values,
            ["Ordinal"] = row.Ordinal,
            ["RowKind"] = row.RowKind,
            ["ParentRowDefId"] = row.ParentRowDefId,
            ["IsReadOnly"] = row.IsReadOnly,
        };

        // StyleId — лише коли заданий: рядок без стилю й зміна, що стилю не торкається, лишають форму аудиту як була.
        if (row.StyleId is { } styleId)
        {
            state["StyleId"] = styleId;
        }

        // ✎ B175: так само — лише коли задані.
        if (row.CellDefaults.Count > 0)
        {
            state["CellDefaults"] = row.CellDefaults;
        }

        // ✎ no-hardcode-templates: так само — лише коли задані.
        if (row.ExportName is not null)
        {
            state["ExportName"] = row.ExportName;
        }

        if (row.ExportAliases.Count > 0)
        {
            state["ExportAliases"] = row.ExportAliases;
        }

        if (row.CalculationTarget is not null)
        {
            state["CalculationTarget"] = row.CalculationTarget;
        }

        if (row.MonthNumber is { } month)
        {
            state["MonthNumber"] = month;
        }

        if (row.UnitId is { } unitId)
        {
            state["UnitId"] = unitId;
        }

        return System.Text.Json.JsonSerializer.Serialize(state);
    }
}

/// <summary>Налаштування рядка, що приходять із форми.</summary>
/// <param name="LabelL10n">Підпис рядка мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — новий рядок стає останнім за порядком.</param>
/// <param name="RowKind">Роль рядка; незмінна після створення (див. коментар класу).</param>
/// <param name="ParentRowKey">Ключ батьківського рядка в тій самій таблиці; <c>null</c> — корінь.</param>
/// <param name="IsReadOnly">Заборона ручного вводу (наприклад, підсумковий рядок).</param>
/// <param name="StyleId">
/// Стиль рядка (<c>cfg.StyleDef</c> цієї версії). <c>null</c>/відсутній — НЕ чіпати наявний стиль (на відміну від
/// колонки); скинути — <c>PATCH …/presentation</c> з <c>RowDef.StyleId = null</c>.
/// </param>
/// <param name="CellDefaults">
/// ✎ B175: значення комірок рядка за замовчуванням, код колонки → текст (Lookup — код запису довідника; <c>""</c> —
/// прибрати дефолт колонки в цьому рядку). <c>null</c>/відсутній — НЕ чіпати наявні; <c>{}</c> — прибрати всі.
/// Лише в чернетці; підставляються при читанні, у комірки не пишуться.
/// </param>
/// <param name="ExportName">
/// ✎ no-hardcode-templates: «назва для розрахунків» — ім'я показника, під яким рядок читають методології з документа-джерела
/// (<c>DOCVALUE</c>); <c>""</c> — рядок не експортується; ключ рядка — назва за замовчуванням. <c>null</c>/відсутній — НЕ
/// чіпати наявну.
/// </param>
/// <param name="ExportAliases">
/// ✎ no-hardcode-templates: імена, які рядок дає як запасне джерело, → пріоритет (менше — раніше). <c>null</c> — не чіпати;
/// <c>{}</c> — прибрати.
/// </param>
/// <param name="CalculationRole">✎ no-hardcode PR11: роль рядка в розрахунку місячних колонок; <c>null</c> — не чіпати.</param>
/// <param name="CalculationTarget">Short formula target of a calculated row; <c>""</c> - remove; <c>null</c> - keep.</param>
/// <param name="MonthNumber">Month of the row in a year table with months in rows (1-12); 0 - remove; <c>null</c> - keep.</param>
/// <param name="UnitId">Unit of the numbers of the row, for its cells in columns without a unit; 0 - remove; <c>null</c> - keep.</param>
public sealed record SaveRowDefCommand(
    IReadOnlyDictionary<string, string> LabelL10n,
    int? Ordinal,
    RowKind RowKind,
    string? ParentRowKey,
    bool IsReadOnly,
    int? StyleId = null,
    IReadOnlyDictionary<string, string>? CellDefaults = null,
    string? ExportName = null,
    IReadOnlyDictionary<string, int>? ExportAliases = null,
    RowCalculationRole? CalculationRole = null,
    string? CalculationTarget = null,
    byte? MonthNumber = null,
    int? UnitId = null);

/// <summary>Рядок у відповіді на запис/читання через цей обробник.</summary>
/// <remarks>
/// ⛔ Окремий тип від <c>TemplateRowDto</c> (`Dto/TemplateStructureDto.cs`) і
/// від <c>RowDto</c> (рядок зі значеннями в зрізі документа) — той самий
/// принцип, що вже діє для колонок (`Q-012`, <see cref="ColumnDefDto"/>).
/// </remarks>
public sealed record RowDefDto(
    int Id,
    string RowKey,
    LocalizedText LabelL10n,
    int Ordinal,
    RowKind RowKind,
    string? ParentRowKey,
    bool IsReadOnly,
    int? StyleId = null,
    IReadOnlyDictionary<string, string>? CellDefaults = null,
    string? ExportName = null,
    IReadOnlyDictionary<string, int>? ExportAliases = null,
    RowCalculationRole CalculationRole = RowCalculationRole.None,
    string? CalculationTarget = null,
    byte? MonthNumber = null,
    int? UnitId = null);

/// <summary>
/// Прибирає рядок із таблиці версії-чернетки — м'яко (<c>ФВ-7.6</c>).
/// </summary>
/// <remarks>
/// ⛔ Рядок не зникає фізично: на нього посилаються комірки документів і
/// власний <c>RowKey</c> у формулах. <see cref="RowDef.SoftDelete"/> лишає
/// запис — той самий підхід, що й <see cref="DeleteSheetDefHandler"/> і
/// <see cref="DeleteColumnDefHandler"/>.
/// </remarks>
public sealed class DeleteRowDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    // ✎ D-603: прив'язки комірок до PI, чию комірку прибрало видалення, знімаються в тій самій транзакції
    // (ICellSourceBindingStore.DeactivateDetachedAsync); `null` — збирання без прив'язок (модульні тести).
    ICellSourceBindingStore? cellBindings = null)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Видаляє рядок.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить рядок.</param>
    /// <param name="code">Ключ рядка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії, таблиці або рядка немає.</exception>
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

        var row = table.Rows.FirstOrDefault(r => string.Equals(r.RowKeyValue, code, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Рядка «{code}» у таблиці {tableDefId} немає.",
                new Dictionary<string, object?>
                {
                    // Той самий ключ, що FormulaDefHandlers.FindTarget (2026-09-25):
                    // той самий факт «рядка з таким RowKey немає в таблиці».
                    ["messageKey"] = "err.ECR-TMPL-0404.row",
                    ["rowKey"] = code,
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);
        var change = classifier.ClassifyDeletion(nameof(RowDef), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(change, code, hasDocuments, "Видалення");

        // ⛔ Q-244: аудит і `SoftDelete`/`SaveChanges` тепер одна транзакція.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: блок рядка версії першим, «ще чернетка» — під ним.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(RowDef), row.Id,
                    change, "Delete",
                    SaveRowDefHandler.Describe(row), NewJson: null, ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            row.SoftDelete(userId, clock.UtcNow);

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
