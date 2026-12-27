// src/Ecr.Application/Permits/Bindings/IPermitBindingService.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.Bindings;

/// <summary>Підсумок створення рядків документа з дозволу.</summary>
/// <param name="Rows">Скільки рядків створено.</param>
/// <param name="Warnings">Попередження: дозволу немає, стелю рядків урізано, поле не читається тощо.</param>
/// <param name="ChangedCells">
/// PM-10b: комірки (рядок, колонка), записані з дозволу, - насіння перерахунку формул; <c>null</c> - нічого не записано.
/// </param>
/// <param name="EntryTableInstanceId">PM-10b: екземпляр першої зміненої комірки - точка входу задачі перерахунку (<c>0</c> - немає).</param>
public sealed record PermitMaterialization(
    int Rows,
    IReadOnlyList<PermitBindingIssue> Warnings,
    IReadOnlyList<PermitChangedCell>? ChangedCells = null,
    long EntryTableInstanceId = 0)
{
    /// <summary>Нічого не створено, попереджень немає.</summary>
    public static PermitMaterialization None { get; } = new(0, []);

    /// <summary>Intents of the recalculation, stored in the transaction of these rows (<see cref="IPermitBindingService.RecalculationQueuedAsync"/>).</summary>
    public IReadOnlyList<RecalcIntentTicket> Recalculation { get; init; } = [];
}

/// <summary>
/// Рантайм прив'язок аркуша до дозволів (Permits, PM-10): рядки й ЗАБЛОКОВАНІ ліміти таблиці документа беруться з
/// дозволу, чинного для документа.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Єдина реалізація плану з переглядом PM-09 (<see cref="PermitPlanBuilder"/>): перегляд не розходиться з тим, що
/// створює документ.
/// </para>
/// <para>
/// ⛔ Кличеться з <c>RowStore.EnsureTableInstancesAsync</c>, який викликають і шляхи ЧИТАННЯ (зріз таблиць, експорт,
/// перегляд імпорту). Збій ПЛАНУВАННЯ (вибір дозволу, читання довідників) відкриття не ламає: екземпляр лишається без
/// рядків і з попередженням <c>planFailed</c>. Дозволу немає - те саме, з попередженням <c>noPermit</c>. Збій ЗАПИСУ
/// (рядки, комірки, аудит) виходить назовні й відкочує транзакцію викликача разом із щойно створеними екземплярами.
/// </para>
/// </remarks>
public interface IPermitBindingService
{
    /// <summary>
    /// Locks what rows of a permit will show in: the month itself and, for a table kept once a year, every month that could be approved,
    /// also of the sheets that read the table. One pass in the order of all writers.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month the tables are created in.</param>
    /// <param name="tableDefIds">Tables that are about to get rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> - no table is bound to a permit: nothing is locked and <see cref="MaterializeAsync"/> has nothing to do.</returns>
    /// <remarks>
    /// Called in the transaction of the rows, after the lock of the structure and before any other lock of a sheet and any number of a row.
    /// </remarks>
    public Task<bool> EnterMonthsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>What <see cref="EnterMonthsAsync"/> would lock, for a caller that takes these locks together with its own.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month the tables are created in.</param>
    /// <param name="tableDefIds">Tables that are about to get rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The sheets and months in the order of all writers; empty - no table is bound to a permit.</returns>
    public Task<IReadOnlyList<SheetPeriod>> MonthsToEnterAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Створює рядки з дозволу для ЩОЙНО створених екземплярів таблиць: рядки <c>P&lt;id&gt;</c> і значення
    /// зіставлених колонок (походження <c>Permit</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="createdTableDefIds">Описи таблиць, екземпляри яких щойно створено (і збережено) у цій транзакції.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки створено й чому щось не створено.</returns>
    /// <remarks>
    /// ⚠ Викликач тримає спільний замок структури документа, замки місяців (<see cref="EnterMonthsAsync"/>) і транзакцію;
    /// без прив'язки до жодної з таблиць - один дешевий запит і вихід.
    /// </remarks>
    public Task<PermitMaterialization> MaterializeAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> createdTableDefIds, CancellationToken ct);

    /// <summary>
    /// The caller has queued the recalculation of the formulas that read these rows. Without this call the intents of the rows hold submit
    /// and approval, and the dispatcher recalculates the month.
    /// </summary>
    /// <param name="materialized">What <see cref="MaterializeAsync"/> returned, after its transaction is committed.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task RecalculationQueuedAsync(PermitMaterialization materialized, CancellationToken ct) => Task.CompletedTask;

    /// <summary>План прив'язки для документа: який дозвіл обрано й які рядки він породжує (читання, нічого не пише).</summary>
    /// <param name="view">Прив'язка.</param>
    /// <param name="documentId">Документ: з його шапки беруться об'єкт чи дозвіл.</param>
    /// <param name="periodEnd">Останній день періоду документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Той самий план, що створює <see cref="MaterializeAsync"/> і показує перегляд PM-09.</remarks>
    public Task<PermitBindingPlan> PlanAsync(PermitBindingView view, long documentId, DateOnly periodEnd, CancellationToken ct);

    /// <summary>
    /// Оновлює екземпляр таблиці за планом: ДОДАЄ рядки <c>P&lt;id&gt;</c>, яких ще немає, і перезаписує ліміти/довідкові
    /// значення лише там, де остання зміна комірки - від дозволу. Рядків НЕ видаляє.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці прив'язки.</param>
    /// <param name="view">Прив'язка.</param>
    /// <param name="plan">План з <see cref="PlanAsync"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="actorUserId">
    /// ✎ D-577 (L5, BUG-7): людина, що натиснула «Refresh from permit», — автор записів журналу (походження лишається
    /// <c>Permit</c>, тож правило «остання зміна від дозволу» не змінюється). Без неї журнал писав системного користувача,
    /// і сама людина на наступному опитуванні бачила «оновив інший користувач». <c>null</c> — системний автор, як доти.
    /// </param>
    /// <param name="protectedBy">
    /// fx-shared-value-edit-in-approved-month: the approved months, with their sheets, that protect the value of (row key, column) of an
    /// EXISTING row; such a cell stays as it is, with the warning <c>approvedMonths</c>. Empty or <c>null</c> — not protected.
    /// </param>
    /// <param name="keepRows">The sheet is submitted: values of its rows are refreshed, new rows wait, with a warning.</param>
    /// <remarks>
    /// ⚠ Кличеться ВСЕРЕДИНІ транзакції запису, під замком структури й аркуша (обробник перевірив права й стан).
    /// </remarks>
    public Task<PermitRefreshResult> RefreshAsync(
        long documentId, PeriodKey periodKey, long tableInstanceId, PermitBindingView view, PermitBindingPlan plan, CancellationToken ct,
        int? actorUserId = null, Func<string, int, IReadOnlyList<(string Sheet, int Period)>>? protectedBy = null,
        bool keepRows = false);
}

/// <summary>Підсумок оновлення екземпляра з дозволу.</summary>
/// <param name="Added">Скільки рядків додано.</param>
/// <param name="Updated">У скількох наявних рядках змінено значення.</param>
/// <param name="RemovedFromPermit">Ключі наявних рядків <c>P&lt;id&gt;</c>, яких у дозволі більше немає (НЕ видалені).</param>
/// <param name="Warnings">Попередження.</param>
/// <param name="ChangedCells">Змінені комірки (рядок, колонка) - насіння перерахунку.</param>
public sealed record PermitRefreshResult(
    int Added,
    int Updated,
    IReadOnlyList<string> RemovedFromPermit,
    IReadOnlyList<PermitBindingIssue> Warnings,
    IReadOnlyList<PermitChangedCell> ChangedCells);

/// <summary>A cell the permit wrote. A year sheet keeps the values shared by its months in the first month, so a cell names its place.</summary>
/// <param name="RowId">Row.</param>
/// <param name="ColumnId">Column.</param>
/// <param name="PeriodKey">Month that keeps the cell.</param>
/// <param name="TableInstanceId">Table of that month.</param>
public sealed record PermitChangedCell(long RowId, int ColumnId, int PeriodKey, long TableInstanceId);
