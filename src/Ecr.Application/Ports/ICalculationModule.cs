// src/Ecr.Application/Ports/ICalculationModule.cs

using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Модуль розрахунку емісій. <b>Окрема точка розширення від</b>
/// <see cref="IFormulaEngine"/>: не всі обчислення є формулами (ФВ-9.2).
/// </summary>
public interface ICalculationModule
{
    /// <summary>Код модуля, унікальний у системі.</summary>
    public string Code { get; }

    /// <summary>Рівень драбини виразності, який реалізує модуль.</summary>
    public CalculationLevel Level { get; }

    /// <summary>Чи здатний модуль обробити цю методологію.</summary>
    public bool CanHandle(MethodologyDescriptor methodology);

    /// <summary>
    /// Читає все, що НЕ залежить від рядка: склад версії методології і
    /// календарний контекст періоду (`CAL-06`).
    /// </summary>
    /// <remarks>
    /// ⛔ Окремий крок, а не ліниве поле всередині модуля. Склад версії
    /// (формули, речовини, виходи, константи) і межі періоду однакові для всієї
    /// прив'язки «методологія × період», а <see cref="ExecuteAsync(
    /// CalculationBindingContext, CalculationInput, CancellationToken)"/>
    /// викликають на КОЖЕН рядок таблиці. Доти три читання сховища й один
    /// похід по межі періоду робилися 4 × N разів на прив'язку: на 300 рядках
    /// це 1200 запитів по відповідь, яка не змінюється.
    ///
    /// ⚠ Кеш усередині модуля цього не замінив би: модуль резолвиться зі
    /// scope гілки пакета (<c>Q-249</c>), тобто живе рівно стільки, скільки
    /// гілка, і мусив би сам розрізняти, для якої прив'язки його кеш чинний.
    /// Явний контекст робить цю межу видимою — і перевірюваною.
    /// </remarks>
    /// <param name="methodology">Версія методології, яку виконують.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період — він задає календарний контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Контекст прив'язки, придатний для всіх її рядків.</returns>
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology, long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Те саме, що <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, CancellationToken)"/>,
    /// але знімок довідників береться з кешу ПРОГОНУ (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
    /// </summary>
    /// <remarks>
    /// ⚠ Кеш — окремий параметр, а не поле модуля: модуль живе рівно стільки, скільки
    /// гілка пакета (<c>Q-249</c>), а знімок спільний для ВСІХ прив'язок прогону. Той самий
    /// аргумент, що вже стоїть вище про склад версії.
    ///
    /// ⚠ Типова реалізація відкидає кеш: модуль, що довідників не читає, нічого не
    /// перевизначає, і поведінка лишається тією, що була до кроку.
    /// </remarks>
    /// <param name="methodology">Версія методології, яку виконують.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="registries">Кеш знімків прогону; <c>null</c> — модуль вантажить сам.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        CancellationToken ct)
        => PrepareAsync(methodology, documentId, periodKey, ct);

    /// <summary>
    /// Виконує розрахунок одного рядка в уже готовому контексті прив'язки.
    /// Не пише в БД — повертає результат.
    /// </summary>
    /// <param name="binding">
    /// Контекст із <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, CancellationToken)"/>.
    /// </param>
    /// <param name="input">Рядок документа з аргументами.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<CalculationOutput> ExecuteAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct);

    /// <summary>
    /// Виконує розрахунок одного рядка, готуючи контекст тут-таки.
    /// </summary>
    /// <remarks>
    /// ⚠ Форма для ОДИНОЧНОГО виклику — публікація золотого набору,
    /// симуляція в конфігураторі — де рядок один і ділити контекст нема з
    /// ким. У прогоні (<c>CalculationOrchestrator</c>) її використання було б
    /// поверненням до 4 × N читань, від яких `CAL-06` і позбувся.
    /// </remarks>
    /// <param name="input">Рядок документа з аргументами.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct);
}

/// <summary>
/// Усе, що модуль читає РАЗ НА ПРИВ'ЯЗКУ «методологія × період» (`CAL-06`).
/// </summary>
/// <remarks>
/// ⛔ Контекст несе власні <see cref="Methodology"/>, <see cref="DocumentId"/>
/// і <see cref="PeriodKey"/> не для зручності, а щоб виконання могло
/// ПЕРЕВІРИТИ, що рядок і контекст — з однієї прив'язки. Підставити чужий
/// контекст означало б порахувати рядок формулами іншої версії або поділити
/// на дні іншого періоду: число лишилося б правдоподібним, а помилки не було
/// б ніде.
/// </remarks>
/// <param name="Methodology">Версія методології, склад якої прочитано.</param>
/// <param name="DocumentId">Документ прив'язки.</param>
/// <param name="PeriodKey">Період прив'язки.</param>
/// <param name="Formulas">
/// Формули версії <b>вже в порядку обчислення</b> (<c>EvaluationOrder</c> з
/// <c>Publish</c>, ФВ-9.4) — сортувати їх повторно на рядку заборонено.
/// </param>
/// <param name="Substances">Речовини версії; порожньо — один прогін без речовини.</param>
/// <param name="Outputs">Оголошені виходи версії.</param>
/// <param name="Period">Календарний контекст періоду за режимом версії (ФВ-16.11).</param>
/// <param name="OutputScales">
/// Код виходу → масштаб колонки-приймача (<c>cfg.ColumnDef.Scale</c>):
/// скільки знаків несе саме цей вихід. Виходу немає в словнику або значення
/// <c>null</c> — колонка масштабу не оголошує, і береться
/// <c>NumericPolicy.DefaultOutputScale</c>.
/// </param>
/// <param name="Constants">
/// Код константи → УСІ її кандидати у версії (темпоральні, за речовиною, за
/// категорією), прочитані одним запитом (аудит P1). Вибір серед них — у
/// <c>ConstantResolver.Resolve</c>, у пам'яті, на кожну речовину. Коду немає
/// в словнику — константи немає, формула читає <c>#REF</c>.
/// </param>
/// <param name="Registries">
/// Знімок довідників, які читають формули версії (RT-23a, <c>D-162</c>); <c>null</c> —
/// формули довідників не читають, і функції <c>REG*</c> дали б <c>#REF</c>.
/// ⛔ Завантажується тут, у підготовці, а не на рядку: під час обчислення звернень до
/// БД немає жодного.
/// </param>
/// <param name="Libraries">
/// ✎ HSE301 L: формули імпортованих методологій, на які транзитивно посилається версія,
/// з версіями бібліотек, чинними на бізнес-дату прив'язки; <c>null</c> — версія за межу
/// своїх формул не посилається.
/// </param>
/// <param name="CategoryRule">
/// ✎ L-2 (<c>calc.CategoryRule</c>): вираз, що з рядка дає ключ категорії констант; <c>null</c> —
/// правила немає, і константи резолвляться без категорії, як до L-2. Читається раз на прив'язку.
/// </param>
/// <param name="SubstanceCodes">
/// ✎ LP-07 (форма B): <c>SubstanceEntryId</c> → код запису довідника речовини; категорія константи
/// <c>{ключ}_{код}</c> має пріоритет над <c>{ключ}</c>. <c>null</c> — кодів немає, і поведінка та сама, що до форми B.
/// </param>
/// <param name="Script">
/// MS (план §4.1): скомпільований скрипт версії з <c>Engine = Script</c>; <c>null</c> — версія формульна.
/// </param>
/// <param name="SubstanceIds">MS: код речовини → Id запису довідника (для <c>foreach substance</c>); <c>null</c> — немає.</param>
/// <param name="ScriptRuntime">
/// MS: непрозорий для застосунку вантаж рушія скрипта (бібліотеки, Id записів <c>entry()</c>, таблиці-псевдоніми,
/// карти місячних колонок); його тип живе в <c>Ecr.Calculations</c>, шар застосунку його не розбирає.
/// </param>
/// <param name="StepDependencies">
/// MS Етап 7: для кожного кроку скрипта (<c>var</c>/<c>output</c> верхнього рівня) — кроки, які його вираз читає
/// (<c>CompiledScript.StepDependencies</c>); модуль місячних колонок бере з нього залежності замість розбору тексту
/// формул. <c>null</c> — формульна версія (залежності з тексту).
/// </param>
/// <param name="KnownCategories">
/// ✎ F13 RC #806 (doc 95): категорії констант версії й її бібліотек (без <c>Common</c>, без пробілів) — ключ правила
/// категорії, якого серед них немає (ні точно, ні префіксом <c>{ключ}_</c>), відхиляє рядок, а не дає мовчки
/// порожній результат. <c>null</c> — правила немає або категорій лише <c>Common</c>: перевірки немає.
/// </param>
/// <param name="SourceDocuments">
/// ✎ hse400-direct-ref P1: значення документа-джерела ПРОЄКТУ документа прив'язки для <c>DOCVALUE</c>; <c>null</c> —
/// версія <c>DOCVALUE</c> не кличе або прогін без документа (тест-кейс): «немає проєкту» (AC-10).
/// </param>
public sealed record CalculationBindingContext(
    MethodologyDescriptor Methodology,
    long DocumentId,
    PeriodKey PeriodKey,
    IReadOnlyList<MethodologyFormula> Formulas,
    IReadOnlyList<MethodologySubstance> Substances,
    IReadOnlyList<MethodologyOutput> Outputs,
    Ecr.Expressions.PeriodContext Period,
    IReadOnlyDictionary<string, byte?> OutputScales,
    IReadOnlyDictionary<string, IReadOnlyList<MethodologyConstant>> Constants,
    Ecr.Expressions.Evaluation.IRegistrySnapshot? Registries = null,
    CalculationLibraries? Libraries = null,
    string? CategoryRule = null,
    IReadOnlyDictionary<long, string>? SubstanceCodes = null,
    IReadOnlySet<string>? KnownCategories = null,
    Ecr.Scripting.CompiledScript? Script = null,
    IReadOnlyDictionary<string, long>? SubstanceIds = null,
    object? ScriptRuntime = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? StepDependencies = null,
    Ecr.Expressions.Evaluation.ISourceDocumentLookup? SourceDocuments = null)
{
    /// <summary>
    /// ✎ calc-pi-2b: довідкові потоки розрахунку для <c>STREAMVALUE</c> — рядки потоків, які версія читає літералом, до
    /// кінця періоду прив'язки; <c>null</c> — версія <c>STREAMVALUE</c> не кличе або сховища потоків немає.
    /// </summary>
    public Ecr.Expressions.Evaluation.IReferenceStreamLookup? ReferenceStreams { get; init; }
}

/// <summary>
/// Замикання бібліотечних формул версії (HSE301 L): що з імпортованих методологій
/// рахується в контексті рядка викликача.
/// </summary>
/// <remarks>
/// ⛔ Формула бібліотеки рахується В КОНТЕКСТІ РЯДКА ВИКЛИКАЧА: аргументи — рядка
/// викликача, константи — версії бібліотеки (з кандидатами на поточну речовину),
/// посилання — у просторі імен бібліотеки. Результат бібліотеки, записаний її власним
/// прогоном, не читається: у бібліотеки рядків немає, і число залежало б від того,
/// хто рахувався першим.
/// </remarks>
/// <param name="Imports">Імена <c>!Code</c> викликача, що ведуть за межу його версії.</param>
/// <param name="Versions">Версії бібліотек у порядку, в якому їх знайдено.</param>
public sealed record CalculationLibraries(
    IReadOnlyDictionary<string, LibraryLink> Imports,
    IReadOnlyList<CalculationLibrary> Versions);

/// <summary>Одна версія бібліотеки в замиканні — лише потрібні формули.</summary>
/// <param name="MethodologyId">Методологія-бібліотека.</param>
/// <param name="MethodologyCode">Її код — джерело кроку в трейсі.</param>
/// <param name="MethodologyVersionId">Версія, чинна на дату.</param>
/// <param name="NumericMode">Арифметика версії (публікація звіряє з викликачем).</param>
/// <param name="CalendarMode">Календар версії (публікація звіряє з викликачем).</param>
/// <param name="Formulas">Потрібні формули в порядку <c>EvaluationOrder</c> бібліотеки.</param>
/// <param name="Constants">Код константи → усі кандидати версії бібліотеки.</param>
/// <param name="Imports">Імена цієї бібліотеки, що ведуть далі — в її власні імпорти.</param>
public sealed record CalculationLibrary(
    int MethodologyId,
    string MethodologyCode,
    int MethodologyVersionId,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    IReadOnlyList<MethodologyFormula> Formulas,
    IReadOnlyDictionary<string, IReadOnlyList<MethodologyConstant>> Constants,
    IReadOnlyDictionary<string, LibraryLink> Imports);

/// <summary>Куди веде <c>!Code</c> за межею своєї версії.</summary>
/// <param name="MethodologyId">Методологія, у формулу якої веде ім'я.</param>
/// <param name="MethodologyCode">Її код.</param>
/// <param name="MethodologyVersionId">Її версія, чинна на дату.</param>
/// <param name="IsCycle">
/// Імпорт веде назад у методологію, що вже є на шляху від викликача: обчислення дасть
/// <c>#CYCLE</c>, а не рекурсію. Так виглядає бібліотека, перевидана з посиланням назад
/// уже після публікації викликача.
/// </param>
public sealed record LibraryLink(
    int MethodologyId,
    string MethodologyCode,
    int MethodologyVersionId,
    bool IsCycle);

/// <summary>
/// Кеш знімків довідників ОДНОГО прогону: ключ — (довідники, бізнес-дата, момент
/// <c>AS OF</c>) (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
/// </summary>
/// <remarks>
/// ⛔ Один момент на прогін (<c>CalculationRun.RegistryAsOfUtc</c>, <c>D-158</c>): усі
/// прив'язки бачать довідник у тому самому стані, тож повтор прогону відтворює числа
/// побітно (AC-7). Момент задає той, хто створює кеш, — модуль його не вибирає.
///
/// ⚠ Потокобезпечний: прив'язки одного пакета йдуть паралельно
/// (<c>CalculationOrchestrator</c>, <c>MaxParallelism</c>), і дві гілки з тим самим
/// ключем чекають ОДНОГО завантаження, а не роблять два. Завантажує гілка, яка прийшла
/// першою, своїм власним завантажувачем (власний scope, <c>Q-249</c>); знімок
/// незмінний, тож ділити його між гілками безпечно (<c>IRegistrySnapshot</c>).
///
/// ⚠ Невдале завантаження з кешу прибирається: наступна прив'язка спробує знову, а не
/// отримає чужий виняток.
/// </remarks>
/// <param name="registryAsOfUtc">
/// Системний момент знімка; <c>null</c> — поточні дані (прогін без моменту, §3.5).
/// </param>
public sealed class RegistrySnapshotCache(DateTime? registryAsOfUtc)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>>> _snapshots =
        new(StringComparer.Ordinal);

    /// <summary>Системний момент знімків цього прогону.</summary>
    public DateTime? RegistryAsOfUtc { get; } = registryAsOfUtc;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<int>>>> _registryIds =
        new(StringComparer.Ordinal);

    /// <summary>Скільки різних знімків завантажено (для перевірки спільності кешу).</summary>
    public int Count => _snapshots.Count;

    /// <summary>
    /// Перелік довідників прив'язки — один раз на прогін для того самого ключа
    /// (рев'ю AN-38, P3-7).
    /// </summary>
    /// <param name="key">Що визначає перелік: методологія й коди довідників у формулах.</param>
    /// <param name="resolve">Як дістати перелік, якщо його ще немає.</param>
    /// <remarks>
    /// ⛔ Знімок кешувався, а запити, що будують його ключ (<c>FindDefinitionsAsync</c>,
    /// <c>ListLookupRegistryIdsAsync</c>), ішли на КОЖЕН документ прогону: 300 документів —
    /// 300 однакових пар запитів на методологію. Невдале розв'язання прибирається, як і знімок.
    /// </remarks>
    public async Task<IReadOnlyList<int>> GetOrResolveRegistryIdsAsync(
        string key, Func<Task<IReadOnlyList<int>>> resolve)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(resolve);

        // ✎ DESIGN-calc-speedup P4: у задачі перерахунку перелік — раз на ЗАДАЧУ (він не залежить від періоду: методологія,
        // коди довідників формул, lookup-колонки її прив'язок), а не на кожен прогін-період.
        var job = CalculationJobCache.Current;
        var entry = _registryIds.GetOrAdd(
            key,
            _ => new Lazy<Task<IReadOnlyList<int>>>(job is null
                ? resolve
                : () => job.GetOrAddAsync("registryIds|" + key, resolve)));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _registryIds.TryRemove(new KeyValuePair<string, Lazy<Task<IReadOnlyList<int>>>>(key, entry));
            throw;
        }
    }

    /// <summary>Знімок із кешу або завантажений заданим завантажувачем.</summary>
    /// <param name="registryDefIds">Довідники, які читають формули.</param>
    /// <param name="businessDate">Бізнес-дата — останній день періоду.</param>
    /// <param name="loader">Завантажувач гілки, яка питає.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Ecr.Expressions.Evaluation.IRegistrySnapshot> GetOrLoadAsync(
        IReadOnlyCollection<int> registryDefIds,
        DateOnly businessDate,
        IRegistrySnapshotLoader loader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(loader);

        var ids = registryDefIds.Distinct().Order().ToList();
        var key = string.Join(',', ids) + "|" + businessDate.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                  + "|" + (RegistryAsOfUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-");

        var entry = _snapshots.GetOrAdd(
            key,
            _ => new Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>>(CalculationJobCache.Current is { } job
                // ✎ DESIGN-calc-speedup P2-fix: у задачі — знімок на дату з джерела задачі (одне читання БД на набір
                // довідників і момент для всіх дат і прогонів), LoadAsync ≡ LoadSourceAsync + Build(date).
                ? () => job.GetOrLoadSnapshotAsync(ids, businessDate, RegistryAsOfUtc, loader, ct)
                : () => loader.LoadAsync(ids, businessDate, RegistryAsOfUtc, ct)));

        return AwaitAsync(key, entry);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Registries.DatedRegistrySnapshots>>> _sources =
        new(StringComparer.Ordinal);

    /// <summary>Скільки різних джерел знімків «на дату рядка» завантажено (AC-8: одне на набір довідників за прогін).</summary>
    public int SourceCount => _sources.Count;

    /// <summary>
    /// ✎ DESIGN-sg-flaring §5.2a (E3): джерело знімків на БУДЬ-ЯКУ дату для <c>registry as of</c> — одне читання БД на набір
    /// довідників за прогін (спільне для всіх документів), далі знімок будується в пам'яті раз на інтервал чинності
    /// (<see cref="Registries.DatedRegistrySnapshots"/>).
    /// </summary>
    /// <param name="registryDefIds">Довідники, які читають формули.</param>
    /// <param name="loader">Завантажувач гілки, яка питає.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Registries.DatedRegistrySnapshots> GetOrLoadSourceAsync(
        IReadOnlyCollection<int> registryDefIds,
        IRegistrySnapshotLoader loader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(loader);

        var ids = registryDefIds.Distinct().Order().ToList();
        var key = string.Join(',', ids) + "|"
                  + (RegistryAsOfUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-");

        var entry = _sources.GetOrAdd(
            key,
            _ => new Lazy<Task<Registries.DatedRegistrySnapshots>>(CalculationJobCache.Current is { } job
                ? () => job.GetOrLoadDatedAsync(ids, RegistryAsOfUtc, loader, ct)
                : async () => new Registries.DatedRegistrySnapshots(
                    await loader.LoadSourceAsync(ids, RegistryAsOfUtc, ct).ConfigureAwait(false))));

        return AwaitSourceAsync(key, entry);
    }

    private async Task<Registries.DatedRegistrySnapshots> AwaitSourceAsync(
        string key, Lazy<Task<Registries.DatedRegistrySnapshots>> entry)
    {
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _sources.TryRemove(new KeyValuePair<string, Lazy<Task<Registries.DatedRegistrySnapshots>>>(key, entry));
            throw;
        }
    }

    private async Task<Ecr.Expressions.Evaluation.IRegistrySnapshot> AwaitAsync(
        string key, Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>> entry)
    {
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _snapshots.TryRemove(new KeyValuePair<string, Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>>>(key, entry));
            throw;
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Типи, яких у пакеті не було (Q-014). Чернетка на затвердження.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Опис версії методології — те, за чим модуль вирішує, чи здатний він її
/// обробити, і за чим рушій знає, як саме рахувати.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Склад полів визначений двома
/// джерелами. По-перше, <c>GenericCalculationModule.CanHandle</c> у своєму
/// <c>TODO</c> вимагає <c>methodology.Level == Configuration</c> — отже
/// <see cref="Level"/> обов'язковий. По-друге, <c>MethodologyVersion</c>
/// (`05b`) називає три режими, кожен з яких <b>визначає числа</b>:
/// <c>NumericMode</c> (момент округлення, ФВ-9.9), <c>CalendarMode</c>
/// (тривалість періоду, ФВ-16.11) і <c>TraceLevel</c> (обсяг журналу, ФВ-9.13).
/// Модуль не може рахувати, не знаючи їх, і читати сутність сам він не має
/// права — тому вони тут.
/// Опис <b>не</b> містить формул, констант і речовин: їх модуль бере через
/// власні залежності, а descriptor лишається легким — його передають на
/// кожен рядок.
/// </remarks>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="MethodologyVersionId">Версія — те, що реально рахує.</param>
/// <param name="Code">Код методології.</param>
/// <param name="VersionNumber">Номер версії.</param>
/// <param name="Level">Рівень драбини виразності.</param>
/// <param name="NumericMode">Арифметика; <c>Legacy</c> відтворює числа чинної системи.</param>
/// <param name="CalendarMode">Джерело тривалості періоду.</param>
/// <param name="TraceLevel">Скільки писати в <c>calc.CalculationStep</c>.</param>
/// <param name="Engine">Рушій версії; старі версії — <c>Formulas</c> (MS).</param>
public sealed record MethodologyDescriptor(
    int MethodologyId,
    int MethodologyVersionId,
    string Code,
    string VersionNumber,
    CalculationLevel Level,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    TraceLevel TraceLevel,
    MethodologyEngine Engine = MethodologyEngine.Formulas)
{
    /// <summary>
    /// ✎ D-565 (PERF-03): прапор методології «трасувати проміжні кроки» (<c>Methodology.TraceSteps</c>).
    /// <c>false</c> (типово) — прогін не пише <c>calc.CalculationStep</c>; результати й входи пишуться як і раніше.
    /// </summary>
    /// <remarks>
    /// ⚠ На обчислення не впливає: модуль рахує й збирає трейс у пам'яті за <see cref="TraceLevel"/> однаково
    /// (з кроків виводяться входи <c>calc.CalculationInput</c> і проблема рядка <c>StepError</c>), а відкидає кроки
    /// лише запис (<c>CalculationOutputWriter</c>). Тому числа з прапором і без нього побітово ті самі.
    /// Ставить оркестратор одним читанням на прогін (<c>MethodologyResolver.TraceStepMethodologiesAsync</c>).
    /// </remarks>
    public bool TraceSteps { get; init; }
}

/// <summary>
/// Вхід розрахунку — <b>один рядок документа</b> з усіма аргументами.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Гранульованість «один рядок»
/// задана <c>CalculationInputBuilder.BuildAsync</c>: «для кожного рядка зібрати
/// CalculationInput» — і тим, що метод повертає
/// <c>IReadOnlyList&lt;CalculationInput&gt;</c> на набір <c>rowKeys</c>.
/// Склад <see cref="CalculationArgument"/> дослівно повторює колонки
/// <c>calc.CalculationInput</c> (`02a-db-schema.md` рядок 1158):
/// <c>ArgumentCode</c>, <c>Value</c>, <c>ValueString</c>, <c>UnitId</c>.
/// <c>DocumentId</c> і <c>SourceRowKey</c> — теж колонки тієї таблиці.
/// <see cref="TableInstanceId"/> і <see cref="PeriodKey"/> додано мною:
/// без них модуль не має календарного контексту, а <c>CalendarMode</c> без
/// періоду не працює (D-78).
/// </remarks>
/// <param name="Methodology">Версія методології, яку виконують.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableInstanceId">Таблиця документа, з якої взято рядок.</param>
/// <param name="PeriodKey">Період — потрібен для календарного контексту.</param>
/// <param name="SourceRowKey">Рядок документа; <c>null</c> для розрахунку рівня таблиці.</param>
/// <param name="Arguments">Аргументи в одиницях джерела.</param>
public sealed record CalculationInput(
    MethodologyDescriptor Methodology,
    long DocumentId,
    long TableInstanceId,
    PeriodKey PeriodKey,
    string? SourceRowKey,
    IReadOnlyList<CalculationArgument> Arguments)
{
    /// <summary>
    /// ✎ integ-missing-inputs-optional: імена псевдонімів місяця (<c>cfg.MonthInputAlias</c>), що є МІСЯЧНИМИ ДАНИМИ (колонка псевдоніма
    /// редаговна; якщо таких немає в таблиці - усі псевдоніми). <c>null</c>/порожньо - таблиця без псевдонімів, правило не діє.
    /// Рядок, чиї місячні дані порожні всі, не є проблемою <c>MissingInputs</c>: нема активності - нема що рахувати.
    /// </summary>
    public IReadOnlySet<string>? ActivityAliases { get; init; }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 8): кроки сліду цього рядка не будуть записані (прогін оркестратора без
    /// <c>MethodologyDescriptor.TraceSteps</c>, D-565), тож модуль не серіалізує JSON кроку (<see cref="CalculationTraceStep.Detail"/>).
    /// Самі кроки (код, значення, помилка, маска) лишаються — їх читають проблеми рядка. Типово <c>false</c>: перегляд,
    /// симуляція, паритет та інші викликачі отримують слід, як і раніше.
    /// </summary>
    public bool OmitTraceDetail { get; init; }
}

/// <summary>Один аргумент розрахунку — рядок <c>calc.CalculationInput</c>.</summary>
/// <remarks>
/// Значення зберігається <b>в одиниці джерела</b>: конверсія на межі, а не в
/// сховищі, інакше повторний перерахунок з архіву дасть інший результат (ФВ-16.9).
/// </remarks>
/// <param name="ArgumentCode">Ім'я аргументу — те, на що посилається <c>@Arg</c>.</param>
/// <param name="Value">Числове значення; <c>null</c> — порожньо.</param>
/// <param name="ValueString">Текстове значення для нечислових аргументів.</param>
/// <param name="UnitId">Одиниця значення; <c>null</c> — безрозмірне.</param>
/// <param name="EntryId">
/// Запис довідника з <c>Lookup</c>-комірки — <c>EntryRef</c> аргументу (RT-23a, §5.3).
/// ⛔ Заповнюється ЛИШЕ для версій <c>Strict</c> (<c>D-161</c>): у <c>Legacy</c> аргумент
/// лишається побітно таким, як до кроку, бо чинна система id запису в формулу не
/// передавала, і <c>Legacy</c> мусить відтворювати саме її числа.
/// </param>
/// <param name="ValueDate">
/// ✎ DESIGN-sg-flaring §5.2a: дата з <c>Date</c>-комірки (час події <c>$start</c> — у поясі проєкту, так її пише
/// <c>SourceEventRowBuilder</c>). Бачить її лише рушій скриптів (<c>row.X</c> → значення-дата, <c>registry as of</c>);
/// рушій формул її не читає, і в <c>calc.CalculationInput</c> вона не пишеться.
/// </param>
public sealed record CalculationArgument(
    string ArgumentCode,
    decimal? Value,
    string? ValueString,
    int? UnitId,
    long? EntryId = null,
    DateTime? ValueDate = null);

/// <summary>
/// Результат розрахунку одного рядка: <b>усі</b> виходи методології плюс трейс.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Контейнер, а не один рядок, бо
/// <c>GenericCalculationModule.ExecuteAsync</c> повертає <b>один</b>
/// <c>CalculationOutput</c> на вхід, а рахувати має «для КОЖНОЇ речовини
/// методології … виходи (tons, gsec)» — тобто кілька значень.
/// <see cref="CalculationOutputValue"/> лягає 1:1 на <c>calc.CalculationResult</c>
/// (`02a` рядок 1131), <see cref="CalculationTraceStep"/> — на
/// <c>calc.CalculationStep</c> (`02a` рядок 1179).
/// Модуль у БД не пише (D-69) — запис робить реалізація
/// <c>ICalculationResultStore</c>.
/// </remarks>
/// <param name="DocumentId">Документ.</param>
/// <param name="SourceRowKey">Рядок документа.</param>
/// <param name="Values">Обчислені виходи.</param>
/// <param name="Trace">Кроки трейсу; порожній список, якщо <c>TraceLevel = Off</c>.</param>
/// <param name="Inputs">
/// Аргументи рядка, які прочитали записані кроки, — рядки <c>calc.CalculationInput</c>
/// (HSE301 A3b, FEATURE-HSE301-VIEW §7.1), у одиниці джерела. <c>null</c> чи порожньо — входів
/// не пишемо (<c>TraceLevel = Off</c> або жодного кроку).
/// </param>
/// <param name="TableInstanceId">
/// Екземпляр таблиці документа, з якої взято рядок (D-401); <c>null</c> — невідомий. RowKey унікальний
/// лише в межах екземпляра, тож без цього результати двох таблиць з однаковим ключем неможливо розрізнити.
/// </param>
public sealed record CalculationOutput(
    long DocumentId,
    string? SourceRowKey,
    IReadOnlyList<CalculationOutputValue> Values,
    IReadOnlyList<CalculationTraceStep> Trace,
    IReadOnlyList<CalculationArgument>? Inputs = null,
    long? TableInstanceId = null)
{
    /// <summary>
    /// AN-164: аргументи <c>@Code</c> формул версії, яких у рядку немає (немає комірки або вона порожня), — лише коли рядок
    /// не дав ЖОДНОГО значення. <c>null</c> чи порожньо — рядок дав значення або причина не в аргументах.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього рядок, закритий правилом, але без входів формул (Land doc 96, LTD-A41 C12_02: необов'язкові
    /// аргументи → <c>null</c> → виходи <c>#NULL</c>), давав 0 результатів, 0 невдалих кроків і жодної проблеми —
    /// тихий нуль. Оркестратор пише з цього проблему рядка <c>MissingInputs</c>.
    /// </remarks>
    public IReadOnlyList<string>? MissingArguments { get; init; }

    /// <summary>
    /// B66: перший ВИХІД рядка без результату через помилку (<c>#VALUE</c>, <c>#ARG</c>, <c>#DIV/0</c>; не <c>#NULL</c>), і
    /// скільки різних виходів рядка без результату — незалежно від <c>TraceLevel</c>. <c>null</c> — усі виходи мають
    /// результат (помилка невикористаної формули бібліотеки чи гілки IF сюди не потрапляє).
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього помилки кроків лишались лише в трейсі (doc 96: 64 <c>#VALUE</c>, 0 проблем), а на <c>TraceLevel.Off</c>
    /// — ніде. Оркестратор пише з цього ОДНУ проблему рядка <c>StepError</c>.
    /// </remarks>
    public CalculationStepError? StepError { get; init; }
}

/// <summary>B66: підсумок виходів одного рядка без результату через помилку.</summary>
/// <param name="StepCode">Код першого такого виходу.</param>
/// <param name="ErrorCode">Код помилки, що дійшла до виходу (<c>#VALUE</c>…).</param>
/// <param name="FailedSteps">Скільки різних виходів рядка без результату (≥ 1).</param>
/// <param name="AllMissingArgument">Усі такі виходи впали з <c>#ARG</c> (аргументу немає): коли рядок ще й названий у
/// MissingInputs, StepError повторював би ту саму причину.</param>
public sealed record CalculationStepError(
    string StepCode, string ErrorCode, int FailedSteps, bool AllMissingArgument = false);

/// <summary>Один обчислений вихід — рядок <c>calc.CalculationResult</c>.</summary>
/// <param name="MethodologyVersionId">Версія, що дала число.</param>
/// <param name="SubstanceEntryId">Речовина; <c>null</c> для виходів без речовини.</param>
/// <param name="OutputCode">
/// Код виходу з <c>calc.MethodologyOutput</c>; для проміжного значення — код видимої формули.
/// </param>
/// <param name="Value">Значення. <c>float</c> заборонений (D-30).</param>
/// <param name="UnitId">Одиниця результату — обов'язкова (ФВ-16.6).</param>
/// <param name="Kind">
/// Вихід чи значення видимої формули (<c>D-175</c>, V-6). ⚠ Типове — вихід: модуль, що
/// про проміжні нічого не знає, пише рівно те, що писав до кроку A3a.
/// </param>
public sealed record CalculationOutputValue(
    int MethodologyVersionId,
    int? SubstanceEntryId,
    string OutputCode,
    decimal Value,
    int UnitId,
    CalculationResultKind Kind = CalculationResultKind.Output);

/// <summary>Крок трейсу — рядок <c>calc.CalculationStep</c>.</summary>
/// <remarks>
/// Обсяг трейсу керується <c>TraceLevel</c> версії: керуємо тим, <b>що</b>
/// пишемо, а не скільки зберігаємо (ЗБР-3).
/// </remarks>
/// <param name="StepOrder">Порядок кроку.</param>
/// <param name="StepCode">Код кроку — зазвичай код формули або виходу.</param>
/// <param name="Expression">Вираз як його бачив рушій.</param>
/// <param name="Value">Значення кроку.</param>
/// <param name="TraceJson">
/// Код помилки-значення кроку (<c>#ARG</c>, <c>#REF</c>); <c>null</c> — крок порахувався.
/// ⚠ Назва історична: сюди завжди клався лише код, і так його читає симуляція
/// (<c>MethodologyQueryHandlers</c>). Повна деталізація — у <paramref name="Detail"/>.
/// </param>
/// <param name="Masked">
/// Чому значення стало нулем (<c>H-24d-1</c>). Чинна система маскує
/// <c>NaN</c> і <c>±∞</c> у нуль мовчки; число ми віддаємо те саме, а причину
/// пишемо — саме за нею такі випадки можна перелічити.
/// </param>
/// <param name="Detail">
/// Крок у схемі <c>TraceJson</c> v1 (HSE301 A3b, FEATURE-HSE301-VIEW §7.2): вираз, результат,
/// одиниця, помилка й входи. Саме він лягає в <c>calc.CalculationStep.TraceJson</c>;
/// <c>null</c> — модуль схеми не знає, і пишеться <paramref name="TraceJson"/>, як до кроку.
/// </param>
/// <param name="SubstanceEntryId">
/// Речовина кроку; <c>null</c> — рівень рядка. Разом із документом і рядком
/// <see cref="CalculationOutput"/> це адреса кроку (<c>calc.CalculationStep</c>, HSE301 A3b),
/// за якою він знаходить свій результат.
/// </param>
public sealed record CalculationTraceStep(
    int StepOrder,
    string StepCode,
    string? Expression,
    decimal? Value,
    string? TraceJson,
    Domain.Enums.MaskedZeroReason Masked = Domain.Enums.MaskedZeroReason.None,
    string? Detail = null,
    long? SubstanceEntryId = null);
