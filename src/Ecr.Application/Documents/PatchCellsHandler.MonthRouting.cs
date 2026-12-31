using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Q-17 (запис): комірки колонок з ІНШИМ власником, ніж екземпляр запиту, пишуться в екземпляр власника.
/// </summary>
/// <remarks>
/// <para>
/// Власник (<see cref="IMonthColumnRouter.OwnerPeriodAsync"/>): місячний стовпець <c>m</c> — екземпляр періоду
/// <c>m</c>; введений не-місячний — якір року; обчислювані й таблиці поза маршрутизацією — екземпляр запиту.
/// Усе — лише за прапором <c>Collection:MonthColumnRouting</c>.
/// </para>
/// <para>
/// ⛔ Усе відбувається ВСЕРЕДИНІ транзакції запису, ПІСЛЯ замків усіх задіяних періодів
/// (<see cref="EnsureSheetStillEditableAsync"/>, за зростанням) і матеріалізації нових рядків запиту: тут за потреби
/// створюються екземпляр власника (вузько, <see cref="IRowStore.EnsureTableInstanceAsync"/>) і тіньовий рядок
/// (рядок з потрібним <c>RowKey</c> у власника ще немає). Відкат транзакції забирає їх разом із записом.
/// </para>
/// <para>
/// ⚠ Конфлікт версій рядків ВЛАСНИКІВ: очікувані версії не передаються. Клієнт знає версії лише рядків екземпляра
/// запиту — вони й захоплюються (claim) у власному наборі (навіть коли в батчі самі чужі комірки). Комірку власника
/// захищає ЗНАЧЕННЯ, яке бачила людина (<see cref="PatchCell.Expected"/>): звіряється тут, а під замком рядка власника —
/// сховищем (<see cref="CellChangeSet.ExpectedCells"/>).
/// </para>
/// <para>
/// ⚠ Перерахунок: насіння групується за фізичним екземпляром (<see cref="RecalcGroup"/>). Читачі стовпця в інших
/// періодах (формули, що читають M{m} свого екземпляра) — окремий крок Q-17 (гачок:
/// <see cref="RecalcGroup.InputColumnDefIds"/> — змінені введені стовпці, яких не знають читачі інших періодів).
/// </para>
/// </remarks>
public sealed partial class PatchCellsHandler
{
    /// <summary>
    /// Насіння перерахунку екземпляра ВЛАСНИКА, записаного книгою: задачу періоду власника ставить викликач книги
    /// (<c>ExcelImporter</c>) поруч із задачею книги.
    /// </summary>
    /// <param name="TableInstanceId">Екземпляр власника.</param>
    /// <param name="PeriodKey">Його період.</param>
    /// <param name="Seeds">Адреси змінених комірок (рядок і колонка екземпляра власника).</param>
    public sealed record WorkbookOwnerRecalc(long TableInstanceId, int PeriodKey, IReadOnlyList<RecalculationSeed> Seeds);

    /// <summary>Насіння перерахунку одного фізичного екземпляра.</summary>
    /// <param name="TableInstanceId">Фізичний екземпляр (власник або екземпляр запиту).</param>
    /// <param name="PeriodKey">Його період.</param>
    /// <param name="Seeds">Адреси змінених комірок (рядок і колонка ЦЬОГО екземпляра).</param>
    /// <param name="InputColumnDefIds">Змінені введені колонки екземпляра — вхід для читачів в інших періодах.</param>
    private sealed record RecalcGroup(
        long TableInstanceId, int PeriodKey, IReadOnlyList<RecalculationSeed> Seeds, IReadOnlyList<int> InputColumnDefIds);

    /// <summary>Розкладка батчу по фізичних екземплярах.</summary>
    /// <param name="ViewSet">Набір екземпляра запиту (власні комірки + claim його рядків, у яких щось змінилося).</param>
    /// <param name="OwnerSets">Набори екземплярів власників, по одному на екземпляр, за зростанням періоду.</param>
    /// <param name="Physical">Ті самі зміни на фізичних адресах (для аудиту).</param>
    /// <param name="PreviousPhysical">Попередні значення на фізичних адресах.</param>
    /// <param name="OutOfWindowPhysical">Позначки «поза вікном» на фізичних адресах.</param>
    /// <param name="Groups">Насіння перерахунку по фізичних екземплярах.</param>
    /// <param name="OwnerInstances">Owner's period → its instance of the table.</param>
    /// <param name="AlreadyHeld">Cells that turned out to hold the written value already (<see cref="CellChangeSet.AlreadyHeld"/>).</param>
    private sealed record RoutedWrite(
        CellChangeSet ViewSet,
        IReadOnlyList<CellChangeSet> OwnerSets,
        CellChangeLists Physical,
        Dictionary<CellAddress, CellValueData> PreviousPhysical,
        IReadOnlyCollection<CellAddress> OutOfWindowPhysical,
        IReadOnlyList<RecalcGroup> Groups,
        IReadOnlyDictionary<int, long> OwnerInstances,
        HashSet<CellAddress> AlreadyHeld)
    {
        /// <summary>
        /// Takes the cells somebody has meanwhile set to the value we wrote as unchanged: the journal of this save must not
        /// tell of a change that was made by the other one.
        /// </summary>
        public void ForgetAlreadyHeld()
        {
            foreach (var upsert in Physical.Upserts.Where(u => AlreadyHeld.Contains(u.Address)))
            {
                PreviousPhysical[upsert.Address] = upsert.Value;
            }

            foreach (var delete in Physical.Deletes.Where(AlreadyHeld.Contains))
            {
                PreviousPhysical.Remove(delete);
            }
        }

        /// <summary>Whether one of the cells is written by this item.</summary>
        public bool Writes(IReadOnlyDictionary<CellAddress, CellValueData?> cells)
            => Physical.Upserts.Any(u => cells.ContainsKey(u.Address)) || Physical.Deletes.Any(cells.ContainsKey);
    }

    /// <summary>
    /// План логічного базового стану gate-у обов'язкових входів: адреси введених комірок у екземплярах-власниках
    /// (рядок власника з тим самим <c>RowKey</c>) → логічна адреса екземпляра запиту.
    /// </summary>
    /// <param name="OwnerToLogical">Фізична адреса у власника → адреса рядка запиту (той самий <c>ColumnDefId</c>).</param>
    /// <param name="Shadowed">Логічні адреси колонок із чужим власником: їхнє фізичне значення в екземплярі запиту
    /// «затінене» власником (як у <c>MonthRoutedCellStore</c>).</param>
    private sealed record OwnerBaselinePlan(
        Dictionary<CellAddress, CellAddress> OwnerToLogical, HashSet<CellAddress> Shadowed)
    {
        /// <summary>Addresses that only the owner computes (<see cref="ForeignColumn.OwnerComputes"/>): a computed copy does not count.</summary>
        public HashSet<CellAddress> OwnerOnly { get; } = [];
    }

    /// <summary>
    /// Q-17: gate обов'язкових входів бачить ті самі ЛОГІЧНІ значення, що й користувач у сітці. Фізичне
    /// <c>ICellStore.ReadCellsAsync</c> у не-власному періоді віддає лише місячні комірки рядка — статус і ключі правил
    /// (власник — якір року) там порожні, і фільтр активності D-425 мовчки відсіював рядок (doc 96, T3_00, 202609).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Власник колонки — <see cref="IMonthColumnRouter.ForeignColumnsAsync"/>, той самий роутер, за яким
    /// <see cref="RouteForeignOwnersAsync"/> пише правку чужої колонки в екземпляр власника за <c>RowKey</c>: тож
    /// «збережене» береться звідти ж, куди ляже запис, а правка батчу (логічна адреса) накладається поверх, як і раніше.
    /// Нові рядки батчу (тимчасові Id) теж отримують значення власника за <c>RowKey</c> — так їх покаже сітка після запису.
    /// </para>
    /// <para>
    /// ⛔ Маршрутизація вимкнена / таблиця не «місяці в колонках» / копія аркуша / немає чужих потрібних колонок —
    /// <c>null</c> БЕЗ жодного звернення до бази. Інакше на таблицю: 1 запит екземплярів року і по 1 запиту рядків на
    /// період-власник (≤ 13); комірки власників читаються ТИМ САМИМ пакетним <c>ReadCellsAsync</c>, що й базовий стан.
    /// </para>
    /// </remarks>
    private async Task<OwnerBaselinePlan?> PlanOwnerBaselineAsync(
        IReadOnlyList<(RequestContext Context, CellChangeLists Changes, IReadOnlyCollection<int> ColumnIds)> items,
        CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true })
        {
            return null;
        }

        var plan = new OwnerBaselinePlan([], []);
        foreach (var (context, changes, columnIds) in items)
        {
            if (changes.Touched.Count == 0 || context.Instance.SheetCopyId is not null
                || !monthRouter.AppliesToTable(context.Table))
            {
                continue;
            }

            var document = await monthRouter.GetDocumentAsync(context.Instance.DocumentId, ct).ConfigureAwait(false);
            if (document is null)
            {
                continue;
            }

            var wanted = columnIds.ToHashSet();
            var foreign = (await monthRouter
                    .ForeignColumnsAsync(document, context.Table, context.PeriodKey, ct)
                    .ConfigureAwait(false))
                .Where(f => wanted.Contains(f.Column.Id) && f.OwnerPeriod != context.PeriodKey)
                .ToList();
            if (foreign.Count == 0)
            {
                continue;
            }

            foreach (var column in foreign)
            {
                foreach (var rowId in changes.Touched)
                {
                    var logical = new CellAddress(context.PeriodKey, rowId, column.Column.Id);
                    plan.Shadowed.Add(logical);
                    if (column.OwnerComputes)
                    {
                        plan.OwnerOnly.Add(logical);
                    }
                }
            }

            var instances = (await rowStore
                    .GetTableInstancesOfTableInYearAsync(
                        context.Instance.DocumentId, context.Instance.TableDefId, context.PeriodKey.Year, ct)
                    .ConfigureAwait(false))
                .ToDictionary(i => i.PeriodKey);

            foreach (var byOwner in foreign.GroupBy(f => f.OwnerPeriod))
            {
                if (!instances.TryGetValue(byOwner.Key.Value, out var instance))
                {
                    continue; // екземпляра власника немає — у сітці ці колонки порожні
                }

                var ownerRows = await rowStore.GetRowIdsAsync(instance.TableInstanceId, byOwner.Key, ct).ConfigureAwait(false);
                foreach (var rowId in changes.Touched)
                {
                    if (!changes.RowKeyById.TryGetValue(rowId, out var key) || !ownerRows.TryGetValue(key, out var ownerRowId))
                    {
                        continue;
                    }

                    foreach (var column in byOwner)
                    {
                        plan.OwnerToLogical[new CellAddress(byOwner.Key, ownerRowId, column.Column.Id)] =
                            new CellAddress(context.PeriodKey, rowId, column.Column.Id);
                    }
                }
            }
        }

        return plan.Shadowed.Count == 0 ? null : plan;
    }

    /// <summary>
    /// Базовий стан gate-у ОДНИМ пакетним читанням: фізичні адреси запиту ∪ адреси власників (<paramref name="plan"/>),
    /// далі — логічна розкладка (значення власника на адресі рядка запиту).
    /// </summary>
    /// <remarks>
    /// Як <c>MonthRoutedCellStore</c>: введене фізичне значення колонки з чужим власником у екземплярі запиту
    /// відкидається; обчислена комірка зі значенням лишається і приховує власника.
    /// </remarks>
    private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadRequiredInputBaselineAsync(
        List<CellAddress> addresses, OwnerBaselinePlan? plan, CancellationToken ct)
    {
        if (plan is null)
        {
            return addresses.Count == 0
                ? new Dictionary<CellAddress, CellValueData>()
                : await cellStore.ReadCellsAsync(addresses, ct).ConfigureAwait(false);
        }

        var read = await cellStore
            .ReadCellsAsync([.. addresses.Concat(plan.OwnerToLogical.Keys).Distinct()], ct)
            .ConfigureAwait(false);

        var requested = addresses.ToHashSet();
        var result = new Dictionary<CellAddress, CellValueData>();
        foreach (var (address, value) in read)
        {
            if (!requested.Contains(address))
            {
                continue; // адреса власника — нижче, на логічній адресі
            }

            if (!plan.Shadowed.Contains(address) || (value.IsCalculated && !plan.OwnerOnly.Contains(address) && Text(value) is not null))
            {
                result[address] = value;
            }
        }

        foreach (var (ownerAddress, logical) in plan.OwnerToLogical)
        {
            if (read.TryGetValue(ownerAddress, out var value))
            {
                result.TryAdd(logical, value);
            }
        }

        return result;
    }

    /// <summary>
    /// ✎ B134 (D-457 п.3): екземпляри року для дзеркальних нових рядків батчу (той самий набір, що в
    /// <c>CreateRowHandler</c>: прапор, «місяці в колонках», не копія, документ місячного проєкту, є якір року).
    /// Якоря немає — створюється ліниво. Інакше — <c>null</c>, і нові рядки йдуть лише в екземпляр запиту, як і доти.
    /// </summary>
    private async Task PrepareRowMirrorAsync(RequestContext context, CancellationToken ct)
    {
        if (context.MirrorIsPrepared)
        {
            return;
        }

        context.MirrorInstances = null;
        context.MirrorAnchor = null;
        context.ClosedToNewRows = null;

        if (RowsToCreate(context).Count == 0 || monthRouter is not { Enabled: true } || context.Instance.SheetCopyId is not null
            || !monthRouter.AppliesToTable(context.Table)
            || await monthRouter.GetDocumentAsync(context.Instance.DocumentId, ct).ConfigureAwait(false) is not { } document
            || await monthRouter.AnchorOfAsync(document.ProjectId, context.PeriodKey.Year, ct).ConfigureAwait(false) is not { } anchor)
        {
            return;
        }

        var (instances, anchorInstance) = await MirroredRowCreation
            .InstancesWithAnchorAsync(rowStore, context.Instance, anchor, ct)
            .ConfigureAwait(false);
        context.MirrorInstances = instances;
        context.MirrorAnchor = anchorInstance;
    }

    /// <summary>
    /// ✎ B134: нові рядки батчу — у кожному екземплярі року, де ключа ще немає (одним <c>CreateRowsBatchAsync</c>).
    /// Повертає Id рядків ЕКЗЕМПЛЯРА ЗАПИТУ в порядку <paramref name="creations"/> і журнал «додано рядок» для всіх екземплярів.
    /// </summary>
    private async Task<(IReadOnlyList<long> OwnIds, List<RowChangeRecord> Journal)> CreateMirroredRowsAsync(
        PatchCellsRequest request, RequestContext context, IReadOnlyList<PatchRow> creations, IReadOnlyList<TableInstanceRef> mirror,
        DateTime now, CancellationToken ct)
    {
        var keys = creations.Select(r => RowKey.Create(r.RowKey)).ToList();
        // R4: a month approved before the row doesn't get it, as with an added empty row.
        var (batches, _, closed) = await MirroredRowCreation
            .BatchesAsync(
                rowStore, mirror, keys, ordinal: 0, ct,
                new MirroredRowCreation.ApprovedMonths(
                    context.Table.SheetDefId, [context.Instance.TableInstanceId, context.MirrorAnchor!.TableInstanceId]))
            .ConfigureAwait(false);
        context.ClosedToNewRows = closed;
        var created = await rowStore.CreateRowsBatchAsync(batches, ct).ConfigureAwait(false);

        var own = batches.FindIndex(b => b.TableInstanceId == context.Instance.TableInstanceId);
        if (own < 0 || created[own].Count != keys.Count)
        {
            // Нові рядки PATCH — за визначенням ключі, яких в екземплярі запиту немає (BuildContext).
            throw new InvalidOperationException(
                $"Дзеркальне створення: екземпляр запиту {context.Instance.TableInstanceId} уже мав ключ нового рядка.");
        }

        var origin = request.Origin;
        var correlation = AuditCorrelationId();
        var journal = new List<RowChangeRecord>();
        for (var i = 0; i < batches.Count; i++)
        {
            for (var k = 0; k < batches[i].RowKeys.Count; k++)
            {
                journal.Add(new RowChangeRecord(
                    now, context.Instance.DocumentId, batches[i].PeriodKey.Value, batches[i].TableInstanceId,
                    context.Instance.TableDefId, created[i][k], batches[i].RowKeys[k].Value, RowChangeAction.Added,
                    context.UserId, origin, correlation));
            }
        }

        return (created[own], journal);
    }

    /// <summary>R4: new rows of a year table while an approved month is shown - refused, as an added empty row is.</summary>
    /// <param name="context">The request; its mirror instances are prepared.</param>
    /// <param name="status">State of the sheet in the month of the request, read under its lock.</param>
    /// <remarks>
    /// Not in a yearly version: its page always stands on the first month and shows the rows of the whole year, so one open month is
    /// enough; that every month is approved is refused with the state of the year.
    /// </remarks>
    private void EnsureNewRowsShown(RequestContext context, DocumentStatus status)
    {
        if (context.MirrorInstances is not null && status == DocumentStatus.Approved
            && !IsYearly(context))
        {
            throw NewRowsOfApprovedMonth(context);
        }
    }

    /// <summary>The document has one page for the year (template layout "year with month columns").</summary>
    /// <param name="context">The request.</param>
    private bool IsYearly(RequestContext context)
        => monthRouter?.RoutesComputedVersion(context.Instance.TemplateVersionId) == true;

    /// <summary>R4: new rows of a yearly version that carry values of approved months; without the values they can be added.</summary>
    /// <param name="context">The request.</param>
    /// <param name="valuesOf">New rows that have such values, and the approved months of the values.</param>
    /// <remarks>No <c>reason</c>, as in <see cref="NewRowsOfApprovedMonth"/>.</remarks>
    private static AccessDeniedException NewRowValuesOfApprovedMonths(
        RequestContext context, (SortedSet<int> Months, List<string> RowKeys) valuesOf)
    {
        var count = valuesOf.RowKeys.Count;
        var months = string.Join(", ", valuesOf.Months.Select(PeriodText));
        return new AccessDeniedException(
            "ECR-ACCS-0403",
            $"New rows have values of approved periods ({months}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.newRowApprovedMonthValues",
                ["months"] = months,
                ["documentId"] = DocumentText(context),
                ["count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["rowKeys"] = string.Join(", ", valuesOf.RowKeys.Take(MaxConflictDetails)),
            });
    }

    /// <summary>The key: with the document beside it the answer names the month, the quarter or the year (<c>ReadableNames</c>).</summary>
    private static string PeriodText(int periodKey) => periodKey.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string DocumentText(RequestContext context)
        => context.Instance.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <remarks>
    /// No <c>reason</c>: with it the grid shows its own short text for the cell, without the month and the ways out.
    /// </remarks>
    private static AccessDeniedException NewRowsOfApprovedMonth(RequestContext context)
    {
        var month = PeriodText(context.PeriodKey.Value);
        return new AccessDeniedException(
            "ECR-ACCS-0403",
            $"No rows can be added while period {month} is shown: the sheet is approved for it.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.addRowsMonthApproved",
                ["month"] = month,
                ["documentId"] = DocumentText(context),
                ["count"] = RowsToCreate(context).Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["rowKeys"] = string.Join(", ", RowsToCreate(context).Take(MaxConflictDetails).Select(r => r.RowKey)),
            });
    }

    /// <summary>The rows of the request with a change anywhere (or new ones), and the rows of other months with a change of their own.</summary>
    /// <param name="context">The request.</param>
    /// <param name="changes">Its cells.</param>
    /// <param name="physicalOf">Where each cell is kept; a clearing that has nothing to clear is not in it.</param>
    /// <param name="previous">What is kept there.</param>
    /// <remarks>A mark of a manual value that is set or taken away is a change also with the same number (<see cref="WithoutNoOpRows"/>).</remarks>
    private static (HashSet<long> Here, HashSet<long> AtOwners) ChangedRows(
        RequestContext context, CellChangeLists changes, Dictionary<CellAddress, CellAddress> physicalOf,
        Dictionary<CellAddress, CellValueData> previous)
    {
        var created = context.Creations.Select(c => c.RowKey).ToHashSet(StringComparer.Ordinal);
        var here = changes.Touched
            .Where(id => id < 0 || (changes.RowKeyById.TryGetValue(id, out var key) && created.Contains(key)))
            .ToHashSet();
        var atOwners = new HashSet<long>();
        var marks = context.OverridePlan;

        void Look(CellAddress logical, CellValueData? value)
        {
            if (!physicalOf.TryGetValue(logical, out var physical))
            {
                return;
            }

            var marked = marks is not null && KeyOf(changes, logical) is { } key && (marks.Reasons.ContainsKey(key) || marks.Restores.Contains(key));
            var held = previous.TryGetValue(physical, out var was);
            if (!marked && (value is null ? !held : held && was == value))
            {
                return;
            }

            here.Add(logical.TableRowId);
            if (physical.PeriodKey != context.PeriodKey)
            {
                atOwners.Add(physical.TableRowId);
            }
        }

        foreach (var upsert in changes.Upserts)
        {
            Look(upsert.Address, upsert.Value);
        }

        foreach (var delete in changes.Deletes)
        {
            Look(delete, value: null);
        }

        return (here, atOwners);
    }

    private async Task<RoutedWrite?> RouteForeignOwnersAsync(
        RequestContext context,
        CellChangeLists changes,
        bool isLateEdit,
        IReadOnlyDictionary<CellAddress, CellValueData> previous,
        string origin,
        CancellationToken ct)
    {
        // RS: копії аркушів Q-17 не підтримують — власники місячних стовпців лежали б в оригіналі, і запис копії
        // потрапив би в його екземпляри. Копія зберігає значення у своїх комірках.
        if (monthRouter is not { Enabled: true } || context.Instance.SheetCopyId is not null
            || !monthRouter.AppliesToTable(context.Table))
        {
            return null;
        }

        var document = await monthRouter.GetDocumentAsync(context.Instance.DocumentId, ct).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        // ── 1. Власник кожної колонки батчу ──────────────────────────────
        var columns = context.Table.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Id);
        var ownerOf = new Dictionary<int, PeriodKey>();
        foreach (var columnId in changes.Upserts.Select(u => u.Address.ColumnDefId)
                     .Concat(changes.Deletes.Select(d => d.ColumnDefId)).Distinct())
        {
            ownerOf[columnId] = columns.TryGetValue(columnId, out var column)
                ? await monthRouter.OwnerPeriodAsync(document, context.Table, column, context.PeriodKey, ct).ConfigureAwait(false)
                : context.PeriodKey;
        }

        if (ownerOf.Values.All(p => p == context.PeriodKey))
        {
            return null;
        }

        // The values of PI the cells go back to are read again under their locks before the lists are laid out by months.
        await ReconcileSourceRestoresAsync(context, changes, ct).ConfigureAwait(false);

        // ── 2. Екземпляри й рядки власників (створюються під замками) ────
        var instances = (await rowStore
                .GetTableInstancesOfTableInYearAsync(
                    context.Instance.DocumentId, context.Instance.TableDefId, context.PeriodKey.Year, ct)
                .ConfigureAwait(false))
            .ToDictionary(i => i.PeriodKey);

        var foreignPeriods = ownerOf.Values.Where(p => p != context.PeriodKey).Distinct().OrderBy(p => p.Value).ToList();
        var ownerInstance = new Dictionary<int, TableInstanceRef>();
        var ownerRowIds = new Dictionary<int, Dictionary<string, long>>();

        // ✎ B131: тіньові рядки власника — нові рядки ЙОГО екземпляра (склад періоду власника змінився).
        var shadowRowIds = new Dictionary<int, List<long>>();

        foreach (var period in foreignPeriods)
        {
            var upsertsHere = changes.Upserts.Any(u => ownerOf[u.Address.ColumnDefId] == period);
            if (!instances.TryGetValue(period.Value, out var instance))
            {
                if (!upsertsHere)
                {
                    continue; // стирати нічого: екземпляра власника немає, комірок у ньому теж
                }

                // Ліниво й вузько: лише ця таблиця, без решти таблиць документа за період.
                instance = await rowStore
                    .EnsureTableInstanceAsync(context.Instance.DocumentId, context.Instance.TableDefId, period, ct)
                    .ConfigureAwait(false);
                instances[period.Value] = instance;
            }

            var rowIds = new Dictionary<string, long>(
                await rowStore.GetRowIdsAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false),
                StringComparer.Ordinal);

            // Тіньовий рядок: у власника немає рядка з таким RowKey, а записати в нього треба.
            var missing = changes.Upserts
                .Where(u => ownerOf[u.Address.ColumnDefId] == period)
                .Select(u => changes.RowKeyById[u.Address.TableRowId])
                .Where(key => !rowIds.ContainsKey(key))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (missing.Count > 0)
            {
                var ordinal = await rowStore.GetMaxOrdinalAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false) + 1;
                var created = await rowStore
                    .CreateRowsBatchAsync(
                        [new RowCreationBatch(instance.TableInstanceId, period, [.. missing.Select(RowKey.Create)], ordinal)], ct)
                    .ConfigureAwait(false);
                for (var i = 0; i < missing.Count; i++)
                {
                    rowIds[missing[i]] = created[0][i];
                }

                shadowRowIds[period.Value] = [.. created[0]];
            }

            ownerInstance[period.Value] = instance;
            ownerRowIds[period.Value] = rowIds;
        }

        // ── 3. Розкладка по екземплярах ──────────────────────────────────
        var ownUpserts = new List<CellRecord>();
        var ownDeletes = new List<CellAddress>();
        var physUpserts = new List<CellRecord>();
        var physDeletes = new List<CellAddress>();
        var ownerUpserts = new Dictionary<int, List<CellRecord>>();
        var ownerDeletes = new Dictionary<int, List<CellAddress>>();
        var outOfWindow = new List<CellAddress>();
        var physRowKeys = new Dictionary<long, string>(changes.RowKeyById);
        var physicalOf = new Dictionary<CellAddress, CellAddress>();

        bool TryMap(CellAddress logical, out CellAddress physical, out int ownerPeriod)
        {
            ownerPeriod = ownerOf[logical.ColumnDefId].Value;
            physical = logical;
            if (ownerPeriod == context.PeriodKey.Value)
            {
                // F110: a clearing whose row was not created - there is nothing to clear here.
                return !IsPlaceholder(logical.TableRowId);
            }

            if (!ownerRowIds.TryGetValue(ownerPeriod, out var rows)
                || !changes.RowKeyById.TryGetValue(logical.TableRowId, out var key)
                || !rows.TryGetValue(key, out var ownerRowId))
            {
                return false; // немає ні екземпляра, ні рядка власника — стирати нічого
            }

            physical = new CellAddress(new PeriodKey(ownerPeriod), ownerRowId, logical.ColumnDefId);
            physRowKeys[ownerRowId] = key;
            return true;
        }

        foreach (var upsert in changes.Upserts)
        {
            if (!TryMap(upsert.Address, out var physical, out var ownerPeriod))
            {
                continue;
            }

            physicalOf[upsert.Address] = physical;
            var record = upsert with { Address = physical };
            physUpserts.Add(record);
            if (context.OutOfWindow.Contains(upsert.Address))
            {
                outOfWindow.Add(physical);
            }

            if (ownerPeriod == context.PeriodKey.Value)
            {
                ownUpserts.Add(upsert);
            }
            else
            {
                (ownerUpserts.TryGetValue(ownerPeriod, out var list) ? list : ownerUpserts[ownerPeriod] = []).Add(record);
            }
        }

        foreach (var delete in changes.Deletes)
        {
            if (!TryMap(delete, out var physical, out var ownerPeriod))
            {
                continue;
            }

            physicalOf[delete] = physical;
            physDeletes.Add(physical);
            if (context.OutOfWindow.Contains(delete))
            {
                outOfWindow.Add(physical);
            }

            if (ownerPeriod == context.PeriodKey.Value)
            {
                ownDeletes.Add(delete);
            }
            else
            {
                (ownerDeletes.TryGetValue(ownerPeriod, out var list) ? list : ownerDeletes[ownerPeriod] = []).Add(physical);
            }
        }

        // ── Previous values at the PHYSICAL addresses of the owners ──────
        var previousPhysical = new Dictionary<CellAddress, CellValueData>(previous);
        var ownerAddresses = physUpserts.Select(u => u.Address).Concat(physDeletes)
            .Where(a => a.PeriodKey != context.PeriodKey).Distinct().ToList();
        if (ownerAddresses.Count > 0)
        {
            foreach (var (address, value) in await cellStore.ReadCellsAsync(ownerAddresses, ct).ConfigureAwait(false))
            {
                previousPhysical[address] = value;
            }
        }

        // Of a person only: he saw a value on the page or in the import preview. The integration has no screen.
        var expected = origin is UserEditOrigin or CellChangeOrigins.Import
            ? await EnsureOwnersHoldSeenValuesAsync(context, physUpserts, physDeletes, physRowKeys, previousPhysical, ct)
                .ConfigureAwait(false)
            : null;

        // F410: only now is it known what the cells of other months hold. A row without a change is neither claimed nor touched, as in a table without
        // other months (WithoutNoOpRows): its new version would tell everybody of an update that nobody has made. In the month of an owner it is
        // the row there that counts: a change of the same line in this month is no change of that one.
        var (changedHere, changedAtOwners) = ChangedRows(context, changes, physicalOf, previousPhysical);
        ownUpserts.RemoveAll(u => !changedHere.Contains(u.Address.TableRowId));
        ownDeletes.RemoveAll(d => !changedHere.Contains(d.TableRowId));

        // Власний набір: claim рядків запиту (версії клієнта), навіть коли власних комірок немає.
        // The period is named explicitly: every row here is a row of the request instance (its ids were read by this very
        // period), and without cells the store cannot tell the partition - the claim read every document's rows.
        var viewSet = new CellChangeSet(
            context.Instance.TableInstanceId, ownUpserts, ownDeletes, [.. changes.Touched.Where(changedHere.Contains)],
            context.UserId, isLateEdit, changes.ExpectedRowVersions.Where(v => changedHere.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value),
            context.PeriodKey);

        var alreadyHeld = new HashSet<CellAddress>();
        var ownerSets = new List<CellChangeSet>();
        var groups = new List<RecalcGroup>();

        // ✎ B131 (D-491): нові рядки екземпляра запиту й тіньові рядки власників — насіння й у колонках із придатним
        // дефолтом (дефолт входить в агрегати свого екземпляра). Таблиця без дефолтів — нічого не додається.
        // ⛔ B132: УСІ колонки з дефолтом, а не лише ті, чий власник — екземпляр групи: змінився СКЛАД рядків екземпляра,
        // а його зріз читає чужі колонки маршрутизовано (власника рядка немає — діє дефолт). Звуження до «своїх» колонок
        // лишило б застарілим, напр., SUM(M9) листопада після тіньового рядка (CrossPeriodRoutedSqlTests.B132_…).
        var defaultColumns = Recalculation.ColumnDefaultValues.SeedColumns(context.Table);
        var ownNewSeeds = NewRowDefaultSeeds(changes.NewRowIds, defaultColumns).ToList();

        if (ownUpserts.Count + ownDeletes.Count + ownNewSeeds.Count > 0)
        {
            groups.Add(new RecalcGroup(
                context.Instance.TableInstanceId,
                context.PeriodKey.Value,
                [.. ownUpserts.Select(u => u.Address).Concat(ownDeletes)
                    .Select(a => new RecalculationSeed(a.TableRowId, a.ColumnDefId))
                    .Concat(ownNewSeeds).Distinct()],
                [.. ownUpserts.Select(u => u.Address.ColumnDefId).Concat(ownDeletes.Select(d => d.ColumnDefId))
                    .Concat(ownNewSeeds.Select(s => s.ColumnDefId)).Distinct()]));
        }

        foreach (var period in ownerInstance.Keys.Order())
        {
            var upserts = (ownerUpserts.GetValueOrDefault(period) ?? []).FindAll(u => changedAtOwners.Contains(u.Address.TableRowId));
            var deletes = (ownerDeletes.GetValueOrDefault(period) ?? []).FindAll(d => changedAtOwners.Contains(d.TableRowId));
            if (upserts.Count + deletes.Count == 0)
            {
                continue;
            }

            var instance = ownerInstance[period];
            var touched = upserts.Select(u => u.Address.TableRowId).Concat(deletes.Select(d => d.TableRowId)).Distinct().ToList();

            // Очікуваних версій немає (див. примітку класу); «дотик» рядків власника — сховищем.
            ownerSets.Add(new CellChangeSet(
                instance.TableInstanceId, upserts, deletes, touched, context.UserId, isLateEdit, ExpectedRowVersions: null,
                ExpectedCells: expected?.Where(e => e.Key.PeriodKey.Value == period && changedAtOwners.Contains(e.Key.TableRowId)).ToDictionary(e => e.Key, e => e.Value),
                AlreadyHeld: alreadyHeld));

            var shadowSeeds = NewRowDefaultSeeds(shadowRowIds.GetValueOrDefault(period), defaultColumns).ToList();
            groups.Add(new RecalcGroup(
                instance.TableInstanceId,
                period,
                [.. upserts.Select(u => u.Address).Concat(deletes)
                    .Select(a => new RecalculationSeed(a.TableRowId, a.ColumnDefId))
                    .Concat(shadowSeeds).Distinct()],
                [.. upserts.Select(u => u.Address.ColumnDefId).Concat(deletes.Select(d => d.ColumnDefId))
                    .Concat(shadowSeeds.Select(s => s.ColumnDefId)).Distinct()]));
        }

        var physical2 = new CellChangeLists(
            physUpserts, physDeletes, changes.Touched, physRowKeys, changes.ExpectedRowVersions);

        return new RoutedWrite(viewSet, ownerSets, physical2, previousPhysical, outOfWindow, groups,
            ownerInstance.ToDictionary(p => p.Key, p => p.Value.TableInstanceId), alreadyHeld);
    }
}
