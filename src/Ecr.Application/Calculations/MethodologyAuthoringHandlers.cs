// src/Ecr.Application/Calculations/MethodologyAuthoringHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// Заведення методології **з нуля**, а не клонуванням наявної (директива №09,
/// <c>W6</c>).
/// </summary>
/// <remarks>
/// ⛔ Доти <c>Methodology</c> не створював НІЩО в <c>src/</c>: конструктор
/// викликали лише тести і офлайновий <c>Ecr.DataGen</c>. Наслідок був не
/// «незручно», а «неможливо»: <c>POST …/{id}/versions</c> вимагає
/// ідентифікатора методології, брати який не було звідки, тож увесь
/// конфігуратор версій був досяжний лише для того, що завіз генератор.
///
/// ⛔ <see cref="MethodologyKind"/> задається ПРИ СТВОРЕННІ і разом із кодом.
/// Поле несуче: <c>Bespoke</c>-методології правила прив'язки не мають у
/// принципі, а <c>Library</c> не рахує ні для кого — і саме на цьому тримається
/// перевірка публікації <c>LibraryProblemsAsync</c>, яка доти була мертвою за
/// відсутністю живих методологій.
/// </remarks>
public sealed class CreateMethodologyHandler(
    IMethodologyDraftStore drafts,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на заведення методології (`02-contracts.md` §9).</summary>
    /// <remarks>
    /// ⚠ Те саме право, що й на чернетку версії, а не <c>Calculation.Publish</c>:
    /// порожня методологія без опублікованої версії не рахує нічого і нічого не
    /// змінює в поданих числах. Вимагати для неї небезпечного права означало б,
    /// що методолог не може почати роботу без старшого методолога.
    /// </remarks>
    public const string Permission = "Calculation.EditFormula";

    /// <summary>Заводить методологію-контейнер.</summary>
    /// <param name="code">Код, унікальний у системі.</param>
    /// <param name="name">Назва мовами каталогу.</param>
    /// <param name="kind">Природа методології.</param>
    /// <param name="group">Група в переліку; <c>null</c> — поза групами.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Створену методологію — без жодної версії.</returns>
    /// <exception cref="BusinessRuleException">Код уже зайнято.</exception>
    public async Task<MethodologySummaryDto> HandleAsync(
        string code,
        IReadOnlyDictionary<string, string> name,
        MethodologyKind kind,
        string? group,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var methodologyCode = EcrCode.Create(code);

        // ⛔ Унікальність коду перевіряється ТУТ, щоб відмова мала код і причину; індекс
        // `UQ_Methodology` ловить лише гонку двох одночасних запитів — `UnitOfWork` мапить її в ту саму
        // відмову (B158). Два однакові коди роблять
        // неоднозначним `!Name` через `MethodologyImport`: `MethodologyReferenceResolver`
        // віддав би `Ambiguous`, і публікація ЧУЖОЇ методології відмовлялася б
        // із причиною, яка не вказує на справжнє джерело.
        var clash = await drafts.FindByCodeAsync(methodologyCode.Value, ct).ConfigureAwait(false);
        if (clash is not null)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0409",
                $"Методологія «{methodologyCode.Value}» уже існує (ідентифікатор {clash.Id}): "
                + "код — те, чим на неї посилаються імпорти і прив'язки.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.codeTaken",
                    ["code"] = methodologyCode.Value,
                    ["existingId"] = clash.Id.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ✎ AZ-8: назва кожною мовою — без невидимих символів, як у перейменуванні (група — у SetGroup).
        foreach (var value in name.Values)
        {
            Methodology.RequireVisibleName(value);
        }

        var methodology = new Methodology(
            methodologyCode,
            new LocalizedText(new Dictionary<string, string>(name, StringComparer.OrdinalIgnoreCase)));

        methodology.SetKind(kind);
        methodology.SetGroup(group);

        drafts.AddMethodology(methodology);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return Map(methodology);
    }

    /// <summary>Складає DTO методології-контейнера.</summary>
    /// <param name="methodology">Методологія.</param>
    /// <returns>Методологія для конфігуратора.</returns>
    public static MethodologySummaryDto Map(Methodology methodology)
    {
        ArgumentNullException.ThrowIfNull(methodology);

        return new MethodologySummaryDto(
            methodology.Id,
            methodology.Code,
            methodology.NameL10n.Values,
            methodology.Kind,
            methodology.Group,
            methodology.IsActive);
    }
}

/// <summary>Правила відбору рядків версії (ФВ-13.3).</summary>
public sealed class ListMethodologyRulesHandler(
    IMethodologyDraftStore drafts,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає правила версії — включно з вимкненими.</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Правила в порядку пріоритету.</returns>
    public async Task<IReadOnlyList<MethodologyRuleDto>> HandleAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var rules = await drafts.GetAllRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);

        return [.. rules.Select(MethodologyAuthoringMap.Rule)];
    }
}

/// <summary>
/// Заводить або змінює правило відбору рядків **чернетки** (ФВ-13.3, ФВ-13.4).
/// </summary>
/// <remarks>
/// ⛔ Без жодного правила <c>MethodologyResolver.MatchRowsAsync</c> повертає
/// порожній перелік, і методологія не рахує ЖОДНОГО рядка документа —
/// перерахунок при цьому завершується успіхом. Правило й прив'язка
/// (<c>cfg.CalculationBinding</c>) — різні речі й обидві обов'язкові: прив'язка
/// каже, ЯКА таблиця й куди лягає число, правило — ЯКІ її рядки рахувати.
/// </remarks>
public sealed class SaveMethodologyRuleHandler(
    IMethodologyDraftStore drafts,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    FormulaEngineAuthoring? formulaAuthoring = null)
{
    /// <summary>Право на редагування правил (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.EditRule";

    /// <summary>Записує правило; створює його, якщо коду ще немає.</summary>
    /// <param name="methodologyVersionId">Версія-чернетка.</param>
    /// <param name="code">Код правила.</param>
    /// <param name="matchJson">Структурований предикат; <c>{}</c> — уся таблиця.</param>
    /// <param name="priority">Пріоритет; менше значення — вищий.</param>
    /// <param name="isActive">Чи бере правило участь у зіставленні.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Записане правило.</returns>
    /// <exception cref="NotFoundException">Версії немає.</exception>
    /// <exception cref="BusinessRuleException">Версія опублікована або предикат порожній.</exception>
    public async Task<MethodologyRuleDto> HandleAsync(
        int methodologyVersionId,
        string code,
        string matchJson,
        int priority,
        bool isActive,
        CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var ruleCode = EcrCode.Create(code);

        var version = await drafts.FindVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        // ⛔ MS: версія-скрипт не редагується вручну — і тоді, коли обробник кличуть повз контролер.
        // ✎ c11-10: єдиний виняток — ВИМКНЕННЯ наявного правила чернетки-скрипта з тим самим предикатом і пріоритетом. Рядки
        // відбирає текст скрипта; правила мігрованої версії живлять лише підказки, покриття й вимоги обов'язкових входів. Коли
        // текст звужено (ECW_C11_10 V5 без 28 позичених умов), правило без умови в тексті вимикається, а не лишається хибним
        // джерелом «рахується методологією». Увімкнути, додати чи змінити правило скрипта так само не можна.
        if (version.Engine == MethodologyEngine.Script)
        {
            var retired = await drafts.FindRuleAsync(methodologyVersionId, ruleCode.Value, ct).ConfigureAwait(false);
            if (isActive
                || retired is null
                || !string.Equals(retired.MatchJson, matchJson, StringComparison.Ordinal)
                || retired.Priority != priority)
            {
                MethodologyVersionScope.RequireHandEditable(version);
            }

            version.EditRule(retired!, retired!.MatchJson, retired.Priority, isActive: false);
            await uow.SaveChangesAsync(ct).ConfigureAwait(false);
            return MethodologyAuthoringMap.Rule(retired);
        }

        // ✎ integ-ms-formulas-api-retire (17.12): правило рядків — частина формульного авторингу; формульна чернетка
        // нових правил не отримує (версії-скрипти рядки відбирають текстом, гілка вище).
        if (!FormulaEngineAuthoring.Allows(formulaAuthoring))
        {
            throw FormulaEngineAuthoring.Retired("rule", version.Version);
        }

        // ⛔ V-18: предикат і узгодженість набору перевіряються ДО зміни
        // сутності. Доти зберігалося будь-що — `{not json`, `[1,2]`, однакові
        // пріоритети, `{}` попереду конкретних правил, — і публікація теж це
        // пропускала (`MethodologyRuleChecks`).
        MethodologyRuleChecks.RequireValidPredicate(ruleCode.Value, matchJson);

        if (isActive)
        {
            var others = await drafts.GetAllRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);

            MethodologyRuleChecks.RequireConsistentSet(
            [
                .. others
                    .Where(r => r.IsActive && !string.Equals(r.Code, ruleCode.Value, StringComparison.OrdinalIgnoreCase))
                    .Select(r => new MethodologyRuleChecks.RuleSpec(r.Code, r.MatchJson, r.Priority)),
                new MethodologyRuleChecks.RuleSpec(ruleCode.Value, matchJson, priority),
            ]);
        }

        var existing = await drafts
            .FindRuleAsync(methodologyVersionId, ruleCode.Value, ct)
            .ConfigureAwait(false);

        MethodologyRule rule;

        if (existing is null)
        {
            rule = version.AddRule(ruleCode, matchJson, priority);
            rule.SetActive(isActive);
            drafts.Add(rule);
        }
        else
        {
            version.EditRule(existing, matchJson, priority, isActive);
            rule = existing;
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return MethodologyAuthoringMap.Rule(rule);
    }
}

/// <summary>Обов'язкові вхідні колонки версії (директива «обов'язкові вхідні колонки методології»).</summary>
public sealed class ListMethodologyRequiredInputsHandler(
    IMethodologyDraftStore drafts,
    ICalculationBindingStore bindings,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає вимоги версії.</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Вимоги в порядку <c>ColumnDefId</c>.</returns>
    /// <exception cref="NotFoundException">Версії немає.</exception>
    public async Task<IReadOnlyList<MethodologyRequiredInputDto>> HandleAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var version = await drafts.FindVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        var requiredInputs = await drafts.GetAllRequiredInputsAsync(methodologyVersionId, ct)
            .ConfigureAwait(false);

        // ⛔ UI-аудит, lane 5 (`Q-337`): «зависла» вимога — колонка, чию
        // прив'язку деактивували, і далі блокувала збереження без жодного
        // натяку. Прив'язки належать МЕТОДОЛОГІЇ (`Q-337`/`SaveCalculationBindingHandler`),
        // не версії, — тому окремий запит саме за `version.MethodologyId`.
        var activeColumns = (await bindings.ListAsync(version.MethodologyId, ct).ConfigureAwait(false))
            .Where(b => b.IsActive)
            .Select(b => b.ColumnDefId)
            .ToHashSet();

        // ⚠ F-21: колонка — кодом, а не голим `ColumnDefId`.
        var columns = new Dictionary<int, BoundColumnRef>();
        foreach (var columnDefId in requiredInputs.Select(r => r.ColumnDefId).Distinct())
        {
            if (await bindings.FindColumnAsync(columnDefId, ct).ConfigureAwait(false) is { } column)
            {
                columns[columnDefId] = column;
            }
        }

        // ✎ ms-script-inputs-names: назва колонки — і для вимог, яких скрипт не читає (їх немає в derived-inputs).
        return [.. requiredInputs.Select(
            r => MethodologyAuthoringMap.RequiredInput(r, activeColumns.Contains(r.ColumnDefId))
                with
                {
                    ColumnCode = columns.GetValueOrDefault(r.ColumnDefId)?.Code,
                    NameL10n = columns.GetValueOrDefault(r.ColumnDefId)?.Header,
                })];
    }
}

/// <summary>
/// Заводить або змінює обов'язкову вхідну колонку **чернетки** (директива
/// «обов'язкові вхідні колонки методології», gate перед збереженням клітинки).
/// </summary>
/// <remarks>
/// ⛔ Конфігурація ЦІЄЇ вимоги — під окремим правом
/// (<c>Calculation.ManageRequiredInputs</c>), а НЕ під <c>Calculation.EditRule</c>:
/// сама перевірка при збереженні клітинки (<c>PatchCellsHandler</c>) права не
/// питає ні в кого — інакше сенс gate-у зникає для будь-кого без права
/// редагувати методологію, тобто для всіх, хто насправді вводить дані.
/// </remarks>
public sealed class SaveMethodologyRequiredInputHandler(
    IMethodologyDraftStore drafts,
    ICalculationBindingStore bindings,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на конфігурацію вимог (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.ManageRequiredInputs";

    /// <summary>Записує вимогу; створює її, якщо для цієї колонки ще немає.</summary>
    /// <param name="methodologyVersionId">Версія-чернетка.</param>
    /// <param name="columnDefId">Колонка документа, обов'язкова як вхід.</param>
    /// <param name="severity">Блокує чи лише попереджає збереження.</param>
    /// <param name="hint">Текст поверх типового шаблону; <c>null</c> — типового достатньо.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Записану вимогу.</returns>
    /// <exception cref="NotFoundException">Версії або колонки немає.</exception>
    /// <exception cref="BusinessRuleException">Версія опублікована.</exception>
    /// <remarks>
    /// ⛔ UI-аудит, lane 5 (`Q-337`): до цього нічого не перевіряло, що
    /// `columnDefId` — реальна колонка. Навіть коли вибір іде через
    /// searchable dropdown (`Q-332`), клієнт лише ПРОПОНУЄ реальні id — сервер
    /// має перевіряти сам, а не покладатись на те, що клієнт чесний. Перевірка
    /// — та сама, що вже `SaveCalculationBindingHandler` (той самий
    /// `ECR-TMPL-0404`, той самий `FindColumnAsync`): існування
    /// колонки, а НЕ наявність активної прив'язки цієї методології — вимогу
    /// свідомо можна додати ДО прив'язки (нижче в UI лишається лише
    /// попередження, не блокування).
    /// </remarks>
    public async Task<MethodologyRequiredInputDto> HandleAsync(
        int methodologyVersionId,
        int columnDefId,
        RequiredInputSeverity severity,
        IReadOnlyDictionary<string, string>? hint,
        CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var version = await drafts.FindVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        // ⚠ Лише ІСНУВАННЯ колонки. Тип тут НЕ перевіряється, і це не пропуск:
        // обов'язковий ВХІД методології — це, як правило, саме колонка ручного
        // вводу, тож вимога `IsComputed` (`ECR-TMPL-4227`, яка стоїть на
        // колонці-ПРИЙМАЧІ) відхиляла б нормальну конфігурацію.
        _ = await bindings.FindColumnAsync(columnDefId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-TMPL-0404",
                $"Колонки {columnDefId} не існує або її видалено: обов'язковий вхід нема до чого прив'язати.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.column",
                    ["columnDefId"] = columnDefId.ToString(CultureInfo.InvariantCulture),
                });

        var hintText = hint is null ? null : new LocalizedText(hint);

        var existing = await drafts
            .FindRequiredInputAsync(methodologyVersionId, columnDefId, ct)
            .ConfigureAwait(false);

        MethodologyRequiredInput requiredInput;

        if (existing is null)
        {
            requiredInput = version.AddRequiredInput(columnDefId, severity, hintText);
            drafts.Add(requiredInput);
        }
        else
        {
            version.EditRequiredInput(existing, severity, hintText);
            requiredInput = existing;
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // ⚠ Активну прив'язку не рахуємо ТУТ: щойно заведена вимога свідомо
        // МОЖЕ бути без неї (методологію ще проєктують) — не помилка на
        // збереженні, лише позначка в списку (`ListMethodologyRequiredInputsHandler`).
        var activeColumns = (await bindings.ListAsync(version.MethodologyId, ct).ConfigureAwait(false))
            .Where(b => b.IsActive)
            .Select(b => b.ColumnDefId)
            .ToHashSet();

        return MethodologyAuthoringMap.RequiredInput(requiredInput, activeColumns.Contains(columnDefId));
    }
}

/// <summary>
/// Прибирає обов'язкову вхідну колонку **чернетки** (✎ P-1124-1, UI-прохід редактора скрипта 24.11: вимогу можна
/// було лише завести й змінити, а помилково заведену — ні).
/// </summary>
/// <remarks>
/// ⚠ Те саме право, що й запис (<see cref="SaveMethodologyRequiredInputHandler.Permission"/>); дозвіл дає домен
/// (<c>MethodologyVersion.RemoveRequiredInput</c>: лише чернетка, лише свій запис); слід — як у запису вимоги
/// (журнал структури не пишеться: вимога чернетки нічого не рахує, доки версію не опубліковано).
/// </remarks>
public sealed class DeleteMethodologyRequiredInputHandler(
    IMethodologyDraftStore drafts,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право — те саме, що й на запис вимоги.</summary>
    public const string Permission = SaveMethodologyRequiredInputHandler.Permission;

    /// <summary>Видаляє вимогу.</summary>
    /// <param name="methodologyVersionId">Версія-чернетка.</param>
    /// <param name="columnDefId">Колонка вимоги.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії або вимоги для колонки немає.</exception>
    /// <exception cref="DomainException">Версія не чернетка.</exception>
    public async Task HandleAsync(int methodologyVersionId, int columnDefId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var version = await drafts.FindVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        var existing = await drafts
            .FindRequiredInputAsync(methodologyVersionId, columnDefId, ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Обов'язкової вхідної колонки {columnDefId} у версії {methodologyVersionId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.requiredInput",
                    ["columnDefId"] = columnDefId.ToString(CultureInfo.InvariantCulture),
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        version.RemoveRequiredInput(existing);
        drafts.Remove(existing);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Золотий набір версії (ФВ-13.7).</summary>
public sealed class ListMethodologyTestCasesHandler(
    IMethodologyDraftStore drafts,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає тести версії.</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Тести в порядку коду.</returns>
    public async Task<IReadOnlyList<MethodologyTestCaseDto>> HandleAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var tests = await drafts
            .GetTestCaseEntitiesAsync(methodologyVersionId, ct)
            .ConfigureAwait(false);

        return [.. tests.Select(MethodologyAuthoringMap.TestCase)];
    }
}

/// <summary>
/// Заводить або змінює тест золотого набору **чернетки** (ФВ-13.7, ФВ-9.12).
/// </summary>
/// <remarks>
/// ⛔ Це не «тести заради тестів», а умова публікації: порожній набір НЕ
/// зелений (<c>GoldenSet.IsGreen</c>), і <c>MethodologyVersion.Publish</c>
/// відхиляє версію без нього (<c>ECR-CALC-0422</c>). Доки набір не було чим
/// заповнити, опублікувати заведену з нуля методологію було неможливо в
/// принципі — правило працювало, і користі з нього не було жодної.
///
/// ⚠ Вхід і очікування приходять JSON-ом і зберігаються як є: форма входу — це
/// <c>CalculationInput</c>, тип застосунку, і розбирати його тут означало б
/// завести другу правду про те, що таке вхід розрахунку. Зіпсований JSON робить
/// тест ЧЕРВОНИМ при публікації (<c>MethodologyStore.GetTestCasesAsync</c>), а
/// не мовчки відсутнім.
/// </remarks>
public sealed class SaveMethodologyTestCaseHandler(
    IMethodologyDraftStore drafts,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на редагування формул (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.EditFormula";

    /// <summary>Записує тест; створює його, якщо коду ще немає.</summary>
    /// <param name="methodologyVersionId">Версія-чернетка.</param>
    /// <param name="code">Код тесту.</param>
    /// <param name="inputJson">Вхід прогону.</param>
    /// <param name="expectedJson">Очікувані виходи.</param>
    /// <param name="tolerance">Допуск; нуль — точна рівність.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Записаний тест.</returns>
    /// <exception cref="NotFoundException">Версії немає.</exception>
    /// <exception cref="BusinessRuleException">Версія опублікована.</exception>
    public async Task<MethodologyTestCaseDto> HandleAsync(
        int methodologyVersionId,
        string code,
        string inputJson,
        string expectedJson,
        decimal tolerance,
        CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var testCode = EcrCode.Create(code);

        // P2 (walk-reg): без цього некоректний JSON зберігався з 200, а публікація/симуляція
        // падали 500. Той самий розбір, що в MethodologyStore.GetTestCasesAsync, плюс форма входу.
        TestCaseJson.RequireInput(testCode.Value, inputJson);
        TestCaseJson.RequireExpected(testCode.Value, expectedJson);

        var version = await drafts.FindVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        var existing = await drafts
            .FindTestCaseAsync(methodologyVersionId, testCode.Value, ct)
            .ConfigureAwait(false);

        MethodologyTestCaseEntity testCase;

        if (existing is null)
        {
            testCase = version.AddTestCase(testCode.Value, inputJson, expectedJson, tolerance);
            drafts.Add(testCase);
        }
        else
        {
            version.EditTestCase(existing, inputJson, expectedJson, tolerance);
            testCase = existing;
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return MethodologyAuthoringMap.TestCase(testCase);
    }
}

/// <summary>
/// Задає режими обчислення версії-чернетки (ФВ-9.9, ФВ-16.11, ФВ-9.13).
/// </summary>
/// <remarks>
/// ⛔ Доти <c>MethodologyVersion.SetModes</c> мав рівно одного викликача —
/// <c>CloneAsDraft</c>, який ПЕРЕНОСИТЬ режими джерела. Тобто змінити їх було
/// неможливо в принципі: конструктор ставить <c>Legacy</c> і <c>Actual</c>,
/// клон переносить, а третього шляху не існувало. <c>NumericMode.Strict</c>
/// був недосяжним станом — при тому, що саме він вимкнено маскує ділення на
/// нуль у <c>null</c> замість тихого нуля (ФВ-9.14).
///
/// ⛔ Дія окрема від створення версії, а не поле в ньому. Режими змінюють УСІ
/// числа версії, не змінивши жодної формули; окрема дія робить цю зміну
/// подією, яку видно в журналі й у diff публікації (обидва режими там
/// обов'язкові — <c>D-78</c>).
/// </remarks>
public sealed class SetMethodologyModesHandler(
    IMethodologyDraftStore drafts,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на редагування формул (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.EditFormula";

    /// <summary>Записує режими чернетки.</summary>
    /// <param name="methodologyVersionId">Версія-чернетка.</param>
    /// <param name="numericMode">Арифметичний режим.</param>
    /// <param name="calendarMode">Календарна конвенція.</param>
    /// <param name="traceLevel">Обсяг журналу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Версію з новими режимами.</returns>
    /// <exception cref="NotFoundException">Версії немає.</exception>
    /// <exception cref="BusinessRuleException">Версія опублікована.</exception>
    public async Task<MethodologyDraftVersionDto> HandleAsync(
        int methodologyVersionId,
        NumericMode numericMode,
        CalendarMode calendarMode,
        TraceLevel traceLevel,
        CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var version = await drafts.FindVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        // ⛔ Заборону «опублікована незмінна» тримає домен, а не ця дія:
        // `SetModes` сам вимагає чернетки (`ECR-CALC-0409`).
        version.SetModes(numericMode, calendarMode, traceLevel);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return ListMethodologyVersionsHandler.Map(version);
    }
}

/// <summary>
/// Ставить або знімає фільтр активності рядків методології — «лише Running» для Land (D-425).
/// </summary>
/// <remarks>
/// ⛔ Право — <c>Calculation.Publish</c>, а не <c>EditFormula</c>: дія змінює числа вже опублікованих версій БЕЗ
/// нової версії (фільтр — властивість контейнера, не входить у <c>ContentHash</c>).
///
/// fx-row-filter-change-marks-months: a change leaves a record that marks the calculated months (<see cref="CalculationBindingChange"/>), and
/// the open ones are queued after the commit, like after a change of a binding. The same value again does nothing. Nothing is refused for
/// approved sheets: the filter acts only inside a run, a run does not calculate an approved sheet, and nothing on the screen reads it.
///
/// ⚠ Формат значення — <c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c>. Невідомий довідник чи запис не відмовляє: фільтр тоді
/// просто не діє (так само, як таблиця без колонки статусу), а прогін це не ламає.
/// </remarks>
public sealed class SetMethodologyRowActivityFilterHandler(
    IMethodologyDraftStore drafts,
    IRegistryUseStore registryUses,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    Domain.Abstractions.IClock clock,
    ICalculationBindingStore bindings,
    IBindingMonthStore bindingMonths,
    ICalculationTrigger recalculation,
    ILogger<SetMethodologyRowActivityFilterHandler>? logger = null,
    IRecalcOutbox? outbox = null)
{
    /// <summary>Право на публікацію методологій (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.Publish";

    /// <summary>Записує фільтр на контейнер методології.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="filter"><c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c>; <c>null</c> — зняти фільтр.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Методологію з її поточним фільтром.</returns>
    /// <exception cref="NotFoundException">Методології немає — <c>ECR-CALC-0404</c>.</exception>
    /// <exception cref="DomainException">Формат не той — <c>ECR-CALC-0422</c>.</exception>
    public async Task<MethodologyRowActivityFilterDto> HandleAsync(
        int methodologyId, string? filter, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var methodology = await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Методології {methodologyId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.methodology",
                    ["methodologyId"] = methodologyId.ToString(CultureInfo.InvariantCulture),
                });

        // PRMG: група типів дозволів - порожній реєстр без записів; фільтр над нею мовчки не діяв би.
        Permits.Groups.PermitGroupRegistryGuard.RequireNotRowActivityTarget(filter);

        var before = methodology.RowActivityFilter;
        methodology.SetRowActivityFilter(string.IsNullOrWhiteSpace(filter) ? null : filter.Trim());
        var result = new MethodologyRowActivityFilterDto(methodology.Id, methodology.RowActivityFilter);
        if (string.Equals(before, methodology.RowActivityFilter, StringComparison.Ordinal))
        {
            return result;
        }

        DateTime changedAt = default;
        IReadOnlyList<CalculatedTableMonth> months = [];
        var written = 0;
        RecalcIntentRef? intent = null;
        var kept = new BindingChangeRecalculation.Kept(null, []);
        await uow.ExecuteInTransactionAsync(
            async token => (changedAt, months, written, intent, kept) = await SaveAsync(methodology, before, token).ConfigureAwait(false), ct).ConfigureAwait(false);

        // The change is saved: a request that is cancelled now must not leave the months without their recalculation.
        if (outbox is not null && intent is { } stored)
        {
            if (await ChangedSettingsIntentHandler.DispatchNowAsync(outbox, stored).ConfigureAwait(false))
            {
                await kept.DoneAsync(failed: null, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await QueueAsync(methodology, months, kept).ConfigureAwait(false);
            }

            return result;
        }

        await EnqueueAsync(methodology, changedAt, months, written, kept).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// The filter, the registry it uses, the record of the change, the marks and the recalculation of the months: all or nothing. Returns the moment, the
    /// months, how many marks were written, the intent that looks for the calculations going on meanwhile, and what is stored for the dispatcher.
    /// </summary>
    private async Task<(DateTime ChangedAt, IReadOnlyList<CalculatedTableMonth> Months, int Written, RecalcIntentRef? Intent, BindingChangeRecalculation.Kept Kept)>
        SaveAsync(Methodology methodology, string? before, CancellationToken ct)
    {
        var changedAt = clock.UtcNow;
        var months = await ReachedMonthsAsync(methodology, changedAt, ct).ConfigureAwait(false);

        // fx-methodology-substance-registry-use: published versions use the filter's registry from now on.
        await registryUses
            .ReplaceRowFilterUsesAsync(methodology.Id, RowActivityFilterSpec.TryParse(methodology.RowActivityFilter)?.RegistryCode, ct)
            .ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        var record = new StructureChangeRecord(
                ChangedAt: changedAt,

                // Zero, like a binding: the filter belongs to the methodology, not to a template version.
                TemplateVersionId: 0,
                EntityType: CalculationBindingChange.RowFilterEntityType,
                EntityId: methodology.Id,
                ChangeClass: ChangeClass.Guarded,
                Operation: "Update",
                OldJson: JsonSerializer.Serialize(new { rowActivityFilter = before }),
                NewJson: JsonSerializer.Serialize(new { rowActivityFilter = methodology.RowActivityFilter }),
                ChangeReason: null,
                ChangedByUserId: currentUser.UserId ?? 0,
                CorrelationId: currentUser.CorrelationId);
        await audit.WriteStructureChangeAsync(record, ct).ConfigureAwait(false);
        var tables = await TablesAsync(methodology, ct).ConfigureAwait(false);
        var written = await bindingMonths.MarkAsync(tables, months, ct).ConfigureAwait(false);
        var kept = await BindingChangeRecalculation.KeepAsync(outbox, methodology.Id, months, ct).ConfigureAwait(false);
        var intent = tables.Count == 0 || !methodology.Versions.Any(v => v.Engine == MethodologyEngine.Formulas)
            ? null
            : await outbox
                .TryAddAsync(
                    RecalcIntents.ForChangedSettings(
                        $"filter{methodology.Id}",
                        new RecalcIntents.ChangedSettingsPayload(methodology.Id, tables, changedAt, Marked: written > 0, FormulasOnly: true)),
                    ct)
                .ConfigureAwait(false);

        return (changedAt, months, written, intent, kept);
    }

    /// <summary>Tables of the active bindings: the filter reaches no other.</summary>
    private async Task<IReadOnlyList<int>> TablesAsync(Methodology methodology, CancellationToken ct)
        => [.. (await bindings.ListAsync(methodology.Id, ct).ConfigureAwait(false))
            .Where(b => b.IsActive).Select(b => b.TableDefId).Distinct().Order()];

    /// <summary>
    /// Months that are calculated or were being calculated since the change, approved ones included, in which a version of the <c>Formulas</c> engine is in force.
    /// A month of a document counts as approved only when every reached table in it lies on an approved sheet.
    /// </summary>
    private async Task<IReadOnlyList<CalculatedTableMonth>> ReachedMonthsAsync(Methodology methodology, DateTime since, CancellationToken ct)
        => [.. (await OverlappingRunMark
                .ListReachedAsync(bindingMonths, await TablesAsync(methodology, ct).ConfigureAwait(false), since, clock.UtcNow, ct)
                .ConfigureAwait(false))
            .Where(m => methodology.VersionOn(m.PeriodEnd)?.Engine == MethodologyEngine.Formulas)];

    /// <summary>
    /// Without an intent: marks the months of a calculation that ran during the save and queues the months that may be recalculated. Never throws: the
    /// filter is already saved, and a month that was not queued stays marked.
    /// </summary>
    private async Task EnqueueAsync(
        Methodology methodology, DateTime changedAt, IReadOnlyList<CalculatedTableMonth> months, int written, BindingChangeRecalculation.Kept kept)
    {
        try
        {
            if (methodology.Versions.Any(v => v.Engine == MethodologyEngine.Formulas))
            {
                months = await OverlappingRunMark
                             .WriteAsync(
                                 bindingMonths, await TablesAsync(methodology, CancellationToken.None).ConfigureAwait(false), changedAt,
                                 written > 0 ? months : [], token => ReachedMonthsAsync(methodology, changedAt, token))
                             .ConfigureAwait(false)
                         ?? months;
            }

        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            BindingChangeRecalculation.NotQueued(logger, ex, $"Row filter of methodology {methodology.Id}");
        }

        await QueueAsync(methodology, months, kept).ConfigureAwait(false);
    }

    private async Task QueueAsync(Methodology methodology, IReadOnlyList<CalculatedTableMonth> months, BindingChangeRecalculation.Kept kept)
    {
        try
        {
            var working = months.Where(m => !m.Approved).ToList();
            if (working.Count > 0)
            {
                await BindingChangeRecalculation
                    .EnqueueAsync(
                        recalculation, logger, $"Row filter of methodology {methodology.Id}", working, kept, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            BindingChangeRecalculation.NotQueued(logger, ex, $"Row filter of methodology {methodology.Id}");
        }
    }
}

/// <summary>Фільтр активності рядків методології (D-425).</summary>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="RowActivityFilter"><c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c>; <c>null</c> — фільтра немає.</param>
public sealed record MethodologyRowActivityFilterDto(int MethodologyId, string? RowActivityFilter);

/// <summary>Прив'язки методології до колонок документів (<c>D-69</c>).</summary>
public sealed class ListCalculationBindingsHandler(
    ICalculationBindingStore bindings,
    IMethodologyDraftStore drafts,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає прив'язки методології.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Прив'язки, включно з вимкненими.</returns>
    /// <exception cref="NotFoundException">Методології немає.</exception>
    public async Task<IReadOnlyList<CalculationBindingDto>> HandleAsync(
        int methodologyId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var found = await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false);

        // ⛔ B-07: порожній перелік — ще не відповідь «прив'язок немає».
        // Неіснуюча методологія давала `200 []`, і клієнт показував «жодної
        // прив'язки» на адресі, якої не існує. Питаємо лише коли порожньо:
        // методологія з прив'язками існує за побудовою (`FK_CalcBinding_Methodology`).
        if (found.Count == 0 && await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false) is null)
        {
            throw new NotFoundException(
                "ECR-CALC-0404",
                $"Методології {methodologyId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.methodology",
                    ["methodologyId"] = methodologyId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // Назви таблиць — одним запитом на весь перелік, не по запиту на прив'язку.
        var tables = await bindings
            .ListTableNamesAsync([.. found.Select(b => b.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);

        // F-21: the column by its code, not a bare `ColumnDefId` ("193 / 6017"). One command for the whole list: a methodology
        // collects thousands of bindings, because every template version keeps its own copies.
        var columnCodes = await bindings.ListBoundColumnCodesAsync(methodologyId, ct).ConfigureAwait(false);

        return [.. found.Select(b =>
        {
            var dto = MethodologyAuthoringMap.Binding(b) with { ColumnCode = columnCodes.GetValueOrDefault(b.ColumnDefId) };

            return tables.TryGetValue(b.TableDefId, out var table)
                ? dto with { TableCode = table.Code, TableNameL10n = table.NameL10n }
                : dto;
        })];
    }
}

/// <summary>
/// Прив'язує вихід методології до колонки документа — **головний блокер
/// розрахунку** (директива №09, <c>W6</c> §3).
/// </summary>
/// <remarks>
/// ⛔ <c>cfg.CalculationBinding</c> не створювало НІЩО: ні обробник, ні
/// контролер, ні навіть тест. Наслідок мовчазний і повний:
/// <c>RecalculationJob.BindingsAsync</c> віддавав порожній перелік,
/// <c>CalculationOrchestrator</c> одразу повертав порожній профіль, задача
/// завершувалася <c>Succeeded</c> — і не рахувала нічого. Ані стан задачі, ані
/// журнал про це не казали: порожній набір прив'язок не є помилкою.
///
/// ⛔ Адреса прив'язки — трійка <c>(ColumnDefId, MethodologyId, OutputCode)</c>
/// (<c>UQ_CalculationBinding</c>), тому дія одна: <c>PUT</c> створює і змінює.
/// <c>TableDefId</c> у запиті НЕМАЄ — він виводиться з колонки: два поля, що
/// описують те саме, розходяться мовчки, а прив'язка з чужою таблицею просто не
/// спрацьовує.
///
/// ⛔ HSE301 C5b: запис іде ОДНІЄЮ транзакцією, і перша її дія — блок рядка
/// версії шаблону, якій належить колонка-приймач
/// (<see cref="ITemplateVersionStore.LockVersionForUpdateAsync"/>, той самий
/// блок, що бере публікація шаблону). Публікація читає активні прив'язки
/// (<c>ListBoundColumnIdsAsync</c>, перевірка <c>ECR-TMPL-4226</c>) під цим
/// блоком; без нього прив'язка чи відв'язка, закомічена між цим читанням і
/// комітом публікації, проскакувала повз перевірку.
///
/// ⚠ Лише блок, БЕЗ заборони для опублікованої версії — на відміну від
/// структурних правок (<c>DraftVersionLock.EnsureDraftUnderLockAsync</c>).
/// Прив'язка до колонки ОПУБЛІКОВАНОЇ версії — штатний порядок ролей, а не
/// обхід: джерело <c>Calculated</c>-колонки заводить методолог уже після
/// публікації структури (<c>PublishChecks.CheckComputedColumns</c>,
/// <c>ConsistencyCheckJob.UnboundCalculatedColumnsAsync</c>,
/// <c>CalculationOrchestratorConcurrencyScenarios</c>: публікує версію, потім
/// прив'язує). Блок тут лише впорядковує: правка, що прийшла під час
/// публікації, чекає її коміту — так само, як презентаційний патч
/// (<c>PatchPresentationHandler</c>).
///
/// ⛔ Одна вузька заборона все ж є (<c>D-215</c>): відв'язка, після якої в колонки
/// типу <c>Formula</c> опублікованої версії не лишається жодного джерела, —
/// <c>409 ECR-TMPL-4091</c> (<see cref="RequireSourceLeftAsync"/>).
///
/// fx-binding-change-marks-months: the grid reads bindings live, so a change of a binding of a published methodology alters what every
/// calculated month shows. A change that would alter approved numbers is refused (<see cref="ApprovedBindingNumbers"/>). The record of a
/// saved change marks the months that are not approved as out of date (<see cref="CalculationBindingChange"/>), and the open ones are
/// queued after the commit (<see cref="BindingChangeRecalculation"/>).
/// </remarks>
public sealed class SaveCalculationBindingHandler(
    ICalculationBindingStore bindings,
    IMethodologyDraftStore drafts,
    IMethodologyStore methodologies,
    IUnitOfWork uow,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    Domain.Abstractions.IClock clock,
    ITemplateVersionStore templateVersions,
    IRepository<TableDef, int> tables,
    IRepository<SheetDef, int> sheets,
    ICalculationIssueStore? issues = null,
    ICalculationRowStatusStore? rowStatuses = null,
    IBindingMonthStore? bindingMonths = null,
    ICalculationTrigger? recalculation = null,
    ILogger<SaveCalculationBindingHandler>? logger = null,
    IBackgroundJobScheduler? jobs = null,
    IMetadataCache? metadata = null,
    IMonthColumnRouter? monthRouter = null,
    IRecalcOutbox? outbox = null,
    IUnitCatalog? units = null)
{
    /// <summary>Право на редагування правил прив'язки (`02-contracts.md` §9).</summary>
    /// <remarks>
    /// ⚠ <c>EditRule</c>, а не <c>EditFormula</c>: прив'язка не змінює жодного
    /// виразу — вона вирішує, ДЕ і ДЛЯ ЧОГО методологію запускають. Це те саме
    /// рішення, що й правило відбору рядків, лише з боку шаблону.
    /// </remarks>
    public const string Permission = "Calculation.EditRule";

    /// <summary>Записує прив'язку; створює її, якщо такої трійки ще немає.</summary>
    /// <param name="methodologyId">Методологія-джерело.</param>
    /// <param name="columnDefId">Колонка-приймач.</param>
    /// <param name="outputCode">Який вихід методології лягає в колонку.</param>
    /// <param name="matchJson">Як звузити рядки таблиці; <c>{}</c> — усі.</param>
    /// <param name="isActive">Чи бере прив'язка участь у прогоні.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Записану прив'язку.</returns>
    /// <exception cref="NotFoundException">Методології або колонки немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Порожній предикат або колонка-приймач не обчислювана (<c>ECR-TMPL-4227</c>).
    /// </exception>
    public async Task<CalculationBindingDto> HandleAsync(
        int methodologyId,
        int columnDefId,
        string outputCode,
        string matchJson,
        bool isActive,
        CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401", "Authentication required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var code = EcrCode.Create(outputCode);

        // ⚠ Адреса колонки (колонка → таблиця → аркуш → версія) читається ДО
        // блоку, бо без неї не знати, ЯКИЙ рядок блокувати. Це не перевірка
        // застарілого стану: ідентичність колонки незмінна, а всі перевірки й
        // запис нижче йдуть уже під блоком.
        var templateVersionId = await TemplateVersionOfColumnAsync(columnDefId, ct).ConfigureAwait(false);

        SavedBinding? saved = null;
        int? reads = null;
        RecalcIntentRef? intent = null;
        var kept = new BindingChangeRecalculation.Kept(null, []);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ C5b: блок рядка версії ПЕРШОЮ дією транзакції — до читання
            // методології, колонки й наявної прив'язки. Порядок блокувань той
            // самий, що в публікації й структурних обробниках: версія першою.
            // ⚠ Колонки немає — блокувати нічого; відмову `ECR-TMPL-0404` дає
            // перевірка колонки нижче, у звичному порядку відмов.
            TemplateVersionStatus? lockedStatus = null;
            if (templateVersionId is { } versionId)
            {
                lockedStatus = await templateVersions.LockVersionForUpdateAsync(versionId, innerCt).ConfigureAwait(false);
            }

            saved = await SaveLockedAsync(
                methodologyId, columnDefId, code, matchJson, isActive, userId,
                templateVersionId, lockedStatus, innerCt).ConfigureAwait(false);

            // fx-registry-use-complete: in a published version the binding works at once; in a draft its publication asks for the reading.
            reads = isActive && lockedStatus is (TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated) ? templateVersionId : null;
            if (jobs is not null && reads is { } bound)
            {
                await RegistryUseTask.QueueAsync(jobs, bound, inTransaction: true, innerCt).ConfigureAwait(false);
            }

            kept = await BindingChangeRecalculation.KeepAsync(outbox, methodologyId, saved.Months, innerCt).ConfigureAwait(false);

            // The last statement: a calculation that begins before the commit is looked for after it, however often that fails.
            intent = saved.Question is { } altered && bindingMonths is not null
                ? await outbox
                    .TryAddAsync(
                        RecalcIntents.ForChangedSettings(
                            $"binding{saved.Binding.Id}",
                            new RecalcIntents.ChangedSettingsPayload(methodologyId, [altered.TableDefId], saved.ChangedAt, Marked: saved.Written > 0)),
                        innerCt)
                    .ConfigureAwait(false)
                : null;
        }, ct).ConfigureAwait(false);
        if (jobs is not null && reads is { } later)
        {
            await RegistryUseTask.QueueAsync(jobs, later, inTransaction: false, ct).ConfigureAwait(false);
        }

        var months = saved!.Months;
        // A calculation that ran during the save: its months are marked and listed again.
        if (outbox is not null && intent is { } stored)
        {
            if (await ChangedSettingsIntentHandler.DispatchNowAsync(outbox, stored).ConfigureAwait(false))
            {
                await kept.DoneAsync(failed: null, CancellationToken.None).ConfigureAwait(false);
                return saved.Binding;
            }
        }
        else if (saved.Question is { } question && bindingMonths is not null)
        {
            try
            {
                months = await OverlappingRunMark
                             .WriteAsync(bindingMonths, [question.TableDefId], saved.ChangedAt, saved.Written > 0 ? months : [], saved.RelistAsync!)
                             .ConfigureAwait(false)
                         ?? months;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                BindingChangeRecalculation.NotQueued(logger, ex, $"Binding {saved.Binding.Id}");
            }
        }

        // ⛔ After the commit: a job started earlier would calculate with the old binding. The change is saved, so a request that is
        // cancelled now must not leave the months without their recalculation.
        if (recalculation is not null && months.Any(m => !m.Approved))
        {
            await BindingChangeRecalculation
                .EnqueueAsync(recalculation, logger, $"Binding {saved.Binding.Id}", [.. months.Where(m => !m.Approved)], kept, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return saved.Binding;
    }

    /// <summary>What was saved.</summary>
    /// <param name="Binding">The binding.</param>
    /// <param name="Months">Months, calculated or being calculated, whose numbers the change can alter; empty - none.</param>
    /// <param name="Question">Whose numbers the change can alter; <c>null</c> - nobody's.</param>
    /// <param name="ChangedAt">Moment of the change, before its months were listed.</param>
    /// <param name="RelistAsync">Lists the months again.</param>
    /// <param name="Written">How many marks were written with the change.</param>
    private sealed record SavedBinding(
        CalculationBindingDto Binding, IReadOnlyList<CalculatedTableMonth> Months, BindingNumbersQuestion? Question = null,
        DateTime ChangedAt = default, Func<CancellationToken, Task<IReadOnlyList<CalculatedTableMonth>>>? RelistAsync = null, int Written = 0);

    /// <summary>Версія шаблону, якій належить колонка; <c>null</c> — колонки немає.</summary>
    /// <param name="columnDefId">Колонка-приймач.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор версії або <c>null</c>.</returns>
    /// <remarks>
    /// ⚠ <c>cfg.CalculationBinding</c> і <see cref="BoundColumnRef"/> власного
    /// <c>TemplateVersionId</c> не мають: версія дістається через
    /// <c>ColumnDef → TableDef → SheetDef</c>, як і в <c>ListBoundColumnIdsAsync</c>.
    /// Таблицю й аркуш тримають зовнішні ключі, тож <c>null</c> на них означає
    /// лише «колонки немає».
    /// </remarks>
    private async Task<int?> TemplateVersionOfColumnAsync(int columnDefId, CancellationToken ct)
    {
        if (await bindings.FindColumnAsync(columnDefId, ct).ConfigureAwait(false) is not { } column
            || await tables.FindAsync(column.TableDefId, ct).ConfigureAwait(false) is not { } table)
        {
            return null;
        }

        return (await sheets.FindAsync(table.SheetDefId, ct).ConfigureAwait(false))?.TemplateVersionId;
    }

    /// <summary>Перевірки й запис прив'язки — під блоком версії, у транзакції викликача.</summary>
    /// <remarks>
    /// <paramref name="templateVersionId"/> — версія колонки (<c>null</c> — колонки немає);
    /// <paramref name="lockedStatus"/> — її стан, прочитаний ПІД блоком.
    /// </remarks>
    private async Task<SavedBinding> SaveLockedAsync(
        int methodologyId,
        int columnDefId,
        EcrCode code,
        string matchJson,
        bool isActive,
        int userId,
        int? templateVersionId,
        TemplateVersionStatus? lockedStatus,
        CancellationToken ct)
    {
        var methodology = await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Методології {methodologyId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.methodology",
                    ["methodologyId"] = methodologyId.ToString(CultureInfo.InvariantCulture),
                });

        var column = await bindings.FindColumnAsync(columnDefId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-TMPL-0404",
                $"Колонки {columnDefId} не існує або її видалено: прив'язати вихід нема до чого.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.column",
                    ["columnDefId"] = columnDefId.ToString(CultureInfo.InvariantCulture),
                });

        RequireComputedColumn(column);

        var tableDefId = column.TableDefId;

        // ⛔ F-09 (четвертий раунд UX): предикат перевіряється тим самим правилом,
        // що й предикат правила відбору (`MethodologyRuleChecks`). Доти `"not json"`
        // зберігався з `200`, а `MethodologyRuleMatcher` вважає битий предикат
        // таким, що не збігається НІ З ЧИМ — колонка лишалася порожньою мовчки.
        RequireValidBindingPredicate(code.Value, matchJson);

        var existing = await bindings
            .FindAsync(columnDefId, methodologyId, code.Value, ct)
            .ConfigureAwait(false);

        if (isActive && existing?.IsActive != true && templateVersionId is { } ofVersion)
        {
            await RequireNoMonthsInRowsAsync(ofVersion, column, ct).ConfigureAwait(false);
            if (lockedStatus is TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated)
            {
                await RequireNotOnceForYearAsync(ofVersion, columnDefId, column, ct).ConfigureAwait(false);
            }
        }

        // ⛔ F-09: вихід мусить бути оголошений хоч однією версією методології.
        // `NO_SUCH_OUT` приймався з `200`, і прив'язка чекала числа, якого жодна
        // версія не дасть. ⚠ Вимкнути наявну прив'язку дозволено й тоді, коли
        // виходу вже немає: інакше осиротілу прив'язку неможливо прибрати з прогону.
        if (existing is null || isActive)
        {
            // The units are compared when a pair is switched on; a pair that works already stays, and the methodology page names it.
            await RequireDeclaredOutputAsync(methodologyId, code.Value, existing?.IsActive == true ? null : column, ct).ConfigureAwait(false);
        }

        if (isActive && existing?.IsActive != true)
        {
            await RequireOneUnitAsync(methodologyId, columnDefId, code.Value, column, ct).ConfigureAwait(false);
        }

        CalculationBinding binding;

        // Стан ДО правки — половина запису журналу; після `Update` його вже немає.
        var before = existing is null ? null : new { existing.MatchJson, existing.IsActive };

        binding = existing
                  ?? new CalculationBinding(tableDefId, columnDefId, methodologyId, code.Value, matchJson);

        // ⚠ Виклик і для нової прив'язки теж: конструктор вмикає її беззастережно
        // і предиката не перевіряє, а вимкнена одразу — законний стан (прив'язку
        // заводять наперед, поки методологію ще правлять). Порожній предикат
        // відхиляє домен звідси, а не форма.
        binding.Update(matchJson, isActive);

        if (existing is null)
        {
            bindings.Add(binding);
        }
        else if (string.Equals(before!.MatchJson, binding.MatchJson, StringComparison.Ordinal)
                 && before.IsActive == binding.IsActive)
        {
            // Повтор того самого PUT — нічого не змінилось, і журналювати нічого.
            return new SavedBinding(MethodologyAuthoringMap.Binding(binding), []);
        }

        // ⛔ F-10 (UX-прохід, четвертий раунд): зміна прив'язки — у журнал
        // структурних змін, у ТІЙ САМІЙ транзакції. Прив'язка живе на
        // методології, а не на версії (клоном не копіюється), тож для
        // ОПУБЛІКОВАНОЇ методології правка тут одразу змінює, куди лягають
        // уже пораховані числа, — без чотирьох очей публікації і доти без
        // жодного сліду, хто це зробив і що було до того.
        //
        // ⚠ Рішення: журнал, а не заборона. Заборонити зміну прив'язок
        // опублікованої методології означало б зачинити їх назавжди: окремої
        // версії прив'язок немає, і виправити помилкову колонку не було б чим.
        // Чи потрібне тут погодження другою людиною — питання продукту
        // (відкрите, названо у звіті лінії A), журнал потрібен за будь-якої
        // відповіді. `publishedMethodology` у записі каже, чи діяла правка на
        // живі числа.
        var published = methodology.Versions.Any(v => v.Status == TemplateVersionStatus.Published);

        // A binding that was and stays switched off takes part in nothing, whatever its condition is. A version that is no longer current
        // still gives the numbers of its months.
        var altersNumbers = (published || methodology.Versions.Any(v => v.Status == TemplateVersionStatus.Deprecated))
                            && (binding.IsActive || before?.IsActive == true);

        // ⛔ Before the question about approved sheets, not after the save: an approval that the question does not see must be later than
        // the change, or the approval would hide the mark.
        var changedAt = clock.UtcNow;
        var months = altersNumbers
            ? await ReachedMonthsAsync(methodology, tableDefId, changedAt, ct).ConfigureAwait(false)
            : [];

        // ⛔ The one place of the refusal: nothing is saved yet, the transaction and the lock of the version are held, and an exception from
        // here leaves no record, no mark and no job.
        var question = altersNumbers
            ? new BindingNumbersQuestion(
                tableDefId, columnDefId, methodologyId, binding.OutputCode, SwitchesOn: binding.IsActive && before?.IsActive != true,
                before is { IsActive: true } && binding.IsActive && !BindingPredicate.AreEquivalent(before.MatchJson, binding.MatchJson)
                    ? new ChangedCondition(before.MatchJson, binding.MatchJson)
                    : null)
            : null;
        if (question is not null)
        {
            await RequireNoApprovedNumbersAsync(question, column, ct).ConfigureAwait(false);
        }

        // ⚠ Запис і журнал — у транзакції викликача (`HandleAsync`), тій самій,
        // що тримає блок версії: окрема транзакція тут відпустила б його раніше.
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // AN-160: щойно вимкнули прив'язку - якщо в таблиці не лишилось активних, її поточні проблеми розрахунку
        // прибираються в цій самій транзакції (прохід таку таблицю більше не відвідає). Таблиці з іншою активною
        // прив'язкою набір не зачіпає.
        if (issues is not null && existing is not null && before!.IsActive && !binding.IsActive)
        {
            _ = await issues.DeleteForUnboundTablesAsync(null, null, [tableDefId], ct).ConfigureAwait(false);
        }

        // ✎ R3 F2: row statuses of this methodology on this table — only if it has no other active binding here.
        if (rowStatuses is not null && existing is not null && before!.IsActive && !binding.IsActive)
        {
            _ = await rowStatuses.DeleteUnboundAsync(tableDefId, binding.MethodologyId, ct).ConfigureAwait(false);
        }

        // ⛔ HSE301 C5b (D-215): відв'язка останнього джерела `Formula`-колонки
        // ОПУБЛІКОВАНОЇ версії — 409. Джерела рахуються ПІСЛЯ запису, у цій самій
        // транзакції під блоком версії: так заміна «прив'язати нове → відв'язати
        // старе» (двома PUT, як робить клієнт) проходить, а відмова відкочує запис.
        if (existing is not null && before!.IsActive && !binding.IsActive
            && column.DataType == CellDataType.Formula
            && lockedStatus is TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated
            && templateVersionId is { } versionId)
        {
            await RequireSourceLeftAsync(versionId, column, columnDefId, ct).ConfigureAwait(false);
        }

        var record = new StructureChangeRecord(
                ChangedAt: changedAt,

                // ⚠ Нуль, як і для довідників: прив'язка — властивість
                // методології, а не однієї версії шаблону; таблиця й колонка — у JSON.
                TemplateVersionId: 0,
                EntityType: CalculationBindingChange.BindingEntityType,
                EntityId: binding.Id,
                ChangeClass: ChangeClass.Guarded,
                Operation: existing is null ? "Create" : "Update",
                OldJson: before is null ? null : JsonSerializer.Serialize(new
                {
                    matchJson = before.MatchJson,
                    isActive = before.IsActive,
                }),
                NewJson: JsonSerializer.Serialize(new
                {
                    methodologyId,
                    tableDefId = binding.TableDefId,
                    columnDefId,
                    outputCode = binding.OutputCode,
                    matchJson = binding.MatchJson,
                    isActive = binding.IsActive,
                    publishedMethodology = published,

                    // How far the change reached when it was made.
                    calculatedMonths = months.Count,
                    approvedMonths = months.Count(m => m.Approved),
                }),
                ChangeReason: null,
                ChangedByUserId: userId,
                CorrelationId: currentUser.CorrelationId);
        await audit.WriteStructureChangeAsync(record, ct).ConfigureAwait(false);
        var written = 0;
        if (bindingMonths is not null)
        {
            written = await bindingMonths.MarkAsync([tableDefId], months, ct).ConfigureAwait(false);
            if (question is not null && (question.Conditions is not null || binding.IsActive != (before?.IsActive == true)))
            {
                var submitted = await bindingMonths.NoteSubmittedAsync(question, changedAt, ct).ConfigureAwait(false);
                if (submitted.Count > 0)
                {
                    await audit.WriteStructureChangesAsync(
                            [
                                .. submitted.Select(s => RecalculatedAfterSubmissionEntry.Of(
                                    changedAt, s.TemplateVersionId, s.SheetDefId, s.SheetCode, s.SheetCopyId, s.DocumentId, s.PeriodKey, userId,
                                    source: "binding")),
                            ],
                            ct)
                        .ConfigureAwait(false);
                }
            }
        }

        return new SavedBinding(
            MethodologyAuthoringMap.Binding(binding), months, question, changedAt,
            token => ReachedMonthsAsync(methodology, tableDefId, changedAt, token), written);
    }

    /// <summary>
    /// Months of the table that are calculated or were being calculated since the change, for which the methodology has a version: in an earlier month the
    /// binding gives nothing.
    /// </summary>
    private async Task<IReadOnlyList<CalculatedTableMonth>> ReachedMonthsAsync(
        Methodology methodology, int tableDefId, DateTime since, CancellationToken ct)
        => bindingMonths is null
            ? []
            : [.. (await OverlappingRunMark.ListReachedAsync(bindingMonths, [tableDefId], since, clock.UtcNow, ct).ConfigureAwait(false))
                .Where(m => methodology.VersionOn(m.PeriodEnd) is not null)];

    /// <summary>The change does not alter a number that is already approved.</summary>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>, <c>bindingChangesApproved</c>.</exception>
    private async Task RequireNoApprovedNumbersAsync(
        BindingNumbersQuestion change, BoundColumnRef column, CancellationToken ct)
    {
        if (bindingMonths is null)
        {
            return;
        }

        var approved = await bindingMonths.ListApprovedWithNumbersAsync(change, ct).ConfigureAwait(false);
        if (approved.Count == 0)
        {
            return;
        }

        var sheet = await sheets.FindAsync(approved[0].SheetDefId, ct).ConfigureAwait(false);
        throw ApprovedBindingNumbers.Refusal(
            approved, change.OutputCode, column, sheet?.NameL10n.Get(currentUser.Language) ?? sheet?.Code ?? string.Empty);
    }

    /// <summary>
    /// Після відв'язки в колонки лишилося хоч одне джерело: формула шаблону або
    /// інша АКТИВНА прив'язка будь-якої методології (<c>D-215</c>).
    /// </summary>
    /// <param name="templateVersionId">Опублікована версія колонки (під блоком).</param>
    /// <param name="column">Колонка-приймач.</param>
    /// <param name="columnDefId">Її ідентифікатор.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-4091</c>, <c>lastSourceOfPublishedColumn</c>.</exception>
    /// <remarks>
    /// ⚠ Те саме визначення джерела, що в публікації (<c>PublishChecks.CheckComputedColumns</c>,
    /// <c>ECR-TMPL-4226</c>): формула шаблону на колонці або активна прив'язка
    /// (<c>ListBoundColumnIdsAsync</c>). Питання ставиться базі ПІСЛЯ <c>SaveChanges</c> —
    /// відповідь уже враховує цю відв'язку. Структура версії вантажиться лише тоді, коли
    /// прив'язок не лишилося, тобто на рідкісному шляху відмови.
    /// </remarks>
    private async Task RequireSourceLeftAsync(
        int templateVersionId, BoundColumnRef column, int columnDefId, CancellationToken ct)
    {
        var bound = await bindings.ListBoundColumnIdsAsync(templateVersionId, ct).ConfigureAwait(false);
        if (bound.Contains(columnDefId))
        {
            return;
        }

        var version = await templateVersions.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);
        var hasFormula = version.Sheets
            .SelectMany(s => s.Tables)
            .Any(t => t.Id == column.TableDefId && Recalculation.FormulaOutputs.SourcedColumnsOf(t).Contains(columnDefId));

        if (hasFormula)
        {
            return;
        }

        throw new BusinessRuleException(
            Domain.Errors.ErrorCodes.LastSourceOfPublishedColumn,
            $"Колонка {column.Code} опублікованої версії {version.Version} лишилася б без джерела: "
            + "ні формули шаблону, ні іншої активної прив'язки. Спершу прив'яжіть нове джерело, "
            + "потім вимикайте це.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-4091.lastSourceOfPublishedColumn",
                ["columnCode"] = column.Code,
                ["columnName"] = (column.Header ?? new()).Labelled(column.Code),
                ["templateVersion"] = version.Version,
            });
    }

    /// <summary>Предикат прив'язки — плаский JSON-об'єкт «колонка → значення».</summary>
    /// <param name="outputCode">Вихід — для повідомлення.</param>
    /// <param name="matchJson">Предикат.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>, <c>bindingMatchInvalid</c>.</exception>
    /// <remarks>
    /// ⚠ Порожній рядок лишається справою домену (<c>CalculationBinding.Update</c>,
    /// <c>ECR-CFG-0422</c>) — тут лише той предикат, який домен пропускав.
    /// </remarks>
    private static void RequireValidBindingPredicate(string outputCode, string matchJson)
    {
        if (CalculationBindingRules.IsAcceptedPredicate(matchJson))
        {
            return;
        }

        throw new BusinessRuleException(
            "ECR-CALC-0422",
            $"Предикат прив'язки виходу «{outputCode}» не є пласким JSON-об'єктом «колонка → значення»: "
            + "такий предикат не збігається з жодним рядком, і колонка лишилася б порожньою.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.bindingMatchInvalid",
                ["outputCode"] = outputCode,
            });
    }

    /// <summary>
    /// Вихід або видиму формулу оголошено хоч однією версією методології.
    /// </summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="outputCode">Код виходу або видимої формули.</param>
    /// <param name="column">The column, to compare its unit; <c>null</c> - not compared.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>, <c>bindingUnknownOutput</c>.</exception>
    /// <remarks>
    /// ⛔ HSE301 A3a (D-175, V-6): колонку можна прив'язати й до ВИДИМОЇ формули —
    /// її значення лягає в <c>calc.CalculationResult</c> з <c>Kind = Intermediate</c> і
    /// кодом формули, і сітка читає його тим самим шляхом, що й вихід (<c>M_t</c> у
    /// сітці 301). ⚠ Невидима — ні: її значення не пишеться, і колонка чекала б числа,
    /// якого ніхто не запише.
    /// </remarks>
    private async Task RequireDeclaredOutputAsync(int methodologyId, string outputCode, BoundColumnRef? column, CancellationToken ct)
    {
        var versions = await drafts.GetAllVersionsAsync(methodologyId, ct).ConfigureAwait(false);
        var catalog = units is not null && column?.UnitId is not null
            ? await units.GetAsync(ct).ConfigureAwait(false)
            : UnitCatalogSnapshot.Empty;

        // Refused only when no version gives the result in a unit that can be a number of the column.
        int? otherUnitId = null;

        foreach (var version in versions)
        {
            // ⚠ Правило — `CalculationBindingRules` (спільне з планом імпорту пакета шаблону, D-588); формули читаються
            // лише тоді, коли виходу з таким кодом немає.
            var outputs = await methodologies.GetOutputsAsync(version.Id, ct).ConfigureAwait(false);
            if (CalculationBindingRules.Declares(CalculationBindingRules.DeclaredOutputCodes(outputs, []), outputCode))
            {
                var unitId = outputs.First(o => string.Equals(o.Code, outputCode, StringComparison.OrdinalIgnoreCase)).UnitId;
                if (!OutputColumnUnits.AreOfOtherDimension(unitId, column?.UnitId, catalog))
                {
                    return;
                }

                otherUnitId ??= unitId;
                continue;
            }

            var formulas = await methodologies.GetFormulasAsync(version.Id, ct).ConfigureAwait(false);
            if (CalculationBindingRules.Declares(CalculationBindingRules.DeclaredOutputCodes([], formulas), outputCode))
            {
                var unitId = formulas.First(f => string.Equals(f.Code, outputCode, StringComparison.OrdinalIgnoreCase)).OutputUnitId;
                if (!OutputColumnUnits.AreOfOtherDimension(unitId, column?.UnitId, catalog))
                {
                    return;
                }

                otherUnitId ??= unitId;
            }
        }

        if (otherUnitId is not null)
        {
            throw OutputColumnUnits.Refusal(
                outputCode, otherUnitId, column!.Code, column.UnitId, await TableOfAsync(column, ct).ConfigureAwait(false), catalog);
        }

        throw new BusinessRuleException(
            "ECR-CALC-0422",
            $"Методологія {methodologyId.ToString(CultureInfo.InvariantCulture)} не оголошує виходу «{outputCode}» "
            + "у жодній версії: прив'язка чекала б числа, якого ніхто не порахує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.bindingUnknownOutput",
                ["outputCode"] = outputCode,
            });
    }

    /// <summary>
    /// One number is stored for a row and a result, so two columns of a table with different units cannot both take it. One command more when a pair
    /// is switched on for a column with a unit.
    /// </summary>
    private async Task RequireOneUnitAsync(int methodologyId, int columnDefId, string outputCode, BoundColumnRef column, CancellationToken ct)
    {
        if (units is null || column.UnitId is null || column.DataType != CellDataType.Calculated)
        {
            return;
        }

        var facts = await bindings.ListBindingFactsAsync(methodologyId, ct).ConfigureAwait(false);
        var first = facts.FirstOrDefault(f => f is { IsActive: true, IsColumnDeleted: false, DataType: CellDataType.Calculated }
                                              && f.TableDefId == column.TableDefId
                                              && f.ColumnDefId != columnDefId
                                              && string.Equals(f.OutputCode, outputCode, StringComparison.OrdinalIgnoreCase)
                                              && OutputColumnUnits.AreTwoUnits(f.ColumnUnitId, column.UnitId));
        if (first is not null)
        {
            throw OutputColumnUnits.SecondUnitRefusal(
                outputCode, first.ColumnCode, first.ColumnUnitId, column.Code, column.UnitId,
                await TableOfAsync(column, ct).ConfigureAwait(false), await units.GetAsync(ct).ConfigureAwait(false));
        }
    }

    /// <summary>The table with its template version, for the text of a refusal.</summary>
    private async Task<BoundTable?> TableOfAsync(BoundColumnRef column, CancellationToken ct)
        => (await bindings.ListBoundTablesAsync([column.TableDefId], ct).ConfigureAwait(false) ?? []).FirstOrDefault(t => t.TableDefId == column.TableDefId);

    /// <summary>
    /// ⛔ fx-month-rows-two-numbers: a year table with its months in rows is kept and calculated in the first month of the year. A result of a
    /// methodology belongs to a month and a sheet, not to a row: an approved month could not keep the result of its rows. Publishing a version
    /// refuses the same (<c>PublishChecks.CheckYearLayoutPeriodDependence</c>); a binding can also be added to a published one.
    /// </summary>
    private async Task RequireNoMonthsInRowsAsync(int templateVersionId, BoundColumnRef column, CancellationToken ct)
    {
        if (metadata is null || monthRouter is null)
        {
            return;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        if (snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is not { } table
            || !RowMonths.Has(table)
            || !monthRouter.AppliesToTable(table))
        {
            return;
        }

        throw new BusinessRuleException(
            Domain.Errors.ErrorCodes.TemplateInvalid,
            $"Table {table.Code} holds its months in rows and is kept once for the year: the results of a methodology cannot be protected month by month.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.rowMonthBinding",
                ["tableCode"] = table.Code,
                ["tableName"] = table.NameL10n.Labelled(table.Code),
                ["columnCode"] = column.Code,
                ["columnName"] = (column.Header ?? new()).Labelled(column.Code),
            });
    }

    /// <summary>
    /// E17: a column kept once for the year has no place for the result of a month, and one that is approved would hold back the number of the others.
    /// Publishing refuses the same (<c>PublishChecks.CheckYearLayoutPeriodDependence</c>), so it is asked here only of a version that is published
    /// already: a draft may still change its layout.
    /// </summary>
    private async Task RequireNotOnceForYearAsync(int templateVersionId, int columnDefId, BoundColumnRef column, CancellationToken ct)
    {
        if (metadata is null)
        {
            return;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId);
        if (table is null
            || !snapshot.YearLayout
            || !snapshot.ColumnsById.TryGetValue(columnDefId, out var target)
            || !Templates.PublishChecks.HasOneValueForYear(TemplateLayout.YearWithMonthColumns, table.LayoutKind, target.IsMonthColumn))
        {
            return;
        }

        throw new BusinessRuleException(
            Domain.Errors.ErrorCodes.TemplateInvalid,
            $"Column {column.Code} of table {table.Code} is kept once for the year: the monthly result of a methodology cannot be bound to it.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.yearLayoutNonMonthBinding",
                ["tableCode"] = table.Code,
                ["tableName"] = table.NameL10n.Labelled(table.Code),
                ["count"] = "1",
                ["columns"] = (column.Header ?? new()).Labelled(column.Code),
            });
    }

    /// <summary>
    /// Колонка-приймач мусить бути ОБЧИСЛЮВАНОЮ (<c>ECR-TMPL-4227</c>).
    /// </summary>
    /// <param name="column">Колонка, до якої прив'язується вихід.</param>
    /// <remarks>
    /// ⛔ Колонка ручного вводу (наприклад <c>Decimal</c>) лишає
    /// <c>ColumnDef.IsComputed</c> хибним, тож <c>EditRules.CanEdit</c> пускає
    /// оператора всередину. Далі на одну колонку існують ДВІ правди: число,
    /// яке оператор увів і бачить у гріді (<c>doc.CellValue</c>), і число, яке
    /// порахувала методологія (<c>calc.CalculationResult</c>). Перезапису тут
    /// немає — ці сховища різні (<c>RecalculationJob</c>), — але у звіт іде
    /// друге (<c>ReportDefHandlers</c>, <c>RowSource = "CalculationResults"</c>),
    /// а оператор працює з першим, і розбіжності не показує жоден екран.
    ///
    /// ⚠ Приймається будь-яка обчислювана, не лише <c>Calculated</c>: правило
    /// одне — «ціль обчислення оголошена обчислюваною». Чи має саме
    /// <c>Formula</c>-колонка приймати ще й вихід методології (два автори
    /// одного числа) — окреме питання, і вирішувати його мовчки, у складі
    /// цього фіксу, означало б відхилити конфігурації, яких ніхто не міряв.
    /// </remarks>
    /// <exception cref="BusinessRuleException">Колонка не обчислювана.</exception>
    private static void RequireComputedColumn(BoundColumnRef column)
    {
        if (CalculationBindingRules.IsComputed(column.DataType))
        {
            return;
        }

        // ⚠ `messageKey` — див. той самий аргумент у `FormulaDefHandlers`:
        // мови продукту `en`/`ru`/`kz`, і без ключа подробиця відмови їхала б
        // конфігураторові українською. Українське речення лишається запасним.
        throw new BusinessRuleException(
            Domain.Errors.ErrorCodes.ComputationOnManualColumn,
            $"Колонка {column.Code} має тип {column.DataType}: це колонка ручного вводу. "
            + "Оператор правитиме її руками, а у звіт піде результат методології — і жоден "
            + "екран не покаже, що числа розійшлися. Прив'яжіть вихід до колонки типу "
            + "Calculated (тип незмінний — потрібна нова колонка).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-4227.bindingOnManualColumn",
                ["columnCode"] = column.Code,
                ["columnName"] = (column.Header ?? new()).Labelled(column.Code),
                ["dataType"] = column.DataType.ToString(),
            });
    }
}

/// <summary>Складання DTO конфігуратора методологій — в одному місці.</summary>
/// <remarks>
/// ⚠ Проєкції зібрані тут, бо ті самі сутності віддають і читання, і запис:
/// повторена в обох місцях проєкція розходиться на першому ж доданому полі, і
/// клієнт бачить різні форми того самого об'єкта залежно від того, звідки він
/// прийшов.
/// </remarks>
public static class MethodologyAuthoringMap
{
    /// <summary>Складає DTO правила.</summary>
    /// <param name="rule">Правило версії.</param>
    /// <returns>Правило для конфігуратора.</returns>
    public static MethodologyRuleDto Rule(MethodologyRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        return new MethodologyRuleDto(rule.Id, rule.Code, rule.MatchJson, rule.Priority, rule.IsActive);
    }

    /// <summary>Складає DTO обов'язкової вхідної колонки.</summary>
    /// <param name="requiredInput">Вимога версії.</param>
    /// <param name="hasActiveBinding">
    /// Чи має колонка вимоги хоч одну АКТИВНУ прив'язку цієї методології
    /// (`Q-337`, lane 5 UI-аудиту) — обчислюється викликачем, бо для цього
    /// потрібен окремий запит бінднгів методології, не самої вимоги.
    /// </param>
    /// <returns>Вимога для конфігуратора.</returns>
    public static MethodologyRequiredInputDto RequiredInput(
        MethodologyRequiredInput requiredInput, bool hasActiveBinding)
    {
        ArgumentNullException.ThrowIfNull(requiredInput);

        return new MethodologyRequiredInputDto(
            requiredInput.Id, requiredInput.ColumnDefId, requiredInput.Severity,
            requiredInput.HintL10n?.Values, hasActiveBinding);
    }

    /// <summary>Складає DTO тесту золотого набору.</summary>
    /// <param name="testCase">Тест версії.</param>
    /// <returns>Тест для конфігуратора.</returns>
    public static MethodologyTestCaseDto TestCase(MethodologyTestCaseEntity testCase)
    {
        ArgumentNullException.ThrowIfNull(testCase);

        return new MethodologyTestCaseDto(
            testCase.Id, testCase.Code, testCase.InputJson, testCase.ExpectedJson, testCase.Tolerance);
    }

    /// <summary>Складає DTO прив'язки.</summary>
    /// <param name="binding">Прив'язка методології до колонки.</param>
    /// <returns>Прив'язка для конфігуратора.</returns>
    public static CalculationBindingDto Binding(CalculationBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        return new CalculationBindingDto(
            binding.Id,
            binding.TableDefId,
            binding.ColumnDefId,
            binding.MethodologyId,
            binding.OutputCode,
            binding.MatchJson,
            binding.IsActive);
    }
}

/// <summary>Перевірка JSON тесту золотого набору при записі (P2, walk-reg 2026-10-01).</summary>
/// <remarks>
/// ⛔ Розбору не досить (аудит ent3, P2): <c>"{}"</c> для позиційного record розбирається в не-null
/// об'єкт з <c>Arguments = null</c>, і симуляція падала 500 на <c>input.Arguments.ToDictionary</c>.
/// Тому вхід перевіряється ще й за формою. Період тут не вимагається: шаблон нового тесту в
/// клієнті має <c>periodKey = 0</c>, а період перевіряє публікація (<c>ФВ-9.12</c>).
/// <para>
/// ⚠ Причина відмови — лише шлях і позиція в JSON (<c>$.arguments[0].argumentCode</c>), без тексту
/// винятку System.Text.Json: той називає повні імена типів .NET (аудит ent3, P3).
/// </para>
/// </remarks>
internal static class TestCaseJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Відхиляє вхід тесту, який не розбереться або не має форми для прогону.</summary>
    /// <param name="testCode">Код тесту.</param>
    /// <param name="json">Текст JSON поля <c>inputJson</c>.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>.</exception>
    public static void RequireInput(string testCode, string json)
    {
        const string field = "inputJson";

        var input = Parse<CalculationInput>(testCode, field, json);
        var broken = BrokenPath(input);

        if (broken is not null)
        {
            throw Refusal(testCode, field, broken);
        }
    }

    /// <summary>Відхиляє JSON, який не розбереться як <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">Очікувана форма.</typeparam>
    /// <param name="testCode">Код тесту.</param>
    /// <param name="field">Ім'я поля запиту.</param>
    /// <param name="json">Текст JSON.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>.</exception>
    public static void Require<T>(string testCode, string field, string json)
        where T : class
    {
        _ = Parse<T>(testCode, field, json);
    }

    /// <summary>
    /// Очікування: словник «ключ → число», і кожен ключ читається так, як його читатиме
    /// <c>GoldenSet.Judge</c> (аудит L7-10: інакше <c>tons@abc</c> зберігався, а публікація — 500).
    /// </summary>
    /// <param name="testCode">Код тесту.</param>
    /// <param name="json">Текст <c>expectedJson</c>.</param>
    public static void RequireExpected(string testCode, string json)
    {
        const string field = "expectedJson";

        foreach (var key in Parse<Dictionary<string, decimal>>(testCode, field, json).Keys)
        {
            if (!GoldenSet.TryParseKey(key, out _, out _))
            {
                throw ExpectedKeyRefusal(testCode, key);
            }
        }
    }

    /// <summary>
    /// Відмова для ключа очікування, що не читається (<c>$.&lt;ключ&gt;</c>): одна й та сама при збереженні тесту і
    /// при публікації/симуляції зі старим зіпсованим записом (аудит L7-10: там був InvalidOperationException → 500).
    /// </summary>
    /// <param name="testCode">Код тесту.</param>
    /// <param name="declaration">Ключ очікування як записано в <c>expectedJson</c>.</param>
    /// <returns><c>ECR-CALC-0422</c>, ключ каталогу <c>err.ECR-CALC-0422.testCaseJsonInvalid</c>.</returns>
    public static BusinessRuleException ExpectedKeyRefusal(string testCode, string declaration)
        => Refusal(testCode, "expectedJson", "$." + declaration);

    private static T Parse<T>(string testCode, string field, string json)
        where T : class
    {
        string path;

        try
        {
            if (JsonSerializer.Deserialize<T>(json, Options) is { } value)
            {
                return value;
            }

            path = "$";
        }
        catch (JsonException error)
        {
            path = Position(error);
        }
        catch (NotSupportedException)
        {
            path = "$";
        }

        throw Refusal(testCode, field, path);
    }

    /// <summary>Шлях і позиція без тексту винятку: лише те, що людина знайде у своєму JSON.</summary>
    private static string Position(JsonException error)
    {
        var path = string.IsNullOrEmpty(error.Path) ? "$" : error.Path;

        return error.LineNumber is { } line && error.BytePositionInLine is { } position
            ? string.Create(CultureInfo.InvariantCulture, $"{path} @ {line + 1}:{position + 1}")
            : path;
    }

    /// <summary>Перший шлях, без якого прогін тесту впаде; <c>null</c> — форма придатна.</summary>
    private static string? BrokenPath(CalculationInput input)
    {
        if (input.Arguments is null)
        {
            return "$.arguments";
        }

        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < input.Arguments.Count; i++)
        {
            var at = i.ToString(CultureInfo.InvariantCulture);
            var argument = input.Arguments[i];

            if (argument is null)
            {
                return $"$.arguments[{at}]";
            }

            // Прогін складає аргументи в словник за кодом без урахування регістру: порожній чи
            // повторений код там — виняток, тобто 500 на симуляції замість відмови тут.
            if (string.IsNullOrWhiteSpace(argument.ArgumentCode) || !codes.Add(argument.ArgumentCode))
            {
                return $"$.arguments[{at}].argumentCode";
            }
        }

        return null;
    }

    private static BusinessRuleException Refusal(string testCode, string field, string reason)
        => new(
            "ECR-CALC-0422",
            $"Тест «{testCode}»: поле {field} не є коректним JSON потрібної форми ({reason}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.testCaseJsonInvalid",
                ["testCode"] = testCode,
                ["field"] = field,
                ["reason"] = reason,
            });
}