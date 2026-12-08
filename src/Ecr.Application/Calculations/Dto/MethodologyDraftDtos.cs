// src/Ecr.Application/Calculations/Dto/MethodologyDraftDtos.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;

namespace Ecr.Application.Calculations.Dto;

/// <summary>
/// Версія методології в **конфігураторі** — на відміну від
/// <see cref="MethodologyVersionDto"/>, тут є і чернетки.
/// </summary>
/// <remarks>
/// ⛔ Окремий тип, а не додаткове поле в наявному. У
/// <see cref="MethodologyVersionDto"/> <c>EffectiveFrom</c> обов'язковий, бо
/// той перелік описує ЧИННІ версії й обчислює межу вікна з початку наступної.
/// Чернетка вікна не має взагалі — зробити поле нульовним означало б, що
/// перелік для розрахунку теж почав би допускати версію без дати, тобто
/// версію, для якої <c>VersionOn</c> не має відповіді (ФВ-13.3).
/// </remarks>
/// <param name="Id">Ідентифікатор версії.</param>
/// <param name="VersionNumber">Номер версії.</param>
/// <param name="Status">Чернетка, опублікована чи виведена з обігу.</param>
/// <param name="Level">Рівень драбини виразності.</param>
/// <param name="EffectiveFrom">Початок вікна дії; <c>null</c> — чернетка.</param>
/// <param name="NumericMode">Арифметика; переноситься в клон незмінною.</param>
/// <param name="CalendarMode">Джерело тривалості періоду.</param>
/// <param name="TraceLevel">Обсяг журналу.</param>
/// <param name="IsEditable">
/// Чи можна правити вміст. Відповідь дає СЕРВЕР, а не форма: клієнт, який
/// вирішує це сам за <c>status</c>, розійдеться з доменом на першому ж новому
/// стані версії.
/// </param>
/// <param name="CreatedByUserId">Автор; публікувати власну правку він не зможе (D-40).</param>
/// <param name="Engine">Рушій версії: формули чи скрипт (MS); для версій до MS — <c>Formulas</c>.</param>
public sealed record MethodologyDraftVersionDto(
    int Id,
    string VersionNumber,
    TemplateVersionStatus Status,
    CalculationLevel Level,
    DateOnly? EffectiveFrom,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    TraceLevel TraceLevel,
    bool IsEditable,
    int CreatedByUserId,
    MethodologyEngine Engine = MethodologyEngine.Formulas);

/// <summary>Формула версії методології, як її бачить конфігуратор.</summary>
/// <remarks>
/// ⚠ <paramref name="EvaluationOrder"/> віддається, але не приймається:
/// порядок топологічний і рахується при публікації (ФВ-9.4). Показувати його
/// варто — він пояснює, чому формула бачить результат сусідньої; приймати
/// його від клієнта означало б дозволити людині зсунути обчислення так, що
/// помилка стане числом у звіті, а не помилкою публікації.
/// </remarks>
/// <param name="Id">Ідентифікатор формули.</param>
/// <param name="Code">Код — те, на що посилається <c>!Name</c>.</param>
/// <param name="Expression">Вираз діалекту методологій.</param>
/// <param name="ResultType">Число чи текст.</param>
/// <param name="OutputUnitId">Одиниця результату; <c>null</c> — безрозмірна або текст.</param>
/// <param name="EvaluationOrder">Позиція в топологічному порядку; нуль до публікації.</param>
/// <param name="ArgumentsCsv">
/// ✎ 2026-11-02 (похідні аргументи): ПОХІДНИЙ від <paramref name="Expression"/> <c>;</c>-список
/// (<c>@A?;CST.K;!F</c>), лише для читання. Той самий текст, що лежить у <c>calc.MethodologyFormula.ArgumentsCsv</c>;
/// рантайм бере з нього маркери <c>?</c> (об'єднання по версії).
/// </param>
/// <param name="Scope">
/// Область формули (L2-1): <c>Substance</c> — на кожну речовину (типове), <c>Row</c> — раз на рядок,
/// до циклу речовин; саме Row-формули бачить правило категорії (<c>!Name</c>).
/// </param>
/// <param name="Arguments">
/// Похідний список структуровано (лише читання): вид, ім'я, маркер «необов'язковий» — у порядку першої появи у виразі.
/// </param>
public sealed record MethodologyFormulaDto(
    int Id,
    string Code,
    string Expression,
    FormulaResultType ResultType,
    int? OutputUnitId,
    int EvaluationOrder,
    string? ArgumentsCsv,
    MethodologyFormulaScope Scope,
    IReadOnlyList<MethodologyFormulaArgumentDto> Arguments)
{
    /// <summary>DTO формули з похідним списком аргументів.</summary>
    /// <param name="formula">Формула версії.</param>
    /// <returns>DTO.</returns>
    /// <remarks>
    /// ⚠ Структурований список виводиться з ВИРАЗУ, а не з колонки: навіть рядок, який міграція ще не
    /// вирівняла, показує методологу те, що справді написано.
    /// </remarks>
    public static MethodologyFormulaDto Of(MethodologyFormula formula)
    {
        ArgumentNullException.ThrowIfNull(formula);

        return new MethodologyFormulaDto(
            formula.Id,
            formula.Code,
            formula.Expression,
            formula.ResultType,
            formula.OutputUnitId,
            formula.EvaluationOrder,
            formula.ArgumentsCsv,
            formula.Scope,
            [.. ArgumentDeclarationChecker.Derive(formula.Expression)
                .Select(a => new MethodologyFormulaArgumentDto(a.Kind, a.Name, a.IsOptional, a.Text))]);
    }
}

/// <summary>Елемент похідного списку аргументів формули (лише читання).</summary>
/// <param name="Kind"><c>Argument</c> (<c>@A</c>), <c>Constant</c> (<c>CST.K</c>) чи <c>Formula</c> (<c>!F</c>).</param>
/// <param name="Name">Ім'я як у виразі, без префікса й маркера.</param>
/// <param name="IsOptional">Маркер <c>?</c> у виразі (<c>@A?</c>) — аргумент без комірки дає <c>null</c>.</param>
/// <param name="Text">Запис, як у <c>argumentsCsv</c>: <c>@A?</c>, <c>CST.K</c>, <c>!F</c>.</param>
public sealed record MethodologyFormulaArgumentDto(
    DeclaredArgumentKind Kind,
    string Name,
    bool IsOptional,
    string Text);

/// <summary>
/// Методологія-контейнер, як її бачить конфігуратор — <b>без</b> версій.
/// </summary>
/// <remarks>
/// ⛔ Окремий тип, а не <see cref="MethodologyDto"/>. Той віддає перелік для
/// РОЗРАХУНКУ і за побудовою містить лише методології, що мають бодай одну
/// опубліковану версію: щойно створена методологія в ньому не з'являється
/// взагалі. Повернути її тим типом означало б віддати клієнтові запис, якого
/// той самий клієнт не побачить у переліку через секунду.
/// </remarks>
/// <param name="Id">Ідентифікатор методології.</param>
/// <param name="Code">Код — те, чим на неї посилаються імпорти й прив'язки.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="Kind">Природа: обирається правилом, зашита в модуль або бібліотека.</param>
/// <param name="Group">Група в переліку; <c>null</c> — поза групами.</param>
/// <param name="IsActive">Чи бере методологія участь у розрахунку.</param>
public sealed record MethodologySummaryDto(
    int Id,
    string Code,
    IReadOnlyDictionary<string, string> NameL10n,
    MethodologyKind Kind,
    string? Group,
    bool IsActive);

/// <summary>Константа версії методології (ФВ-16.1, ФВ-16.5).</summary>
/// <remarks>
/// ⚠ Число і текст віддаються ОБИДВА, і обидва нульовні: константа не завжди
/// число (поправка 2-біс директиви ПК-1 №05), а числова константа з
/// нерозібраним рядком джерела має <c>value = null</c> при
/// <c>kind = Numeric</c> — саме це й показує <paramref name="IsResolved"/>.
/// </remarks>
/// <param name="Id">Ідентифікатор константи.</param>
/// <param name="Code">Код — те, що стоїть після <c>CST.</c>.</param>
/// <param name="Kind">Число, текст або мітка категорії.</param>
/// <param name="Value">Число; <c>null</c> — нечислова або нерозібрана.</param>
/// <param name="TextValue">Текст або сирий рядок джерела.</param>
/// <param name="UnitId">Одиниця; <c>null</c> — нечислова.</param>
/// <param name="ValidFrom">Перший чинний день; <c>null</c> — від початку.</param>
/// <param name="ValidTo">Перший НЕчинний день (виключно); <c>null</c> — без межі.</param>
/// <param name="Category">Категорія звуження; <c>null</c> — спільна.</param>
/// <param name="Source">Звідки взято значення.</param>
/// <param name="IsResolved">Чи придатна константа до підстановки у вираз.</param>
/// <param name="SubstanceEntryId">
/// Речовина звуження (запис довідника); <c>null</c> — спільна. Код речовини — з <c>GET …/substances</c> версії.
/// </param>
public sealed record MethodologyConstantDto(
    int Id,
    string Code,
    ConstantKind Kind,
    decimal? Value,
    string? TextValue,
    int? UnitId,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    string? Category,
    string? Source,
    bool IsResolved,
    long? SubstanceEntryId = null);

/// <summary>Категорія констант версії (план CONST-CATEGORY).</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код — значення <c>category</c> константи і ключ, який повертає правило категорії.</param>
/// <param name="Description">Опис; <c>null</c> — немає.</param>
/// <param name="Ordinal">Порядок у переліку.</param>
/// <param name="IsRetired">Виведена з ужитку: нова константа її не вибирає.</param>
/// <param name="ConstantCount">Скільки рядків констант версії стоїть під цією категорією.</param>
public sealed record MethodologyCategoryDto(
    int Id,
    string Code,
    string? Description,
    int Ordinal,
    bool IsRetired,
    int ConstantCount);

/// <summary>Правило відбору рядків документа (ФВ-13.3, ФВ-13.4).</summary>
/// <param name="Id">Ідентифікатор правила.</param>
/// <param name="Code">Код, унікальний у межах версії.</param>
/// <param name="MatchJson">Структурований предикат; <c>{}</c> — уся таблиця.</param>
/// <param name="Priority">Менше значення — вищий пріоритет; перший збіг виграє.</param>
/// <param name="IsActive">Вимкнене правило не бере участі в зіставленні.</param>
public sealed record MethodologyRuleDto(
    int Id,
    string Code,
    string MatchJson,
    int Priority,
    bool IsActive);

/// <summary>
/// Правило категорії константи версії (L-2, <c>calc.CategoryRule</c>): вираз «рядок → ключ категорії».
/// </summary>
/// <param name="Expression">
/// Вираз діалекту Methodology (<c>!ECW_Location</c>, <c>if(@Land_TypeFuel = …, 'Diesel', …)</c>);
/// <c>null</c> — у версії правила немає, і константи резолвляться без категорії.
/// </param>
/// <param name="UpdatedAt">Коли правило востаннє змінювали (UTC); <c>null</c> — правила немає.</param>
public sealed record MethodologyCategoryRuleDto(string? Expression, DateTime? UpdatedAt);

/// <summary>Речовина, яку рахує версія методології (<c>calc.MethodologySubstance</c>).</summary>
/// <param name="SubstanceEntryId">Запис довідника речовин.</param>
/// <param name="Code">
/// Код запису довідника (<c>RegistryEntry.Code</c>, для повітряних речовин — 301, 304, …): те, що
/// форма B підставляє у ключ константи <c>{ключ}_{код}</c>.
/// </param>
/// <param name="RegistryDefId">Довідник, до якого належить запис.</param>
/// <param name="Ordinal">Порядок у переліку речовин версії.</param>
/// <param name="IsDeleted">Запис довідника видалено логічно (речовина лишилась у складі старої версії).</param>
public sealed record MethodologySubstanceDto(
    long SubstanceEntryId, string Code, int RegistryDefId, int Ordinal, bool IsDeleted);

/// <summary>Склад речовин версії методології.</summary>
/// <param name="Items">Речовини в порядку <c>ordinal</c>; порожньо — версія без речовин.</param>
public sealed record MethodologySubstancesDto(IReadOnlyList<MethodologySubstanceDto> Items);

/// <summary>
/// Обов'язкова вхідна колонка методології — gate перед збереженням клітинки
/// (директива «обов'язкові вхідні колонки методології»).
/// </summary>
/// <param name="Id">Ідентифікатор вимоги.</param>
/// <param name="ColumnDefId">Колонка документа, обов'язкова як вхід.</param>
/// <param name="Severity">Блокує чи лише попереджає збереження.</param>
/// <param name="HintL10n">
/// Текст поверх типового шаблону; <c>null</c> — типового шаблону достатньо.
/// </param>
/// <param name="HasActiveBinding">
/// ⛔ UI-аудит, lane 5 (`Q-337`): без цього поля панель показувала
/// `Column: X, Severity: Block` для колонки, чию прив'язку (`CalculationBinding`)
/// давно деактивували — вимога й далі блокувала збереження даних для
/// колонки, яку методологія вже не пише, БЕЗ жодного натяку чому. `false`
/// НЕ помилка сама по собі: вимогу можна додати ДО прив'язки — лише
/// попередження в UI, не заборона.
/// </param>
/// <param name="ColumnCode">Код колонки — підпис замість голого <c>ColumnDefId</c> (F-21); лише в переліку.</param>
/// <param name="NameL10n">✎ ms-script-inputs-names: назва колонки (заголовок); лише в переліку, <c>null</c> — колонки немає.</param>
public sealed record MethodologyRequiredInputDto(
    int Id,
    int ColumnDefId,
    RequiredInputSeverity Severity,
    IReadOnlyDictionary<string, string>? HintL10n,
    bool HasActiveBinding,
    string? ColumnCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? NameL10n = null);

/// <summary>Оголошений вихід версії — те, що методологія повертає (ФВ-16.6).</summary>
/// <param name="Id">Ідентифікатор виходу.</param>
/// <param name="Code">Код виходу — адреса, на яку посилається прив'язка.</param>
/// <param name="UnitId">Одиниця результату; обов'язкова.</param>
/// <param name="Ordinal">Порядок у переліку.</param>
public sealed record MethodologyOutputDto(int Id, string Code, int UnitId, int Ordinal);

/// <summary>Тест золотого набору версії (ФВ-13.7, ФВ-9.12).</summary>
/// <remarks>
/// ⛔ Порожній набір — не зелений, і публікація без тестів відхиляється
/// (<c>GoldenSet.IsGreen</c>). Тому екран версії показує тести поруч із
/// формулами, а не в окремому кутку: без них кнопка публікації не спрацює
/// жодного разу.
/// </remarks>
/// <param name="Id">Ідентифікатор тесту.</param>
/// <param name="Code">Код тесту — те, що потрапляє в повідомлення про провал.</param>
/// <param name="InputJson">Вхід прогону у формі <c>CalculationInput</c>.</param>
/// <param name="ExpectedJson">Очікувані виходи: код виходу → число.</param>
/// <param name="Tolerance">Допуск порівняння; нуль — точна рівність.</param>
public sealed record MethodologyTestCaseDto(
    int Id,
    string Code,
    string InputJson,
    string ExpectedJson,
    decimal Tolerance);

/// <summary>
/// Прив'язка виходу методології до колонки документа (<c>D-69</c>).
/// </summary>
/// <remarks>
/// ⚠ <paramref name="TableDefId"/> віддається, але не приймається: він
/// виводиться з колонки. Пара, у якій вони розійшлися, не має симптому —
/// прив'язка просто не спрацьовує.
/// </remarks>
/// <param name="Id">Ідентифікатор прив'язки.</param>
/// <param name="TableDefId">Таблиця колонки-приймача.</param>
/// <param name="ColumnDefId">Колонка-приймач.</param>
/// <param name="MethodologyId">Методологія-джерело.</param>
/// <param name="OutputCode">Який вихід методології лягає в колонку.</param>
/// <param name="MatchJson">Як звузити рядки таблиці; <c>{}</c> — усі.</param>
/// <param name="IsActive">Вимкнена прив'язка не бере участі в прогоні.</param>
/// <param name="TableCode">
/// Код таблиці. Заповнює лише перелік прив'язок (<c>GET …/bindings</c>);
/// в інших відповідях — <c>null</c>.
/// </param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу; як і код — лише в переліку.</param>
/// <param name="ColumnCode">Код колонки-приймача (F-21); як і код таблиці — лише в переліку.</param>
public sealed record CalculationBindingDto(
    int Id,
    int TableDefId,
    int ColumnDefId,
    int MethodologyId,
    string OutputCode,
    string MatchJson,
    bool IsActive,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    string? ColumnCode = null);

/// <summary>
/// Число, яке дав актуальний прогін розрахунку на документі.
/// </summary>
/// <remarks>
/// ⛔ Результат методології **не** лежить у <c>doc.CellValue</c> (<c>D-69</c>):
/// у документ він приходить посиланням через <c>cfg.CalculationBinding</c>.
/// Тому це окреме читання, а не поле зрізу таблиці.
/// </remarks>
/// <param name="MethodologyVersionId">Версія, що дала число.</param>
/// <param name="SourceRowKey">Рядок документа; <c>null</c> — рівень таблиці.</param>
/// <param name="OutputCode">Код виходу методології.</param>
/// <param name="Value">Значення.</param>
/// <param name="UnitId">Одиниця результату.</param>
/// <param name="SubstanceEntryId">Речовина; <c>null</c> — вихід без речовини.</param>
/// <param name="MethodologyCode">Код методології — підпис числа (F-21).</param>
/// <param name="MethodologyVersion">Номер версії методології («1.2.0»), а не її ідентифікатор (F-21).</param>
/// <param name="IsStale">
/// Входи документа змінилися після прогону, що дав це число (F-05): число
/// вже не відповідає даним, потрібен перерахунок.
/// </param>
/// <param name="CalculatedAt">Коли завершився прогін (UTC).</param>
/// <param name="InputsChangedAt">Остання зміна входів після прогону (UTC); <c>null</c> — не змінювались.</param>
/// <param name="ChangedRegistries">Коди довідників, змінених після прогону й прочитаних методологією (RT-25); порожньо — не змінювались.</param>
/// <param name="TableInstanceId">
/// Екземпляр таблиці документа, що дав число (D-401); <c>null</c> — результат, записаний до D-401. RowKey унікальний
/// лише в межах екземпляра, тож пара (<c>TableInstanceId</c>, <c>SourceRowKey</c>) однозначно адресує рядок.
/// </param>
public sealed record CalculationResultDto(
    int MethodologyVersionId,
    string? SourceRowKey,
    string OutputCode,
    decimal Value,
    int UnitId,
    long? SubstanceEntryId,
    string? MethodologyCode = null,
    string? MethodologyVersion = null,
    bool IsStale = false,
    DateTime? CalculatedAt = null,
    DateTime? InputsChangedAt = null,
    IReadOnlyList<string>? ChangedRegistries = null,
    long? TableInstanceId = null);
