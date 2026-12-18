// src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Security;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Integration;

/// <summary>
/// Запис комірок від інтеграції через <b>спільний</b> обробник (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⛔ Тут немає жодного власного SQL і не має бути. Директива забороняє другий
/// шлях запису в комірки прямо, і причина названа: саме другий шлях дав
/// `A7-27` — мапа колонок будувалася там інакше, ніж на основному, і
/// адресація розійшлася. Ця реалізація лише **готує запит** і віддає його
/// тому самому <see cref="PatchCellsHandler"/>, яким пише людина.
///
/// ⚠ Комірки з правкою людини відсіюються ДО виклику, а не після: обробник не
/// знає про походження попереднього значення, і питати його про це означало б
/// навчити основний шлях правилам інтеграції.
///
/// ⛔ Наявний рядок адресується ЙОГО поточною версією, <c>null</c> — лише
/// рядок, якого ще немає (R-B2: <c>null</c> = «створити»). Доти тут стояв
/// <c>null</c> завжди, і запис у НАЯВНИЙ рядок — фіксовані рядки заводяться
/// при відкритті періоду, а будь-який другий прогін пише туди ж — падав
/// <c>ECR-ROW-0409</c> «рядки з такими ключами вже існують» на весь прогін.
///
/// ⚠ Рядок змінили між читанням версії і записом (<c>ECR-CELL-0409</c>) —
/// обмежений повтор: перечитати стан і спробувати знову, не більше
/// <see cref="MaxAttempts"/> разів. Після цього комірки повертаються в
/// <see cref="IntegrationWriteResult.WriteConflicts"/> — і задача кладе їх у
/// журнал покриття статусом <c>SkippedWriteConflict</c>, а не валить прогін
/// винятком (<c>D-118</c>: «зібрано, але не записано» — не мовчки, але й не
/// аварія). ⛔ Не в <see cref="IntegrationWriteResult.KeptManual"/>: людина
/// комірку не правила, і журнал писав би «має правку людини» неправду.
///
/// ⚠ Незмінні значення відсіюються тут, до обробника (ідемпотентність
/// повторного прогону). Обробник сам не дає рядка аудиту на незмінне
/// значення (`U-22`), але комірку однаково ПИШЕ: версія рядка, «дотик»
/// документа і задача перерахунку — на кожен прогін, у якому нічого не
/// змінилося.
/// </remarks>
public sealed class IntegrationCellPatcher(
    EcrDbContext db,
    IRowStore rowStore,
    ICellStore cellStore,
    PatchCellsHandler patch,
    IAccessDecisionService access,
    ICurrentUser currentUser,

    // ⛔ PRMG: ціль Lookup-колонки може бути ГРУПОЮ типів дозволів; порівняння цілі - лише через `LookupTargetMatcher`.
    // `null` (прямий конструктор у тестах) - груп немає.
    Application.Permits.Groups.ILookupTargetResolver? groups = null,

    // ⛔ D-462 (Q-17 разом зі збором): з увімкненим `Collection:MonthColumnRouting` значення й журнал колонки з чужим
    // власником лежать в екземплярі-ВЛАСНИКУ. `null` (прямий конструктор у тестах) — маршрутизації немає.
    IMonthColumnRouter? monthRouter = null,

    // ✎ recalc-window (рішення 9-A, план «вікно проєкту» §6 п. 8): чинний стан місяця ДЛЯ ДОКУМЕНТА (правило шаблону,
    // вікно, виняток документа) — той самий, яким гейтить обробник запису. `null` (прямий конструктор у тестах) —
    // збережений стан періоду проєкту, як доти.
    IPeriodStore? periods = null) : ICellPatcher
{
    /// <summary>Скільки разів пробувати запис, якщо рядок змінили між читанням і записом.</summary>
    public const int MaxAttempts = 3;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-118 / D-603 (рішення власника 18.12): поштучний запис — це <see cref="ApplyIntegrationBatchAsync"/> з одним
    /// екземпляром (з одним — рівно поштучні читання, що й доти); відмова, як і доти, — виняток.
    /// </remarks>
    public async Task<IntegrationWriteResult> ApplyIntegrationAsync(
        long documentId,
        long tableInstanceId,
        PeriodKey periodKey,
        IReadOnlyList<IntegrationCellValue> cells,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);

        if (cells.Count == 0)
        {
            return new IntegrationWriteResult(0, []);
        }

        var outcome = (await ApplyIntegrationBatchAsync(
                [new IntegrationInstanceWrite(documentId, tableInstanceId, periodKey, cells)], ct)
            .ConfigureAwait(false))[0];

        if (outcome.Refusal is { } refusal)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
        }

        return outcome.Written!;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Той самий план (<see cref="PlanAsync"/>), той самий відсів правок людини, той самий обробник
    /// (<see cref="PatchCellsHandler.HandleManyAsync"/> — пакетний режим ЄДИНОГО шляху запису) і той самий обмежений
    /// повтор на гонці за рядок — лише на багато екземплярів за раз: читання плану — пакетом на виклик (рядки, позначки,
    /// чинні значення, рішення доступу), запис — одна транзакція обробника на пакет.
    /// </remarks>
    public async Task<IReadOnlyList<IntegrationBatchOutcome>> ApplyIntegrationBatchAsync(
        IReadOnlyList<IntegrationInstanceWrite> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);

        if (writes.Select(w => w.TableInstanceId).Distinct().Count() != writes.Count)
        {
            throw new ArgumentException("Пакет запису інтеграції: екземпляри мусять бути різними.", nameof(writes));
        }

        var targets = writes
            .Select(w => new Target(
                w.TableInstanceId,
                w.PeriodKey,
                [.. w.Cells.Select(c => new PlannedCell(c.RowKey, c.ColumnDefId, c.Value) { Governed = c.Governed })],
                rowsOf: null))
            .ToList();

        foreach (var target in targets.Where(t => t.Cells.Count == 0))
        {
            target.Written = new IntegrationWriteResult(0, []);
        }

        await WriteAsync([.. targets.Where(t => t.Pending)], ct).ConfigureAwait(false);

        return [.. targets.Select(t => new IntegrationBatchOutcome(t.Written, t.Failure))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Той самий шлях, що й <see cref="ApplyIntegrationAsync"/> (HR-15): той
    /// самий план, той самий відсів правок людини (<see cref="KeepManual"/>),
    /// той самий обробник і повтор. Відмінностей дві, і обидві — від того, що
    /// батч тут несе РІЗНІ події, а обробник відхиляє батч цілком:
    /// <list type="bullet">
    /// <item>значення, якого колонка не прийме (вид, тип, запис не з довідника
    /// колонки), відсіюється ДО обробника в <see cref="IntegrationWriteResult.Rejected"/>
    /// (<see cref="RejectedValuesAsync"/>) — інакше одна зіпсована подія
    /// зупиняла б запис усіх;</item>
    /// <item>рядок, який створили між читанням обробника і вставкою
    /// (<c>UQ_TableRow_Key</c> → <c>ECR-ROW-0409</c> <c>rowKeyExists</c>), — теж
    /// гонка, яку знімає перечитування (<see cref="IsCreatedMeanwhile"/>).</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentException">Ключ рядка не проходить <see cref="RowKey.Pattern"/>.</exception>
    public async Task<IntegrationWriteResult> ApplyIntegrationRowsAsync(
        long documentId,
        long tableInstanceId,
        PeriodKey periodKey,
        IReadOnlyList<IntegrationRowUpsert> rows,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);

        // ⚠ Невалідний ключ — помилка викликача (`IntegrationRowUpsert.EventRowKey`
        // такого не дає), а не дані: обробник упав би на ньому лише під час
        // вставки, і разом із ним — увесь батч.
        var invalid = rows.Where(r => !RowKey.TryCreate(r.RowKey, out _)).Select(r => r.RowKey).ToList();
        if (invalid.Count > 0)
        {
            throw new ArgumentException($"Недопустимі ключі рядків: {string.Join(", ", invalid)}.", nameof(rows));
        }

        var cells = rows
            .SelectMany(r => r.Cells.Select(c => new PlannedCell(r.RowKey, c.ColumnDefId, c.Value.Raw, c.Value.Kind)))
            .ToList();

        if (cells.Count == 0)
        {
            return new IntegrationWriteResult(0, []);
        }

        var target = new Target(tableInstanceId, periodKey, cells, new RowsOf(documentId));
        await WriteAsync([target], ct).ConfigureAwait(false);

        if (target.Failure is { } refusal)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
        }

        return target.Written!;
    }

    /// <summary>Одне значення для запису — спільна форма обох методів порту.</summary>
    /// <param name="RowKey">Рядок-адресат.</param>
    /// <param name="ColumnDefId">Колонка-адресат.</param>
    /// <param name="Value">Значення так, як його прийме <see cref="CellValueReader.Read"/>.</param>
    /// <param name="Kind">Вид значення — лише для рядків (<see cref="ApplyIntegrationRowsAsync"/>).</param>
    private sealed record PlannedCell(string RowKey, int ColumnDefId, object? Value, IntegrationValueKind? Kind = null)
    {
        /// <summary>✎ D-603: «ручне» вирішує лише позначка заміни, не журнал (<see cref="IntegrationCellValue.Governed"/>).</summary>
        public bool Governed { get; init; }
    }

    /// <summary>Запис рядків документа (<see cref="ApplyIntegrationRowsAsync"/>), а не комірок збору.</summary>
    /// <param name="DocumentId">Документ — для меж періоду в перевірці чинності запису довідника.</param>
    private sealed record RowsOf(long DocumentId);

    /// <summary>Екземпляр, у який пише виклик, і все, що про нього з'ясовано.</summary>
    private sealed class Target(long tableInstanceId, PeriodKey periodKey, IReadOnlyList<PlannedCell> cells, RowsOf? rowsOf)
    {
        public long TableInstanceId { get; } = tableInstanceId;

        public PeriodKey PeriodKey { get; } = periodKey;

        public IReadOnlyList<PlannedCell> Cells { get; } = cells;

        /// <summary>Рядки документа (<see cref="ApplyIntegrationRowsAsync"/>); <c>null</c> — комірки збору.</summary>
        public RowsOf? RowsOf { get; } = rowsOf;

        public long DocumentId { get; set; }

        public int TableDefId { get; set; }

        public Dictionary<int, ColumnDef> ColumnById { get; set; } = [];

        public Routing? Routing { get; set; }

        /// <summary>Рядки екземпляра за ПОТОЧНОЮ спробою.</summary>
        public Dictionary<string, RowState> Existing { get; set; } = [];

        public WritePlan? Plan { get; set; }

        public IntegrationWriteResult? Written { get; set; }

        public Exception? Failure { get; set; }

        public bool Pending => Written is null && Failure is null;
    }

    /// <summary>
    /// Спільне ядро запису: план за поточним станом, обробник, обмежений повтор — для одного екземпляра або пакета.
    /// </summary>
    /// <param name="targets">Екземпляри з непорожніми значеннями.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task WriteAsync(List<Target> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            return;
        }

        await ResolveTargetsAsync(targets, ct).ConfigureAwait(false);

        var pending = targets.Where(t => t.Pending).ToList();
        for (var attempt = 1; pending.Count > 0; attempt++)
        {
            var writing = new List<Target>();
            IReadOnlyList<PatchCellsOutcome> outcomes;

            // ✎ D-603/D-118: умови доступу зрізів — одні на спробу: відсів «потрібне підтвердження» в плані й рішення
            // обробника питають про ті самі екземпляри (обидва — поза транзакцією запису; під блокуванням обробник читає
            // своє заново). Нова спроба (гонка за рядок) — нові умови.
            // Пряме конструювання в старих тестах передає access = null — тоді без повторного використання умов.
            using (access?.ReuseSliceContexts())
            {
                await PlanAsync(pending, ct).ConfigureAwait(false);

                foreach (var target in pending.Where(t => t.Pending))
                {
                    var plan = target.Plan!;
                    if (plan.Rows.Count == 0)
                    {
                        target.Written = new IntegrationWriteResult(
                            0, plan.Kept, plan.AwaitingConfirmation, Rejected: RejectedOf(plan), SkippedClosedPeriod: ClosedOf(plan));
                        continue;
                    }

                    writing.Add(target);
                }

                if (writing.Count == 0)
                {
                    return;
                }

                outcomes = await patch
                    .HandleManyAsync(
                        [.. writing.Select(t => new PatchCellsRequest(
                            t.TableInstanceId, t.PeriodKey.Value, Ecr.Application.Documents.CellChangeOrigins.Integration, t.Plan!.Rows))],
                        ct)
                    .ConfigureAwait(false);
            }

            var raced = new List<Target>();
            var anyRace = false;
            for (var i = 0; i < writing.Count; i++)
            {
                var target = writing[i];
                var plan = target.Plan!;

                if (outcomes[i].Refusal is not { } refusal)
                {
                    target.Written = new IntegrationWriteResult(
                        plan.Applied, plan.Kept, plan.AwaitingConfirmation, Rejected: RejectedOf(plan), SkippedClosedPeriod: ClosedOf(plan));
                    continue;
                }

                if (refusal is EcrException ex && (IsRowRace(ex) || IsCreatedMeanwhile(ex)))
                {
                    anyRace = true;
                    if (attempt >= MaxAttempts)
                    {
                        target.Written = new IntegrationWriteResult(
                            0,
                            plan.Kept,
                            plan.AwaitingConfirmation,
                            [.. plan.Rows.SelectMany(r => r.Cells.Select(c => $"{r.RowKey}:{c.ColumnCode}"))],
                            RejectedOf(plan),
                            ClosedOf(plan));
                        continue;
                    }

                    raced.Add(target);
                    continue;
                }

                target.Failure = refusal;
            }

            if (anyRace)
            {
                // ⚠ Відкинутий батч міг лишити в трекері контексту зміни, яких
                // у базі вже немає (транзакцію запису відкочено), — наступна
                // спроба не має їх дописувати.
                db.ChangeTracker.Clear();
            }

            pending = raced;
        }
    }

    private static List<string>? RejectedOf(WritePlan plan) => plan.Rejected.Count == 0 ? null : plan.Rejected;

    private static List<string>? ClosedOf(WritePlan plan) => plan.SkippedClosed.Count == 0 ? null : plan.SkippedClosed;

    /// <summary>
    /// Екземпляр, його живі колонки й маршрутизація Q-17. Один екземпляр — ті самі два запити, що й доти; пакет —
    /// по одному на пакет.
    /// </summary>
    /// <remarks>
    /// ⚠ Коди колонок беруться з опису таблиці, а не з мапінгу: мапінг
    /// зберігає `ColumnDefId`, а шлях запису адресує КОДОМ. Переклад робимо
    /// тут і в межах ЦІЄЇ таблиці — саме звуження до таблиці й було
    /// виправленням `A7-27`.
    /// </remarks>
    private async Task ResolveTargetsAsync(List<Target> targets, CancellationToken ct)
    {
        Dictionary<long, (int TableDefId, long DocumentId, long? SheetCopyId, int PeriodKey)> found;
        if (targets.Count == 1)
        {
            var only = targets[0];
            var one = await db.TableInstances
                .AsNoTracking()
                .Where(t => t.Id == only.TableInstanceId && t.PeriodKeyValue == only.PeriodKey.Value)
                .Select(t => new { t.Id, t.TableDefId, t.DocumentId, t.SheetCopyId, t.PeriodKeyValue })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            found = one is null ? [] : new() { [one.Id] = (one.TableDefId, one.DocumentId, one.SheetCopyId, one.PeriodKeyValue) };
        }
        else
        {
            var ids = targets.Select(t => t.TableInstanceId).ToList();
            var periods = targets.Select(t => t.PeriodKey.Value).Distinct().ToList();
            found = await db.TableInstances
                .AsNoTracking()
                .Where(t => periods.Contains(t.PeriodKeyValue) && ids.Contains(t.Id))
                .Select(t => new { t.Id, t.TableDefId, t.DocumentId, t.SheetCopyId, t.PeriodKeyValue })
                .ToDictionaryAsync(t => t.Id, t => (t.TableDefId, t.DocumentId, t.SheetCopyId, t.PeriodKeyValue), ct)
                .ConfigureAwait(false);
        }

        foreach (var target in targets)
        {
            if (!found.TryGetValue(target.TableInstanceId, out var instance) || instance.PeriodKey != target.PeriodKey.Value)
            {
                target.Failure = new InvalidOperationException(
                    $"Екземпляра таблиці {target.TableInstanceId} за період {target.PeriodKey.Value} не існує.");
                continue;
            }

            // ⛔ RS (Q5): інтеграція пише лише в оригінал аркуша. Адресати (MaterializationTargets, SourceEventSyncJob)
            // копій не містять; екземпляр копії тут — помилка викликача, і мовчки писати в копію не можна.
            if (instance.SheetCopyId is not null)
            {
                target.Failure = new InvalidOperationException(
                    $"Екземпляр таблиці {target.TableInstanceId} належить копії аркуша {instance.SheetCopyId}: інтеграція пише лише в оригінал.");
                continue;
            }

            target.TableDefId = instance.TableDefId;
            target.DocumentId = instance.DocumentId;
        }

        var live = targets.Where(t => t.Pending).ToList();
        var tableIds = live.Select(t => t.TableDefId).Distinct().ToList();
        if (tableIds.Count == 0)
        {
            return;
        }

        var columns = tableIds.Count == 1
            ? await db.ColumnDefs
                .AsNoTracking()
                .Where(c => c.TableDefId == tableIds[0] && !c.IsDeleted)
                .ToListAsync(ct)
                .ConfigureAwait(false)
            : await db.ColumnDefs
                .AsNoTracking()
                .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted)
                .ToListAsync(ct)
                .ConfigureAwait(false);

        var byTable = columns.GroupBy(c => c.TableDefId).ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Id));
        foreach (var target in live)
        {
            target.ColumnById = byTable.GetValueOrDefault(target.TableDefId) ?? [];
            target.Routing = await RoutingAsync(target.DocumentId, target.TableDefId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Те, що піде в обробник за одну спробу, і те, що лишено.</summary>
    private sealed record WritePlan(
        List<PatchRow> Rows,
        List<string> Kept,
        int Applied,
        List<string> AwaitingConfirmation,
        List<string> Rejected,
        List<string> SkippedClosed);

    /// <summary>Маршрутизація Q-17 таблиці: опис таблиці й документ місячного проєкту.</summary>
    private sealed record Routing(TableDef Table, MonthRoutingDocument Document);

    /// <summary>
    /// Рядок, якого не було, створили між читанням обробника і вставкою:
    /// <c>UQ_TableRow_Key</c> не пускає дубль, і <c>RowStore</c> дає
    /// <c>ECR-ROW-0409</c> <c>rowKeyExists</c> (однина — один новий рядок у батчі).
    /// </summary>
    /// <remarks>
    /// ⛔ RC15: і для комірок збору. Раніше повтор тут був лише для рядків подій; дві задачі матеріалізації,
    /// що одночасно створюють той самий динамічний рядок (`SRC_GEN1`), програвша падала винятком без запису.
    /// Повтор безпечний: <c>PlanAsync</c> перечитує рядки і пише в НАЯВНИЙ (версія), а не створює.
    /// </remarks>
    private static bool IsCreatedMeanwhile(EcrException ex)
        => string.Equals(ex.ErrorCode, ErrorCodes.RowDuplicate, StringComparison.Ordinal)
           && ex.Details?.GetValueOrDefault("messageKey") is "err.ECR-ROW-0409.rowKeyExists";

    /// <summary>
    /// Чи це гонка за рядок, яку знімає перечитування: версію змінили
    /// (<c>ECR-CELL-0409</c>) або рядок, якого не було, щойно створили
    /// (<c>ECR-ROW-0409</c> «ключі вже існують»).
    /// </summary>
    private static bool IsRowRace(EcrException ex)
        => string.Equals(ex.ErrorCode, ErrorCodes.CellConflict, StringComparison.Ordinal)
           || (string.Equals(ex.ErrorCode, ErrorCodes.RowDuplicate, StringComparison.Ordinal)
               && ex.Details?.GetValueOrDefault("messageKey") is "err.ECR-ROW-0409.rowKeysExist");

    /// <summary>Будує батч кожного екземпляра за ПОТОЧНИМ станом таблиці.</summary>
    /// <remarks>
    /// ⛔ Порядок читань — частина правила <c>D-118</c>, а не стиль. Спершу
    /// ВЕРСІЇ рядків, потім правки людини, потім значення. Людина, що встигла
    /// до читання версій, видна в журналі; людина, що встигла після, змінила
    /// версію рядка, і обробник відхилить батч (<c>ECR-CELL-0409</c>) — а
    /// повтор уже побачить її правку. Навпаки (журнал, потім версії) лишало б
    /// вікно, у якому правку людини мовчки затирає інтеграція.
    /// <para>
    /// ✎ D-603 (пакет): той самий порядок для всього пакета — кожне читання (рядки, позначки, значення, рішення доступу)
    /// одне на пакет; відмова плану одного екземпляра — його наслідок, а не пакета.
    /// </para>
    /// </remarks>
    private async Task PlanAsync(List<Target> targets, CancellationToken ct)
    {
        // 1. Версії рядків.
        if (targets.Count == 1)
        {
            var only = targets[0];
            only.Existing = (await rowStore.GetRowsAsync(only.TableInstanceId, only.PeriodKey, ct).ConfigureAwait(false))
                .ToDictionary(r => r.RowKey, StringComparer.Ordinal);
        }
        else
        {
            foreach (var byPeriod in targets.GroupBy(t => t.PeriodKey))
            {
                var rows = await rowStore
                    .GetRowsBatchAsync([.. byPeriod.Select(t => t.TableInstanceId)], byPeriod.Key, ct)
                    .ConfigureAwait(false);
                foreach (var target in byPeriod)
                {
                    target.Existing = rows.GetValueOrDefault(target.TableInstanceId, Array.Empty<RowState>())
                        .ToDictionary(r => r.RowKey, StringComparer.Ordinal);
                }
            }
        }

        // 2. Правки людини (журнал) — лише екземплярам, де є комірки не під прив'язкою PI.
        // ✎ D-603: батч лише з комірок під прив'язкою PI журнал правок не читає зовсім — він їм не суддя.
        var manual = new Dictionary<Target, HashSet<string>>();
        foreach (var target in targets)
        {
            await PlanStepAsync(target, async () =>
                manual[target] = target.Cells.All(c => c.Governed)
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : target.Routing is not null
                        ? await ManualCellsRoutedAsync(target.DocumentId, target.Routing.Table.Id, target.PeriodKey, ct).ConfigureAwait(false)
                        : await ManualCellsAsync(target.DocumentId, target.TableInstanceId, target.PeriodKey, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        // 3. Позначки ручного значення (D-603) — один запит на період пакета.
        var overridden = await OverriddenCellsAsync([.. targets.Where(t => t.Pending)], ct).ConfigureAwait(false);

        var candidates = new Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>>();
        var kept = new Dictionary<Target, List<string>>();
        foreach (var target in targets.Where(t => t.Pending))
        {
            var keptOfTarget = new List<string>();
            candidates[target] = KeepManual(
                target.Cells, target.ColumnById, manual[target], keptOfTarget, overridden.GetValueOrDefault(target) ?? []);
            kept[target] = keptOfTarget;
        }

        // 4. Чинні значення: без маршрутизації — одним читанням на пакет; з нею — логічний зріз екземпляра.
        var current = await CurrentValuesAsync([.. targets.Where(t => t.Pending && t.Routing is null)], candidates, ct)
            .ConfigureAwait(false);

        var changedOf = new Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>>();
        var closedOf = new Dictionary<Target, List<string>>();
        var rejectedOf = new Dictionary<Target, HashSet<string>>();
        foreach (var target in targets.Where(t => t.Pending))
        {
            await PlanStepAsync(target, async () =>
            {
                var values = target.Routing is null
                    ? current
                    : await LogicalValuesAsync(target.TableInstanceId, target.PeriodKey, ct).ConfigureAwait(false);

                // ⚠ D-462: очищення (Value = null) рядка, якого ще немає, — не запис: створювати рядок заради порожнечі не можна.
                var changed = candidates[target]
                    .Where(c => target.Existing.TryGetValue(c.Cell.RowKey, out var row)
                        ? !Unchanged(c.Cell, c.Column, row.Id, target.PeriodKey, values)
                        : c.Cell.Value is not null)
                    .ToList();

                var skippedClosed = target.Routing is null
                    ? []
                    : await ClosedOwnersAsync(target.Routing, target.PeriodKey, changed, ct).ConfigureAwait(false);

                if (skippedClosed.Count > 0)
                {
                    var skipped = skippedClosed.Select(c => c[..c.LastIndexOf('@')]).ToHashSet(StringComparer.Ordinal);
                    changed = [.. changed.Where(c => !skipped.Contains($"{c.Cell.RowKey}:{c.Column.Code}"))];
                }

                var rejected = target.RowsOf is null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : await RejectedValuesAsync(target.RowsOf.DocumentId, target.PeriodKey, changed, ct).ConfigureAwait(false);

                if (rejected.Count > 0)
                {
                    changed = [.. changed.Where(c => !rejected.Contains($"{c.Cell.RowKey}:{c.Column.Code}"))];
                }

                changedOf[target] = changed;
                closedOf[target] = skippedClosed;
                rejectedOf[target] = rejected;
            }).ConfigureAwait(false);
        }

        // 5. Підтвердження людини (ФВ-2.16) — двома пакетними рішеннями служби доступу.
        var awaitingOf = await AwaitingConfirmationAsync([.. targets.Where(t => t.Pending)], changedOf, ct).ConfigureAwait(false);

        foreach (var target in targets.Where(t => t.Pending))
        {
            var awaiting = awaitingOf.GetValueOrDefault(target) ?? [];
            var rows = new List<PatchRow>();
            var applied = 0;

            foreach (var group in changedOf[target].GroupBy(c => c.Cell.RowKey, StringComparer.Ordinal))
            {
                target.Existing.TryGetValue(group.Key, out var row);

                var patchCells = group
                    .Where(c => !awaiting.Contains($"{c.Cell.RowKey}:{c.Column.Code}"))
                    .Select(c => new PatchCell(c.Column.Code, c.Cell.Value))
                    .ToList();

                if (patchCells.Count == 0)
                {
                    continue;
                }

                // ⚠ Наявний рядок — з його версією (оновлення), відсутній — `null`
                // (створення, R-B2): рядок-адресат описаний у шаблоні, і його
                // поява — не конфлікт.
                rows.Add(new PatchRow(group.Key, BaseVersion: row?.RowVersion, patchCells));
                applied += patchCells.Count;
            }

            target.Plan = new WritePlan(
                rows,
                kept[target],
                applied,
                [.. awaiting.Order(StringComparer.Ordinal)],
                [.. rejectedOf[target].Order(StringComparer.Ordinal)],
                closedOf[target]);
        }
    }

    /// <summary>Крок плану одного екземпляра: відмова — наслідок екземпляра (поштучний виклик її кидає далі).</summary>
    private static async Task PlanStepAsync(Target target, Func<Task> step)
    {
        if (!target.Pending)
        {
            return;
        }

        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            target.Failure = ex;
        }
    }

    /// <summary>
    /// D-462 (Q-17, варіант A рішення власника продукту): змінені комірки колонок, чий власник — інший і ЗАКРИТИЙ
    /// період (якір року): <c>rowKey:columnCode@periodKey</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Обробник запису відхиляє батч ЦІЛКОМ, якщо хоч одна комірка лягає в закритий період власника, — і
    /// матеріалізація відкритого місяця падала через одну колонку закритого якоря. Тепер такі комірки знімаються з
    /// батча до обробника (решта пишеться), а задача кладе подію в журнал покриття. Значень у переліку немає.
    /// <para>
    /// ✎ recalc-window (рішення 9-A, план «вікно проєкту» §6 п. 8): «закритий» — за ПРАВИЛОМ ШАБЛОНУ документа
    /// (<see cref="IPeriodStore.FindPeriodStatesAsync"/>: чинний стан на годиннику, вікно шаблону в проєкті, виняток
    /// «місяць відкрито для документа»), а не за збереженим <c>doc.Period.State</c> проєкту. Доти: шаблон із власним
    /// (вужчим) правилом уже закрив місяць, а стан проєкту ще <c>Grace</c> — комірки лишались у батчі, обробник запису
    /// відхиляв його цілком, і матеріалізація відкритого місяця падала; і навпаки — місяць, відкритий для документа
    /// винятком, знімався з батча, хоч обробник його прийняв би. Запит — один, як і доти.
    /// </para>
    /// </remarks>
    private async Task<List<string>> ClosedOwnersAsync(
        Routing routing, PeriodKey periodKey, List<(PlannedCell Cell, ColumnDef Column)> changed, CancellationToken ct)
    {
        var owners = new Dictionary<int, PeriodKey>();
        foreach (var column in changed.Select(c => c.Column).DistinctBy(c => c.Id))
        {
            var owner = await monthRouter!
                .OwnerPeriodAsync(routing.Document, routing.Table, column, periodKey, ct)
                .ConfigureAwait(false);
            if (owner != periodKey)
            {
                owners[column.Id] = owner;
            }
        }

        if (owners.Count == 0)
        {
            return [];
        }

        var keys = owners.Values.Select(o => o.Value).Distinct().ToList();
        var closedKeys = periods is not null
            ? (await periods.FindPeriodStatesAsync(routing.Document.DocumentId, keys, ct).ConfigureAwait(false))
                .Where(s => s.Value == PeriodState.Closed)
                .Select(s => s.Key)
                .ToHashSet()
            : (await db.Periods.AsNoTracking()
                .Where(p => p.ProjectId == routing.Document.ProjectId && keys.Contains(p.PeriodKeyValue)
                            && p.State == PeriodState.Closed)
                .Select(p => p.PeriodKeyValue)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();

        return
        [
            .. changed
                .Where(c => owners.TryGetValue(c.Column.Id, out var owner) && closedKeys.Contains(owner.Value))
                .Select(c => c.Cell.RowKey + ":" + c.Column.Code + "@"
                             + owners[c.Column.Id].Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Order(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Змінені значення рядків, яких колонка не прийме: <c>rowKey:columnCode</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Запис довідника має належати довіднику КОЛОНКИ і бути в обігу — ті
    /// самі умови, якими обробник відхиляє батч (<c>C7</c>, <c>ECR-CELL-4223</c>:
    /// чужий, відсутній, видалений, вимкнений, нечинний на останній день
    /// періоду), і та сама проєкція (<see cref="RegistryStore.FindEntryStandingsAsync"/>).
    /// Правила не підміняються: обробник перевірить ще раз; тут відсіюється
    /// лише те, на чому він відхилив би ВЕСЬ батч подій через одну.
    ///
    /// ⚠ Лише змінені значення: те саме, що вже стоїть у комірці, обробник
    /// пропускає без перевірки (<c>C7</c>), а до нього воно й не доходить.
    ///
    /// ⚠ Вид значення й тип колонки: <see cref="IntegrationValueKind.Lookup"/> —
    /// лише в колонку <c>Lookup</c> і навпаки (Id запису й число однаково цілі,
    /// і в числовій колонці Id записався б мовчки); решту розбирає
    /// <see cref="CellValueReader.Read"/> — той самий розбір, що в обробнику.
    /// </remarks>
    private async Task<HashSet<string>> RejectedValuesAsync(
        long documentId,
        PeriodKey periodKey,
        List<(PlannedCell Cell, ColumnDef Column)> changed,
        CancellationToken ct)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var lookups = new List<(string Address, long EntryId, int? RegistryDefId)>();

        foreach (var (cell, column) in changed)
        {
            var address = $"{cell.RowKey}:{column.Code}";

            var isLookup = cell.Kind == IntegrationValueKind.Lookup;

            if (isLookup != (column.DataType == CellDataType.Lookup) || !Readable(cell, column))
            {
                rejected.Add(address);
                continue;
            }

            if (isLookup)
            {
                lookups.Add((address, (long)cell.Value!, column.LookupRegistryDefId));
            }
        }

        if (lookups.Count == 0)
        {
            return rejected;
        }

        var standings = (await new RegistryStore(db)
                .FindEntryStandingsAsync([.. lookups.Select(l => l.EntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(s => s.Id);

        // Дата чинності — останній день періоду: D-158, як в обробнику, пікері й OrphanScanner.
        var bounds = await new PeriodStore(db)
            .FindPeriodBoundsAsync(documentId, periodKey.Value, ct)
            .ConfigureAwait(false);

        // PRMG: знімок груп оновлюється лише при незбігу реєстру (Land - недосяжно).
        await Application.Permits.Groups.LookupTargetMatcher.EnsureFreshOnMismatchAsync(
            groups,
            lookups.Where(l => standings.ContainsKey(l.EntryId)).Select(l => (l.RegistryDefId, standings[l.EntryId].RegistryDefId)),
            ct).ConfigureAwait(false);

        foreach (var (address, entryId, registryDefId) in lookups)
        {
            // ⚠ Без профілю (null): Deny реєстру запису тут не відсіюється - запис від імені інтеграції; обробник
            // PatchCells перевіряє ще раз із профілем виконавця (S18).
            if (!standings.TryGetValue(entryId, out var standing)
                || !Application.Permits.Groups.LookupTargetMatcher.Belongs(groups, null, registryDefId, standing.RegistryDefId)
                || standing.IsDeleted
                || !standing.IsActive
                || (bounds is { } period && !standing.IsValidOn(period.PeriodEnd)))
            {
                rejected.Add(address);
            }
        }

        return rejected;
    }

    /// <summary>Чи розбере колонка значення (<see cref="CellValueReader.Read"/>).</summary>
    private static bool Readable(PlannedCell cell, ColumnDef column)
    {
        try
        {
            _ = CellValueReader.Read(cell.Value, column);
            return true;
        }
        catch (EcrException)
        {
            return false;
        }
    }

    /// <summary>
    /// Відсів того, що лишається за людиною (<c>D-118</c>): повертає кандидатів
    /// на запис, а лишене дописує в <paramref name="kept"/> (<c>rowKey:columnCode</c>).
    /// </summary>
    /// <param name="cells">Значення для запису.</param>
    /// <param name="columnById">Живі колонки таблиці.</param>
    /// <param name="manual">Комірки з останньою правкою людини (<see cref="ManualCellsAsync"/>).</param>
    /// <param name="kept">Лишене за людиною.</param>
    /// <param name="overridden">✎ D-603: комірки з позначкою ручного значення (<see cref="OverriddenCellsAsync"/>).</param>
    /// <remarks>
    /// ⛔ Один помічник на обидва методи порту — і комірки збору, і рядки
    /// подій. Два відсіви одного правила розійшлися б так само, як розійшлася
    /// адресація двох шляхів запису (<c>A7-27</c>).
    /// </remarks>
    private static List<(PlannedCell Cell, ColumnDef Column)> KeepManual(
        IReadOnlyList<PlannedCell> cells,
        Dictionary<int, ColumnDef> columnById,
        HashSet<string> manual,
        List<string> kept,
        HashSet<string> overridden)
    {
        var candidates = new List<(PlannedCell Cell, ColumnDef Column)>();

        foreach (var cell in cells)
        {
            if (!columnById.TryGetValue(cell.ColumnDefId, out var column))
            {
                // Колонки немає серед живих колонок цієї таблиці. Мапінги
                // чужих таблиць сюди вже не доходять (задача звужує їх до
                // таблиці екземпляра, суміжне D16-03), тож лишається
                // видалена колонка — помилка конфігурації, і мовчати про
                // неї не можна, але й падати посеред перенесення теж.
                kept.Add($"{cell.RowKey}:columnDef={cell.ColumnDefId}");
                continue;
            }

            // ⛔ Комірки, що їх правила людина, не чіпаємо (`D-118`). Ознака —
            // походження останньої зміни в журналі комірок: `UserEdit` (сітка)
            // і `Import` (книга Excel, D2-01) означають свідоме рішення, і
            // інтеграція не має права його стерти.
            //
            // ✎ D-603: комірку під прив'язкою PI (`Governed`) судить ЛИШЕ позначка ручного значення
            // (`doc.CellFormulaOverride`): журнал тут бреше — людина, що стерла ручне значення, лишає останній
            // запис людським, і PI не повернувся б ніколи.
            var address = $"{cell.RowKey}:{column.Code}";
            if (cell.Governed ? overridden.Contains(address) : manual.Contains(address))
            {
                kept.Add(address);
                continue;
            }

            // ⛔ Z2-01: число межі (згортка, конверсія, точка події) — обчислене, а не введене: до `Scale`
            // колонки (не більше 16) ДО відсіву незмінних і до обробника (<see cref="IntegrationValueScale"/>).
            // Інакше колонка зі `Scale = 3` відхиляла `1.3333333333333333` (`ValidateValue` п. 7), обробник —
            // увесь батч таблиці, а порівняння з чинним значенням бачило б «зміну» на кожному прогоні.
            candidates.Add((cell.Value is null ? cell : cell with { Value = IntegrationValueScale.ToColumn(cell.Value, column) }, column));
        }

        return candidates;
    }

    /// <summary>
    /// ✎ D-603: комірки під прив'язкою PI (<see cref="PlannedCell.Governed"/>) з позначкою ручного значення
    /// (<c>doc.CellFormulaOverride</c>, будь-якого виду): <c>rowKey:columnCode</c> кожного екземпляра.
    /// </summary>
    /// <remarks>
    /// ⚠ Читається ПІСЛЯ версій рядків (порядок <see cref="PlanAsync"/>): позначку, поставлену після читання, супроводжує
    /// запис людини в рядок — версія змінилася, обробник відхилить батч, повтор побачить позначку. Нуль запитів, якщо
    /// керованих комірок немає або їхніх рядків ще немає (позначка без рядка неможлива). Пошук — за PK
    /// <c>(PeriodKey, TableRowId, ColumnDefId)</c>; пакет — один запит на період.
    /// </remarks>
    private async Task<Dictionary<Target, HashSet<string>>> OverriddenCellsAsync(List<Target> targets, CancellationToken ct)
    {
        var result = targets.ToDictionary(t => t, _ => new HashSet<string>(StringComparer.Ordinal));

        foreach (var byPeriod in targets.GroupBy(t => t.PeriodKey))
        {
            var rowIds = byPeriod
                .SelectMany(t => t.Cells
                    .Where(c => c.Governed && t.Existing.ContainsKey(c.RowKey))
                    .Select(c => t.Existing[c.RowKey].Id))
                .Distinct()
                .ToList();

            if (rowIds.Count == 0)
            {
                continue;
            }

            var periodValue = byPeriod.Key.Value;
            var marks = await db.CellFormulaOverrides
                .AsNoTracking()
                .Where(o => o.PeriodKeyValue == periodValue && rowIds.Contains(o.TableRowId))
                .Select(o => new { o.TableRowId, o.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var ownerOfRow = byPeriod
                .SelectMany(t => t.Existing.Values.Select(r => (r.Id, Target: t, r.RowKey)))
                .ToDictionary(r => r.Id, r => (r.Target, r.RowKey));
            foreach (var mark in marks)
            {
                if (ownerOfRow.TryGetValue(mark.TableRowId, out var owner)
                    && owner.Target.ColumnById.TryGetValue(mark.ColumnDefId, out var column))
                {
                    result[owner.Target].Add($"{owner.RowKey}:{column.Code}");
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Комірки, запис у які правило періоду дозволяє лише з підтвердженням
    /// людини (<c>ФВ-2.16</c>, <c>AllowWithConfirmation</c>): <c>rowKey:columnCode</c> кожного екземпляра.
    /// </summary>
    /// <remarks>
    /// ⛔ Підтвердження — дія людини, а інтеграція підтверджувати не може і не
    /// повинна: запис у таку комірку від технічного запису означав би
    /// автоматичне підтвердження, якого ніхто не давав. Тому такі комірки НЕ
    /// пишуться, а повертаються окремим переліком — задача кладе їх у журнал
    /// покриття (<c>D-118</c>: «зібрано, але не записано» — не мовчки).
    ///
    /// ⚠ Питаємо ту саму службу доступу з тим самим профілем, яким рішення
    /// ухвалить обробник запису, — не повторюємо правила тут. Решту відмов
    /// (закритий період, поданий аркуш, обчислювана колонка) дає обробник, як
    /// і доти: тут відсіюється лише те, що обробник ДОЗВОЛИВ би без
    /// підтвердження, якого не було.
    ///
    /// ⚠ Нуль запитів, коли писати нічого: сторож області мапінгів
    /// (<c>MaterializeMappingScopeTests</c>) ганяє патчер без служб доступу.
    /// ✎ D-603 (пакет): один екземпляр — поштучні рішення, як і доти; кілька — два пакетні рішення на виклик.
    /// </remarks>
    private async Task<Dictionary<Target, HashSet<string>>> AwaitingConfirmationAsync(
        List<Target> targets,
        Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>> changedOf,
        CancellationToken ct)
    {
        var result = new Dictionary<Target, HashSet<string>>();
        var asking = targets.Where(t => changedOf.TryGetValue(t, out var changed) && changed.Count > 0).ToList();

        if (asking.Count == 0)
        {
            return result;
        }

        var userId = currentUser.UserId
                     ?? throw new InvalidOperationException(
                         "Запис інтеграції поза задачею: автора немає (IntegrationActor.EnterAsync не викликано).");

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        var inExistingOf = asking.ToDictionary(
            t => t,
            t => changedOf[t]
                .Where(c => t.Existing.ContainsKey(c.Cell.RowKey))
                .Select(c => (c.Cell.RowKey, c.Column.Code, Address: new CellAddress(t.PeriodKey, t.Existing[c.Cell.RowKey].Id, c.Column.Id)))
                .ToList());
        var inNewOf = asking.ToDictionary(
            t => t, t => changedOf[t].Where(c => !t.Existing.ContainsKey(c.Cell.RowKey)).ToList());

        Dictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>> cellDecisions = [];
        Dictionary<long, IReadOnlyDictionary<string, NewRowAccess>> rowDecisions = [];

        if (asking.Count == 1)
        {
            var only = asking[0];
            if (inExistingOf[only].Count > 0)
            {
                cellDecisions[only.TableInstanceId] = await access
                    .CanEditCellsAsync(
                        profile, only.TableInstanceId, only.PeriodKey, [.. inExistingOf[only].Select(c => c.Address).Distinct()], ct)
                    .ConfigureAwait(false);
            }

            if (inNewOf[only].Count > 0)
            {
                rowDecisions[only.TableInstanceId] = await access
                    .CanCreateRowsAsync(
                        profile, only.TableInstanceId, [.. inNewOf[only].Select(c => c.Cell.RowKey).Distinct(StringComparer.Ordinal)], ct)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            var cellRequests = asking
                .Where(t => inExistingOf[t].Count > 0)
                .Select(t => new CellsAccessRequest(
                    t.TableInstanceId, t.PeriodKey, [.. inExistingOf[t].Select(c => c.Address).Distinct()]))
                .ToList();
            if (cellRequests.Count > 0)
            {
                foreach (var (id, decisions) in await access.CanEditCellsBatchAsync(profile, cellRequests, ct).ConfigureAwait(false))
                {
                    cellDecisions[id] = decisions;
                }
            }

            var rowRequests = asking
                .Where(t => inNewOf[t].Count > 0)
                .ToDictionary(
                    t => t.TableInstanceId,
                    IReadOnlyCollection<string> (t) => [.. inNewOf[t].Select(c => c.Cell.RowKey).Distinct(StringComparer.Ordinal)]);
            if (rowRequests.Count > 0)
            {
                foreach (var (id, decisions) in await access.CanCreateRowsBatchAsync(profile, rowRequests, ct).ConfigureAwait(false))
                {
                    rowDecisions[id] = decisions;
                }
            }
        }

        foreach (var target in asking)
        {
            var awaiting = new HashSet<string>(StringComparer.Ordinal);

            if (cellDecisions.TryGetValue(target.TableInstanceId, out var decisions))
            {
                foreach (var (rowKey, code, address) in inExistingOf[target])
                {
                    if (decisions.TryGetValue(address, out var decision) && decision.RequiresConfirmation)
                    {
                        awaiting.Add($"{rowKey}:{code}");
                    }
                }
            }

            if (rowDecisions.TryGetValue(target.TableInstanceId, out var rows))
            {
                foreach (var (cell, column) in inNewOf[target])
                {
                    if (rows.TryGetValue(cell.RowKey, out var row)
                        && row.Columns.TryGetValue(column.Id, out var decision)
                        && decision.RequiresConfirmation)
                    {
                        awaiting.Add($"{cell.RowKey}:{column.Code}");
                    }
                }
            }

            result[target] = awaiting;
        }

        return result;
    }

    /// <summary>Чинні значення комірок-кандидатів у наявних рядках — одним читанням на виклик.</summary>
    private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> CurrentValuesAsync(
        List<Target> targets,
        Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>> candidates,
        CancellationToken ct)
    {
        var addresses = targets
            .SelectMany(t => candidates[t]
                .Where(c => t.Existing.ContainsKey(c.Cell.RowKey))
                .Select(c => new CellAddress(t.PeriodKey, t.Existing[c.Cell.RowKey].Id, c.Column.Id)))
            .Distinct()
            .ToList();

        return addresses.Count == 0
            ? new Dictionary<CellAddress, CellValueData>()
            : await cellStore.ReadCellsAsync(addresses, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Чи застосовна до таблиці маршрутизація Q-17 (<c>Collection:MonthColumnRouting</c>, таблиця
    /// <c>MonthsInColumns</c>, документ місячного проєкту).
    /// </summary>
    /// <remarks>
    /// ⚠ Прапор вимкнено — жодного звернення до бази (як і решта споживачів роутера).
    /// </remarks>
    private async Task<Routing?> RoutingAsync(long documentId, int tableDefId, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true })
        {
            return null;
        }

        var table = await db.TableDefs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tableDefId, ct).ConfigureAwait(false);

        if (table is null || !monthRouter.AppliesToTable(table))
        {
            return null;
        }

        return await monthRouter.GetDocumentAsync(documentId, ct).ConfigureAwait(false) is { } document
            ? new Routing(table, document)
            : null;
    }

    /// <summary>
    /// Чинні значення таблиці так, як їх бачить людина: ЛОГІЧНИЙ зріз (Q-17) — введені комірки колонок із чужим
    /// власником узято з екземпляра-власника, на ідентифікаторах рядків екземпляра запиту (D-462).
    /// </summary>
    /// <remarks>
    /// ⛔ Фізичне читання за адресами екземпляра запиту (<see cref="CurrentValuesAsync"/>) для такої колонки не
    /// бачить нічого — і незмінне значення щопрогону «змінювалося»: запис, «дотик» рядка і перерахунок на
    /// кожен збір. Зріз читає <c>MonthRoutedCellStore</c> тим самим правилом, що й сітка.
    /// </remarks>
    private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> LogicalValuesAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var slice = await cellStore.ReadSliceAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);

        var values = new Dictionary<CellAddress, CellValueData>(slice.Count);
        foreach (var record in slice)
        {
            values[new CellAddress(periodKey, record.Address.TableRowId, record.Address.ColumnDefId)] = record.Value;
        }

        return values;
    }

    /// <summary>Чи збіглося б записане значення з чинним.</summary>
    /// <remarks>
    /// ⚠ Порівняння — тим самим критерієм, яким обробник вирішує «зміни не
    /// було» для журналу (`U-22`): значення, розібране за колонкою
    /// (<see cref="CellValueReader.Read"/>), дорівнює збереженому як запис,
    /// включно з <c>IsCalculated</c> і <c>IsEmpty</c>. Значення, яке колонка не
    /// приймає, — «змінене»: відмову з причиною має дати обробник, а не
    /// мовчазний пропуск тут.
    /// </remarks>
    private static bool Unchanged(
        PlannedCell cell,
        ColumnDef column,
        long rowId,
        PeriodKey periodKey,
        IReadOnlyDictionary<CellAddress, CellValueData> current)
    {
        var found = current.TryGetValue(new CellAddress(periodKey, rowId, column.Id), out var stored);

        // ⚠ D-462: очищення — «незмінне», якщо комірки немає або вона вже порожня (інакше щопрогону запис і перерахунок).
        if (cell.Value is null)
        {
            return !found || stored!.IsEmpty;
        }

        if (!found)
        {
            return false;
        }

        try
        {
            return CellValueReader.Read(cell.Value, column) == stored;
        }
        catch (EcrException)
        {
            return false;
        }
    }

    /// <summary>
    /// Текст запиту «комірки, останню зміну яких зробила людина» — бойовий, його ж міряє тест.
    /// </summary>
    /// <remarks>
    /// ⛔ R5-Q1-01: <c>c.DocumentId = @document</c> — провідна колонка <c>IX_CellChange_Cell
    /// (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)</c>. Без неї жоден індекс
    /// <c>aud.CellChange</c> не давав seek (PK — <c>(ChangedAt, Id)</c>, партиції за <c>ChangedAt</c>),
    /// і запит сканував УВЕСЬ журнал аудиту системи на кожен запис інтеграції, кожну спробу повтору
    /// й кожну комірку поштучного фолбеку. Семантика та сама: журнал рядка екземпляра завжди
    /// належить документу екземпляра, а з'єднання з <c>r.Id</c> і раніше відкидало аудит
    /// видалених/перестворених рядків.
    /// </remarks>
    public const string ManualCellsSql = $"""
        WITH last_change AS (
            SELECT c.RowKey, c.ColumnDefId, c.Origin,
                   ROW_NUMBER() OVER (PARTITION BY c.RowKey, c.ColumnDefId
                                          ORDER BY c.ChangedAt DESC, c.Id DESC) AS rn
              FROM doc.TableRow AS r
              JOIN aud.CellChange AS c
                ON c.DocumentId = @document
               AND c.TableRowId = r.Id
               AND c.PeriodKey = r.PeriodKey
             WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance
        )
        SELECT lc.RowKey, cd.Code
          FROM last_change AS lc
          JOIN cfg.ColumnDef AS cd ON cd.Id = lc.ColumnDefId
         WHERE lc.rn = 1 AND lc.Origin IN ({CellChangeOrigins.HumanOriginsSql});
        """;

    /// <summary>
    /// Те саме для таблиці з маршрутизацією Q-17 (D-462): журнал комірок УСІХ екземплярів цієї таблиці документа
    /// в році періоду — правка людини колонки з чужим власником лежить на фізичній адресі власника.
    /// </summary>
    /// <remarks>
    /// ⚠ Остання зміна (рядок, колонка) — серед усіх екземплярів року: у колонки один власник, а фізичні копії
    /// в інших екземплярах (дані до ввімкнення маршрутизації) старші за його записи.
    /// </remarks>
    public const string ManualCellsRoutedSql = $"""
        WITH last_change AS (
            SELECT c.RowKey, c.ColumnDefId, c.Origin,
                   ROW_NUMBER() OVER (PARTITION BY c.RowKey, c.ColumnDefId
                                          ORDER BY c.ChangedAt DESC, c.Id DESC) AS rn
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r
                ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN aud.CellChange AS c
                ON c.DocumentId = @document
               AND c.TableRowId = r.Id
               AND c.PeriodKey = r.PeriodKey
             WHERE i.DocumentId = @document AND i.TableDefId = @table
               AND i.PeriodKey BETWEEN @yearFrom AND @yearTo
        )
        SELECT lc.RowKey, cd.Code
          FROM last_change AS lc
          JOIN cfg.ColumnDef AS cd ON cd.Id = lc.ColumnDefId
         WHERE lc.rn = 1 AND lc.Origin IN ({CellChangeOrigins.HumanOriginsSql});
        """;

    /// <summary>Комірки таблиці з маршрутизацією Q-17, останню зміну яких зробила людина (D-462).</summary>
    private Task<HashSet<string>> ManualCellsRoutedAsync(
        long documentId, int tableDefId, PeriodKey periodKey, CancellationToken ct)
        => ReadManualAsync(
            ManualCellsRoutedSql,
            parameters =>
            {
                parameters.Add("@document", System.Data.SqlDbType.BigInt).Value = documentId;
                parameters.Add("@table", System.Data.SqlDbType.Int).Value = tableDefId;
                parameters.Add("@yearFrom", System.Data.SqlDbType.Int).Value = (periodKey.Year * 100) + 1;
                parameters.Add("@yearTo", System.Data.SqlDbType.Int).Value = (periodKey.Year * 100) + 99;
            },
            ct);

    /// <summary>Комірки, останню зміну яких зробила людина.</summary>
    /// <param name="documentId">Документ екземпляра — провідна колонка індексу журналу (R5-Q1-01).</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Сирий запит, а не LINQ: <c>aud.CellChange</c> — незмінний журнал, і
    /// він навмисно НЕ є сутністю EF. Дати йому <c>DbSet</c> означало б
    /// відкрити можливість писати в нього з коду застосунку, а «незмінний
    /// журнал» тримається саме на тому, що такої можливості немає (B01 §6.4).
    ///
    /// ⚠ Береться ОСТАННЯ зміна кожної комірки, а не будь-яка: комірку могли
    /// спершу заповнити руками, а потім свідомо віддати інтеграції.
    /// </remarks>
    private Task<HashSet<string>> ManualCellsAsync(
        long documentId, long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => ReadManualAsync(
            ManualCellsSql,
            parameters =>
            {
                parameters.AddWithValue("@period", periodKey.Value);
                parameters.AddWithValue("@instance", tableInstanceId);
                parameters.Add("@document", System.Data.SqlDbType.BigInt).Value = documentId;
            },
            ct);

    /// <summary>Виконує запит «правки людини» власним з'єднанням: <c>rowKey:columnCode</c>.</summary>
    /// <remarks>⚠ Одне місце відкриття з'єднання на обидва запити (сторож <c>OutboundConnectionPolicyTests</c>).</remarks>
    private async Task<HashSet<string>> ReadManualAsync(
        string sql, Action<Microsoft.Data.SqlClient.SqlParameterCollection> bind, CancellationToken ct)
    {
        var manual = new HashSet<string>(StringComparer.Ordinal);

        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(
            db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command.Parameters);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            manual.Add($"{reader.GetString(0)}:{reader.GetString(1)}");
        }

        return manual;
    }
}

/// <summary>Журнал покриття збору поверх <c>itg.CollectionCoverage</c>.</summary>
public sealed class CoverageJournal(EcrDbContext db, IClock clock) : ICoverageJournal
{
    /// <inheritdoc />
    public async Task RecordAsync(
        int sourceEntityId, PeriodKey periodKey, string status, string details, CancellationToken ct)
    {
        db.CollectionCoverages.Add(
            CollectionCoverage.Skipped(sourceEntityId, periodKey.Value, status, details, clock.UtcNow));

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RecordManyAsync(IReadOnlyList<CoverageEvent> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }

        var now = clock.UtcNow;

        foreach (var e in events)
        {
            db.CollectionCoverages.Add(
                CollectionCoverage.Skipped(e.SourceEntityId, e.PeriodKey.Value, e.Status, e.Details, now));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
