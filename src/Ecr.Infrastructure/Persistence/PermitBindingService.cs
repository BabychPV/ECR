// src/Ecr.Infrastructure/Persistence/PermitBindingService.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Рантайм прив'язок аркуша до дозволів (Permits, PM-10): створює рядки <c>P&lt;id&gt;</c> і заблоковані значення
/// таблиць документа з дозволу.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Заблоковані колонки (лише для читання) не пройдуть через <c>PatchCells</c> - там <c>ColumnIsReadOnly</c> відхиляє
/// всіх. Тому значення пишуться напряму через <see cref="ICellStore.ApplyAsync"/> і <see cref="IAuditWriter"/> з
/// походженням <see cref="CellChangeOrigins.Permit"/> від системного користувача, за зразком
/// <c>RecalculationService</c>. Це машинне походження: рядок з таким значенням ручно не видаляється
/// (<c>RowStore.HasMachineOriginAsync</c>).
/// </para>
/// <para>
/// ⚠ Усе - у транзакції й під спільним замком <c>doc-structure</c> викликача (<c>RowStore.EnsureTableInstancesAsync</c>):
/// рядки створюються лише для щойно створених екземплярів, тож паралельне друге відкриття програє на
/// <c>UQ_TableInstance</c> ДО цього коду, а не дублює рядки.
/// </para>
/// </remarks>
public sealed partial class PermitBindingService(
    EcrDbContext db,
    BulkCellLoader bulk,
    IPermitBindingStore bindings,
    IPermitTypeStore types,
    IPermitResolver resolver,
    IRegistrySnapshotLoader snapshots,
    IDocumentHeaderStore headers,
    IRegistryStore registries,
    IPeriodStore periods,
    ICellStore cells,
    IAuditWriter audit,
    IRowChangeAudit rowAudit,
    ISheetEditGate sheetGate,
    IClock clock,
    ILogger<PermitBindingService>? log = null,

    // The intent to recalculate, in the caller's transaction; `null` - a direct constructor in tests.
    IRecalcOutbox? outbox = null,

    // Which tables are kept once a year; `null` - a direct constructor in tests: only the month itself is locked.
    IMonthColumnRouter? monthRouter = null)
    : IPermitBindingService
{
    /// <summary>Системний користувач як автор змін від дозволу (як у перерахунку).</summary>
    public const int SystemUserId = 0;

    /// <inheritdoc />
    public async Task<PermitMaterialization> MaterializeAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> createdTableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(createdTableDefIds);

        // Охоронець: таблиці без прив'язки (Land та решта) платять одним дешевим запитом і не торкаються нічого іншого.
        if (createdTableDefIds.Count == 0
            || !await bindings.AnyActiveRowsAsync(createdTableDefIds, ct).ConfigureAwait(false))
        {
            return PermitMaterialization.None;
        }

        var warnings = new List<PermitBindingIssue>();

        // ⛔ D-39: закритий період не змінюється. Відкриття (читання) документа в закритому періоді створює порожні
        // екземпляри, як і раніше, але рядків і лімітів з дозволу НЕ пише (отже й перерахунок не ставиться) - та сама
        // умова ефективного стану, що в PATCH, перерахунку й тригера (`IPeriodStore.FindPeriodStateAsync`).
        if (await periods.FindPeriodStateAsync(documentId, periodKey.Value, ct).ConfigureAwait(false)
            == Ecr.Domain.Enums.PeriodState.Closed)
        {
            warnings.Add(Warning("binding.warning.periodClosed", "Період закрито: рядки з дозволу не створено."));
            return Finish(documentId, 0, warnings);
        }

        var views = await bindings.ListActiveRowsAsync(createdTableDefIds, ct).ConfigureAwait(false);
        var created = 0;
        var changed = new List<PermitChangedCell>();
        long entryInstanceId = 0;

        var bounds = await periods.FindPeriodBoundsAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
        if (bounds is null)
        {
            warnings.Add(Warning("binding.warning.periodUnknown", "Межі періоду невідомі: рядки з дозволу не створено."));
            return Finish(documentId, 0, warnings);
        }

        // RS (Q5): рядки з дозволу — лише в оригінал аркуша.
        var instanceIds = await db.TableInstances
            .AsNoTracking()
            .OriginalOnly()
            .Where(t => t.PeriodKeyValue == periodKey.Value && t.DocumentId == documentId && createdTableDefIds.Contains(t.TableDefId))
            .ToDictionaryAsync(t => t.TableDefId, t => t.Id, ct)
            .ConfigureAwait(false);

        var tableOf = await db.TableDefs.AsNoTracking()
            .Where(t => createdTableDefIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, ct)
            .ConfigureAwait(false);
        var sheetOf = tableOf.ToDictionary(t => t.Key, t => t.Value.SheetDefId);

        // fx-integration-approved-month: a table may appear in a month that is submitted or approved already (a move to another
        // template version). The month stays what was approved: no rows. The state is read under the lock of the sheet, which
        // is held to the end of the caller's transaction; the sheets go in the order of all writers.
        var locked = new HashSet<int>();
        foreach (var sheet in views.Where(v => instanceIds.ContainsKey(v.Binding.SheetTableDefId))
                     .Select(v => sheetOf[v.Binding.SheetTableDefId]).Distinct().Order())
        {
            if (await sheetGate.EnterEditAsync(documentId, sheet, periodKey, ct).ConfigureAwait(false) is { } status
                && Application.Security.SourceMonthRule.KeepsRows(status))
            {
                locked.Add(sheet);
            }
        }

        // Знімок довідників - раз на виклик (за набором довідників і датою).
        var cache = new Dictionary<string, IRegistrySnapshot>(StringComparer.Ordinal);

        foreach (var view in views)
        {
            if (!instanceIds.TryGetValue(view.Binding.SheetTableDefId, out var instanceId))
            {
                continue;
            }

            if (locked.Contains(sheetOf[view.Binding.SheetTableDefId]))
            {
                warnings.Add(Warning(
                    "binding.warning.sheetLocked",
                    $"The sheet is submitted or approved for the month: no rows of the permit were created for binding '{view.Binding.Code}'."));
                continue;
            }

            PermitBindingPlan plan;
            try
            {
                plan = await PlanCoreAsync(view, documentId, bounds.PeriodEnd, cache, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // ⛔ Збій ПЛАНУВАННЯ (вибір дозволу, читання довідників) не ламає відкриття документа: екземпляр лишається
                // порожнім із попередженням. Це єдиний `catch` сервісу: збій ЗАПИСУ нижче (рядки, комірки, аудит) виходить
                // назовні й відкочує транзакцію викликача разом з екземплярами.
                if (log is not null)
                {
                    LogPlanFailed(log, ex, view.Binding.Code, documentId);
                }

                warnings.Add(Warning(
                    "binding.warning.planFailed", $"Прив'язку «{view.Binding.Code}» не розраховано: {ex.GetType().Name}."));
                continue;
            }

            warnings.AddRange(plan.Warnings);
            if (plan.Resolution.EntryId is null)
            {
                warnings.Add(Warning(
                    "binding.warning.noPermit",
                    $"Дозволу для прив'язки «{view.Binding.Code}» немає ({plan.Resolution.ReasonIfNone}): рядків не створено."));
                continue;
            }

            // fx-open-month-of-permit-rows: a later month of a year sheet has the rows of the first month already.
            var before = changed.Count;
            var year = await YearOfAsync(documentId, periodKey, tableOf[view.Binding.SheetTableDefId], ct).ConfigureAwait(false);
            var known = await KnownRowsAsync(documentId, periodKey, instanceId, view.Binding.SheetTableDefId, year?.First, ct)
                .ConfigureAwait(false);
            WarnDeleted(known, plan.Rows, warnings);
            created += year is null
                ? await InsertRowsAsync(documentId, periodKey, instanceId, view, plan.Rows, known, warnings, changed, ct)
                    .ConfigureAwait(false)
                : await InsertRowsOfYearAsync(documentId, periodKey, instanceId, view, plan.Rows, known, year, warnings, changed, ct)
                    .ConfigureAwait(false);
            _ = await UpdateExistingAsync(
                    documentId, periodKey, instanceId, view, plan.Rows, known, warnings, changed, ct, year: year)
                .ConfigureAwait(false);
            if (entryInstanceId == 0 && changed.Count > before)
            {
                entryInstanceId = instanceId;
            }
        }

        var materialized = Finish(documentId, created, warnings, changed, entryInstanceId);
        if (outbox is null || materialized is not { ChangedCells.Count: > 0, EntryTableInstanceId: not 0 })
        {
            return materialized;
        }

        var projectId = await db.Documents.Where(d => d.Id == documentId).Select(d => d.ProjectId).SingleAsync(ct).ConfigureAwait(false);
        return materialized with
        {
            Recalculation = await outbox
                .AddDocumentsForCallerAsync(
                    [.. materialized.ChangedCells.Select(c => c.PeriodKey).Distinct().Order()
                        .Select(p => (projectId, new CalculationTarget(documentId, new PeriodKey(p))))],
                    [], ct)
                .ConfigureAwait(false),
        };
    }

    /// <inheritdoc />
    public Task RecalculationQueuedAsync(PermitMaterialization materialized, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(materialized);
        return outbox is null ? Task.CompletedTask : outbox.DoneByCallerAsync(materialized.Recalculation, ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Permit binding {Code} of document {DocumentId} could not be planned.")]
    private static partial void LogPlanFailed(ILogger logger, Exception exception, string code, long documentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Permit binding warning for document {DocumentId}: {Warning}")]
    private static partial void LogWarning(ILogger logger, long documentId, string warning);

    private PermitMaterialization Finish(
        long documentId,
        int created,
        List<PermitBindingIssue> warnings,
        IReadOnlyList<PermitChangedCell>? changed = null,
        long entryInstanceId = 0)
    {
        foreach (var warning in warnings)
        {
            if (log is not null)
            {
                LogWarning(log, documentId, warning.Text);
            }
        }

        return new PermitMaterialization(created, warnings, changed is { Count: > 0 } ? changed : null, entryInstanceId);
    }

    /// <inheritdoc />
    public Task<PermitBindingPlan> PlanAsync(PermitBindingView view, long documentId, DateOnly periodEnd, CancellationToken ct)
        => PlanCoreAsync(view, documentId, periodEnd, new Dictionary<string, IRegistrySnapshot>(StringComparer.Ordinal), ct);

    private async Task<PermitBindingPlan> PlanCoreAsync(
        PermitBindingView view, long documentId, DateOnly periodEnd, Dictionary<string, IRegistrySnapshot> cache, CancellationToken ct)
    {
        var type = await types.FindByCodeAsync(view.PermitTypeCode, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Permit type '{view.PermitTypeCode}' of binding '{view.Binding.Code}' not found.");
        var table = (await types.ListTablesAsync(type.Id, ct).ConfigureAwait(false))
            .First(t => t.Id == view.Binding.PermitTypeTableId);

        var (facilityNames, headerEntryId) = await PermitDocumentSource
            .ReadAsync(headers, registries, documentId, view.Binding.SelectionRule, view.HeaderFieldCode, view.FacilityFieldCode, ct)
            .ConfigureAwait(false);

        return await PermitPlanBuilder
            .BuildAsync(view, type, table, new PermitPlanSource(periodEnd, facilityNames, headerEntryId), resolver, snapshots, cache, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The table keeps its rows once a year and the month is not the first one; <c>null</c> - the month has rows of its own.</summary>
    private async Task<YearTable?> YearOfAsync(long documentId, PeriodKey periodKey, TableDef table, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true }
            || !monthRouter.AppliesToTable(table)
            || await monthRouter.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false) is not { } document
            || await monthRouter.AnchorOfAsync(document.ProjectId, periodKey.Year, ct).ConfigureAwait(false) is not { } first
            || first == periodKey)
        {
            return null;
        }

        return new YearTable(document, table, first);
    }

    /// <summary>
    /// The rows the table has in the month, deleted ones included. With <paramref name="firstMonth"/> also the rows of that month: a year
    /// sheet has one set of rows, so what was deleted for the year does not come back with the next month, and a new row goes there too.
    /// </summary>
    /// <remarks>
    /// One command. The caller holds the lock of the sheet for the month, so nobody adds a row between this and the insert.
    /// </remarks>
    private Task<List<ExistingRow>> KnownRowsAsync(
        long documentId, PeriodKey periodKey, long instanceId, int tableDefId, PeriodKey? firstMonth, CancellationToken ct)
    {
        var rows = db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value && r.TableInstanceId == instanceId)
            .Select(r => new ExistingRow
            {
                Id = r.Id, Key = r.RowKeyValue, IsDeleted = r.IsDeleted, Ordinal = r.Ordinal,
                InstanceId = r.TableInstanceId, OfFirstMonth = false,
            });
        if (firstMonth is { } first)
        {
            rows = rows.Concat(
                from instance in db.TableInstances.AsNoTracking().OriginalOnly()
                where instance.PeriodKeyValue == first.Value && instance.DocumentId == documentId && instance.TableDefId == tableDefId
                join row in db.TableRows.AsNoTracking()
                    on new { P = instance.PeriodKeyValue, I = instance.Id } equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
                where row.PeriodKeyValue == first.Value
                select new ExistingRow
                {
                    Id = row.Id, Key = row.RowKeyValue, IsDeleted = row.IsDeleted, Ordinal = row.Ordinal,
                    InstanceId = row.TableInstanceId, OfFirstMonth = true,
                });
        }

        return rows.ToListAsync(ct);
    }

    private static void WarnDeleted(List<ExistingRow> existing, PermitRowPlan plan, List<PermitBindingIssue> warnings)
    {
        var planned = plan.Rows.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
        planned.ExceptWith(existing.Where(r => !r.IsDeleted && !r.OfFirstMonth).Select(r => r.Key));
        foreach (var key in existing.Where(r => r.IsDeleted && planned.Contains(r.Key)).Select(r => r.Key).Distinct(StringComparer.Ordinal))
        {
            warnings.Add(Warning(
                "binding.warning.rowDeleted", $"Рядок {key} видалено в документі: ключ зайнятий, рядок не відновлено."));
        }
    }

    /// <summary>A table whose rows are kept once a year, seen from a later month.</summary>
    private sealed record YearTable(MonthRoutingDocument Document, TableDef Table, PeriodKey First);

    /// <summary>A row the table has already.</summary>
    private sealed class ExistingRow
    {
        public long Id { get; init; }

        public string Key { get; init; } = string.Empty;

        public bool IsDeleted { get; init; }

        public int Ordinal { get; init; }

        public long InstanceId { get; init; }

        /// <summary>A row of the first month of the year; it takes no place in this one.</summary>
        public bool OfFirstMonth { get; init; }
    }

    /// <summary>
    /// Додає в екземпляр рядки плану, яких ще немає (за ключем), з заблокованими значеннями; повертає скільки додано.
    /// </summary>
    private async Task<int> InsertRowsAsync(
        long documentId,
        PeriodKey periodKey,
        long instanceId,
        PermitBindingView view,
        PermitRowPlan plan,
        List<ExistingRow> existing,
        List<PermitBindingIssue> warnings,
        List<PermitChangedCell>? changed,
        CancellationToken ct,
        int author = SystemUserId)
    {
        var existingKeys = existing.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var fresh = plan.Rows.Where(r => !existingKeys.Contains(r.RowKey)).ToList();
        if (fresh.Count == 0)
        {
            return 0;
        }

        var tableDefId = view.Binding.SheetTableDefId;
        var live = existing.Where(r => !r.OfFirstMonth).ToList();
        fresh = await WithinLimitAsync(tableDefId, fresh, live.Count, warnings, ct).ConfigureAwait(false);
        if (fresh.Count == 0)
        {
            return 0;
        }

        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableDefId && !c.IsDeleted)
            .Select(c => new { c.Id, c.Code, c.DataType })
            .ToDictionaryAsync(c => c.Code, c => (c.Id, c.DataType), StringComparer.Ordinal, ct)
            .ConfigureAwait(false);

        var now = clock.UtcNow;
        var firstId = await bulk.ReserveIdsAsync("doc.TableRowSeq", fresh.Count, ct).ConfigureAwait(false);
        var ordinal = live.Count == 0 ? 0 : live.Max(r => r.Ordinal);

        var upserts = new List<CellRecord>();
        var audits = new List<CellChangeRecord>();
        var added = new List<RowChangeRecord>(fresh.Count);
        for (var i = 0; i < fresh.Count; i++)
        {
            var planned = fresh[i];
            var rowId = firstId + i;
            db.TableRows.Add(new TableRow(periodKey, rowId, instanceId, RowKey.Create(planned.RowKey), ++ordinal, now));
            added.Add(new RowChangeRecord(
                now, documentId, periodKey.Value, instanceId, tableDefId, rowId, planned.RowKey, RowChangeAction.Added,
                author, CellChangeOrigins.Permit, CorrelationId: null));

            foreach (var (code, value) in planned.Cells)
            {
                if (value is null || !columns.TryGetValue(code, out var column))
                {
                    continue;
                }

                var data = ToCellValue(column.DataType, value);
                if (data is null)
                {
                    warnings.Add(Warning(
                        "binding.warning.valueSkipped",
                        $"Значення колонки «{code}» рядка {planned.RowKey} типу {column.DataType} не записано: тип не підтримано."));
                    continue;
                }

                var address = new CellAddress(periodKey, rowId, column.Id);
                changed?.Add(new PermitChangedCell(rowId, column.Id, periodKey.Value, instanceId));
                upserts.Add(new CellRecord(address, tableDefId, data));
                audits.Add(new CellChangeRecord(
                    now, address, documentId, planned.RowKey, OldValue: null, NewValue: Describe(data),
                    author, CellChangeOrigins.Permit, IsLateEdit: false, CorrelationId: null));
            }
        }

        // Рядки мають бути в базі до комірок (FK) - у цій самій транзакції викликача.
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // The row journal goes with the rows, in the same transaction: a rollback takes both.
        await rowAudit.WriteRowChangesAsync(added, ct).ConfigureAwait(false);

        if (upserts.Count > 0)
        {
            await cells.ApplyAsync(
                new CellChangeSet(instanceId, upserts, Deletes: [], TouchedRowIds: [], author, IsLateEdit: false), ct)
                .ConfigureAwait(false);
            await audit.WriteCellChangesAsync(audits, ct).ConfigureAwait(false);
        }

        return fresh.Count;
    }

    /// <summary>The new rows that the ceiling of the table leaves room for, with a warning if some are left out.</summary>
    private async Task<List<PlannedRow>> WithinLimitAsync(
        int tableDefId, List<PlannedRow> fresh, int taken, List<PermitBindingIssue> warnings, CancellationToken ct)
    {
        var max = await db.TableDefs.AsNoTracking()
            .Where(t => t.Id == tableDefId)
            .Select(t => t.MaxDynamicRows)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (max is { } limit)
        {
            var room = Math.Max(0, limit - taken);
            if (fresh.Count > room)
            {
                warnings.Add(Warning(
                    "binding.warning.rowsClamped",
                    $"Дозвіл має {fresh.Count} нових рядків, а в таблиці вільно {room} із межі {limit}: решту не створено."));
                return [.. fresh.Take(room)];
            }
        }

        return fresh;
    }

    /// <summary>Writes the cells of each month's table, then their journal.</summary>
    private async Task WriteCellsAsync(IEnumerable<CellChangeSet> sets, List<CellChangeRecord> audits, CancellationToken ct)
    {
        foreach (var set in sets)
        {
            _ = await cells.ApplyAsync(set, ct).ConfigureAwait(false);
        }

        await audit.WriteCellChangesAsync(audits, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PermitRefreshResult> RefreshAsync(
        long documentId, PeriodKey periodKey, long tableInstanceId, PermitBindingView view, PermitBindingPlan plan, CancellationToken ct,
        int? actorUserId = null, Func<string, int, IReadOnlyList<(string Sheet, int Period)>>? protectedBy = null, bool keepRows = false)
    {
        var author = actorUserId ?? SystemUserId;
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(plan);

        var warnings = new List<PermitBindingIssue>(plan.Warnings);
        var changed = new List<PermitChangedCell>();

        if (plan.Resolution.EntryId is null)
        {
            warnings.Add(Warning(
                "binding.warning.noPermit",
                $"Дозволу для прив'язки «{view.Binding.Code}» немає ({plan.Resolution.ReasonIfNone}): нічого не змінено."));
            return new PermitRefreshResult(0, 0, [], warnings, changed);
        }

        // A year sheet: only a caller that holds the locks of its months may write to the first one, and it knows what protects them.
        var tableDefId = view.Binding.SheetTableDefId;
        var year = protectedBy is null
            ? null
            : await YearOfAsync(
                    documentId, periodKey,
                    await db.TableDefs.AsNoTracking().FirstAsync(t => t.Id == tableDefId, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
        var existing = await KnownRowsAsync(documentId, periodKey, tableInstanceId, tableDefId, year?.First, ct).ConfigureAwait(false);
        var existingKeys = OfTheMonth(existing).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var plannedKeys = plan.Rows.Rows.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
        WarnDeleted(existing, plan.Rows, warnings);

        // Рядки, яких у дозволі більше немає, НЕ видаляються (там можуть бути введені факти) - лише повідомляються.
        var removed = existing
            .Where(r => !r.IsDeleted && !r.OfFirstMonth && IsPermitKey(r.Key) && !plannedKeys.Contains(r.Key))
            .Select(r => r.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        var added = 0;
        if (!keepRows)
        {
            added = year is null
                ? await InsertRowsAsync(documentId, periodKey, tableInstanceId, view, plan.Rows, existing, warnings, changed, ct, author)
                    .ConfigureAwait(false)
                : await InsertRowsOfYearAsync(
                        documentId, periodKey, tableInstanceId, view, plan.Rows, existing, year, warnings, changed, ct, author)
                    .ConfigureAwait(false);
        }
        else if (plannedKeys.Except(existingKeys).Any())
        {
            // A submitted sheet keeps its set of rows; the refresh after its return adds them.
            warnings.Add(Warning(
                "binding.warning.sheetLocked",
                $"The sheet is submitted for the month: no new rows of the permit were created for binding '{view.Binding.Code}'."));
        }

        var updated = await UpdateExistingAsync(
                documentId, periodKey, tableInstanceId, view, plan.Rows, existing, warnings, changed, ct, author, protectedBy, year)
            .ConfigureAwait(false);

        return new PermitRefreshResult(added, updated, removed, warnings, changed);
    }

    private static bool IsPermitKey(string key)
        => key.Length > 1 && key[0] == 'P' && key.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    /// <summary>
    /// Перезаписує ліміти й довідкові значення наявних рядків, але лише там, де остання зміна комірки - від дозволу:
    /// чужу правку (інтеграція, адміністратор) мовчки затирати не можна.
    /// </summary>
    private async Task<int> UpdateExistingAsync(
        long documentId,
        PeriodKey periodKey,
        long instanceId,
        PermitBindingView view,
        PermitRowPlan plan,
        List<ExistingRow> existing,
        List<PermitBindingIssue> warnings,
        List<PermitChangedCell> changed,
        CancellationToken ct,
        int author = SystemUserId,
        Func<string, int, IReadOnlyList<(string Sheet, int Period)>>? protectedBy = null,
        YearTable? year = null)
    {
        var live = existing.Where(r => !r.IsDeleted && !r.OfFirstMonth).ToDictionary(r => r.Key, r => r.Id, StringComparer.Ordinal);
        var targets = plan.Rows.Where(p => live.ContainsKey(p.RowKey)).ToList();
        if (targets.Count == 0)
        {
            return 0;
        }

        var tableDefId = view.Binding.SheetTableDefId;

        // Ключ рядка (RowKey) незмінний; оновлюються лише ліміти й довідкові колонки.
        var mapped = view.Columns
            .Where(c => c.Role != PermitColumnRole.RowKey)
            .Select(c => view.SheetColumnCodes.GetValueOrDefault(c.SheetColumnDefId))
            .OfType<string>()
            .ToList();
        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableDefId && !c.IsDeleted && mapped.Contains(c.Code))
            .ToDictionaryAsync(c => c.Code, StringComparer.Ordinal, ct)
            .ConfigureAwait(false);

        // A shared value of the year is kept in the first month and shown from there, so a value of this month would be seen by nobody. The
        // opening of a month leaves it as it is; a refresh, which comes with the months that protect it, writes it there or says why not.
        var first = year is not null && protectedBy is not null ? existing.Find(r => r.OfFirstMonth)?.InstanceId : null;
        var firstIsClosed = first is not null && await IsClosedAsync(documentId, year!.First, ct).ConfigureAwait(false);
        Dictionary<string, long> liveOfFirst = first is null
            ? []
            : existing.Where(r => !r.IsDeleted && r.OfFirstMonth).ToDictionary(r => r.Key, r => r.Id, StringComparer.Ordinal);
        var places = new List<(string Code, ColumnDef Column, PeriodKey Period)>(mapped.Count);
        foreach (var code in mapped.Where(columns.ContainsKey))
        {
            if (await KeptInAsync(year, columns[code], periodKey, ct).ConfigureAwait(false) is { } kept
                && (kept == periodKey || first is not null))
            {
                places.Add((code, columns[code], kept));
            }
        }

        long? RowOf(string rowKey, PeriodKey period)
            => (period == periodKey ? live : liveOfFirst).TryGetValue(rowKey, out var id) ? id : null;

        var addresses = (
            from target in targets
            from place in places
            let rowId = RowOf(target.RowKey, place.Period)
            where rowId is not null
            select new CellAddress(place.Period, rowId.Value, place.Column.Id)).ToList();
        if (addresses.Count == 0)
        {
            return 0;
        }

        var current = await cells.ReadCellsAsync(addresses, ct).ConfigureAwait(false);
        var origins = await LastOriginsAsync(documentId, periodKey, instanceId, ct).ConfigureAwait(false);
        if (first is { } firstInstance && places.Exists(p => p.Period != periodKey))
        {
            foreach (var (cell, origin) in await LastOriginsAsync(documentId, year!.First, firstInstance, ct).ConfigureAwait(false))
            {
                origins[cell] = origin;
            }
        }

        var now = clock.UtcNow;
        var upserts = new List<CellRecord>();
        var deletes = new List<CellAddress>();
        var audits = new List<CellChangeRecord>();
        var touchedRows = new HashSet<string>(StringComparer.Ordinal);
        var notFromPermit = 0;
        var ofApprovedMonth = 0;
        var ofClosedMonth = new HashSet<string>(StringComparer.Ordinal);
        var approvedMonths = new HashSet<(string Sheet, int Period)>();

        foreach (var target in targets)
        {
            foreach (var (code, column, period) in places)
            {
                if (RowOf(target.RowKey, period) is not { } rowId)
                {
                    continue;
                }

                var address = new CellAddress(period, rowId, column.Id);

                CellValueData? desired = null;
                if (target.Cells.TryGetValue(code, out var value) && value is not null)
                {
                    desired = ToCellValue(column.DataType, value);
                    if (desired is null)
                    {
                        warnings.Add(Warning(
                            "binding.warning.valueSkipped",
                            $"Значення колонки «{code}» рядка {target.RowKey} типу {column.DataType} не записано: тип не підтримано."));
                        continue;
                    }
                }

                current.TryGetValue(address, out var existingValue);
                var hasCurrent = existingValue is { IsEmpty: false };

                if (desired is null && !hasCurrent)
                {
                    continue;
                }

                if (desired is not null && hasCurrent && desired == existingValue)
                {
                    continue;
                }

                // Комірка з вмістом, остання зміна якої не від дозволу, - чужа: не чіпаємо.
                if (hasCurrent && !string.Equals(origins.GetValueOrDefault((rowId, code)), CellChangeOrigins.Permit, StringComparison.Ordinal))
                {
                    notFromPermit++;
                    continue;
                }

                // fx-shared-value-edit-in-approved-month: a value that an approved month shows stays as it was approved.
                if (protectedBy?.Invoke(target.RowKey, column.Id) is { Count: > 0 } months)
                {
                    ofApprovedMonth++;
                    approvedMonths.UnionWith(months);
                    continue;
                }

                if (firstIsClosed && period != periodKey)
                {
                    ofClosedMonth.Add(target.RowKey);
                    continue;
                }

                if (desired is null)
                {
                    deletes.Add(address);
                }
                else
                {
                    upserts.Add(new CellRecord(address, tableDefId, desired));
                }

                audits.Add(new CellChangeRecord(
                    now, address, documentId, target.RowKey,
                    OldValue: existingValue is null ? null : Describe(existingValue),
                    NewValue: desired is null ? null : Describe(desired),
                    author, CellChangeOrigins.Permit, IsLateEdit: false, CorrelationId: null));
                changed.Add(new PermitChangedCell(rowId, column.Id, period.Value, period == periodKey ? instanceId : first!.Value));
                touchedRows.Add(target.RowKey);
            }
        }

        if (notFromPermit > 0)
        {
            warnings.Add(Warning(
                "binding.warning.cellNotFromPermit",
                $"{notFromPermit} комірок не оновлено: їхня остання зміна не від дозволу."));
        }

        if (ofApprovedMonth > 0)
        {
            var months = Application.Security.DependentMonthsRule.Describe(approvedMonths);
            warnings.Add(new PermitBindingIssue(
                "binding.warning.approvedMonths",
                new Dictionary<string, string>
                {
                    ["count"] = ofApprovedMonth.ToString(CultureInfo.InvariantCulture),
                    ["months"] = months,
                },
                $"{ofApprovedMonth} cells were not updated: approved months ({months}) show them."));
        }

        if (ofClosedMonth.Count > 0)
        {
            warnings.Add(FirstMonthHeld(ofClosedMonth.Count, year!.First));
        }

        if (audits.Count == 0)
        {
            return 0;
        }

        await WriteCellsAsync(
                audits.Select(a => a.Address.PeriodKey).Distinct().OrderBy(p => p.Value).Select(p => new CellChangeSet(
                    p == periodKey ? instanceId : first!.Value,
                    [.. upserts.Where(u => u.Address.PeriodKey == p)],
                    [.. deletes.Where(d => d.PeriodKey == p)],
                    [.. audits.Where(a => a.Address.PeriodKey == p).Select(a => a.Address.TableRowId).Distinct()],
                    author, IsLateEdit: false)),
                audits, ct)
            .ConfigureAwait(false);

        return touchedRows.Count;
    }

    /// <summary>Походження останньої зміни кожної комірки екземпляра (гарячий журнал + архів, як у <c>RowStore</c>).</summary>
    /// <remarks>
    /// ⛔ Комірка впізнається за КОДОМ колонки, а не за <c>ColumnDefId</c> (PM-10c): після переносу документа на нову версію
    /// шаблону комірки лежать на колонках цільової версії, а журнал досі посилається на колонки старої. За Id походження
    /// <c>Permit</c> «губилося» б, і «Оновити з дозволу» вважало б усі перенесені ліміти чужою правкою. Колонку перейменовано
    /// при переносі - збігу за кодом немає, комірка вважається чужою (безпечний бік: не затирати).
    /// </remarks>
    private Task<Dictionary<(long RowId, string ColumnCode), string>> LastOriginsAsync(
        long documentId, PeriodKey periodKey, long instanceId, CancellationToken ct)
        => AuditReader.WithArchiveFallbackAsync(
            withArchive => QueryOriginsAsync(documentId, periodKey, instanceId, withArchive, ct), log);

    private async Task<Dictionary<(long RowId, string ColumnCode), string>> QueryOriginsAsync(
        long documentId, PeriodKey periodKey, long instanceId, bool withArchive, CancellationToken ct)
    {
        var pk = periodKey.Value;
        var query = withArchive
            ? db.Database.SqlQuery<OriginRow>($"""
                SELECT x.TableRowId AS TableRowId, x.ColumnCode AS ColumnCode, x.Origin AS Origin
                FROM (
                    SELECT u.TableRowId, d.Code AS ColumnCode, u.Origin,
                           ROW_NUMBER() OVER (PARTITION BY u.TableRowId, d.Code ORDER BY u.ChangedAt DESC, u.Id DESC) AS Rn
                    FROM (
                        SELECT c.Id, c.ChangedAt, c.TableRowId, c.ColumnDefId, c.Origin
                        FROM aud.CellChange c
                        WHERE c.DocumentId = {documentId} AND c.PeriodKey = {pk}
                          AND c.TableRowId IN (SELECT r.Id FROM doc.TableRow r WHERE r.PeriodKey = {pk} AND r.TableInstanceId = {instanceId})
                        UNION ALL
                        SELECT a.Id, a.ChangedAt, a.TableRowId, a.ColumnDefId, a.Origin
                        FROM arc.AuditCellChange a
                        WHERE a.DocumentId = {documentId} AND a.PeriodKey = {pk}
                          AND a.TableRowId IN (SELECT r.Id FROM doc.TableRow r WHERE r.PeriodKey = {pk} AND r.TableInstanceId = {instanceId})
                    ) u
                    JOIN cfg.ColumnDef d ON d.Id = u.ColumnDefId
                ) x
                WHERE x.Rn = 1
                """)
            : db.Database.SqlQuery<OriginRow>($"""
                SELECT x.TableRowId AS TableRowId, x.ColumnCode AS ColumnCode, x.Origin AS Origin
                FROM (
                    SELECT c.TableRowId, d.Code AS ColumnCode, c.Origin,
                           ROW_NUMBER() OVER (PARTITION BY c.TableRowId, d.Code ORDER BY c.ChangedAt DESC, c.Id DESC) AS Rn
                    FROM aud.CellChange c
                    JOIN cfg.ColumnDef d ON d.Id = c.ColumnDefId
                    WHERE c.DocumentId = {documentId} AND c.PeriodKey = {pk}
                      AND c.TableRowId IN (SELECT r.Id FROM doc.TableRow r WHERE r.PeriodKey = {pk} AND r.TableInstanceId = {instanceId})
                ) x
                WHERE x.Rn = 1
                """);

        var rows = await query.ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => (r.TableRowId, r.ColumnCode), r => r.Origin);
    }

    private sealed class OriginRow
    {
        public long TableRowId { get; set; }

        public string ColumnCode { get; set; } = string.Empty;

        public string Origin { get; set; } = string.Empty;
    }

    /// <summary>Значення плану у значення комірки за типом колонки; <c>null</c> - тип не підтримано.</summary>
    internal static CellValueData? ToCellValue(CellDataType type, object value) => type switch
    {
        CellDataType.String => value is string s ? new CellValueData { ValueString = s } : null,
        CellDataType.Int or CellDataType.Decimal => value is decimal d ? new CellValueData { ValueNumeric = d } : null,
        CellDataType.Bool => value is bool b ? new CellValueData { ValueBool = b } : null,
        CellDataType.Date => value is DateOnly day ? new CellValueData { ValueDate = day.ToDateTime(TimeOnly.MinValue) } : null,
        CellDataType.Lookup => value is decimal id && id == decimal.Truncate(id)
            ? new CellValueData { ValueRegistryEntryId = (long)id }
            : null,
        _ => null,
    };

    private static string? Describe(CellValueData v)
        => v.IsEmpty ? string.Empty
         : v.ValueNumeric?.ToString(CultureInfo.InvariantCulture)
           ?? v.ValueString
           ?? v.ValueBool?.ToString()
           ?? v.ValueDate?.ToString("O", CultureInfo.InvariantCulture)
           ?? v.ValueRegistryEntryId?.ToString(CultureInfo.InvariantCulture)
           ?? v.ValueUnitId?.ToString(CultureInfo.InvariantCulture);

    private static PermitBindingIssue Warning(string key, string text)
        => new(key, new Dictionary<string, string>(), text);
}
