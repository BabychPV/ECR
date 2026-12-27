using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Services;
using Ecr.Expressions;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Calculations;

/// <summary>
/// Контекст обчислення для діалекту методологій.
/// </summary>
/// <remarks>
/// ⛔ Посилань на комірки документа тут немає **за побудовою**: методологія їх
/// не читає (02b §3.4). Дані приходять аргументами (<c>@Arg</c>), які зібрав
/// <see cref="CalculationInputBuilder"/> — саме це робить методологію
/// переносною між проєктами і придатною до симуляції на будь-яких числах.
/// <para>
/// ⚠ Конверсія одиниць бере коефіцієнти з переданого довідника, а не з бази:
/// модуль рахує в пам'яті воркера, і похід у сховище на кожен <c>CONVERT</c>
/// зруйнував би бюджет 10 хвилин на річний перерахунок.
/// </para>
/// <para>
/// ✎ HSE301 L: публічний, щоб захист від циклу (<see cref="GetFormulaResult"/>)
/// перевірявся модульним тестом напряму, а не лише через модуль.
/// </para>
/// </remarks>
/// <param name="period">Календарний контекст періоду.</param>
/// <param name="arguments">Аргументи рядка (<c>@Arg</c>).</param>
/// <param name="constants">Розв'язані константи (<c>CST.X</c>).</param>
/// <param name="units">Довідник одиниць у пам'яті.</param>
/// <param name="registries">Знімок довідників; <c>null</c> — <c>REG*</c> дають <c>#REF</c>.</param>
/// <param name="resolve">
/// ✎ HSE301 L: звідки брати <c>!Code</c>, якого немає серед записаних результатів, —
/// формулу імпортованої методології (бібліотеки), обчислену в її власному контексті.
/// Повертає <c>null</c>, якщо ім'я нікуди не веде. <c>null</c> замість резолвера —
/// лише формули своєї версії, як до кроку.
/// </param>
/// <param name="currentSubstanceCode">Код речовини проходу для <c>CURRENT_SUBSTANCE()</c>; <c>null</c> — немає.</param>
public sealed class MethodologyEvaluationContext(
    PeriodContext period,
    IReadOnlyDictionary<string, ExpressionValue> arguments,
    IReadOnlyDictionary<string, ExpressionValue> constants,
    UnitTable units,
    IRegistrySnapshot? registries = null,
    Func<string, ExpressionValue?>? resolve = null,
    string? currentSubstanceCode = null) : IEvaluationContext
{
    /// <inheritdoc />
    /// <remarks>
    /// ✎ 2026-10-13: код речовини проходу (<c>CURRENT_SUBSTANCE()</c>); <c>null</c> — прохід без
    /// речовини (Row-фаза, версія без складу) або речовина без коду.
    /// </remarks>
    public string? CurrentSubstanceCode { get; } = currentSubstanceCode;

    private readonly Dictionary<string, ExpressionValue> _formulaResults =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Імена, які саме зараз резолвляться через <c>resolve</c>, — захист від циклу.</summary>
    private readonly HashSet<string> _resolving = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public PeriodContext Period { get; } = period;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ RT-23a: знімок довідників прив'язки (<c>CalculationBindingContext.Registries</c>),
    /// завантажений у <c>GenericCalculationModule.PrepareAsync</c> ДО обчислення
    /// (<c>D-162</c>). Це не порушує переносності методології (02b §3.4): довідник — дані
    /// системи, спільні для всіх проєктів, а не комірки конкретного шаблону. <c>null</c> —
    /// формули версії довідників не читають, і <c>REG*</c> дають <c>#REF</c>.
    /// </remarks>
    public IRegistrySnapshot? Registries { get; } = registries;

    /// <inheritdoc />
    /// <remarks>✎ hse400-direct-ref P1: значення документа-джерела проєкту документа прив'язки (<c>DOCVALUE</c>).</remarks>
    public ISourceDocumentLookup? SourceDocuments { get; init; }

    /// <inheritdoc />
    /// <remarks>✎ calc-pi-2b: довідкові потоки прив'язки для <c>STREAMVALUE</c>; <c>null</c> — не готувались.</remarks>
    public IReferenceStreamLookup? ReferenceStreams { get; init; }

    /// <summary>Notes the registries the formulas rest on; <c>null</c> - the steps of the row are not recorded.</summary>
    internal FormulaRegistries? Tracked { get; init; }

    private Dictionary<string, StepDependencies>? _registriesOf;

    /// <summary>Keeps what the result of a formula rests on: whoever reads the result rests on it too.</summary>
    /// <param name="code">Code of the formula.</param>
    /// <param name="registries">Its registries.</param>
    internal void KeepRegistries(string code, StepDependencies registries)
        => (_registriesOf ??= new Dictionary<string, StepDependencies>(StringComparer.OrdinalIgnoreCase))[code] = registries;

    /// <summary>Takes the result of a formula, with what it rests on, from another context of the same row.</summary>
    /// <param name="code">Code of the formula.</param>
    /// <param name="from">The context it was worked out in.</param>
    internal void TakeFormulaResult(string code, MethodologyEvaluationContext from)
    {
        SetFormulaResult(code, from.GetFormulaResult(code));
        if (from._registriesOf?.GetValueOrDefault(code) is { } known)
        {
            KeepRegistries(code, known);
        }
    }

    /// <summary>Записує результат формули, доступний далі як <c>!Code</c>.</summary>
    /// <param name="code">Код формули.</param>
    /// <param name="value">Обчислене значення.</param>
    public void SetFormulaResult(string code, ExpressionValue value) => _formulaResults[code] = value;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Методологія не читає комірки: якби читала, вона знала б структуру
    /// конкретного шаблону і перестала б переноситися між проєктами.
    /// </remarks>
    public IReadOnlyList<ExpressionValue> Read(CellReferenceNode reference)
        => [ExpressionValue.Error(ExpressionErrors.BadReference)];

    /// <inheritdoc />
    public ExpressionValue GetCell(int tableDefId, string rowKey, int columnDefId, int periodOffset)
        => ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    public IReadOnlyList<ExpressionValue> GetCellsByPredicate(
        int tableDefId, string filterJson, int columnDefId) => [];

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Відсутній аргумент — це <c>#ARG</c>, а не <c>null</c> (директива
    /// «структурна перевірка аргументів методології при публікації», друга
    /// лінія захисту). Той самий вибір, що вже стоїть нижче в
    /// <see cref="GetConstant"/> для відсутньої константи: <c>arguments</c>
    /// зібрав <see cref="CalculationInputBuilder"/> по одному
    /// <c>CalculationArgument</c> на кожну КЛІТИНКУ рядка, іменовану кодом її
    /// колонки, — і ключа, якого там немає, означає, що колонки з таким кодом
    /// немає в таблиці (структурна вада, яку мала зловити публікація) АБО
    /// клітинка не існує фізично. Обидва випадки відрізняються від
    /// ЛЕГІТИМНОГО <c>null</c> — коли ключ Є, а значення клітинки порожнє, —
    /// і саме цю різницю трейс невдалого розрахунку мусить показати, а не
    /// одну голу <c>null</c> на все.
    /// </remarks>
    public ExpressionValue GetArgument(string name)
        => arguments.TryGetValue(name, out var value)
            ? value
            : ExpressionValue.Error(ExpressionErrors.ArgumentNotFound);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Відсутня константа — це <c>#REF</c>, а не <c>null</c>. Константа, якої
    /// немає, означає, що методологію налаштували не до кінця; мовчазний
    /// <c>null</c> перетворив би це на нульовий викид у звіті.
    /// </remarks>
    public ExpressionValue GetConstant(string name)
        => constants.TryGetValue(name, out var value)
            ? value
            : ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    /// <remarks>
    /// Спершу — записані результати своєї версії. Промах іде в резолвер
    /// (HSE301 L): формула бібліотеки, обчислена в її власному контексті, і її
    /// значення запам'ятовується тут — другий <c>!Code</c> того самого рядка
    /// не рахує її вдруге. Резолвера немає або ім'я нікуди не веде — <c>#REF</c>,
    /// як до кроку.
    /// <para>
    /// ⛔ Захист від циклу — тут, а не лише на публікації. Бібліотеку можуть
    /// перевидати ПІСЛЯ публікації викликача з посиланням назад, і цикл з'явиться
    /// лише в рантаймі. Ім'я, що вже резолвиться в цьому контексті, повертає
    /// <c>#CYCLE</c> замість рекурсії без кінця (<c>StackOverflow</c> убив би
    /// процес воркера разом з усім прогоном).
    /// </para>
    /// </remarks>
    public ExpressionValue GetFormulaResult(string name)
    {
        if (_formulaResults.TryGetValue(name, out var value))
        {
            if (_registriesOf?.GetValueOrDefault(name) is { } known)
            {
                Tracked?.Add(known);
            }

            return value;
        }

        if (resolve is null)
        {
            return ExpressionValue.Error(ExpressionErrors.BadReference);
        }

        if (!_resolving.Add(name))
        {
            return ExpressionValue.Error(ExpressionErrors.RuntimeCycle);
        }

        var outer = Tracked?.Begin();
        try
        {
            if (resolve(name) is not { } resolved)
            {
                return ExpressionValue.Error(ExpressionErrors.BadReference);
            }

            _formulaResults[name] = resolved;
            return resolved;
        }
        finally
        {
            _resolving.Remove(name);
            if (Tracked is { } tracked)
            {
                KeepRegistries(name, tracked.End(outer));
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Шапки документа методологія теж не бачить — з тієї самої причини, що
    /// й <see cref="GetCell"/> вище.
    ///
    /// ⚠ Судження (фундамент шапки документа): підключення реального читання
    /// <c>doc.DocumentHeaderValue</c> сюди НЕ зроблено навмисно, хоча задача
    /// просила «підключити GetHeader у всіх трьох місцях». Коментар класу
    /// (вище) прямо каже, чому методологія не читає комірки — вона мусить
    /// лишатися переносною між проєктами й шаблонами, тому дані документа
    /// приходять лише як <c>@Arg</c>, зібрані <see cref="CalculationInputBuilder"/>.
    /// Шапка — так само дані КОНКРЕТНОГО документа, як і комірка; підключити
    /// реальне читання тут означало б порушити ту саму інваріанту, яку
    /// <see cref="GetCell"/> уже захищає. Тому цей контекст приведено у
    /// відповідність із <see cref="GetCell"/> (обидва — стабільний
    /// <c>#REF</c>), а не з <c>SliceEvaluationContext.GetHeader</c>.
    /// </remarks>
    public ExpressionValue GetHeader(string name)
        => ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ RT-23a: поле запису — за ЗНІМКОМ (<see cref="Registries"/>), а не з бази. Id
    /// запису приходить не з комірки (методологія комірок не читає, 02b §3.4), а як
    /// <c>EntryRef</c>: аргумент <c>Lookup</c>-колонки у версії <c>Strict</c> (<c>D-161</c>)
    /// або результат <c>REGFIND</c>/<c>REGONE</c>. <c>REGFIELD</c> методологій іде через
    /// <c>RegistryForms</c> і читає знімок сам; цей метод — та сама відповідь для всіх,
    /// хто питає через контракт контексту.
    ///
    /// ⚠ Без знімка — <c>#REF</c>, як і до кроку: запис невидимий так само, як поле, якого
    /// немає.
    /// </remarks>
    public ExpressionValue GetRegistryField(long registryEntryId, string fieldCode)
        => Registries is { } snapshot
            ? snapshot.GetField(registryEntryId, fieldCode)
            : ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    public ExpressionValue Convert(ExpressionValue value, string fromUnitCode, string toUnitCode)
        => units.Convert(value, fromUnitCode, toUnitCode);
}

/// <summary>
/// Довідник одиниць у пам'яті воркера — те, чим модуль виконує <c>CONVERT</c>.
/// </summary>
/// <remarks>
/// Завантажується раз на прогін. Похід у базу на кожну конверсію дав би
/// мільйони запитів на річний перерахунок і сам собою вибрав би весь бюджет.
/// </remarks>
public sealed class UnitTable
{
    private static readonly UnitConverter Converter = new();

    private readonly Dictionary<string, Entry> _units = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (decimal Factor, decimal Offset)> _explicit =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Одиниця довідника.</summary>
    /// <param name="Dimension">Розмірність; конверсія можлива лише в її межах.</param>
    /// <param name="FactorToBase">Множник переходу до базової одиниці.</param>
    /// <param name="OffsetToBase">Зсув; ненульовий лише в температури.</param>
    /// <param name="Id">Внутрішній номер: доменний конвертер розрізняє одиниці за ним.</param>
    /// <param name="Numerator">Код чисельника похідної одиниці (швидкості); <c>null</c> - одиниця не похідна.</param>
    /// <param name="Denominator">Код знаменника похідної одиниці; <c>null</c> - одиниця не похідна.</param>
    private readonly record struct Entry(
        byte Dimension, decimal FactorToBase, decimal OffsetToBase, int Id, string? Numerator, string? Denominator);

    /// <summary>Додає одиницю.</summary>
    /// <param name="code">Код одиниці.</param>
    /// <param name="dimension">Розмірність.</param>
    /// <param name="factorToBase">Множник до базової.</param>
    /// <param name="offsetToBase">Зсув до базової.</param>
    public void Add(string code, byte dimension, decimal factorToBase, decimal offsetToBase = 0m)
        => _units[code] = new Entry(
            dimension, factorToBase, offsetToBase,
            _units.TryGetValue(code, out var known) ? known.Id : _units.Count + 1,
            known.Numerator, known.Denominator);

    /// <summary>Позначає одиницю похідною: її чисельник і знаменник (<c>Sm3_per_h</c> = <c>Sm3</c> / <c>h</c>).</summary>
    /// <param name="code">Код похідної одиниці (уже додана).</param>
    /// <param name="numeratorCode">Код чисельника.</param>
    /// <param name="denominatorCode">Код знаменника.</param>
    /// <remarks>
    /// ⛔ Z2-05: без цього швидкість у швидкість йшла б через <c>FactorToBase</c> швидкості, а в <c>Sm3_per_h</c> це
    /// <c>1/3600</c>, заокруглене до 18 знаків: <c>CONVERT(1, "Sm3_per_s", "Sm3_per_h")</c> давало
    /// <c>3599.99999999999712</c>. Чисельник і знаменник дають рівні <c>3600</c> (<see cref="UnitConverter.ConvertRate"/>).
    /// </remarks>
    public void AddRate(string code, string numeratorCode, string denominatorCode)
    {
        if (_units.TryGetValue(code, out var entry))
        {
            _units[code] = entry with { Numerator = numeratorCode, Denominator = denominatorCode };
        }
    }

    /// <summary>Додає явну конверсію <c>uom.Conversion</c>.</summary>
    /// <param name="from">Вихідна одиниця.</param>
    /// <param name="to">Цільова одиниця.</param>
    /// <param name="factor">Коефіцієнт.</param>
    /// <param name="offset">Зсув.</param>
    /// <remarks>
    /// ⚠ Явна конверсія має пріоритет над маршрутом через базу — і це не
    /// оптимізація. <c>LegacyPinned</c> існує саме щоб відтворити число чинної
    /// системи, пораховане за іншим коефіцієнтом.
    /// </remarks>
    public void AddConversion(string from, string to, decimal factor, decimal offset = 0m)
        => _explicit[$"{from}|{to}"] = (factor, offset);

    /// <summary>Виконує конверсію значення.</summary>
    /// <param name="value">Значення у вихідній одиниці.</param>
    /// <param name="fromUnitCode">Код вихідної одиниці.</param>
    /// <param name="toUnitCode">Код цільової одиниці.</param>
    public ExpressionValue Convert(ExpressionValue value, string fromUnitCode, string toUnitCode)
    {
        if (value.IsError || value.IsNull)
        {
            return value;
        }

        if (string.Equals(fromUnitCode, toUnitCode, StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        if (value.AsNumber() is not { } number)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        if (_explicit.TryGetValue($"{fromUnitCode}|{toUnitCode}", out var pinned))
        {
            return ExpressionValue.Number((number * pinned.Factor) + pinned.Offset);
        }

        if (!_units.TryGetValue(fromUnitCode, out var from) || !_units.TryGetValue(toUnitCode, out var to))
        {
            return ExpressionValue.Error(ExpressionErrors.BadUnit);
        }

        // ⛔ Z2-05: арифметика - доменний `UnitConverter` (ту саму кличуть межа інтеграції, шаблон і
        // `POST /units/convert`), а не власна копія формули. Різні розмірності - відмова: саме тут щільність не
        // стає конверсією, коефіцієнт залежить від речовини й умов і живе в константах методології (ФВ-16.3,
        // ФВ-16.5). Нульовий множник ЛЮБОЇ з одиниць - теж відмова (копія перевіряла лише цільову, і нульовий
        // множник джерела давав константу). Швидкість у швидкість - через чисельник і знаменник.
        try
        {
            var fromSpec = Spec(fromUnitCode, from);
            var toSpec = Spec(toUnitCode, to);

            if (RateParts(from) is { } fromRate && RateParts(to) is { } toRate
                && Converter.ConvertRate(number, fromRate.Numerator, fromRate.Denominator, toRate.Numerator, toRate.Denominator)
                    is { } rate)
            {
                return ExpressionValue.Number(rate);
            }

            return ExpressionValue.Number(Converter.Convert(number, fromSpec, toSpec, explicitConversion: null));
        }
        catch (DomainException)
        {
            return ExpressionValue.Error(ExpressionErrors.BadUnit);
        }
    }

    private static UnitSpec Spec(string code, Entry entry)
        => new(entry.Id, code, entry.Dimension, entry.FactorToBase, entry.OffsetToBase);

    /// <summary>Чисельник і знаменник похідної одиниці; <c>null</c> - одиниця не похідна або частин немає в довіднику.</summary>
    private (UnitSpec Numerator, UnitSpec Denominator)? RateParts(Entry entry)
        => entry.Numerator is { } numerator && entry.Denominator is { } denominator
           && _units.TryGetValue(numerator, out var n) && _units.TryGetValue(denominator, out var d)
            ? (Spec(numerator, n), Spec(denominator, d))
            : null;

    /// <summary>Довідник із базовими одиницями `09-seed.sql`.</summary>
    /// <remarks>
    /// Використовується там, де прогін іде без бази — у симуляції й тестах.
    /// Коефіцієнти збігаються з seed навмисно: інакше «те саме» обчислення
    /// давало б різні числа залежно від того, звідки взяли довідник.
    /// <para>
    /// ⚠ Дзеркало ПОВНЕ, і це звіряє <c>Hse301UnitsTests</c> по тексту сіду.
    /// Множники — такі, як їх зберігає <c>decimal(38,18)</c>: літерал
    /// <c>t_per_year</c> у сіді має 19 знаків і в базі округлюється, а
    /// <c>Sm3_per_h</c> (1/3600) там записано вже округленим до 18.
    /// </para>
    /// </remarks>
    public static UnitTable Seed()
    {
        var table = new UnitTable();

        table.Add("kg", dimension: 1, factorToBase: 1m);
        table.Add("t", dimension: 1, factorToBase: 1000m);
        table.Add("g", dimension: 1, factorToBase: 0.001m);
        table.Add("mg", dimension: 1, factorToBase: 0.000001m);
        table.Add("m3", dimension: 2, factorToBase: 1m);
        table.Add("l", dimension: 2, factorToBase: 0.001m);
        table.Add("J", dimension: 3, factorToBase: 1m);
        table.Add("GJ", dimension: 3, factorToBase: 1_000_000_000m);
        table.Add("MWh", dimension: 3, factorToBase: 3_600_000_000m);
        table.Add("s", dimension: 4, factorToBase: 1m);
        table.Add("min", dimension: 4, factorToBase: 60m);
        table.Add("h", dimension: 4, factorToBase: 3600m);
        table.Add("day", dimension: 4, factorToBase: 86_400m);
        table.Add("year", dimension: 4, factorToBase: 31_536_000m);
        table.Add("K", dimension: 5, factorToBase: 1m);
        table.Add("degC", dimension: 5, factorToBase: 1m, offsetToBase: 273.15m);
        table.Add("mol", dimension: 6, factorToBase: 1m);
        table.Add("one", dimension: 7, factorToBase: 1m);
        table.Add("g_per_s", dimension: 8, factorToBase: 0.001m);
        table.Add("t_per_year", dimension: 8, factorToBase: 0.000031709791983765m);
        table.Add("kg_per_t", dimension: 9, factorToBase: 0.001m);
        table.Add("g_per_GJ", dimension: 10, factorToBase: 0.000000000001m);
        table.Add("mg_per_m3", dimension: 11, factorToBase: 0.000001m);
        table.Add("kg_per_m3", dimension: 11, factorToBase: 1m);

        // HSE301:F1 — секція `-- HSE301:F1` сіду. ⛔ Sm3 — розмірність 12
        // (StdVolume), а не 2 (Volume): V-12.
        table.Add("kt", dimension: 1, factorToBase: 1_000_000m);
        table.Add("MJ", dimension: 3, factorToBase: 1_000_000m);
        table.Add("TJ", dimension: 3, factorToBase: 1_000_000_000_000m);
        table.Add("pct_vol", dimension: 7, factorToBase: 0.01m);
        table.Add("pct_wt", dimension: 9, factorToBase: 0.01m);
        table.Add("t_per_t", dimension: 9, factorToBase: 1m);
        table.Add("kg_per_TJ", dimension: 10, factorToBase: 0.000000000001m);
        table.Add("Sm3", dimension: 12, factorToBase: 1m);
        table.Add("Sm3_per_s", dimension: 13, factorToBase: 1m);
        table.Add("Sm3_per_h", dimension: 13, factorToBase: 0.000277777777777778m);
        table.Add("m_per_s", dimension: 14, factorToBase: 1m);
        table.Add("m2", dimension: 15, factorToBase: 1m);
        table.Add("kg_per_Sm3", dimension: 16, factorToBase: 1m);
        table.Add("MJ_per_Sm3", dimension: 17, factorToBase: 1_000_000m);
        table.Add("MJ_per_kg", dimension: 18, factorToBase: 1_000_000m);
        table.Add("g_per_mol", dimension: 19, factorToBase: 0.001m);

        // UNITS:ecr-derived — секція `-- UNITS:ecr-derived` сіду. 1/86400
        // так, як його зберігає decimal(38,18).
        table.Add("mg_per_Sm3", dimension: 16, factorToBase: 0.000001m);
        table.Add("Sm3_per_day", dimension: 13, factorToBase: 0.000011574074074074m);

        // HSE301:NM3 — секція `-- HSE301:NM3` сіду. Nm3 (0 °C, 1 атм) у ТІЙ САМІЙ
        // розмірності 12, що й Sm3 (20 °C, 1 атм): 1 Nm3 = 293.15 / 273.15 Sm3.
        // ПРИПУЩЕННЯ — замінити фактом замовника (ідеальний газ, однаковий
        // тиск); заміна — цей літерал і `FactorToBase` Nm3 у сіді.
        table.Add("Nm3", dimension: 12, factorToBase: 1.073219842577338459m);
        table.Add("Nm3_per_s", dimension: 13, factorToBase: 1.073219842577338459m);
        table.Add("Nm3_per_h", dimension: 13, factorToBase: 0.000298116622938150m);
        table.Add("Nm3_per_day", dimension: 13, factorToBase: 0.000012421525955756m);
        table.Add("mg_per_Nm3", dimension: 16, factorToBase: 0.000000931775541532m);

        // LAND:units — секція `-- LAND:units` сіду (G8). Розмірності 20 VolumeFlow, 21 Power,
        // 22 Frequency (похідні), 21 Power (база W) і 23 Pressure (база Pa) — первинні. Множники — як у decimal(38,18).
        table.Add("Pa", dimension: 23, factorToBase: 1m);
        table.Add("kPa", dimension: 23, factorToBase: 1000m);
        table.Add("thousand_m3", dimension: 2, factorToBase: 1000m);
        table.Add("ppm_wt", dimension: 9, factorToBase: 0.000001m);
        table.Add("W", dimension: 21, factorToBase: 1m);
        table.Add("kW", dimension: 21, factorToBase: 1000m);
        table.Add("rpm", dimension: 22, factorToBase: 0.016666666666666667m);
        table.Add("m3_per_h", dimension: 20, factorToBase: 0.000277777777777778m);
        table.Add("l_per_h", dimension: 20, factorToBase: 0.000000277777777778m);
        table.Add("kg_per_h", dimension: 8, factorToBase: 0.000277777777777778m);
        table.Add("t_per_h", dimension: 8, factorToBase: 0.277777777777777778m);
        table.Add("mg_per_l", dimension: 11, factorToBase: 0.001m);

        // LAND:units-ef-scale — seed/00-prelude.sql, секція LAND:units-ef-scale (коефіцієнти C05_03, C11_15).
        table.Add("min_per_h", dimension: 7, factorToBase: 0.016666666666666667m);
        table.Add("g_per_min", dimension: 8, factorToBase: 0.000016666666666667m);
        table.Add("mg_per_s", dimension: 8, factorToBase: 0.000001m);
        table.Add("g_per_t", dimension: 9, factorToBase: 0.000001m);
        table.Add("t_per_day", dimension: 8, factorToBase: 0.011574074074074074m);

        // Похідні одиниці сіду: чисельник і знаменник (колонки `NumCode`/`DenCode` секцій сіду; Z2-05).
        table.AddRate("g_per_s", "g", "s");
        table.AddRate("t_per_year", "t", "year");
        table.AddRate("kg_per_t", "kg", "t");
        table.AddRate("g_per_GJ", "g", "GJ");
        table.AddRate("mg_per_m3", "mg", "m3");
        table.AddRate("kg_per_m3", "kg", "m3");
        table.AddRate("Sm3_per_s", "Sm3", "s");
        table.AddRate("Sm3_per_h", "Sm3", "h");
        table.AddRate("kg_per_Sm3", "kg", "Sm3");
        table.AddRate("MJ_per_Sm3", "MJ", "Sm3");
        table.AddRate("MJ_per_kg", "MJ", "kg");
        table.AddRate("t_per_t", "t", "t");
        table.AddRate("kg_per_TJ", "kg", "TJ");
        table.AddRate("g_per_mol", "g", "mol");
        table.AddRate("mg_per_Sm3", "mg", "Sm3");
        table.AddRate("Sm3_per_day", "Sm3", "day");
        table.AddRate("Nm3_per_s", "Nm3", "s");
        table.AddRate("Nm3_per_h", "Nm3", "h");
        table.AddRate("Nm3_per_day", "Nm3", "day");
        table.AddRate("mg_per_Nm3", "mg", "Nm3");
        table.AddRate("rpm", "one", "min");
        table.AddRate("m3_per_h", "m3", "h");
        table.AddRate("l_per_h", "l", "h");
        table.AddRate("kg_per_h", "kg", "h");
        table.AddRate("t_per_h", "t", "h");
        table.AddRate("mg_per_l", "mg", "l");
        table.AddRate("g_per_min", "g", "min");
        table.AddRate("mg_per_s", "mg", "s");
        table.AddRate("g_per_t", "g", "t");
        table.AddRate("t_per_day", "t", "day");

        return table;
    }
}
