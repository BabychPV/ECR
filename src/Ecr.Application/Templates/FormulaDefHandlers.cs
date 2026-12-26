// src/Ecr.Application/Templates/FormulaDefHandlers.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;

namespace Ecr.Application.Templates;

/// <summary>
/// Записує формулу колонки чи рядка таблиці версії-чернетки: наступний
/// вертикальний зріз авторства структури шаблону через API (<c>W5.3</c>), за
/// зразком <see cref="SaveSheetDefHandler"/> (<c>W5.0</c>).
/// </summary>
/// <remarks>
/// ⛔ До цього зрізу <c>FormulaDef</c> міг завести лише офлайновий генератор
/// тестових даних чи тест напряму через конструктор — <c>ColumnDefId</c> і
/// <c>RowDefId</c> не мали навіть публічного сеттера (<c>CascadeRecalculationTests</c>
/// виставляв їх рефлексією). Валідація виразу (<c>POST
/// /expressions/validate</c>) вже існувала, але вона перевіряє текст
/// ІЗОЛЬОВАНО — вона не знає, що результат треба комусь приписати. Це і є
/// відсутня частина: реально ЗБЕРЕГТИ формулу на колонці чи рядку таблиці, щоб
/// вона з'явилася в графі залежностей і рушії перерахунку.
///
/// ⚠ Адреса — <c>(tableDefId, scope, target)</c>, а НЕ код, на відміну від
/// <see cref="SaveSheetDefHandler"/>. <see cref="FormulaDef"/> не несе
/// власного <c>EcrCode</c> взагалі (див. <c>FormulaDef.cs</c>): його
/// ідентичність — це САМЕ колонка чи рядок, який він обчислює.
///
/// ⛔ <c>target</c> означає РІЗНЕ залежно від <c>scope</c>, і це навмисно, а не
/// недогляд:
/// <list type="bullet">
/// <item><c>Column</c> — числовий <c>ColumnDefId</c> (той самий, що й
/// <c>TemplateColumnDto.Id</c> у структурі версії: він глобально унікальний і
/// вже показаний клієнту).</item>
/// <item><c>Row</c> — <c>RowKeyValue</c> (текст). <c>RowDef.Id</c> НЕ можна
/// було взяти за адресу: <c>TemplateRowDto</c> (`GetTemplateStructureHandler`)
/// взагалі не віддає клієнту числового ідентифікатора рядка — лише
/// <c>RowKey</c>, і так само описаний сам <c>RowDef</c> («ідентичність —
/// <c>RowKey</c>, <c>Ordinal</c> відповідає лише за порядок»). Адресація
/// числовим <c>Id</c> зробила б половину цього ендпоінта викликаною лише з
/// Swagger, ніколи — з реального клієнта.</item>
/// </list>
/// Через це <c>RowKey</c> унікальний лише В МЕЖАХ ТАБЛИЦІ (бізнес-ключ, а не
/// сурогатний), тому таблицю в адресі треба назвати явно — на відміну від
/// колонки, чий <c>Id</c> сам по собі однозначний. Один і той самий сегмент
/// <c>tableDefId</c> для обох областей — це узгодженість адреси, а не
/// технічна потреба Column-гілки.
///
/// ⛔ <c>TableDef.AddFormula</c> (написаний іншим зрізом, W5.1) не перевіряє
/// дублікат — на відміну від <c>AddColumn</c>/<c>AddRow</c> на тому самому
/// класі. Тому перевірку «на цій колонці чи рядку вже є формула» робить ЦЕЙ
/// обробник: шукає серед <c>table.Formulas</c> ту, що вказує на ту саму ціль,
/// і якщо є — оновлює її, а не додає другу.
///
/// ⛔ Читає й пише через <see cref="ITemplateVersionStore.GetWithStructureAsync"/>
/// і викликає <see cref="IMetadataCache.InvalidateAsync"/> явно — той самий
/// фікс, що й у <see cref="SaveSheetDefHandler"/>: структурна правка чернетки
/// не піднімає <c>PresentationRevision</c>, тож без інвалідації прогрітий кеш
/// віддавав би структуру без щойно доданої чи зміненої формули.
/// </remarks>
public sealed class SaveFormulaDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IFormulaEngine formulaEngine,
    ICellFillers? fillers = null)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Створює або змінює формулу колонки чи рядка.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить ціль.</param>
    /// <param name="scope"><c>Column</c>, <c>Row</c> або <c>Cell</c> (D1).</param>
    /// <param name="target">
    /// <c>ColumnDefId</c> числом при <c>Column</c>; <c>RowKey</c> текстом при
    /// <c>Row</c> і <c>Cell</c>.
    /// </param>
    /// <param name="command">Вираз і діалект.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="columnTarget">
    /// Лише для <c>Cell</c>: <c>ColumnDefId</c> числом (друга половина адреси
    /// комірки). Для <c>Column</c>/<c>Row</c> не використовується.
    /// </param>
    /// <returns>Збережена формула.</returns>
    /// <exception cref="NotFoundException">Версії, таблиці, колонки чи рядка немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Невідома область (<c>ECR-TMPL-0422</c>) або колонка колонкової формули
    /// не обчислювана (<c>ECR-TMPL-4227</c>; для Cell і Row — не перевіряється, WW-02).
    /// </exception>
    /// <exception cref="DomainException">
    /// Версія структурно заморожена (<c>ECR-TMPL-0409</c>).
    /// </exception>
    public async Task<FormulaDto> HandleAsync(
        int templateVersionId, int tableDefId, FormulaScope scope, string target,
        SaveFormulaDefCommand command, CancellationToken ct, string? columnTarget = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireKnownScope(scope);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                ErrorCodes.Unauthorized,
                "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        // ⛔ Повний граф версії, ВІДСТЕЖУВАНИЙ — так само, як SaveSheetDefHandler:
        // порожній `IRepository.FindAsync` без `Include` не бачив би жодної
        // таблиці, колонки чи рядка, і пошук цілі нижче завжди провалювався б у 404.
        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⛔ ПЕРШИМ ділом і доменом — так само, як в усіх обробниках структури
        // чернетки: усе інше нижче має сенс лише там, де правка дозволена.
        version.EnsureStructurallyMutable();
        version.TouchDraft(userId, clock.UtcNow);

        var (table, existing, resolvedId, cellColumnId) =
            FindTarget(version, tableDefId, scope, target, columnTarget);

        RequireComputedColumn(table, scope, scope == FormulaScope.Cell ? cellColumnId!.Value : resolvedId);

        // ⛔ V-19: синтаксис і посилання — ДО запису. Раніше `[CDEC] * * 2` і
        // `[NOPE] + 1` зберігалися з «saved», і автор дізнавався про помилку
        // лише на публікації, та ще й загальним «does not pass validation».
        // ⚠ Для Cell сайт має і рядок, і колонку — так само, як у публікації
        // (`PublishChecks.Run`): `{Month}` резолвиться в колонку комірки.
        ExpressionRejection.RequireValid(
            formulaEngine, version, command.Expression, command.Dialect,
            scope switch
            {
                FormulaScope.Column => new ExpressionSite(table.Id, null, resolvedId),
                FormulaScope.Cell => new ExpressionSite(
                    table.Id, table.Rows.First(r => r.Id == resolvedId).RowKeyValue, cellColumnId),
                _ => new ExpressionSite(table.Id, table.Rows.First(r => r.Id == resolvedId).RowKeyValue, null),
            },
            FormulaDef.MaxExpressionLength);

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ Класифікація йде і для СТВОРЕННЯ теж — так само, як в SheetDef і
        // TableRelation: клас пишеться в аудит незалежно від того, чи міг він
        // щось зламати.
        var change = existing is null
            ? classifier.ClassifyAddition(nameof(FormulaDef))
            : classifier.Classify(nameof(FormulaDef), nameof(FormulaDef.Expression), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(
            change, Address(tableDefId, scope, target, columnTarget), hasDocuments, "Зміна");

        var asksFillers = existing is null && scope != FormulaScope.Column;
        var oldJson = existing is null ? null : Describe(existing);

        // ⛔ Q-244: «запис → аудит → SaveChanges» — одним замиканням
        // `IUnitOfWork.ExecuteInTransactionAsync`, коміт рівно один,
        // наприкінці (той самий клас дефекту, що Q-243).
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: блок рядка версії першим, «ще чернетка» — під ним.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);
            if (asksFillers && fillers is not null)
            {
                await RequireNoSourceAsync(fillers, table, scope, target, cellColumnId, command, innerCt).ConfigureAwait(false);
            }

            if (existing is null)
            {
                existing = new FormulaDef(table.Id, scope, command.Expression, command.Dialect);

                if (scope == FormulaScope.Column)
                {
                    existing.AssignColumn(resolvedId);
                }
                else if (scope == FormulaScope.Cell)
                {
                    existing.AssignCell(resolvedId, cellColumnId!.Value);
                }
                else
                {
                    existing.AssignRow(resolvedId);
                }

                table.AddFormula(existing);

                // ⛔ Запис ПЕРЕД аудитом, і лише для створення — так само, як
                // SaveSheetDefHandler: аудит несе `EntityId`, якого в щойно
                // доданої сутності ще немає до `SaveChanges`.
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
            else
            {
                existing.SetExpression(command.Expression);
                existing.SetDialect(command.Dialect);
            }

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(FormulaDef), existing.Id,
                    change, oldJson is null ? "Create" : "Update",
                    oldJson, Describe(existing), ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⛔ Той самий фікс, що й у SaveSheetDefHandler: без цього виклику
        // `GET …/structure`, прочитаний хоч раз до цієї правки, віддавав би
        // знімок без щойно доданої чи зміненої формули, доки версію не
        // опублікують.
        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ `existing` завжди присвоєно всередині щойно завершеного замикання
        // — той самий довід, що в `SaveColumnDefHandler`.
        return Map(existing!);
    }

    /// <summary>
    /// A new formula of a row or a cell is refused where a mapping or a binding fills the cell already: both would write it in turn. The time
    /// windows of the rows do not count: a total beside them is a row without a window.
    /// </summary>
    private async Task RequireNoSourceAsync(
        ICellFillers fillers, TableDef table, FormulaScope scope, string rowKey, int? cellColumnId, SaveFormulaDefCommand command, CancellationToken ct)
    {
        // Without a column a formula writes the columns that take its result; the sources write numbers only.
        var made = scope == FormulaScope.Row ? formulaEngine.Parse(command.Expression, command.Dialect).Expression?.ResultType : null;
        IReadOnlyCollection<int> columns = cellColumnId is { } cell
            ? [cell]
            : made is null or Ecr.Expressions.Ast.ExpressionValueType.Null or Ecr.Expressions.Ast.ExpressionValueType.Number
                ? [.. table.Columns.Where(c => c is { IsDeleted: false, DataType: CellDataType.Int or CellDataType.Decimal }).Select(c => c.Id)]
                : [];
        await Sources.CellFillerRefusals.HoldFreeAsync(
            fillers, columns, rowKey, static k => k is CellFillerKind.Mapping or CellFillerKind.Binding, ct).ConfigureAwait(false);
    }

    /// <summary>Область формули, яку приймає цей зріз: Column, Row або Cell (D1).</summary>
    /// <exception cref="BusinessRuleException">Значення поза переліком.</exception>
    private static void RequireKnownScope(FormulaScope scope)
    {
        if (scope is FormulaScope.Column or FormulaScope.Row or FormulaScope.Cell)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Область формули {scope} тут не приймається: адресується Column, Row або Cell.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.formulaScopeInvalid",
                ["scope"] = scope.ToString(),
            });
    }

    /// <summary>
    /// Колонка, яку рахує формула, мусить бути ОБЧИСЛЮВАНОЮ
    /// (<c>ECR-TMPL-4227</c>).
    /// </summary>
    /// <param name="table">Таблиця цілі.</param>
    /// <param name="scope">Область формули.</param>
    /// <param name="resolvedId">Колонка при <c>Column</c>; рядок при <c>Row</c>.</param>
    /// <remarks>
    /// ⛔ Дефект тихої втрати даних оператора. <c>ColumnDef.IsComputed</c> —
    /// це не опис формули, а ТИП колонки, і саме його читає
    /// <c>EditRules.CanEdit</c> (<c>ColumnIsComputed</c> →
    /// <c>EditDenyReason.CalculatedCell</c>). Формула на колонці типу
    /// <c>Decimal</c> лишає цей прапорець хибним: оператор заходить у комірку
    /// на законних підставах, уводить число, бачить його — а найближчий
    /// перерахунок кладе туди свій результат
    /// (<c>RecalculationService.Targets</c> для <c>Column</c> пише В КОЖЕН
    /// рядок колонки і типу не питає). Ні помилки, ні попередження; єдиний
    /// слід — рядок аудиту з автором «система».
    ///
    /// ⚠ Межа — ЗБЕРЕЖЕННЯ формули, а не публікація, і це навмисно ІНШИЙ
    /// висновок, ніж у дзеркальної перевірки <c>ECR-TMPL-4226</c>
    /// («обчислювана колонка без джерела»). Там публікація — єдина можлива
    /// межа: колонку заводять ПЕРШОЮ, а прив'язують до неї вихід методології
    /// другим кроком, тож заборона на збереженні зробила б нормальний порядок
    /// роботи неможливим. Тут порядок зворотний і жодного «потім» немає:
    /// колонка вже існує (інакше <see cref="FindTarget"/> дав би 404), а її
    /// <c>DataType</c> НЕЗМІННИЙ після створення
    /// (<c>SaveColumnDefHandler</c>: «Заведіть нову колонку або клонуйте
    /// версію», <c>ECR-TMPL-0422</c>). Отже всі факти вже на столі в момент
    /// збереження, і жоден наступний крок цю формулу не узаконить — відкласти
    /// відмову до публікації означало б лише дати конфігураторові піти далі з
    /// формулою, яку доведеться видаляти.
    ///
    /// ⚠ Лише <c>Column</c>. Рядкова формула без <c>ColumnDefId</c> пише в УСІ
    /// колонки свого рядка (той самий <c>Targets</c>), тож вимога
    /// «обчислювані всі» зробила б рядок підсумку неможливим у будь-якій
    /// реальній таблиці. Це не менший дефект, але він потребує іншого
    /// рішення, а не цього гейта.
    ///
    /// ⚠ Перевірка живе тут, а НЕ в <see cref="FindTarget"/>, хоч колонку
    /// знаходить саме він: <c>DeleteFormulaDefHandler</c> ходить через ту
    /// саму адресацію, і спільна перевірка зробила б успадковану формулу на
    /// <c>Decimal</c>-колонці невиправною — її не можна було б ані
    /// перезаписати, ані прибрати.
    /// </remarks>
    /// <exception cref="BusinessRuleException">Колонка не обчислювана.</exception>
    private static void RequireComputedColumn(TableDef table, FormulaScope scope, int resolvedId)
    {
        // ⚠ WW-02 (замінює D1 для Cell): вимога «колонка обчислювана» лишається ЛИШЕ для Column, де формула
        // пише в кожен рядок колонки. Cell цілить в ОДНУ явну комірку (рядок + колонка), і захист від тихого
        // затирання введеного живе на рівні комірки: така комірка не редагується
        // (`CellAccessContext.CellIsComputed` → `EditDenyReason.CalculatedCell`), а решта комірок колонки
        // лишається вводом. Так змішана колонка (Water Report, 7a/7b, Waste: елементи вводить людина, підсумок
        // чи баланс у своєму рядку рахує формула) описується без перетворення рядка цілком на «лише читання».
        // Row цілить у рядок і ніколи не перевірявся.
        if (scope != FormulaScope.Column)
        {
            return;
        }

        var column = table.Columns.First(c => c.Id == resolvedId);
        if (column.IsComputed)
        {
            return;
        }

        // ⚠ `messageKey` — не прикраса: без нього подробиця відмови доїхала б
        // до конфігуратора українською незалежно від мови його інтерфейсу
        // (мови продукту — `en`/`ru`/`kz`). Українське речення поруч лишається
        // запасним варіантом і тим, що бачить журнал сервера. Підстановки
        // йдуть РЯДКАМИ: `ResolveGenericMessageAsync` підставляє лише `string`.
        throw new BusinessRuleException(
            ErrorCodes.ComputationOnManualColumn,
            $"Колонка {table.Code}.{column.Code} має тип {column.DataType}: це колонка ручного "
            + "вводу, і формула на ній мовчки затирала б введене оператором при найближчому "
            + "перерахунку. Змініть тип колонки на Formula (тип незмінний — потрібна нова "
            + "колонка) або приберіть формулу.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-4227.formulaOnManualColumn",
                ["tableCode"] = table.Code,
                ["columnCode"] = column.Code,
                ["tableName"] = table.NameL10n.Labelled(table.Code),
                ["columnName"] = column.HeaderL10n.Labelled(column.Code),
                ["dataType"] = column.DataType.ToString(),
            });
    }

    /// <summary>
    /// Шукає таблицю, наявну формулу й СПРАВЖНІЙ (сурогатний) ідентифікатор
    /// цілі за адресою <c>(tableDefId, scope, target)</c>.
    /// </summary>
    /// <returns>
    /// Таблиця; наявна не видалена формула на цій цілі, якщо є; і
    /// <c>ColumnDefId</c>/<c>RowDef.Id</c> — те, що вимагають
    /// <see cref="FormulaDef.AssignColumn"/>/<see cref="FormulaDef.AssignRow"/>
    /// (обидва — сурогатні ключі бази, а не бізнес-адреса запиту).
    /// </returns>
    /// <remarks>
    /// ⚠ Наявна формула шукається серед НЕ видалених: м'яко видалену адреса не
    /// зачіпає, і повторний <c>PUT</c> за тією самою ціллю заводить нову
    /// формулу, а не оживляє стару. <see cref="SaveSheetDefHandler"/> теж не
    /// має операції «оживити», тож ця поведінка узгоджена з тим самим
    /// пропуском в еталоні, а не новим рішенням, узятим лише тут.
    /// </remarks>
    /// <exception cref="NotFoundException">Таблиці, колонки чи рядка з такою адресою немає.</exception>
    internal static (TableDef Table, FormulaDef? Existing, int ResolvedId, int? CellColumnId) FindTarget(
        TemplateVersion version, int tableDefId, FormulaScope scope, string target, string? columnTarget = null)
    {
        // ⛔ B-14 (UX-аудит, четвертий раунд): наявний хелпер, спільний із
        // ColumnDefHandlers/RowDefHandlers — той самий факт «таблиці з таким
        // Id у версії немає», один messageKey незалежно від того, яка дія до
        // нього дійшла.
        var table = SaveColumnDefHandler.FindTable(version, tableDefId);

        if (scope == FormulaScope.Column)
        {
            if (!int.TryParse(target, out var columnDefId)
                || table.Columns.FirstOrDefault(c => c.Id == columnDefId) is not { } column)
            {
                throw new NotFoundException(
                    ErrorCodes.TemplateNotFound,
                    $"Колонки «{target}» у таблиці {tableDefId} немає.",
                    new Dictionary<string, object?>
                    {
                        // Той самий ключ, що ColumnUsageHandler/MethodologyAuthoringHandlers:
                        // той самий факт «колонки з таким Id немає», а не новий текст.
                        ["messageKey"] = "err.ECR-TMPL-0404.column",
                        ["columnDefId"] = target,
                    });
            }

            var existingOnColumn = table.Formulas.FirstOrDefault(f =>
                !f.IsDeleted && f.Scope == FormulaScope.Column && f.ColumnDefId == column.Id);

            return (table, existingOnColumn, column.Id, null);
        }

        var row = table.Rows.FirstOrDefault(r => string.Equals(r.RowKeyValue, target, StringComparison.Ordinal))
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Рядка «{target}» у таблиці {tableDefId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.row",
                    ["rowKey"] = target,
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });

        if (scope == FormulaScope.Cell)
        {
            // ⚠ D1: друга половина адреси — колонка. Колонка живої версії,
            // не видалена; той самий 404, що й для Column-адреси.
            if (!int.TryParse(columnTarget, out var cellColumnId)
                || table.Columns.FirstOrDefault(c => c.Id == cellColumnId && !c.IsDeleted) is not { } cellColumn)
            {
                throw new NotFoundException(
                    ErrorCodes.TemplateNotFound,
                    $"Колонки «{columnTarget}» у таблиці {tableDefId} немає.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0404.column",
                        ["columnDefId"] = columnTarget,
                    });
            }

            var existingOnCell = table.Formulas.FirstOrDefault(f =>
                !f.IsDeleted && f.Scope == FormulaScope.Cell
                && f.RowDefId == row.Id && f.ColumnDefId == cellColumn.Id);

            return (table, existingOnCell, row.Id, cellColumn.Id);
        }

        var existingOnRow = table.Formulas.FirstOrDefault(f =>
            !f.IsDeleted && f.Scope == FormulaScope.Row && f.RowDefId == row.Id);

        return (table, existingOnRow, row.Id, null);
    }

    /// <summary>Текстова адреса формули — для повідомлень про руйнівну зміну.</summary>
    private static string Address(int tableDefId, FormulaScope scope, string target, string? columnTarget = null)
        => columnTarget is null
            ? $"{tableDefId}/{scope}/{target}"
            : $"{tableDefId}/{scope}/{target}/{columnTarget}";

    /// <summary>Складає DTO формули для відповіді.</summary>
    internal static FormulaDto Map(FormulaDef formula)
        => new(
            formula.Id, formula.TableDefId, formula.Scope,
            formula.ColumnDefId, formula.RowDefId, formula.Dialect, formula.Expression)
        {
            AllowManualOverride = formula.AllowManualOverride,
        };

    /// <summary>Стан формули для аудиту.</summary>
    internal static string Describe(FormulaDef formula)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            formula.TableDefId,
            Scope = formula.Scope.ToString(),
            formula.ColumnDefId,
            formula.RowDefId,
            Dialect = formula.Dialect.ToString(),
            formula.Expression,
        });
}

/// <summary>Налаштування формули, що приходять із форми.</summary>
/// <param name="Dialect">Діалект, за яким читається вираз.</param>
/// <param name="Expression">Текст виразу.</param>
public sealed record SaveFormulaDefCommand(ExpressionDialect Dialect, string Expression);

/// <summary>Формула для відповіді клієнту.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="TableDefId">Таблиця, якій належить формула.</param>
/// <param name="Scope">Область: <c>Column</c>, <c>Row</c> чи <c>Cell</c>.</param>
/// <param name="ColumnDefId">Колонка, якщо <c>Scope == Column</c> чи <c>Cell</c>.</param>
/// <param name="RowDefId">Рядок, якщо <c>Scope == Row</c> чи <c>Cell</c> (сурогатний ключ; адреса запиту — <c>RowKey</c>).</param>
/// <param name="Dialect">Діалект виразу.</param>
/// <param name="Expression">Текст виразу.</param>
public sealed record FormulaDto(
    int Id, int TableDefId, FormulaScope Scope,
    int? ColumnDefId, int? RowDefId, ExpressionDialect Dialect, string Expression)
{
    /// <summary>✎ D-461: «Дозволити ручне значення» (змінює <c>PUT …/formulas/{formulaId}/manual-override</c>).</summary>
    public bool AllowManualOverride { get; init; }
}

/// <summary>
/// Прибирає формулу з версії-чернетки — м'яко (<c>ФВ-7.6</c>).
/// </summary>
/// <remarks>
/// ⛔ Формула не зникає фізично: на неї може посилатися граф залежностей
/// інших формул навіть у чернетці. <see cref="FormulaDef.SoftDelete"/> лишає
/// запис, щоб такі посилання лишалися видимими, а не провалювалися в
/// порожнечу — той самий принцип, що й <see cref="SheetDef.SoftDelete"/>.
/// </remarks>
public sealed class DeleteFormulaDefHandler(
    ITemplateVersionStore store,
    ChangeClassifier classifier,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser)
{
    /// <summary>Право на редагування структури версії (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Видаляє формулу колонки чи рядка.</summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить ціль.</param>
    /// <param name="scope"><c>Column</c> чи <c>Row</c>.</param>
    /// <param name="target"><c>ColumnDefId</c> числом при <c>Column</c>; <c>RowKey</c> текстом при <c>Row</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="columnTarget">Лише для <c>Cell</c>: <c>ColumnDefId</c> числом.</param>
    /// <exception cref="NotFoundException">Версії, цілі чи формули на ній немає.</exception>
    /// <exception cref="BusinessRuleException">Версія структурно заморожена.</exception>
    public async Task HandleAsync(
        int templateVersionId, int tableDefId, FormulaScope scope, string target, CancellationToken ct,
        string? columnTarget = null)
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

        var (table, formula, _, _) = SaveFormulaDefHandler.FindTarget(version, tableDefId, scope, target, columnTarget);

        if (formula is null)
        {
            var kind = scope switch
            {
                FormulaScope.Column => "колонці",
                FormulaScope.Cell => "комірці",
                _ => "рядку",
            };
            throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"На {kind} «{target}» у таблиці {tableDefId} немає формули.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.formula",
                    ["scope"] = scope.ToString(),
                    ["target"] = target,
                    ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tableName"] = table.NameL10n.Labelled(table.Code),
                });
        }

        var hasDocuments = await store.HasDocumentsAsync(templateVersionId, ct).ConfigureAwait(false);
        var change = classifier.ClassifyDeletion(nameof(FormulaDef), hasDocuments);

        SaveTableRelationHandler.RejectBreaking(
            change,
            columnTarget is null ? $"{tableDefId}/{scope}/{target}" : $"{tableDefId}/{scope}/{target}/{columnTarget}",
            hasDocuments, "Видалення");

        // ⛔ Q-244: аудит і `SoftDelete`/`SaveChanges` тепер одна транзакція.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5: блок рядка версії першим, «ще чернетка» — під ним.
            await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow, templateVersionId, nameof(FormulaDef), formula.Id,
                    change, "Delete",
                    SaveFormulaDefHandler.Describe(formula), NewJson: null, ChangeReason: null,
                    ChangedByUserId: userId, CorrelationId: null),
                innerCt).ConfigureAwait(false);

            formula.SoftDelete();

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);
    }
}
