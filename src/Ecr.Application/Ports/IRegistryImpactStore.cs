// src/Ecr.Application/Ports/IRegistryImpactStore.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання «які документи зачепила правка довідника» (RT-25, FEATURE-REGISTRY-TABLES §5.10).
/// </summary>
/// <remarks>
/// ⚠ Окремий порт, а не метод <see cref="IRegistryStore"/>: залежність документа від довідника
/// виводиться з чужих таблиць (<c>cfg.RegistryUse</c>, <c>calc.CalculationResult</c>, <c>doc.Period</c>),
/// і розширення <see cref="IRegistryStore"/> зачепило б кожну його реалізацію в тестах.
/// </remarks>
public interface IRegistryImpactStore
{
    /// <summary>Стеля вибірки: рядків «документ × період × методологія» за один виклик.</summary>
    public const int MaxRows = 1000;

    /// <summary>
    /// Документи періодів, які можна перерахувати (відкриті; закриті, поки відкрите вікно проєкту), чий актуальний прогін дав числа
    /// за версією методології, що читає довідник (<c>cfg.RegistryUse</c>, <c>SourceKind = 1</c>),
    /// і почався ДО останньої правки даних довідника (<c>DataChangedAt</c>): перерахований після правки
    /// документ уже свіжий і в перелік не входить.
    /// </summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="projectIds">
    /// Проєкти, документи яких можна повертати; <c>null</c> — усі (лише для задачі в черзі, яка не знає
    /// користувача й звіряє вже перевірений набір).
    /// </param>
    /// <param name="take">Скільки рядків узяти щонайбільше (не більше <see cref="MaxRows"/>); <see cref="int.MaxValue"/> - усі (перерахунок).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядки, впорядковані за документом і періодом; один рядок на методологію.</returns>
    /// <remarks>
    /// A document that reads the registry by a formula of its template is listed too, one row per table
    /// (<see cref="RegistryImpactRow.FormulaTable"/>), until it is recalculated after the change.
    /// A closed month is listed while the project window is open (or while the month is reopened for the document): a recalculation
    /// covers it. After that it is not, nor is a month with every sheet approved: the list must not offer what nobody would do.
    /// <see cref="PeriodState.Scheduled"/> теж поза переліком — чисел там ще немає.
    /// <para>
    /// ⛔ Фільтр <paramref name="projectIds"/> — у ЗАПИТІ, до стелі <paramref name="take"/> (S18): обрізання до
    /// фільтра давало порожній перелік, коли перші рядки належали чужим проєктам, а ознака «обрізано»
    /// розкривала, що документів у невидимих проєктах більше за стелю.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedAsync(
        int registryDefId, IReadOnlyCollection<int>? projectIds, int take, CancellationToken ct);

    /// <summary>
    /// Ті самі рядки, що <see cref="ListImpactedAsync"/>, але лише для НАЗВАНИХ документів і без
    /// стелі <see cref="MaxRows"/> (D2-04).
    /// </summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="documentIds">Документи, вже перевірені правами людини при постановці.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядки, впорядковані за документом і періодом; один рядок на методологію.</returns>
    /// <remarks>
    /// ⛔ Для задачі в черзі, що звіряє набір обробника з поточним станом. Перечитувати весь
    /// довідник по всіх проєктах зі стелею 1000 означало губити вибраний документ, якщо перша
    /// тисяча рядків (за <c>DocumentId</c>) належала іншим документам: задача рахувала його «зниклим».
    /// Межа тут — розмір набору, який обробник уже обмежив. Periods of every state: the trigger decides which may be recalculated.
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForDocumentsAsync(
        int registryDefId, IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>The rows of <see cref="ListImpactedAsync"/> for the named documents only, all of them.</summary>
    /// <param name="registryDefId">Registry.</param>
    /// <param name="documentIds">Documents a person asked for by number.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Rows ordered by document and period; one row per methodology.</returns>
    /// <remarks>
    /// The rule of the list, not of <see cref="ListImpactedForDocumentsAsync"/>: months nobody would recalculate (every sheet
    /// approved, closed after the project window) are left out, so a document that has only such months is refused at once.
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListOfferedForDocumentsAsync(
        int registryDefId, IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>
    /// Ті самі рядки, що <see cref="ListImpactedAsync"/>, але за зміну джерела даних довідника, а не правку
    /// <c>dic.*</c>: без умови «прогін до <c>DataChangedAt</c>» і лише періоди року <paramref name="year"/> (HSE400 3b).
    /// </summary>
    /// <param name="registryDefId">Довідник, який читають методології.</param>
    /// <param name="year">Рік періодів результатів (<c>PeriodKey / 100</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядки, впорядковані за документом і періодом; один рядок на методологію.</returns>
    /// <remarks>
    /// ⚠ Для довідника, чиї дані підміняє документ (<c>LAND_HSE400_COMPOSITION</c> до P4, поки
    /// біт зв'язки <c>ReadFromDocument</c> підміняв його документом; ✎ P4: зв'язки й біта більше немає): рядки <c>dic.*</c> не змінюються, тож
    /// <c>DataChangedAt</c> мовчить. Застарілий — кожен актуальний прогін на момент ВИКОНАННЯ задачі: черга лишає
    /// payload першої постановки, тож момент зміни з payload пропустив би документ, перерахований між двома змінами
    /// джерела. Решта правил — ті самі: лише <c>Open</c>/<c>Grace</c>, методологія читає довідник. Без стелі —
    /// задача в черзі, межа — рік.
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForYearAsync(int registryDefId, int year, CancellationToken ct);

    /// <summary>
    /// The rows of <see cref="ListImpactedForYearAsync(int, int, CancellationToken)"/> of these documents only: whether the job that is going to
    /// read the whole list will find them. One rule for both, or submit would let a document through that the job recalculates later.
    /// </summary>
    /// <param name="registryDefId">Registry.</param>
    /// <param name="year">Year of the periods.</param>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows.</returns>
    public async Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForYearAsync(
        int registryDefId, int year, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => [.. (await ListImpactedForYearAsync(registryDefId, year, ct).ConfigureAwait(false)).Where(r => documentIds.Contains(r.DocumentId))];

    /// <summary>
    /// B179 L2 (замінює N3 <c>ListBoundConsumersForYearAsync</c>): документи шаблонів <paramref name="templateIds"/> у
    /// періодах БУДЬ-ЯКОГО стану в діапазоні (екземпляри таблиць оригіналу аркуша; чи можна перерахувати, вирішує тригер) — НЕЗАЛЕЖНО від
    /// того, чи є в них результат. Шаблон документа за період — <c>d.TemplateId</c>, інакше шаблон версії проєкту за
    /// період (B74).
    /// </summary>
    /// <param name="templateIds">Шаблони-споживачі (з графа залежностей).</param>
    /// <param name="firstPeriod">Найменший ключ періоду (включно).</param>
    /// <param name="lastPeriod">Найбільший ключ періоду (включно).</param>
    /// <param name="month">
    /// Обсяг «місяць» (<c>PeriodScope.Month</c>): з періодів кожного документа лишається лише той, що ВОЛОДІЄ місяцем
    /// (місячний проєкт — <c>(рік, m)</c>, зокрема власник колонки <c>M{m}</c> річної розкладки D-474; квартальний —
    /// перший місяць кварталу; річний — якір року). <c>null</c> — усі періоди діапазону.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядки «документ × період»; <c>MethodologyCode</c> — порожній (результату може не бути).</returns>
    public Task<IReadOnlyList<RegistryImpactRow>> ListTemplateConsumersAsync(
        IReadOnlyCollection<int> templateIds, int firstPeriod, int lastPeriod, int? month, CancellationToken ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>, live Quartz): те саме, що <c>ListTemplateConsumersAsync</c>,
    /// плюс <paramref name="routedMonth"/> — ребро «літеральний місяць у комірці періоду-власника»
    /// (<c>TemplateDependency.MonthOwned</c>): у МІСЯЧНОМУ проєкті лишається лише період <c>(рік, m)</c>, якщо він є в
    /// календарі проєкту (власник колонки <c>M{m}</c>); без такого рядка календаря чи в проєкті іншої періодичності — усі
    /// періоди, як доти (маршрутизація там не віддає комірку одному періоду).
    /// </summary>
    /// <param name="templateIds">Шаблони-споживачі.</param>
    /// <param name="firstPeriod">Найменший ключ періоду (включно).</param>
    /// <param name="lastPeriod">Найбільший ключ періоду (включно).</param>
    /// <param name="month">Обсяг «місяць» (див. перевантаження).</param>
    /// <param name="routedMonth">Місяць правки для ребра <c>MonthOwned</c>; <c>null</c> — без звуження.</param>
    /// <param name="routedVersions">
    /// ✎ W15z M1: версії шаблону, на яких звуження діє (<c>TemplateDependency.OwnedVersions</c>); період на іншій версії —
    /// увесь рік. <c>null</c> — без звуження.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryImpactRow>> ListTemplateConsumersRoutedAsync(
        IReadOnlyCollection<int> templateIds, int firstPeriod, int lastPeriod, int? month, int? routedMonth,
        IReadOnlySet<int>? routedVersions, CancellationToken ct)
        => ListTemplateConsumersAsync(templateIds, firstPeriod, lastPeriod, month, ct);
}

/// <summary>Один зачеплений документ у періоді, через одну методологію.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="BusinessKey">Бізнес-ключ документа.</param>
/// <param name="ProjectId">Проєкт документа — для перевірки права рівня проєкту.</param>
/// <param name="PeriodKey">Період результатів.</param>
/// <param name="PeriodState">Стан періоду: <c>Open</c> або <c>Grace</c>.</param>
/// <param name="MethodologyCode">Код методології, версія якої читає довідник.</param>
/// <param name="FormulaTable">Sheet and table (<c>SHEET.TABLE</c>) whose template formula reads the registry; then there is no methodology.</param>
public sealed record RegistryImpactRow(
    long DocumentId, string BusinessKey, int ProjectId, int PeriodKey, PeriodState PeriodState, string MethodologyCode,
    string? FormulaTable = null);
