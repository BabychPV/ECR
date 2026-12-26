// src/Ecr.Application/Ports/IMonthColumnRouter.cs

using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Q-17 (варіант А): власність комірок таблиць «місяці в колонках» місячного проєкту — одне джерело правди
/// на рік замість копії в кожному екземплярі періоду.
/// </summary>
/// <remarks>
/// <para>
/// Модель власності (рішення людини/координатора 26.10, <c>.sync-local/reports/Q17-DESIGN-2026-10-26.md</c>):
/// </para>
/// <list type="bullet">
/// <item>місячний стовпець <c>m</c> (<c>ColumnDef.IsMonthColumn</c>, <c>MonthNumber = m</c>) — власник
/// екземпляр періоду <c>PeriodKey(рік, m)</c>;</item>
/// <item>введений не-місячний стовпець — власник «якір року»: найменший ключ календаря проєкту
/// (<c>doc.Period</c>) у цьому році;</item>
/// <item>обчислювані стовпці (<c>ColumnDef.IsComputed</c>) і комірки з <c>IsCalculated = 1</c> — в екземплярі
/// перегляду; ✎ LAND-YEAR L1 (D-474 варіант A): лише для версій з розкладкою <c>YearWithMonthColumns</c>
/// (<see cref="RoutesComputedVersion"/>) обчислюваний стовпець має того самого власника, що й введений: місячний
/// <c>m</c> — період <c>m</c>, не-місячний — якір року. ✎ fx-one-cell-two-numbers: an ENTERED column that a formula writes into
/// (a formula of one cell) has the same owner there; before, every month kept and showed its own computed copy.</item>
/// </list>
/// <para>
/// Застосовується лише коли разом: прапор <c>Collection:MonthColumnRouting</c> увімкнено, проєкт
/// <c>Monthly</c>, таблиця <c>LayoutKind = MonthsInColumns</c>, і потрібний період має рядок у <c>doc.Period</c>.
/// Нема Period-рядка (<c>ECR-PRD-0422</c>) → власник — екземпляр перегляду (старе зберігання).
/// </para>
/// <para>
/// ⛔ Прапор за замовчуванням ВИМКНЕНО: тоді жоден метод не ходить до бази, а
/// <see cref="GetDocumentAsync(long, CancellationToken)"/> і <see cref="ResolveInstancesAsync"/> повертають «не застосовується».
/// </para>
/// </remarks>
public interface IMonthColumnRouter
{
    /// <summary>
    /// Маршрутизація можлива: прапор <c>Collection:MonthColumnRouting</c> або (D-474) є хоч одна версія шаблону з
    /// розкладкою <c>YearWithMonthColumns</c>. Вимкнено — решта методів нічого не роблять.
    /// </summary>
    public bool Enabled { get; }

    /// <summary>
    /// D-474: прапор <c>Collection:MonthColumnRouting</c> маршрутизує ВСІ версії (спадковий режим). <c>false</c> при
    /// <see cref="Enabled"/> = <c>true</c> означає: маршрутизуються лише версії з розкладкою
    /// <c>YearWithMonthColumns</c>.
    /// </summary>
    public bool AllVersions => Enabled;

    /// <summary>
    /// ✎ LAND-YEAR L1: чи маршрутизуються ОБЧИСЛЮВАНІ стовпці версії — лише розкладка <c>YearWithMonthColumns</c>
    /// (реєстр у пам'яті, без звернення до бази). Спадковий прапор <c>Collection:MonthColumnRouting</c> сам по собі
    /// цього НЕ вмикає: версії <c>PerMonthCopies</c> (зокрема Land 1.0.16.0) пишуть і читають обчислене в екземплярі
    /// перегляду, як до L1.
    /// </summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    public bool RoutesComputedVersion(int templateVersionId) => false;

    /// <summary>
    /// Таблиця підпадає під маршрутизацію: не видалена і <c>LayoutKind = MonthsInColumns</c> або ✎ b14 (D-579)
    /// <c>PerPeriodInstance</c> версії з розкладкою <c>YearWithMonthColumns</c> («річна» таблиця: одна копія на рік, усі
    /// комірки — у якорі року; спадковий прапор «усі версії» її не вмикає).
    /// </summary>
    /// <param name="table">Опис таблиці зі знімка метаданих.</param>
    public bool AppliesToTable(TableDef table);

    /// <summary>
    /// Документ місячного проєкту, до якого маршрутизація застосовна, з ЧИННОЮ (типовою) версією шаблону пари; <c>null</c> —
    /// прапор вимкнено, проєкт не <c>Monthly</c> або документа немає. Результат кешується на життя роутера (scope).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ ✎ B2 L4 (A-2): це версія «за замовчуванням», а НЕ версія періоду. Після переносу версії «з місяця X» період &lt; X
    /// лишається на старій версії, а її колонки/таблиці мають інші Id — рішення про колонки (маска власника, журнали,
    /// розкладка) за чинною версією для такого періоду хибні. Де відомий період — кликати
    /// <see cref="GetDocumentAsync(long, PeriodKey, CancellationToken)"/>; цей виклик лишено лише там, де періоду немає за
    /// змістом (і де його ще не перенесено).
    /// </remarks>
    public Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B2 L4 (A-2): те саме, що <see cref="GetDocumentAsync(long, CancellationToken)"/>, але
    /// <see cref="MonthRoutingDocument.TemplateVersionId"/> — версія ПЕРІОДУ <paramref name="period"/>
    /// (<c>doc.fn_TemplateVersionOf</c> / <c>doc.fn_VersionOf</c> для документа без шаблону). Маршрутизація
    /// вирішується за цією версією: старий період на версії, що не маршрутизується (чи навпаки), отримує власну відповідь.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Період, за версією якого читаються колонки; невалідний — як без періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Кеш на scope — за парою (документ, період): версія залежить від періоду, а не лише від року.</remarks>
    public Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, PeriodKey period, CancellationToken ct);

    /// <summary>
    /// Tells the router what the caller has just read about table instances. For those whose version is not routed it then answers "not
    /// routed" from memory, both for the instance and for the document in that month. Routed versions are still read.
    /// </summary>
    /// <param name="instances">Instances with the template version of their own month.</param>
    /// <remarks>
    /// Without this every document pays the reads of the router as soon as one year template exists. Only for a request or a job that works
    /// with these versions to its end; not for one that changes the version of the document afterwards.
    /// </remarks>
    public void RememberUnrouted(IEnumerable<TableInstanceRef> instances)
    {
    }

    /// <summary>
    /// Екземпляри таблиць (ОДНИМ запитом), до яких маршрутизація застосовна, — за ідентифікатором. Неіснуючий екземпляр або
    /// з не місячного проєкту у результат не потрапляє. An instance whose year has gone to the archive is found there, by one more
    /// query, and marked <see cref="MonthRoutingInstance.Archived"/>.
    /// </summary>
    /// <param name="tableInstanceIds">Ідентифікатори екземплярів.</param>
    /// <param name="periodKey">Період екземплярів, якщо він відомий викликачеві (ключ партиції); інакше <c>null</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Вимкнений прапор — порожній результат БЕЗ звернення до бази. Ідентичність екземпляра незмінна, тому відповідь (і «немає») кешується на scope.</remarks>
    public Task<IReadOnlyDictionary<long, MonthRoutingInstance>> ResolveInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey? periodKey, CancellationToken ct);

    /// <summary>
    /// «Якір року»: найменший ключ календаря проєкту в році; <c>null</c> — у році немає жодного рядка періоду.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Календар року читається одним запитом і кешується на scope.</remarks>
    public Task<PeriodKey?> AnchorOfAsync(int projectId, int year, CancellationToken ct);

    /// <summary>
    /// ✎ LAND-YEAR B60: ключі календаря проєкту в році за зростанням (той самий кешований календар, що
    /// <see cref="AnchorOfAsync"/>); порожньо — роутер вимкнено або у році немає жодного рядка періоду.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> YearPeriodKeysAsync(int projectId, int year, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// Reads the document of several periods in one query, so that <see cref="GetDocumentAsync(long, PeriodKey, CancellationToken)"/>
    /// for each of them answers from memory (an answer for a whole year).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods that have a row in the project calendar; others are read one by one later.</param>
    /// <param name="ct">Cancellation.</param>
    public Task PrimeDocumentsAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Reads many documents in one query, so that <see cref="GetDocumentAsync(long, CancellationToken)"/> for each of them answers from
    /// memory (a batch of collected numbers).
    /// </summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation.</param>
    public Task PrimeDocumentsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Період-власник введеної комірки колонки <paramref name="column"/> для екземпляра перегляду.
    /// </summary>
    /// <param name="document">Документ (див. <see cref="GetDocumentAsync(long, CancellationToken)"/>).</param>
    /// <param name="table">Таблиця колонки.</param>
    /// <param name="column">Колонка.</param>
    /// <param name="viewPeriod">Період екземпляра перегляду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Місячний <c>m</c> → <c>PeriodKey(рік, m)</c>; введений не-місячний → якір року; обчислюваний (крім версій
    /// <see cref="RoutesComputedVersion"/>, де правило те саме, що для введеного), таблиця поза маршрутизацією, перегляд
    /// поза календарем або власника немає в календарі → <paramref name="viewPeriod"/>.
    /// </returns>
    public Task<PeriodKey> OwnerPeriodAsync(
        MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct);

    /// <summary>Чи має колонка власника, відмінного від екземпляра перегляду (<c>OwnerPeriod != viewPeriod</c>).</summary>
    /// <param name="document">Документ.</param>
    /// <param name="table">Таблиця колонки.</param>
    /// <param name="column">Колонка.</param>
    /// <param name="viewPeriod">Період екземпляра перегляду.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> HasForeignOwnerAsync(
        MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct);

    /// <summary>Усі колонки таблиці з чужим власником для екземпляра перегляду, з періодами-власниками.</summary>
    /// <param name="document">Документ.</param>
    /// <param name="table">Таблиця.</param>
    /// <param name="viewPeriod">Період екземпляра перегляду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Порожній перелік — таблиця не платить нічого понад звичайне читання.</remarks>
    public Task<IReadOnlyList<ForeignColumn>> ForeignColumnsAsync(
        MonthRoutingDocument document, TableDef table, PeriodKey viewPeriod, CancellationToken ct);

    /// <summary>
    /// The same by the table alone, calculated columns included when they are routed: a table belongs to one template version,
    /// so the version of the opened month is known without asking for the document.
    /// </summary>
    /// <param name="projectId">Project of the document.</param>
    /// <param name="table">The table of the opened month, with its columns.</param>
    /// <param name="viewPeriod">The opened month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Empty when the table is not routed or the project does not go by months.</returns>
    /// <remarks>No command but the calendar of the year, which the router reads once per request.</remarks>
    public Task<IReadOnlyList<ForeignColumn>> ForeignColumnsOfTableAsync(int projectId, TableDef table, PeriodKey viewPeriod, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ForeignColumn>>([]);
}

/// <summary>Документ місячного проєкту, до якого застосовна маршрутизація.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт (календар періодів — за ним).</param>
/// <param name="TemplateVersionId">
/// Версія шаблону (знімок метаданих): для запису з <see cref="IMonthColumnRouter.GetDocumentAsync(long, PeriodKey, CancellationToken)"/>
/// і <see cref="IMonthColumnRouter.ResolveInstancesAsync"/> — версія ПЕРІОДУ; з виклику без періоду — чинна.
/// </param>
public sealed record MonthRoutingDocument(long DocumentId, int ProjectId, int TemplateVersionId);

/// <summary>Екземпляр таблиці, до якого застосовна маршрутизація.</summary>
/// <param name="TableInstanceId">Екземпляр.</param>
/// <param name="Document">Документ екземпляра.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="PeriodKey">Період екземпляра (він же період перегляду).</param>
/// <param name="Archived">The year lies in the archive: its rows and the cells of the owner months are read from there.</param>
public sealed record MonthRoutingInstance(
    long TableInstanceId, MonthRoutingDocument Document, int TableDefId, PeriodKey PeriodKey, bool Archived = false);

/// <summary>Колонка з чужим власником і період цього власника.</summary>
/// <param name="Column">Колонка.</param>
/// <param name="OwnerPeriod">Період екземпляра-власника.</param>
/// <param name="WrittenByFormula">
/// The column is of entered values, but a formula of the table writes into some of its cells (<see cref="Recalculation.FormulaOutputs.ColumnsOf"/>);
/// only in a version that routes computed columns (<see cref="IMonthColumnRouter.RoutesComputedVersion"/>).
/// </param>
public sealed record ForeignColumn(ColumnDef Column, PeriodKey OwnerPeriod, bool WrittenByFormula = false)
{
    /// <summary>
    /// ⛔ The one rule of who computes: the month that owns the column. The opened month neither computes nor shows a copy of its own - two
    /// copies are two numbers as soon as one of the months is approved. The report views hold the same rule (<c>Sql/05-rpt-views.sql</c>).
    /// </summary>
    public bool OwnerComputes => Column.IsComputed || WrittenByFormula;
}
