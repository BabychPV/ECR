// src/Ecr.Application/Ports/ICalculationModule.cs

using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Emission calculation module. <b>A separate extension point from</b>
/// <see cref="IFormulaEngine"/>: not every calculation is a formula (FR-9.2).
/// </summary>
public interface ICalculationModule
{
    /// <summary>Module code, unique in the system.</summary>
    public string Code { get; }

    /// <summary>Level of the expressiveness ladder implemented by the module.</summary>
    public CalculationLevel Level { get; }

    /// <summary>Whether the module can process this methodology.</summary>
    public bool CanHandle(MethodologyDescriptor methodology);

    /// <summary>
    /// Читає все, що НЕ залежить від рядка: склад версії методології і
    /// календарний контекст періоду (`CAL-06`).
    /// </summary>
    /// <remarks>
    /// ⛔ A separate step, not a lazy field inside the module. The version composition
    /// (formulas, substances, outputs, constants) and the period boundaries are the same for the whole
    /// "methodology × period" binding, while <see cref="ExecuteAsync(
    /// CalculationBindingContext, CalculationInput, CancellationToken)"/>
    /// is called for EVERY table row. Before this, three storage reads and one
    /// walk over the period boundary were done 4 × N times per binding: with 300 rows
    /// that is 1200 queries for an answer that does not change.
    ///
    /// ⚠ A cache inside the module would not replace this: the module is resolved from the
    /// package branch scope (<c>Q-249</c>), i.e. it lives exactly as long as the
    /// branch, and it would have to tell by itself which binding its cache is valid for.
    /// An explicit context makes this boundary visible — and verifiable.
    /// </remarks>
    /// <param name="methodology">Версія методології, яку виконують.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період — він задає календарний контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Контекст прив'язки, придатний для всіх її рядків.</returns>
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology, long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, CancellationToken)"/>,
    /// but the snapshot of reference registries is taken from the RUN cache (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
    /// </summary>
    /// <remarks>
    /// ⚠ Кеш — окремий параметр, а не поле модуля: модуль живе рівно стільки, скільки
    /// гілка пакета (<c>Q-249</c>), а знімок спільний для ВСІХ прив'язок прогону. Той самий
    /// аргумент, що вже стоїть вище про склад версії.
    ///
    /// ⚠ The default implementation discards the cache: a module that does not read registries overrides
    /// nothing, and the behavior stays what it was before this step.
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
    /// Performs the calculation of a single row in an already prepared binding context.
    /// Does not write to the DB — returns the result.
    /// </summary>
    /// <param name="binding">
    /// Context from <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, CancellationToken)"/>.
    /// </param>
    /// <param name="input">Document row with arguments.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CalculationOutput> ExecuteAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct);

    /// <summary>
    /// Performs the calculation of a single row, preparing the context right here.
    /// </summary>
    /// <remarks>
    /// ⚠ A form for a SINGLE call — publishing the golden set,
    /// simulation in the configurator — where there is one row and nobody to share
    /// the context with. Using it in a run (<c>CalculationOrchestrator</c>) would be
    /// a return to the 4 × N reads that `CAL-06` got rid of.
    /// </remarks>
    /// <param name="input">Document row with arguments.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct);
}

/// <summary>
/// Everything the module reads ONCE PER "methodology × period" BINDING (`CAL-06`).
/// </summary>
/// <remarks>
/// ⛔ The context carries its own <see cref="Methodology"/>, <see cref="DocumentId"/>
/// and <see cref="PeriodKey"/> not for convenience, but so that execution can
/// VERIFY that the row and the context come from one binding. Substituting a foreign
/// context would mean calculating a row with the formulas of another version or dividing
/// by the days of another period: the number would stay plausible, and there would be
/// no error anywhere.
/// </remarks>
/// <param name="Methodology">Methodology version whose composition was read.</param>
/// <param name="DocumentId">Binding document.</param>
/// <param name="PeriodKey">Binding period.</param>
/// <param name="Formulas">
/// The version's formulas <b>already in evaluation order</b> (<c>EvaluationOrder</c> from
/// <c>Publish</c>, FR-9.4) — sorting them again on a row is forbidden.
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
/// Constant code → ALL its candidates in the version (temporal, by substance, by
/// category), read in one query (audit P1). The choice among them is made in
/// <c>ConstantResolver.Resolve</c>, in memory, per substance. If the code is not
/// in the dictionary — there is no constant, and the formula reads <c>#REF</c>.
/// </param>
/// <param name="Registries">
/// Snapshot of the registries read by the version's formulas (RT-23a, <c>D-162</c>); <c>null</c> —
/// the formulas do not read registries, and the <c>REG*</c> functions would give <c>#REF</c>.
/// ⛔ Loaded here, in preparation, not on the row: during evaluation there are no
/// DB accesses at all.
/// </param>
/// <param name="Libraries">
/// ✎ HSE301 L: формули імпортованих методологій, на які транзитивно посилається версія,
/// з версіями бібліотек, чинними на бізнес-дату прив'язки; <c>null</c> — версія за межу
/// своїх формул не посилається.
/// </param>
/// <param name="CategoryRule">
/// ✎ L-2 (<c>calc.CategoryRule</c>): an expression that yields the constant category key from the row; <c>null</c> —
/// there is no rule, and constants are resolved without a category, as before L-2. Read once per binding.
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
/// MS: a payload of the script engine that is opaque to the application (libraries, <c>entry()</c> entry Ids, alias tables,
/// monthly column maps); its type lives in <c>Ecr.Calculations</c>, the application layer does not parse it.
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

    /// <summary>
    /// The columns whose unit differs from the unit of the result (<see cref="CalculationInput.TableDefId"/> names the table); <c>null</c> - none.
    /// </summary>
    public Ecr.Application.Calculations.OutputColumnUnits? OutputUnits { get; init; }

    /// <summary>
    /// What <see cref="Registries"/> went through so that the reads of a wrong gas composition are noted; a snapshot that a row takes on a date
    /// of its own goes through it too. <c>null</c> - nobody listens.
    /// </summary>
    public Func<Ecr.Expressions.Evaluation.IRegistrySnapshot, Ecr.Expressions.Evaluation.IRegistrySnapshot>? WatchRegistries { get; init; }

    /// <summary>
    /// Who is told that the document lacks a table a script reads; the listener of <see cref="Registries"/> sits in the snapshot, and a script
    /// may read no registry. <c>null</c> - nobody listens, and a sum over such a table is 0.
    /// </summary>
    public Ecr.Expressions.Evaluation.IRegistryReasons? TableReasons { get; init; }
}

/// <summary>
/// Closure of the version's library formulas (HSE301 L): what from the imported methodologies
/// is calculated in the context of the caller's row.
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
/// The import leads back into a methodology that is already on the path from the caller: the evaluation will give
/// <c>#CYCLE</c>, not recursion. This is what a library looks like when it is republished with a back reference
/// after the caller was already published.
/// </param>
public sealed record LibraryLink(
    int MethodologyId,
    string MethodologyCode,
    int MethodologyVersionId,
    bool IsCycle);

/// <summary>
/// Cache of registry snapshots of ONE run: the key is (registries, business date, moment
/// <c>AS OF</c>) (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
/// </summary>
/// <remarks>
/// ⛔ One moment per run (<c>CalculationRun.RegistryAsOfUtc</c>, <c>D-158</c>): all
/// bindings see the registry in the same state, so rerunning the run reproduces the numbers
/// bit for bit (AC-7). The moment is set by whoever creates the cache — the module does not choose it.
///
/// ⚠ Thread-safe: bindings of one package run in parallel
/// (<c>CalculationOrchestrator</c>, <c>MaxParallelism</c>), and two branches with the same
/// key wait for ONE load rather than doing two. The load is performed by the branch that came
/// first, with its own loader (its own scope, <c>Q-249</c>); the snapshot is
/// immutable, so sharing it between branches is safe (<c>IRegistrySnapshot</c>).
///
/// ⚠ A failed load is removed from the cache: the next binding tries again rather than
/// receiving someone else's exception.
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

    /// <summary>How many distinct snapshots were loaded (to verify the cache is shared).</summary>
    public int Count => _snapshots.Count;

    /// <summary>
    /// The binding's list of registries — once per run for the same key
    /// (review AN-38, P3-7).
    /// </summary>
    /// <param name="key">What defines the list: the methodology and the registry codes in the formulas.</param>
    /// <param name="resolve">How to obtain the list if it is not there yet.</param>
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

        // ✎ DESIGN-calc-speedup P4: in a recalculation job the list is once per JOB (it does not depend on the period: methodology,
        // formula registry codes, lookup columns of its bindings), not per run-period.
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

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<GasRegistriesWithSumCheck?>>> _gasRegistries =
        new(StringComparer.Ordinal);

    /// <summary>
    /// The registries of gas composition and the allowed deviation of the sum: one command for a run, or for the whole recalculation job;
    /// <c>null</c> - this installation has none.
    /// </summary>
    /// <param name="store">Reader of the branch that asks.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<GasRegistriesWithSumCheck?> GasRegistriesAsync(IGasCompositionStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);

        const string key = "gasRegistriesWithSumCheck";
        if (CalculationJobCache.Current is { } job)
        {
            return await job.GetOrAddAsync(key, () => store.FindRegistriesWithSumCheckAsync(ct), ct).ConfigureAwait(false);
        }

        var entry = _gasRegistries.GetOrAdd(
            key, _ => new Lazy<Task<GasRegistriesWithSumCheck?>>(() => store.FindRegistriesWithSumCheckAsync(ct)));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _gasRegistries.TryRemove(new KeyValuePair<string, Lazy<Task<GasRegistriesWithSumCheck?>>>(key, entry));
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
                // ✎ DESIGN-calc-speedup P2-fix: in a job — a snapshot for a date from the job's source (one DB read per set
                // of registries and moment for all dates and runs), LoadAsync ≡ LoadSourceAsync + Build(date).
                ? () => job.GetOrLoadSnapshotAsync(ids, businessDate, RegistryAsOfUtc, loader, ct)
                : () => loader.LoadAsync(ids, businessDate, RegistryAsOfUtc, ct)));

        return AwaitAsync(key, entry);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Registries.DatedRegistrySnapshots>>> _sources =
        new(StringComparer.Ordinal);

    /// <summary>Скільки різних джерел знімків «на дату рядка» завантажено (AC-8: одне на набір довідників за прогін).</summary>
    public int SourceCount => _sources.Count;

    /// <summary>
    /// ✎ DESIGN-sg-flaring §5.2a (E3): a source of snapshots for ANY date for <c>registry as of</c> — one DB read per set of
    /// registries per run (shared by all documents), then the snapshot is built in memory once per validity interval
    /// (<see cref="Registries.DatedRegistrySnapshots"/>).
    /// </summary>
    /// <param name="registryDefIds">Registries read by the formulas.</param>
    /// <param name="loader">Loader of the branch that asks.</param>
    /// <param name="ct">Cancellation token.</param>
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
// Types that were not in the package (Q-014). Draft for approval.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Description of a methodology version — what the module uses to decide whether it can
/// process it, and what the engine uses to know exactly how to calculate.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, the justification is partial.</b> The set of fields is defined by two
/// sources. First, <c>GenericCalculationModule.CanHandle</c> in its
/// <c>TODO</c> requires <c>methodology.Level == Configuration</c> — hence
/// <see cref="Level"/> is mandatory. Second, <c>MethodologyVersion</c>
/// (`05b`) names three modes, each of which <b>determines the numbers</b>:
/// <c>NumericMode</c> (rounding moment, FR-9.9), <c>CalendarMode</c>
/// (period length, FR-16.11) and <c>TraceLevel</c> (log volume, FR-9.13).
/// The module cannot calculate without knowing them, and it has no right to read the entity itself —
/// hence they are here.
/// The description does <b>not</b> contain formulas, constants and substances: the module takes them through
/// its own dependencies, and the descriptor stays light — it is passed on
/// every row.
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
    /// ⚠ Does not affect the calculation: the module calculates and collects the trace in memory per <see cref="TraceLevel"/> the same way
    /// (inputs of <c>calc.CalculationInput</c> and the row issue <c>StepError</c> are derived from the steps), and only
    /// the write (<c>CalculationOutputWriter</c>) discards the steps. So the numbers with and without the flag are bit-for-bit the same.
    /// Set by the orchestrator with one read per run (<c>MethodologyResolver.RunSwitchesAsync</c>).
    /// </remarks>
    public bool TraceSteps { get; init; }
}

/// <summary>
/// Calculation input — <b>one document row</b> with all arguments.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, the justification is partial.</b> The "one row" granularity
/// is set by <c>CalculationInputBuilder.BuildAsync</c>: "for each row assemble a
/// CalculationInput" — and by the fact that the method returns
/// <c>IReadOnlyList&lt;CalculationInput&gt;</c> for a set of <c>rowKeys</c>.
/// The composition of <see cref="CalculationArgument"/> repeats verbatim the columns of
/// <c>calc.CalculationInput</c> (`02a-db-schema.md` line 1158):
/// <c>ArgumentCode</c>, <c>Value</c>, <c>ValueString</c>, <c>UnitId</c>.
/// <c>DocumentId</c> and <c>SourceRowKey</c> are also columns of that table.
/// <see cref="TableInstanceId"/> and <see cref="PeriodKey"/> were added by me:
/// without them the module has no calendar context, and <c>CalendarMode</c> does not work
/// without a period (D-78).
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
    /// ✎ CALC-ENGINE-PERF 18.12 (step 8): the trace steps of this row will not be written (an orchestrator run without
    /// <c>MethodologyDescriptor.TraceSteps</c>, D-565), so the module does not serialize the step JSON (<see cref="CalculationTraceStep.Detail"/>).
    /// The steps themselves (code, value, error, mask) remain — row issues read them. Default <c>false</c>: view,
    /// simulation, parity and other callers get the trace as before.
    /// </summary>
    public bool OmitTraceDetail { get; init; }

    /// <summary>Table of the row, for the unit of its columns; <c>null</c> - the row is of no document (a test case, a comparison).</summary>
    public int? TableDefId { get; init; }
}

/// <summary>One calculation argument — a <c>calc.CalculationInput</c> row.</summary>
/// <remarks>
/// Значення зберігається <b>в одиниці джерела</b>: конверсія на межі, а не в
/// сховищі, інакше повторний перерахунок з архіву дасть інший результат (ФВ-16.9).
/// </remarks>
/// <param name="ArgumentCode">Ім'я аргументу — те, на що посилається <c>@Arg</c>.</param>
/// <param name="Value">Числове значення; <c>null</c> — порожньо.</param>
/// <param name="ValueString">Текстове значення для нечислових аргументів.</param>
/// <param name="UnitId">Одиниця значення; <c>null</c> — безрозмірне.</param>
/// <param name="EntryId">
/// Registry entry from a <c>Lookup</c> cell — the argument's <c>EntryRef</c> (RT-23a, §5.3).
/// ⛔ Filled ONLY for <c>Strict</c> versions (<c>D-161</c>): in <c>Legacy</c> the argument
/// stays bit-for-bit as it was before this step, because the current system did not
/// pass the entry id to the formula, and <c>Legacy</c> must reproduce exactly its numbers.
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
/// Result of calculating one row: <b>all</b> outputs of the methodology plus the trace.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, the justification is partial.</b> A container rather than a single row, because
/// <c>GenericCalculationModule.ExecuteAsync</c> returns <b>one</b>
/// <c>CalculationOutput</c> per input, yet it must calculate "for EACH substance of the
/// methodology … outputs (tons, gsec)" — i.e. several values.
/// <see cref="CalculationOutputValue"/> maps 1:1 to <c>calc.CalculationResult</c>
/// (`02a` line 1131), <see cref="CalculationTraceStep"/> — to
/// <c>calc.CalculationStep</c> (`02a` line 1179).
/// The module does not write to the DB (D-69) — the write is done by the implementation
/// <c>ICalculationResultStore</c>.
/// </remarks>
/// <param name="DocumentId">Документ.</param>
/// <param name="SourceRowKey">Рядок документа.</param>
/// <param name="Values">Обчислені виходи.</param>
/// <param name="Trace">Кроки трейсу; порожній список, якщо <c>TraceLevel = Off</c>.</param>
/// <param name="Inputs">
/// Row arguments read by the written steps — <c>calc.CalculationInput</c> rows
/// (HSE301 A3b, FEATURE-HSE301-VIEW §7.1), in source units. <c>null</c> or empty — inputs
/// are not written (<c>TraceLevel = Off</c> or no steps at all).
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
    /// AN-164: <c>@Code</c> arguments of the version's formulas that are missing from the row (the cell is missing or empty) — only when the row
    /// produced NO value. <c>null</c> or empty — the row produced a value or the cause is not in the arguments.
    /// </summary>
    /// <remarks>
    /// ⛔ Without this, a row closed by a rule but without formula inputs (Land doc 96, LTD-A41 C12_02: optional
    /// arguments → <c>null</c> → outputs <c>#NULL</c>) gave 0 results, 0 failed steps and no issue —
    /// a silent zero. The orchestrator writes a <c>MissingInputs</c> row issue from this.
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

/// <summary>One calculated output — a <c>calc.CalculationResult</c> row.</summary>
/// <param name="MethodologyVersionId">Version that produced the number.</param>
/// <param name="SubstanceEntryId">Substance; <c>null</c> for outputs without a substance.</param>
/// <param name="OutputCode">
/// Код виходу з <c>calc.MethodologyOutput</c>; для проміжного значення — код видимої формули.
/// </param>
/// <param name="Value">Value. <c>float</c> is forbidden (D-30).</param>
/// <param name="UnitId">Result unit — mandatory (FR-16.6).</param>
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

/// <summary>Trace step — a <c>calc.CalculationStep</c> row.</summary>
/// <remarks>
/// The trace volume is governed by the version's <c>TraceLevel</c>: we control <b>what</b>
/// we write, not how much we keep (ZBR-3).
/// </remarks>
/// <param name="StepOrder">Step order.</param>
/// <param name="StepCode">Step code — usually the formula or output code.</param>
/// <param name="Expression">Expression as the engine saw it.</param>
/// <param name="Value">Step value.</param>
/// <param name="TraceJson">
/// Код помилки-значення кроку (<c>#ARG</c>, <c>#REF</c>); <c>null</c> — крок порахувався.
/// ⚠ Назва історична: сюди завжди клався лише код, і так його читає симуляція
/// (<c>MethodologyQueryHandlers</c>). Повна деталізація — у <paramref name="Detail"/>.
/// </param>
/// <param name="Masked">
/// Why the value became zero (<c>H-24d-1</c>). The current system silently masks
/// <c>NaN</c> and <c>±∞</c> to zero; we return the same number, but
/// we write the reason — it is what lets such cases be enumerated.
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
