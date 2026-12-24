// src/Ecr.Application/Templates/TableDefHandlers.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates;

/// <summary>
/// Записує таблицю аркуша версії-чернетки: другий вертикальний зріз
/// авторства структури шаблону через API (<c>W5.1</c>), той самий патерн, що
/// й <see cref="SaveSheetDefHandler"/> (<c>W5.0</c>).
/// </summary>
/// <remarks>
/// ⛔ До цього зрізу таблицю (як і аркуш) створював лише <c>Ecr.DataGen</c>
/// або тести. <c>SaveSheetDefHandler</c> — еталон, і ця пара повторює його
/// форму буквально: та сама адресація за кодом, та сама послідовність
/// перевірок, та сама явна інвалідація кешу метаданих.
///
/// ⚠ <c>PUT</c> за кодом, а не <c>POST</c> — з тієї самої причини, що й у
/// <see cref="SaveSheetDefHandler"/> (<c>D2-147</c>): адресу задає викликач,
/// створення й зміна — одна ідемпотентна дія.
///
/// ⛔ Таблиця адресується у двох рівнях: <c>{sheetCode}/tables/{code}</c>, а
/// не голим <c>{code}</c> версії. Код таблиці унікальний лише В МЕЖАХ аркуша
/// (<see cref="SheetDef.AddTable"/> перевіряє дублікат саме там), тож без коду
/// аркуша в адресі дві таблиці з однаковим кодом на різних аркушах не можна
/// було б розрізнити маршрутом — довелося б перебирати всю версію, шукаючи,
/// якому аркушу належить кожен збіг.
///
/// ⛔ Читає й пише через <see cref="ITemplateVersionStore.GetWithStructureAsync"/>
/// і явно скидає <see cref="IMetadataCache"/> після запису — той самий доказ,
/// що й у <see cref="SaveSheetDefHandler"/>: кеш ключується презентаційною
/// ревізією, яку структурний запис чернетки не піднімає, тож без
/// <see cref="IMetadataCache.InvalidateAsync"/> прогрітий <c>GET
/// …/structure</c> віддав би знімок без щойно доданої чи зміненої таблиці.
/// </remarks>
public sealed class SaveTableDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IPermitBindingStore permitBindings)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Створює або змінює таблицю на аркуші.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="sheetCode">Код аркуша, якому належить таблиця.</param>
    /// <param name="code">Код таблиці.</param>
    /// <param name="command">Налаштування таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Збережена таблиця.</returns>
    /// <exception cref="NotFoundException">Версії або аркуша немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Версія структурно заморожена (<c>ECR-TMPL-0409</c>).
    /// </exception>
    public async Task<TableDto> HandleAsync(
        int templateVersionId, string sheetCode, string code, SaveTableDefCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                ErrorCodes.Unauthorized,
                "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        // ⛔ Той самий відстежуваний граф, що й у `SaveSheetDefHandler`: порожній
        // `IRepository.FindAsync` без `Include` віддав би `Sheets` (і, отже,
        // `Tables`) порожніми, і перевірка коду на дублікат не побачила б
        // жодної наявної таблиці.
        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⛔ ПЕРШИМ ділом і доменом — так само, як у `SaveSheetDefHandler`.
        version.EnsureStructurallyMutable();
        version.TouchDraft(userId, clock.UtcNow);

        var sheet = version.Sheets.FirstOrDefault(
            s => string.Equals(s.Code, sheetCode, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Аркуша «{sheetCode}» у версії {templateVersionId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.sheet",
                    ["sheetCode"] = sheetCode,
                    ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        var ecrCode = EcrCode.Create(code);
        var name = new LocalizedText(new Dictionary<string, string>(command.NameL10n, StringComparer.OrdinalIgnoreCase));

        // ⛔ Не видалені — той самий фільтр, що й у `SaveSheetDefHandler`
        // (аудит 2026-09-16, §4.4): повторний `PUT` за кодом видаленої таблиці
        // заводить нову, а не оновлює мертву, яку більше ніде не видно.
        var existing = sheet.Tables.FirstOrDefault(
            t => !t.IsDeleted && string.Equals(t.Code, ecrCode.Value, StringComparison.Ordinal));

        // ⛔ Мертва таблиця з тим самим кодом — ЯВНА відмова з поясненням
        // (аудит §4.4), з тієї ж причини, що й в аркуші: `SheetDef.AddTable`
        // тримає код унікальним включно з м'яко видаленими.
        if (existing is null
            && sheet.Tables.Any(
                t => t.IsDeleted && string.Equals(t.Code, ecrCode.Value, StringComparison.Ordinal)))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Код таблиці «{code}» зайнятий видаленою таблицею цього аркуша. " +
                "Код — це ідентичність, і повторно використати його в цій версії не можна. " +
                "Заведіть таблицю з іншим кодом або клонуйте версію.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.tableCodeTakenByDeleted",
                    ["sheetCode"] = sheetCode,
                    ["tableCode"] = code,
                    ["sheetName"] = sheet.NameL10n.Labelled(sheet.Code),
                    ["tableName"] = sheet.Tables.First(t => t.IsDeleted && string.Equals(t.Code, ecrCode.Value, StringComparison.Ordinal)).NameL10n.Labelled(code),
                });
        }

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ Класифікація йде і для СТВОРЕННЯ теж — той самий довід, що й у
        // `SaveSheetDefHandler`: «додано» без класу виглядало б в аудиті так
        // само, як зміна, яку ніхто не класифікував.
        //
        // ⚠ Представницьке поле для класифікації ЗМІНИ — `RowMode`, за тим
        // самим принципом, що й `IsMandatory` у `SaveSheetDefHandler`: жодне
        // з полів команди не є ідентичністю чи презентацією (`Code` у тілі
        // взагалі відсутній — його задає URL), тож обране поле однаково
        // потрапляє у «решту» `ChangeClassifier.Classify` і класифікує зміну
        // ЦІЛОЮ командою, а не одним полем.
        var change = existing is null
            ? classifier.ClassifyAddition(nameof(TableDef))
            : classifier.Classify(nameof(TableDef), nameof(TableDef.RowMode), hasDocuments);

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
                // ⚠ Ordinal, якщо не переданий явно, — за наявними таблицями ЦЬОГО
                // аркуша: нова таблиця стає останньою в порядку показу саме на
                // ньому, а не в межах усієї версії (та сама логіка, що й
                // `SaveSheetDefHandler` для аркушів версії).
                var ordinal = command.Ordinal
                    ?? (sheet.Tables.Count == 0 ? 0 : sheet.Tables.Max(t => t.Ordinal) + 1);

                existing = new TableDef(sheet.Id, ecrCode, name, ordinal, command.LayoutKind, command.RowMode);
                existing.SetMaxDynamicRows(command.MaxDynamicRows);
                existing.SetZeroInputMonthGivesZeroResults(command.ZeroInputMonthGivesZeroResults ?? false);

                sheet.AddTable(existing);

                // ⛔ Запис ПЕРЕД аудитом, і лише для створення — той самий довід,
                // що й у `SaveSheetDefHandler`: аудит несе `EntityId`, якого у
                // щойно доданої сутності ще немає до `SaveChanges`.
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
            else
            {
                // ⛔ PM-09b: Dynamic → Fixed під чинною прив'язкою «рядки» - 409 ECR-PRM-4102 ДО запису, а не 422 при
                // наступному збереженні прив'язки (рантайм режиму рядків не питає, тож без цього розбіжність жила б
                // непомітно). PM-09b2: стеля рядків під такою прив'язкою не знижується. Обидві перевірки - ПІД блоком
                // версії й ПЕРЕД правкою (таблиця ще зі старими режимом і стелею): збереження прив'язки бере той самий
                // блок, тож між перевіркою й комітом прив'язка не з'явиться.
                // ⚠ «Старе» значення для порівняння читається З БАЗИ під блоком (а не з графа `existing`, прочитаного до
                // блоку): друга з двох паралельних правок порівнюється з уже зміненим станом переможця.
                var current = await permitBindings.FindTableStateAsync(existing.Id, innerCt).ConfigureAwait(false)
                    ?? new PermitSheetTableState(existing.RowMode, existing.MaxDynamicRows);
                await PermitSheetBindingGuard.RequireRowModeAllowedAsync(
                    permitBindings, templateVersionId, existing, current.RowMode, command.RowMode, innerCt).ConfigureAwait(false);
                await PermitSheetBindingGuard.RequireMaxRowsNotLoweredAsync(
                    permitBindings, templateVersionId, existing, current.MaxDynamicRows, command.MaxDynamicRows, innerCt).ConfigureAwait(false);

                existing.Rename(name);
                existing.SetLayout(command.LayoutKind);

                // ⚠ Порядок значущий: `RowMode` міняється ПЕРЕД `MaxDynamicRows`,
                // бо саме від фінального `RowMode` залежить, чи взагалі дозволена
                // стеля (`SetMaxDynamicRows` кидає `ECR-TMPL-0422`, якщо ні). Якби
                // виклики стояли навпаки, перевірка бачила б ще СТАРИЙ режим.
                existing.SetRowMode(command.RowMode);
                existing.SetMaxDynamicRows(command.MaxDynamicRows);
                if (command.ZeroInputMonthGivesZeroResults is { } zeroMonth)
                {
                    existing.SetZeroInputMonthGivesZeroResults(zeroMonth);
                }

                if (command.Ordinal is { } ordinal)
                {
                    existing.Reorder(ordinal);
                }
            }

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(TableDef), existing.Id,
                    change, oldJson is null ? "Create" : "Update",
                    oldJson, Describe(existing), ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⛔ Див. коментар класу: без цього виклику `GET …/structure`,
        // прочитаний хоч раз до цієї правки, віддавав би знімок без щойно
        // доданої чи зміненої таблиці, доки версію не опублікують.
        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ `existing` завжди присвоєно всередині щойно завершеного замикання
        // — той самий довід, що в `SaveColumnDefHandler`.
        return Map(existing!);
    }

    /// <summary>Складає DTO таблиці для відповіді.</summary>
    /// <remarks>
    /// ⚠ <c>Columns</c> і <c>Rows</c> — порожні переліки. Цей ендпоінт керує
    /// лише таблицею; колонки й рядки на ній заводять наступні зрізи
    /// (<c>ColumnDef</c>, <c>RowDef</c>), і показувати тут застарілий склад
    /// означало б тримати другий шлях їх читання поруч із <c>GET
    /// …/structure</c> — той самий довід, що й у
    /// <see cref="SaveSheetDefHandler.Map"/> для <c>Tables</c> аркуша.
    /// </remarks>
    internal static TableDto Map(TableDef table)
        => new(
            table.Id, table.Code, table.NameL10n, table.Ordinal,
            table.LayoutKind, table.RowMode, table.MaxDynamicRows,
            [], [])
        {
            ZeroInputMonthGivesZeroResults = table.ZeroInputMonthGivesZeroResults,
        };

    /// <summary>Стан таблиці для аудиту.</summary>
    /// <param name="table">Таблиця.</param>
    /// <returns>JSON із полями, які взагалі можуть змінитися.</returns>
    internal static string Describe(TableDef table)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            table.Code,
            NameL10n = table.NameL10n.Values,
            table.Ordinal,
            table.LayoutKind,
            table.RowMode,
            table.MaxDynamicRows,
            table.ZeroInputMonthGivesZeroResults,
        });
}

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-1, AC-4): правило таблиці «Rows excluded when» — колонка статусу (Lookup) + записи її
/// довідника, при яких рядок РАХУЄТЬСЯ, «порожньо = не рахується», «статус обов'язковий». Лише в ЧЕРНЕТЦІ версії шаблону
/// (<c>EnsureStructurallyMutable</c>): опублікована версія незмінна — зміна правила = нова версія і штатна міграція документів,
/// погоджені періоди не перераховуються тихо (B79). Право — <c>Template.Edit</c> (роль TemplateAdministrator); аудит —
/// структурна зміна <c>TableRowExclusion</c> зі старим і новим станом.
/// </summary>
public sealed class SaveTableRowExclusionHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IRegistryStore registries)
{
    /// <summary>Право на редагування структури версії.</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Тип сутності в аудиті структури.</summary>
    public const string AuditEntityType = "TableRowExclusion";

    /// <summary>Задає або прибирає правило.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="code">Код таблиці.</param>
    /// <param name="command">Правило; <c>StatusColumnCode = null</c> — прибрати.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Збережене правило; <c>null</c> — правила немає.</returns>
    public async Task<TableRowExclusionDto?> HandleAsync(
        int templateVersionId, string sheetCode, string code, SaveTableRowExclusionCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                ErrorCodes.Unauthorized,
                "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⛔ AC-4/B79: опублікована (заморожена) версія — 409 ECR-TMPL-0409 від домену, ДО будь-якої перевірки правила.
        version.EnsureStructurallyMutable();
        version.TouchDraft(userId, clock.UtcNow);

        var table = version.Sheets
            .FirstOrDefault(s => string.Equals(s.Code, sheetCode, StringComparison.Ordinal))?
            .Tables.FirstOrDefault(t => !t.IsDeleted && string.Equals(t.Code, code, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Таблиці «{code}» на аркуші «{sheetCode}» немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.tableByCode",
                    ["tableCode"] = code,
                    ["sheetCode"] = sheetCode,
                    ["sheetName"] = version.Sheets.Where(s => string.Equals(s.Code, sheetCode, StringComparison.Ordinal))
                        .Select(s => s.NameL10n.Labelled(sheetCode)).FirstOrDefault() ?? new LocalizedText(),
                });

        var rule = await ValidateAsync(table, command, ct).ConfigureAwait(false);

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);
        var change = classifier.Classify(nameof(TableDef), "RowExclusion", hasDocuments);
        SaveTableRelationHandler.RejectBreaking(change, code, hasDocuments, "Зміна");

        var oldJson = table.RowExclusionJson;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);
            table.SetRowExclusion(rule);
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, AuditEntityType, table.Id, change,
                    oldJson is null ? "Create" : rule is null ? "Delete" : "Update",
                    oldJson, table.RowExclusionJson, ChangeReason: null, ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);
        return TableRowExclusionDto.Of(table);
    }

    private async Task<TableRowExclusion?> ValidateAsync(TableDef table, SaveTableRowExclusionCommand command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command.StatusColumnCode))
        {
            return null;
        }

        var column = table.Columns.FirstOrDefault(c => !c.IsDeleted
                                                       && string.Equals(c.Code, command.StatusColumnCode, StringComparison.Ordinal));
        if (column is not { DataType: CellDataType.Lookup, LookupRegistryDefId: { } registryId } || column.IsComputed)
        {
            throw Invalid(
                "err.ECR-TMPL-0422.rowExclusionColumn",
                $"Колонка статусу «{command.StatusColumnCode}» має бути введеною колонкою-довідником таблиці {table.Code}.",
                ("columnCode", command.StatusColumnCode));
        }

        var counted = (command.CountedEntryIds ?? []).Distinct().ToList();
        if (counted.Count == 0)
        {
            throw Invalid("err.ECR-TMPL-0422.rowExclusionNoValues", "Потрібне хоча б одне значення, при якому рядок рахується.", ("columnCode", column.Code));
        }

        var standings = await registries.FindEntryStandingsAsync(counted, ct).ConfigureAwait(false);
        var foreign = counted
            .Where(id => standings.FirstOrDefault(s => s.Id == id) is not { IsDeleted: false } s || s.RegistryDefId != registryId)
            .ToList();
        if (foreign.Count > 0)
        {
            throw Invalid(
                "err.ECR-TMPL-0422.rowExclusionValues",
                $"Значення {string.Join(", ", foreign)} не належать довіднику колонки «{column.Code}» або видалені.",
                ("columnCode", column.Code),
                ("values", string.Join(", ", foreign)));
        }

        return new TableRowExclusion(column.Code, counted, command.EmptyIsExcluded, command.StatusRequired);
    }

    private static BusinessRuleException Invalid(string messageKey, string message, params (string Key, string Value)[] parameters)
    {
        var details = new Dictionary<string, object?> { ["messageKey"] = messageKey };
        foreach (var (key, value) in parameters)
        {
            details[key] = value;
        }

        return new BusinessRuleException(ErrorCodes.TemplateInvalid, message, details);
    }
}

/// <summary>✎ R3 F2: правило «Rows excluded when» з форми.</summary>
/// <param name="StatusColumnCode">Код колонки статусу; <c>null</c>/порожньо — прибрати правило.</param>
/// <param name="CountedEntryIds">Записи довідника, при яких рядок рахується.</param>
/// <param name="EmptyIsExcluded">Порожній статус — рядок не рахується.</param>
/// <param name="StatusRequired">Статус обов'язковий у рядку з даними.</param>
public sealed record SaveTableRowExclusionCommand(
    string? StatusColumnCode, IReadOnlyList<long>? CountedEntryIds, bool EmptyIsExcluded = true, bool StatusRequired = false);

/// <summary>Налаштування таблиці, що приходять із форми.</summary>
/// <param name="NameL10n">Назва таблиці мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — нова таблиця стає останньою на аркуші за порядком.</param>
/// <param name="LayoutKind">Розкладка: як періоди лягають на структуру.</param>
/// <param name="RowMode">Спосіб формування рядків.</param>
/// <param name="MaxDynamicRows">Стеля кількості рядків, якщо таблиця приймає додані користувачем; <c>null</c> — без стелі.</param>
/// <param name="ZeroInputMonthGivesZeroResults">All-zero input month gives zero results when read as a source; <c>null</c> - keep.</param>
public sealed record SaveTableDefCommand(
    IReadOnlyDictionary<string, string> NameL10n,
    int? Ordinal,
    TableLayoutKind LayoutKind,
    TableRowMode RowMode,
    int? MaxDynamicRows,
    bool? ZeroInputMonthGivesZeroResults = null);

/// <summary>
/// Прибирає таблицю з аркуша версії-чернетки — м'яко (<c>ФВ-7.6</c>), той
/// самий патерн, що й <see cref="DeleteSheetDefHandler"/>.
/// </summary>
/// <remarks>
/// ⛔ Таблиця не зникає фізично: на неї можуть посилатися формули, правила
/// валідації й зв'язки між таблицями (<c>ФВ-2.12</c>) навіть у чернетці.
/// <see cref="TableDef.SoftDelete"/> лишає запис, щоб такі посилання
/// лишалися видимими, а не провалювалися у порожнечу.
/// </remarks>
public sealed class DeleteTableDefHandler(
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

    /// <summary>Видаляє таблицю.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="sheetCode">Код аркуша, якому належить таблиця.</param>
    /// <param name="code">Код таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії, аркуша або таблиці немає.</exception>
    /// <exception cref="BusinessRuleException">Версія структурно заморожена.</exception>
    public async Task HandleAsync(int templateVersionId, string sheetCode, string code, CancellationToken ct)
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

        var sheet = version.Sheets.FirstOrDefault(
            s => string.Equals(s.Code, sheetCode, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Аркуша «{sheetCode}» у версії {templateVersionId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.sheet",
                    ["sheetCode"] = sheetCode,
                    ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        var table = sheet.Tables.FirstOrDefault(t => string.Equals(t.Code, code, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Таблиці «{code}» на аркуші «{sheetCode}» немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.tableByCode",
                    ["tableCode"] = code,
                    ["sheetCode"] = sheetCode,
                    ["sheetName"] = sheet.NameL10n.Labelled(sheet.Code),
                });

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);
        var change = classifier.ClassifyDeletion(nameof(TableDef), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(change, code, hasDocuments, "Видалення");

        // ⛔ Q-244: аудит і `SoftDelete`/`SaveChanges` тепер одна транзакція.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: блок рядка версії першим, «ще чернетка» — під ним.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);

            // ⛔ PM-09b/PM-09b2: м'яке видалення не зупинить зовнішній ключ - прив'язка лишилась би з мертвою таблицею.
            // Перевірка - ПІД блоком версії, в одній транзакції із записом (збереження прив'язки бере той самий блок).
            await PermitSheetBindingGuard.RequireTableFreeAsync(permitBindings, table, innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(TableDef), table.Id,
                    change, "Delete",
                    SaveTableDefHandler.Describe(table), NewJson: null, ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            table.SoftDelete(userId, clock.UtcNow);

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
