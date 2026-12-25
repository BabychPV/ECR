// src/Ecr.Infrastructure/Jobs/RowWindowFetchJob.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Підтягує значення PI за вікном рядка динамічної таблиці (HSE301 A1, FEATURE-HSE301-VIEW §4.4).
/// </summary>
/// <remarks>
/// ⛔ Задача — на ЕКЗЕМПЛЯР таблиці й перераховує всі його рядки, вікно яких змінилося чи ще не
/// дочитане (<see cref="RowWindowFetch.NeedsFetch"/>): черга зливає постановки на екземпляр, тож ключів
/// рядків у payload немає, а повторний прогін нічого не робить зайвого.
/// <para>
/// ⛔ Вікно — з комірок у ЧАСІ ПРОЄКТУ, у UTC воно лише для запиту (<see cref="RowWindowFetch.TryResolveWindow"/>).
/// Запис — тим самим <see cref="ICellPatcher"/>, що й ручна правка й решта інтеграцій (D-118): ручна правка цілі
/// не перезаписується, статус <see cref="RowWindowValueStatus.KeptManual"/>. Після запису — один
/// <see cref="ICalculationTrigger"/> на екземпляр.
/// </para>
/// <para>
/// ⚠ Провенанс (<c>ext.RowWindowValue</c>) додається, а не переписується: попередній чинний запис комірки
/// знімається (<c>IsCurrent = 0</c>) окремим збереженням ДО вставки нового — унікальний індекс «чинний запис —
/// один» не пробачає їхнього порядку в одному пакеті. «Немає джерела для селектора» й недійсне вікно прив'язки
/// без жодного джерела лише лічаться: <c>RowWindowValue</c> має ключ на сутність джерела, якої тут немає. Виняток —
/// рядок, у комірці якого вже стоїть число іншого джерела (селектор змінили): провенанс <c>NotApplicable</c> пишеться
/// на те джерело, чиє число лишилося (аудит I1-02).
/// </para>
/// </remarks>
public sealed partial class RowWindowFetchJob(
    EcrDbContext db,
    IEnumerable<IExternalDataSource> sources,
    ICellPatcher patcher,
    IntegrationActor actor,
    IClock clock,
    IBackgroundJobScheduler? jobs = null,
    ICalculationTrigger? recalculation = null,
    ICoverageJournal? coverage = null,
    ILogger<RowWindowFetchJob>? logger = null,
    Application.Documents.Waiting.WaitingValueRecorder? waiting = null,
    SourceRefreshSettings? settings = null) : IRowWindowFetchJob
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    // Of ONE run: the job is scoped, a new one for each run.
    private long? _mark;
    private bool _conflicts;
    private DateTime? _conflictsSince;
    private DateTime? _newestSince;

    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "row-window-fetch";

    /// <summary>Скільки рядків за один прогін; решту доганяє продовження, поставлене в кінці.</summary>
    public const int MaxRowsPerRun = 500;

    internal const string WriteConflictCode = "ECR-CELL-0409";
    internal const string NeedsConfirmationCode = "ECR-CELL-0422";
    private const string TransportMissingCode = "ECR-INT-0503";

    /// <summary>Rows of one portion; a test sets a smaller one.</summary>
    internal int RowsPerRun { get; set; } = MaxRowsPerRun;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        var request = RowWindowFetchRequest.Parse(payload);

        // The provenance keeps milliseconds: a start with a finer part would lie after the rows of the first portion.
        var now = clock.UtcNow;
        var began = request.TriedSince ?? now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));

        // The queue joins the requests for one table and keeps the one that waits. So a repeat for a row that was being changed may have gone into this
        // rest of a pass, and the row counts as read in the pass: a number that met an edit before this run is read again in any case.
        var run = request.TriedSince is null ? request : request with { ConflictsSince = now };
        var left = await FetchPortionAsync(run, request.TriedSince, progress, ct).ConfigureAwait(false);

        // ⛔ Стеля рядків не губить решту: продовження в черзі (злиття з чергою — та сама ціль).
        if (left.Count > 0 && jobs is not null)
        {
            await jobs
                .EnqueueCoalescedAsync<IRowWindowFetchJob>(
                    RowWindowFetchTarget.Of(request.TableInstanceId), request with { TriedSince = began }, ct, createdByUserId: null)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<int>> FetchPortionAsync(
        RowWindowFetchRequest request, DateTime? triedSince, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(progress);

        using var author = await actor.EnterAsync(ct).ConfigureAwait(false);

        // RS (Q5): підтягування за вікном пише лише в оригінал аркуша; екземпляр копії — пропуск.
        var instance = await db.TableInstances
            .AsNoTracking()
            .OriginalOnly()
            .FirstOrDefaultAsync(t => t.Id == request.TableInstanceId && t.PeriodKeyValue == request.PeriodKey, ct)
            .ConfigureAwait(false);
        if (instance is null)
        {
            await progress.ReportKeyAsync(100, "jobs.rowWindowSkipped", ct).ConfigureAwait(false);
            return [];
        }

        var project = await (
                from d in db.Documents.AsNoTracking()
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where d.Id == instance.DocumentId
                select new
                {
                    p.Id,
                    p.TimeZoneId,
                    Waits = db.WaitingCellValues.Any(w => w.PeriodKey == request.PeriodKey && w.TableInstanceId == instance.Id),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var state = project is null
            ? (PeriodState?)null
            : await db.Periods
                .AsNoTracking()
                .Where(p => p.ProjectId == project.Id && p.PeriodKeyValue == request.PeriodKey)
                .Select(p => (PeriodState?)p.State)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

        // ⛔ Пишемо лише в Open/Grace: закритий період не змінюється, а Scheduled ще не має що рахувати
        // (так само, як матеріалізація збору й перерахунок).
        if (project is null || state is not (PeriodState.Open or PeriodState.Grace))
        {
            await progress.ReportKeyAsync(100, "jobs.rowWindowSkipped", ct).ConfigureAwait(false);
            return [];
        }

        // ⛔ B2 (знахідка 16): після переносу «з місяця X» прив'язка вказує на таблицю НОВОЇ версії, а екземпляр періоду < X
        // — на таблиці старої. Така прив'язка теж належить екземпляру (та сама таблиця іншої версії, версія прив'язки в
        // шкалі проєкту починається пізніше за період) — тим самим запитом; колонки версії екземпляра — нижче.
        var instanceTable = instance.TableDefId;
        var projectId = project.Id;
        var periodValue = request.PeriodKey;
        var correspondences = MappingTargetResolver.Correspondences(db);
        var maps = await db.RowWindowMaps
            .AsNoTracking()
            .Include(m => m.Sources)
            .Where(m => m.IsActive
                        && (m.TableDefId == instanceTable
                            || correspondences.Any(k => k.MapTableDefId == m.TableDefId
                                                        && k.TableDefId == instanceTable
                                                        && db.ProjectTemplateVersions.Any(v => v.ProjectId == projectId
                                                                                               && v.TemplateVersionId == k.MapVersionId
                                                                                               && v.FromPeriodKey > periodValue))))
            .OrderBy(m => m.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var views = await ViewsAsync(maps, instance, ct).ConfigureAwait(false);
        if (views.Count == 0)
        {
            await progress.ReportKeyAsync(100, "jobs.rowWindowSkipped", ct).ConfigureAwait(false);
            return [];
        }

        var zone = SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo();
        var now = clock.UtcNow;
        var periodKey = new PeriodKey(request.PeriodKey);

        var context = await LoadRowsAsync(instance.Id, request.PeriodKey, views, ct).ConfigureAwait(false);
        var units = await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false);

        await progress.ReportKeyAsync(20, "jobs.rowWindowReading", ct).ConfigureAwait(false);

        // Before any window is read: what another run finds waiting from now on, this run does not remove.
        _mark = project.Waits && waiting is not null ? await waiting.BeginAsync(ct).ConfigureAwait(false) : null;
        _conflicts = false;
        _conflictsSince = request.ConflictsSince;
        _newestSince = request.NewestSince;

        var totals = new Totals();
        var applied = 0;
        var left = new HashSet<int>();

        // All rows first, then the source: rows of the same tag are one question, also when several columns use it.
        var questions = new List<Question>();
        var plans = new List<(MapView View, List<Planned> Rows)>();
        foreach (var view in views)
        {
            plans.Add((view, await PlanAsync(view, zone, now, context, triedSince, questions, left, totals, ct).ConfigureAwait(false)));
        }

        await AskAsync(questions, units, ct).ConfigureAwait(false);
        foreach (var (view, rows) in plans)
        {
            applied += await SettleAsync(view, instance, periodKey, now, context, [.. rows.Select(r => r.Item ?? r.Question!.Answer!)], left, totals, ct)
                .ConfigureAwait(false);
        }

        // The rows were changed at every attempt: the same windows again, whatever their age and also in a pass that has just tried them
        // (RowWindowFetch.NeedsFetch).
        if (_conflicts && jobs is not null)
        {
            _ = await jobs
                .EnqueueCoalescedDelayedAsync<IRowWindowFetchJob>(
                    RowWindowFetchTarget.Of(instance.Id),
                    request with { TriedSince = null, ConflictsSince = null, NewestSince = null, Repeat = request.Repeat + 1 },
                    MaterializeCollectedDataJob.ConflictRetryDelay(request.Repeat), ct,
                    createdByUserId: null)
                .ConfigureAwait(false);
        }

        // ⛔ Крок 5 §4.4: нові числа в комірках — перерахунок методологій; ОДИН виклик на прогін.
        if (applied > 0 && recalculation is not null)
        {
            await recalculation.RequestAsync(instance.DocumentId, periodKey, ct).ConfigureAwait(false);
            await patcher.RecalculationQueuedAsync(ct).ConfigureAwait(false);
        }

        await progress
            .ReportKeyAsync(
                100,
                "jobs.rowWindowDone",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["fetched"] = Text(totals.Fetched),
                    ["partial"] = Text(totals.Partial),
                    ["noData"] = Text(totals.NoData),
                    ["keptManual"] = Text(totals.KeptManual),
                    ["failed"] = Text(totals.Failed),
                    ["invalid"] = Text(totals.Invalid),
                    ["notApplicable"] = Text(totals.NotApplicable),
                },
                ct)
            .ConfigureAwait(false);
        return left;
    }

    /// <summary>
    /// Прив'язки з колонками в ТАБЛИЦІ ЕКЗЕМПЛЯРА: на звичайному шляху — власні колонки прив'язки (без звернень); для
    /// екземпляра періоду «до X» (B2) — колонки його версії через <see cref="MappingTargetResolver"/>. Прив'язка, якої
    /// колонок у версії періоду немає, цьому екземпляру не підтягується (журнал сервера), не помилка.
    /// </summary>
    private async Task<List<MapView>> ViewsAsync(List<RowWindowMap> maps, TableInstance instance, CancellationToken ct)
    {
        var views = maps
            .Where(m => m.TableDefId == instance.TableDefId)
            .Select(m => new MapView(m, m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId))
            .ToList();
        var foreign = maps.Where(m => m.TableDefId != instance.TableDefId).ToList();
        if (foreign.Count == 0)
        {
            return views;
        }

        var resolved = await new MappingTargetResolver(db)
            .MapColumnsAsync(
                [.. foreign.SelectMany(m => new int?[] { m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId })
                    .OfType<int>()],
                instance.TableDefId,
                instance.DocumentId,
                ct)
            .ConfigureAwait(false);

        foreach (var map in foreign)
        {
            if (resolved.TryGetValue(map.TargetColumnDefId, out var target)
                && resolved.TryGetValue(map.StartColumnDefId, out var start)
                && resolved.TryGetValue(map.EndColumnDefId, out var end)
                && (map.SelectorColumnDefId is not { } selector || resolved.ContainsKey(selector)))
            {
                views.Add(new MapView(
                    map, target.ColumnDefId, start.ColumnDefId, end.ColumnDefId,
                    map.SelectorColumnDefId is { } s ? resolved[s].ColumnDefId : null));
            }
            else
            {
                LogMapNotInPeriodVersion(_logger, map.Id, instance.Id, instance.PeriodKeyValue);
            }
        }

        return [.. views.OrderBy(v => v.Map.Id)];
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RowWindowFetchJob: прив'язка {MapId} не має колонок у версії шаблону періоду {PeriodKey} екземпляра {TableInstanceId} (B2, перенос «з місяця»): цьому періоду не підтягується.")]
    private static partial void LogMapNotInPeriodVersion(ILogger logger, int mapId, long tableInstanceId, int periodKey);

    /// <summary>The rows there are: all of the table, or those with these keys.</summary>
    private IQueryable<TableRow> RowsOf(long tableInstanceId, int periodKey, List<string>? rowKeys)
    {
        var rows = db.TableRows.AsNoTracking().Where(r => r.TableInstanceId == tableInstanceId && r.PeriodKeyValue == periodKey && !r.IsDeleted);
        return rowKeys is null ? rows : rows.Where(r => rowKeys.Contains(r.RowKeyValue));
    }

    /// <summary>Cells of these columns in the rows there are.</summary>
    private IQueryable<CellRead> CellsOf(long tableInstanceId, int periodKey, List<int> columnIds, List<string>? rowKeys = null)
    {
        var rows = RowsOf(tableInstanceId, periodKey, rowKeys);
        return from c in db.CellValues.AsNoTracking()
               join r in rows on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
               where columnIds.Contains(c.ColumnDefId)
               select new CellRead(r.RowKeyValue, c.ColumnDefId, c.ValueDate, c.ValueString, c.ValueRegistryEntryId);
    }

    /// <summary>
    /// Rows whose window or selector is not the one this run has read, or that are gone: whoever has changed them may have been served by another
    /// run already.
    /// </summary>
    private async Task<HashSet<string>> MovedAsync(
        MapView view, TableInstance instance, RowContext context, List<Item> items, CancellationToken ct)
    {
        List<int> columns = [.. new int?[] { view.Start, view.End, view.Selector }.OfType<int>().Distinct()];
        var keys = items.Select(i => i.RowKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = (await CellsOf(instance.Id, instance.PeriodKeyValue, columns, [.. keys]).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(c => c.RowKey, StringComparer.OrdinalIgnoreCase);
        return context.Rows
            .Where(r => keys.Contains(r.Key)
                        && !now[r.Key].Select(Of).ToHashSet().SetEquals(r.Cells.Values.Where(c => columns.Contains(c.ColumnId)).Select(Of)))
            .Select(r => r.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        static (int, DateTime?, string?, long?) Of(CellRead cell) => (cell.ColumnId, cell.Date, cell.Text, cell.EntryId);
    }

    private async Task<RowContext> LoadRowsAsync(
        long tableInstanceId, int periodKey, IReadOnlyList<MapView> maps, CancellationToken ct)
    {
        var columnIds = maps
            .SelectMany(m => new int?[] { m.Start, m.End, m.Selector })
            .OfType<int>()
            .Distinct()
            .ToList();

        var cells = await CellsOf(tableInstanceId, periodKey, columnIds).ToListAsync(ct).ConfigureAwait(false);

        var entryIds = cells.Where(c => c.EntryId is not null).Select(c => c.EntryId!.Value).Distinct().ToList();
        var entryCodes = entryIds.Count == 0
            ? new Dictionary<long, string>()
            : await db.RegistryEntries
                .AsNoTracking()
                .Where(e => entryIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.Code, ct)
                .ConfigureAwait(false);

        // ⛔ L3-03: НЕ відстежувані. Патчер ділить із задачею scoped-контекст і на гонці за
        // рядок робить ChangeTracker.Clear(): відчеплений Supersede() не зберігався, і вставка
        // нового чинного запису падала на UX_RowWindowValue_Current. Чинні знімаються запитом.
        var current = await db.RowWindowValues
            .AsNoTracking()
            .Where(v => v.PeriodKey == periodKey && v.TableInstanceId == tableInstanceId && v.IsCurrent)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // A row whose window and selector are all cleared has no cells here, but it still has the record of its last window. It is looked at too, or
        // nobody would take that record off, and a failure in it would hold every refresh. A deleted row needs no record.
        var filled = cells.Select(c => c.RowKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var emptied = current
            .Where(v => v.Status != RowWindowValueStatus.InvalidWindow && !filled.Contains(v.RowKey))
            .Select(v => v.RowKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (emptied.Count > 0)
        {
            emptied = await RowsOf(tableInstanceId, periodKey, emptied).Select(r => r.RowKeyValue).ToListAsync(ct).ConfigureAwait(false);
        }

        // ⛔ B2: перенос «з місяця» переписав провенанс і СТАРИХ періодів на колонку-ціль нової версії; для екземпляра
        // періоду «до X» такий запис — чинний запис колонки ЙОГО версії (інакше рядок вважався б не підтягнутим, а
        // «чинних» на комірку ставало б два). На звичайному шляху псевдонімів немає — ключ той самий, що й доти.
        var alias = maps
            .Where(m => m.Target != m.Map.TargetColumnDefId)
            .GroupBy(m => m.Map.TargetColumnDefId)
            .ToDictionary(g => g.Key, g => g.First().Target);

        return new RowContext(
            [.. cells.GroupBy(c => c.RowKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Key: g.Key, Cells: g.ToDictionary(c => c.ColumnId)))
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new RowCells(g.Key, g.Cells))
                .Concat(emptied.Select(key => new RowCells(key, [])))],
            entryCodes,
            alias.Count == 0
                ? current.ToDictionary(v => (v.RowKey.ToUpperInvariant(), v.ColumnDefId))
                : current
                    .GroupBy(v => (v.RowKey.ToUpperInvariant(), alias.GetValueOrDefault(v.ColumnDefId, v.ColumnDefId)))
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.RetrievedAt).ThenByDescending(v => v.Id).First()));
    }

    /// <summary>What becomes of each row of a map: settled without the source, or a question to it. The source is not asked here.</summary>
    private async Task<List<Planned>> PlanAsync(
        MapView view,
        TimeZoneInfo zone,
        DateTime now,
        RowContext context,
        DateTime? triedSince,
        List<Question> questions,
        HashSet<int> left,
        Totals totals,
        CancellationToken ct)
    {
        var map = view.Map;
        var entities = await db.SourceEntities
            .AsNoTracking()
            .Where(e => map.Sources.Select(s => s.SourceEntityId).Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, ct)
            .ConfigureAwait(false);
        foreach (var entity in entities.Values)
        {
            _sourceCodes[entity.Id] = entity.Code;
        }

        var dataSources = await db.DataSources
            .AsNoTracking()
            .Where(s => entities.Values.Select(e => e.DataSourceId).Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct)
            .ConfigureAwait(false);

        var rows = new List<Planned>();

        foreach (var row in context.Rows)
        {
            row.Cells.TryGetValue(view.Start, out var startCell);
            row.Cells.TryGetValue(view.End, out var endCell);
            context.Current.TryGetValue((row.Key.ToUpperInvariant(), view.Target), out var current);
            if (row.Cells.Count == 0 && current is null)
            {
                // The row is here for the record of another column.
                continue;
            }

            var valid = RowWindowFetch.TryResolveWindow(startCell?.Date, endCell?.Date, zone, out var span);
            var source = PickSource(view, row, context);

            if (!valid)
            {
                // Without a source of its own the row may still have the record of one: it is taken off like any other.
                var (sourceId, path) = (source?.SourceEntityId ?? current?.SourceEntityId, source?.SourceField ?? current?.SourceField);
                if (sourceId is { } id && path is not null && !IsSameInvalid(current, startCell?.Date, endCell?.Date))
                {
                    var invalid = Item.Invalid(row.Key, id, path, startCell?.Date, endCell?.Date);
                    invalid.Previous = current;
                    rows.Add(new Planned(invalid, null));
                }

                totals.Invalid++;
                continue;
            }

            if (source is null)
            {
                totals.NotApplicable++;

                // ⛔ Аудит I1-02: селектор рядка більше не має джерела, а в комірці — число ІНШОГО
                // джерела. Провенанс фіксує «немає джерела» (раз: далі чинний запис уже такий), і
                // журнал покриття каже, що число в комірці — не цього рядка (I1-03).
                if (current is not null && current.Status != RowWindowValueStatus.NotApplicable)
                {
                    var orphan = Item.NotApplicable(row.Key, current, span);
                    orphan.Previous = current;
                    rows.Add(new Planned(orphan, null));
                }

                continue;
            }

            // fx-source-entity-active-toggle: сутність джерела вимкнено з інтерфейсу — рядок не питає джерело й нічого не пише
            // (ні значення, ні провенансу відмови): вимкнено — не збій; чинне значення лишається, увімкнення перечитає.
            if (entities.TryGetValue(source.SourceEntityId, out var sourceEntity) && !sourceEntity.IsActive)
            {
                // A failure of the source the row had before ends here: nobody asks that one for the row any more, and a refresh would wait for it
                // or name it at every press.
                if (current is { Status: RowWindowValueStatus.SourceError } && current.SourceEntityId != source.SourceEntityId)
                {
                    var former = Item.NotApplicable(row.Key, current, span);
                    former.Previous = current;
                    rows.Add(new Planned(former, null));
                }

                continue;
            }

            // ⛔ Аудит I1-02: порівнюється не лише вікно, а й «звідки й як» — селектор, атрибут,
            // згортка, одиниця, прив'язка. Правка селектора ставила задачу (RowWindowTrigger), але
            // рядок пропускався як «уже підтягнутий», і в комірці лишався об'єм старого факела.
            var expected = new RowWindowProvenance(
                map.Id, source.SourceEntityId, source.SourceField, map.Summary, map.TargetUnitId);
            var since = current is { Status: RowWindowValueStatus.SourceError, ErrorCode: WriteConflictCode } ? _conflictsSince ?? triedSince : triedSince;
            if (!RowWindowFetch.NeedsFetch(current, span, map.RefetchWithinDays, now, expected, since, _newestSince))
            {
                continue;
            }

            if (questions.Count >= RowsPerRun)
            {
                left.Add(source.SourceEntityId);
                continue;
            }

            var entity = entities.GetValueOrDefault(source.SourceEntityId);
            var question = new Question(
                map, row.Key, source, span, entity, entity is null ? null : dataSources.GetValueOrDefault(entity.DataSourceId), current);
            questions.Add(question);
            rows.Add(new Planned(null, question));
        }

        return rows;
    }

    /// <summary>Writes what the source has said about the rows of a map, and what they need no source for; returns how many cells were written.</summary>
    private async Task<int> SettleAsync(
        MapView view,
        TableInstance instance,
        PeriodKey periodKey,
        DateTime now,
        RowContext context,
        List<Item> items,
        HashSet<int> left,
        Totals totals,
        CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return 0;
        }

        // The source may have answered for long: what it said about a window the row has not any more is not written.
        var moved = await MovedAsync(view, instance, context, items, ct).ConfigureAwait(false);
        left.UnionWith(items.Where(i => moved.Contains(i.RowKey)).Select(i => i.SourceEntityId));
        items.RemoveAll(i => moved.Contains(i.RowKey));
        if (items.Count == 0)
        {
            return 0;
        }

        await SettleWithoutValueAsync(view, instance, items, ct).ConfigureAwait(false);
        var applied = await WriteAsync(view, instance, periodKey, items, ct).ConfigureAwait(false);
        await RecordAsync(view, instance, items, context, now, ct).ConfigureAwait(false);
        await JournalStaleAsync(view, instance, periodKey, items, ct).ConfigureAwait(false);
        await JournalWaitingAsync(periodKey, items, ct).ConfigureAwait(false);

        foreach (var item in items)
        {
            switch (item.Status)
            {
                case RowWindowValueStatus.Fetched: totals.Fetched++; break;
                case RowWindowValueStatus.Partial: totals.Partial++; break;
                case RowWindowValueStatus.NoData: totals.NoData++; break;
                case RowWindowValueStatus.KeptManual: totals.KeptManual++; break;
                case RowWindowValueStatus.InvalidWindow: break;
                case RowWindowValueStatus.NotApplicable: break;
                default: totals.Failed++; break;
            }
        }

        return applied;
    }

    /// <summary>Джерело рядка: за значенням селектора, інакше «для всіх» (§4.4 крок 2).</summary>
    private static RowWindowSource? PickSource(MapView view, RowCells row, RowContext context)
    {
        var map = view.Map;
        string? selector = null;
        if (view.Selector is { } selectorColumn && row.Cells.TryGetValue(selectorColumn, out var cell))
        {
            selector = cell.EntryId is { } entryId && context.EntryCodes.TryGetValue(entryId, out var code)
                ? code
                : cell.Text;
            selector = selector?.Trim();
        }

        if (!string.IsNullOrEmpty(selector))
        {
            var exact = map.Sources.FirstOrDefault(
                s => s.SelectorValue is not null && string.Equals(s.SelectorValue, selector, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return map.Sources.FirstOrDefault(s => s.SelectorValue is null);
    }

    private static bool IsSameInvalid(RowWindowValue? current, DateTime? start, DateTime? end)
        => current is { Status: RowWindowValueStatus.InvalidWindow }
           && current.FromUtc == (start ?? end ?? Item.Placeholder)
           && current.ToUtc == (end ?? start ?? Item.Placeholder);

    /// <summary>
    /// Asks the sources for all windows of the run. Windows of one tag are one question where the source can do it, and no more questions are open
    /// at once than the setting and the source allow, so the work of a source does not follow the number of rows.
    /// </summary>
    private async Task AskAsync(List<Question> questions, UnitCatalogSnapshot units, CancellationToken ct)
    {
        foreach (var group in questions.GroupBy(q => q.DataSource?.Id))
        {
            var asked = group.ToList();
            if (asked[0].DataSource is not { IsActive: true } dataSource
                || sources.FirstOrDefault(s => s.Transport == dataSource.Transport) is not { } adapter)
            {
                asked.ForEach(q => q.Answer = Item.Failed(q.RowKey, q.Source, q.Span, TransportMissingCode, q.Previous));
                continue;
            }

            List<WindowRequest> requests =
            [
                .. asked.Select(q => new WindowRequest(
                    dataSource.Id,
                    q.Entity!.Id,
                    q.Source.SourceField,
                    q.Span.FromUtc,
                    q.Span.ToUtc,
                    (SourceSummaryKind)(byte)q.Map.Summary,
                    q.Map.IsStep,
                    q.Map.MaxGap)
                {
                    // ✎ all1217-pi-data-flow: names in AF are not unique; an entity with a known ID is read by it.
                    ElementId = q.Entity.ElementIdFor(q.Source.SourceField),
                }),
            ];
            var most = (settings ?? SourceRefreshSettings.Default).MaxQuestionsAtOnce;
            var answers = adapter is IWindowBatchSource batch
                ? await batch.ReadWindowsAsync(dataSource, requests, dataSource.MaxParallel > 0 ? Math.Min(most, dataSource.MaxParallel) : most, ct)
                    .ConfigureAwait(false)
                : await WindowQuestions.FoldedBySourceAsync(adapter.ReadWindowAsync, requests, atOnce: 1, ct).ConfigureAwait(false);
            for (var n = 0; n < asked.Count; n++)
            {
                asked[n].Answer = AnswerOf(asked[n], answers[n], units);
            }
        }
    }

    /// <summary>
    /// A refusal is the answer of its row: the others are written, and the row is asked again later (RefetchWithinDays). An adapter gives raw
    /// exceptions of its transport at the last attempt (L3-02); for the row that is the same as a source that does not answer.
    /// </summary>
    private static Item AnswerOf(Question question, WindowReadItem answer, UnitCatalogSnapshot units)
    {
        var (map, source, span) = (question.Map, question.Source, question.Span);
        if (answer.Result is not { } result)
        {
            return Item.Failed(question.RowKey, source, span, answer.Error is EcrException refusal ? refusal.ErrorCode : TransportMissingCode, question.Previous);
        }

        var fold = RowWindowFetch.Fold(map.Summary, result, map.MinPercentGood, source.SourceUnitId, map.TargetUnitId, units);
        return new Item(question.RowKey, source.SourceEntityId, source.SourceField, span.FromUtc, span.ToUtc, fold, result)
        {
            Previous = question.Previous,
        };
    }

    /// <summary>Codes of the sources of this run, for the journal of changes (as many as the maps name).</summary>
    private readonly Dictionary<int, string> _sourceCodes = [];

    /// <summary>
    /// The row has no source, no valid window or no data any more: a number that waited for the return of a month will not come. A
    /// refusal of the source says nothing about it.
    /// </summary>
    private async Task SettleWithoutValueAsync(MapView view, TableInstance instance, List<Item> items, CancellationToken ct)
    {
        var none = items
            .Where(i => i.Status is RowWindowValueStatus.NoData or RowWindowValueStatus.InvalidWindow or RowWindowValueStatus.NotApplicable)
            .Select(i => new WaitingCellOutcome(new WaitingCellAddress(i.RowKey, view.Target), WaitingCellResult.Settled))
            .ToList();
        if (waiting is null || _mark is null || none.Count == 0)
        {
            return;
        }

        await waiting.ReleaseAsync(
                [new WaitingValueWrite(
                    instance.DocumentId, instance.TableDefId, instance.Id, instance.PeriodKeyValue, WaitingValueOrigin.RowWindow, none)],
                _mark,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Записує значення в цільову колонку й позначає рядки, де людина була першою.</summary>
    private async Task<int> WriteAsync(
        MapView view, TableInstance instance, PeriodKey periodKey, List<Item> items, CancellationToken ct)
    {
        var cells = items
            .Where(i => i.Fold is { Status: RowWindowValueStatus.Fetched or RowWindowValueStatus.Partial, ValueTarget: not null })
            .Select(i => new IntegrationCellValue(i.RowKey, view.Target, i.Fold!.ValueTarget!.Value)
            {
                Waiting = new WaitingValueSource(WaitingValueOrigin.RowWindow, i.SourceEntityId, view.Map.Id, _mark),
                Source = _sourceCodes.GetValueOrDefault(i.SourceEntityId),
            })
            .ToList();
        if (cells.Count == 0)
        {
            return 0;
        }

        IntegrationWriteResult written;
        try
        {
            written = await patcher
                .ApplyIntegrationAsync(instance.DocumentId, instance.Id, periodKey, cells, ct)
                .ConfigureAwait(false);
        }
        catch (AccessDeniedException)
        {
            // Період закрили між перевіркою й записом: нічого не пишемо й не журналюємо — наступний прогін побачить стан.
            foreach (var item in items)
            {
                item.Abandoned = true;
            }

            return 0;
        }
        catch (Exception ex) when (cells.Count > 1 && ex is BusinessRuleException or DomainException)
        {
            // ⛔ L3-02: пакет відхилено цілком (ECR-CELL-0422 validationBlocked, ECR-CALC-0437 …) —
            // одна комірка не валить решту рядків: розводимо по одному, як SourceEventSyncJob.WriteGroupAsync.
            return await WriteOneByOneAsync(instance, periodKey, items, cells, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BusinessRuleException or DomainException)
        {
            MarkRejected(items, cells[0].RowKey, ex);
            return 0;
        }

        Distribute(items, written);
        return written.Applied;
    }

    private async Task<int> WriteOneByOneAsync(
        TableInstance instance, PeriodKey periodKey, List<Item> items, List<IntegrationCellValue> cells, CancellationToken ct)
    {
        var applied = 0;
        foreach (var cell in cells)
        {
            try
            {
                var written = await patcher
                    .ApplyIntegrationAsync(instance.DocumentId, instance.Id, periodKey, [cell], ct)
                    .ConfigureAwait(false);
                Distribute(items, written);
                applied += written.Applied;
            }
            catch (AccessDeniedException)
            {
                foreach (var item in items)
                {
                    item.Abandoned = true;
                }

                return applied;
            }
            catch (Exception ex) when (ex is BusinessRuleException or DomainException)
            {
                MarkRejected(items, cell.RowKey, ex);
            }
        }

        return applied;
    }

    private void Distribute(List<Item> items, IntegrationWriteResult written)
    {
        _conflicts |= written.WriteConflicts is { Count: > 0 };
        Mark(items, written.KeptManual, RowWindowValueStatus.KeptManual, null);
        Mark(items, written.WriteConflicts ?? [], RowWindowValueStatus.SourceError, WriteConflictCode);
        Mark(items, written.AwaitingConfirmation ?? [], RowWindowValueStatus.SourceError, NeedsConfirmationCode);
        foreach (var skip in written.SkippedApprovedMonth ?? [])
        {
            Mark(items, [skip.Cell], RowWindowValueStatus.SourceError, ErrorCodes.AccessDenied, skip);
        }
    }

    private static void MarkRejected(List<Item> items, string rowKey, Exception ex)
        => Mark(
            items,
            [rowKey],
            RowWindowValueStatus.SourceError,
            ex switch
            {
                EcrException ecr => ecr.ErrorCode,
                DomainException domain => domain.ErrorCode,
                _ => TransportMissingCode,
            });

    private static void Mark(
        List<Item> items, IReadOnlyList<string> entries, RowWindowValueStatus status, string? code, ApprovedMonthSkip? waiting = null)
    {
        foreach (var entry in entries)
        {
            var at = entry.IndexOf(':', StringComparison.Ordinal);
            var key = at > 0 ? entry[..at] : entry;
            foreach (var item in items.Where(i => string.Equals(i.RowKey, key, StringComparison.OrdinalIgnoreCase)))
            {
                item.Override(status, code);
                item.Waiting = waiting;
            }
        }
    }

    /// <summary>
    /// Журнал покриття: вікно чи джерело рядка змінилося, а нового числа немає — у комірці лишилося число
    /// попереднього вікна чи джерела (аудит I1-03).
    /// </summary>
    /// <remarks>
    /// ⛔ Інтеграція комірку не стирає (R-B4: <c>IntegrationValue</c> ніколи не null), тож без цього людина бачила
    /// правдоподібне 0,93 Sm3 за вікно 10:00–11:00 у рядку, де вікно вже 10:00–10:05 і PI нічого не дав. Подія —
    /// на те джерело, чиє число лишилося, раз на зміну: наступний прогін бачить чинним уже новий запис
    /// (NoData/SourceError/…), а не Fetched. Стирати комірку — окреме рішення (новий шлях запису, D-118).
    /// <para>
    /// A row that is asked for again at once is not told here: the next pass brings its number, or tells that there is none.
    /// </para>
    /// </remarks>
    private async Task JournalStaleAsync(
        MapView view, TableInstance instance, PeriodKey periodKey, List<Item> items, CancellationToken ct)
    {
        if (coverage is null)
        {
            return;
        }

        var map = view.Map;
        var asksAgain = _conflicts && jobs is not null;
        var settled = items.Where(i => !i.Abandoned && !(asksAgain && IsConflict(i.Status, i.ErrorCode))).ToList();
        var stale = settled
            .Where(i => i.WroteOutdated || KeepsStaleValue(map, i))
            .Select(i => (Item: i, SourceId: i.WroteOutdated ? i.SourceEntityId : i.Previous!.SourceEntityId))
            .ToList();
        stale.AddRange(await KeptSinceConflictAsync(view, instance, settled, ct).ConfigureAwait(false));

        var events = stale
            .Select(s => new CoverageEvent(
                s.SourceId,
                periodKey,
                CollectionCoverage.SkippedNoData,
                CoverageDetails.RowWindowStale(s.Item.RowKey, map.Id, s.Item.Status)))
            .ToList();

        await coverage.RecordManyAsync(events, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// fx-integration-approved-month: a value that waits for the return of a month is told with the value and the month, as in a
    /// collection; the provenance keeps only an error code. Once per value: a repeated run with the same number adds nothing.
    /// </summary>
    private async Task JournalWaitingAsync(PeriodKey periodKey, List<Item> items, CancellationToken ct)
    {
        if (coverage is null)
        {
            return;
        }

        var events = items
            .Where(i => i is { Abandoned: false, Waiting: not null }
                        && !(i.Previous is { Status: RowWindowValueStatus.SourceError, ErrorCode: ErrorCodes.AccessDenied } previous
                             && previous.ValueTarget == i.Fold?.ValueTarget))
            .Select(i => new CoverageEvent(
                i.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict, CoverageDetails.ApprovedMonth(i.Waiting!)))
            .ToList();

        await coverage.RecordManyAsync(events, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rows that were asked for again and have no number now either. What the last run left in the cell is not in its record, so the cell is
    /// looked at: whose number it is, is said by the newest record with that number. One command, and only when there is such a row.
    /// </summary>
    private async Task<List<(Item Item, int SourceId)>> KeptSinceConflictAsync(
        MapView view, TableInstance instance, List<Item> settled, CancellationToken ct)
    {
        var rows = settled
            .Where(i => HasNoNumber(i.Status) && !IsConflict(i.Status, i.ErrorCode)
                        && i.Previous is { } previous && IsConflict(previous.Status, previous.ErrorCode))
            .ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var (periodKey, tableInstanceId, target, mapped) = (instance.PeriodKeyValue, instance.Id, view.Target, view.Map.TargetColumnDefId);
        List<string> rowKeys = [.. rows.Select(i => i.RowKey)];
        var newest =
            from v in db.RowWindowValues.AsNoTracking()
            join r in RowsOf(tableInstanceId, periodKey, rowKeys) on v.RowKey equals r.RowKeyValue
            join c in db.CellValues.AsNoTracking() on new { r.PeriodKeyValue, r.Id } equals new { c.PeriodKeyValue, Id = c.TableRowId }
            where v.PeriodKey == periodKey && v.TableInstanceId == tableInstanceId && (v.ColumnDefId == target || v.ColumnDefId == mapped)
                  && c.ColumnDefId == target && v.ValueTarget != null && c.ValueNumeric == v.ValueTarget
            group v.Id by v.RowKey
            into numbers
            select numbers.Max();
        var owners = (await db.RowWindowValues.AsNoTracking()
                .Where(v => v.PeriodKey == periodKey && newest.Contains(v.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(v => v.RowKey, StringComparer.OrdinalIgnoreCase);

        return
        [
            .. rows
                .Where(i => owners.TryGetValue(i.RowKey, out var owner)
                            && (i.Status is RowWindowValueStatus.NotApplicable || IsOfAnother(view.Map, owner, i)))
                .Select(i => (i, owners[i.RowKey].SourceEntityId)),
        ];
    }

    private static bool IsConflict(RowWindowValueStatus status, string? code)
        => status is RowWindowValueStatus.SourceError && code == WriteConflictCode;

    private static bool HasNoNumber(RowWindowValueStatus status)
        => status is RowWindowValueStatus.NoData or RowWindowValueStatus.SourceError
            or RowWindowValueStatus.InvalidWindow or RowWindowValueStatus.NotApplicable;

    /// <summary>Попередній запис дав число, новий — ні, і відповідає він уже іншому вікну чи джерелу.</summary>
    private static bool KeepsStaleValue(RowWindowMap map, Item item)
    {
        if (item.Previous is not { Status: RowWindowValueStatus.Fetched or RowWindowValueStatus.Partial } previous
            || !HasNoNumber(item.Status))
        {
            return false;
        }

        // Селектор пішов від джерела — число в комірці не цього рядка, навіть за того самого вікна.
        if (item.Status is RowWindowValueStatus.NotApplicable)
        {
            return true;
        }

        // Те саме вікно й джерело (повтор незакритого вікна, збій на повторі) — число все ще «своє».
        return IsOfAnother(map, previous, item);
    }

    /// <summary>Whether the record is of another window, source or way to count than the row has now.</summary>
    private static bool IsOfAnother(RowWindowMap map, RowWindowValue previous, Item item)
        => previous.FromUtc != item.FromUtc
               || previous.ToUtc != item.ToUtc
               || previous.RowWindowMapId != map.Id
               || previous.SourceEntityId != item.SourceEntityId
               || !string.Equals(previous.SourceField, item.SourceField, StringComparison.OrdinalIgnoreCase)
               || previous.Summary != map.Summary
               || previous.TargetUnitId != map.TargetUnitId;

    /// <summary>Знімає чинні записи запитом, потім додає нові (унікальний індекс «чинний — один»).</summary>
    private async Task RecordAsync(
        MapView view, TableInstance instance, List<Item> items, RowContext context, DateTime now, CancellationToken ct)
    {
        // B2: провенанс — на колонці версії ЕКЗЕМПЛЯРА (для періоду «до X» — старої).
        var map = view.Map;
        var recorded = items.Where(i => !i.Abandoned).ToList();
        if (recorded.Count == 0)
        {
            return;
        }

        var superseded = new List<long>();
        foreach (var item in recorded)
        {
            if (context.Current.Remove((item.RowKey.ToUpperInvariant(), view.Target), out var previous))
            {
                superseded.Add(previous.Id);
            }
        }

        var values = new Dictionary<Item, RowWindowValue>(ReferenceEqualityComparer.Instance);
        foreach (var item in recorded)
        {
            var value = new RowWindowValue(
                instance.PeriodKeyValue,
                instance.Id,
                item.RowKey,
                view.Target,
                map.Id,
                item.SourceEntityId,
                item.SourceField,
                item.FromUtc,
                item.ToUtc,
                map.Summary,
                map.TargetUnitId,
                now);

            Fill(item, value);
            values[item] = value;
            context.Current[(item.RowKey.ToUpperInvariant(), view.Target)] = value;
        }

        // A refresh and the job of the table may take the same rows at once (both come back when a row is no longer being edited). So the records
        // are taken off by their place, not only the ones this run has seen, and one run at a time: else the later one fails on the unique index.
        // By a query, not by the tracker (L3-03): the patcher may clear the tracker between the reading and here.
        var rowKeys = recorded.Select(i => i.RowKey).ToList();
        var resource = string.Create(CultureInfo.InvariantCulture, $"ecr.row-window-record.{instance.Id}");
        await db.Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async token =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
                    await db.Database
                        .ExecuteSqlAsync(
                            $"""
                            DECLARE @granted int;
                            EXEC @granted = sys.sp_getapplock @Resource = {resource}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;
                            IF @granted < 0 THROW 51205, N'The lock of the row windows of a table was not granted.', 1;
                            """,
                            token)
                        .ConfigureAwait(false);

                    // Another run has been here since this one looked, for another window, source or way to count, or the source has answered it
                    // differently: it cannot be known whose number the cell has, so the row is read once more. The next run finds this record and
                    // compares it with the row as it is.
                    var others = await db.RowWindowValues.AsNoTracking()
                        .Where(v => v.PeriodKey == instance.PeriodKeyValue && v.TableInstanceId == instance.Id && v.IsCurrent
                                    && v.ColumnDefId == view.Target && rowKeys.Contains(v.RowKey) && !superseded.Contains(v.Id))
                        .ToListAsync(token)
                        .ConfigureAwait(false);
                    foreach (var (item, value) in values)
                    {
                        if (others.Exists(o => string.Equals(o.RowKey, item.RowKey, StringComparison.OrdinalIgnoreCase)
                                               && (!IsOfTheSame(o, value) || HasAnotherNumber(o, value))))
                        {
                            AskAgain(item);
                            Fill(item, value);
                        }
                    }

                    await db.RowWindowValues
                        .Where(v => v.PeriodKey == instance.PeriodKeyValue && v.TableInstanceId == instance.Id && v.IsCurrent
                                    && (superseded.Contains(v.Id) || (v.ColumnDefId == view.Target && rowKeys.Contains(v.RowKey))))
                        .ExecuteUpdateAsync(set => set.SetProperty(v => v.IsCurrent, false), token)
                        .ConfigureAwait(false);
                    await InsertAsync(instance, view, now, values.Values, token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);

        // The window was changed after the look before the writing. This look comes after the record is there for everybody: whoever changes the
        // window later is served by a run that finds the record of the older one and reads again.
        var moved = await MovedAsync(view, instance, context, recorded, ct).ConfigureAwait(false);
        var outdated = recorded.Where(i => moved.Contains(i.RowKey)).ToList();
        if (outdated.Count > 0)
        {
            outdated.ForEach(AskAgain);
            var ids = outdated.Select(i => values[i].Id).ToList();
            await db.RowWindowValues
                .Where(v => v.PeriodKey == instance.PeriodKeyValue && ids.Contains(v.Id) && v.IsCurrent)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(v => v.Status, RowWindowValueStatus.SourceError).SetProperty(v => v.ErrorCode, WriteConflictCode), ct)
                .ConfigureAwait(false);
        }

        static bool IsOfTheSame(RowWindowValue one, RowWindowValue two)
            => one.FromUtc == two.FromUtc && one.ToUtc == two.ToUtc && one.RowWindowMapId == two.RowWindowMapId
               && one.SourceEntityId == two.SourceEntityId && string.Equals(one.SourceField, two.SourceField, StringComparison.OrdinalIgnoreCase)
               && one.Summary == two.Summary && one.TargetUnitId == two.TargetUnitId;

        // A number of a person stays whatever the source has answered to either of them.
        static bool HasAnotherNumber(RowWindowValue other, RowWindowValue own)
            => other.Status is RowWindowValueStatus.Fetched or RowWindowValueStatus.Partial
               && own.Status != RowWindowValueStatus.KeptManual && other.ValueTarget != own.ValueTarget;
    }

    /// <summary>As a number that met a row being changed: the row is read again by a job of its own, and a refresh is not over until then.</summary>
    private void AskAgain(Item item)
    {
        item.WroteOutdated |= item is { Status: RowWindowValueStatus.Fetched or RowWindowValueStatus.Partial, Fold.ValueTarget: not null };
        item.Override(RowWindowValueStatus.SourceError, WriteConflictCode);
        _conflicts = true;
    }

    /// <summary>
    /// Adds the records with one command, whatever their number: the tracker would send one for every forty rows. The records get their ids, by which
    /// <see cref="RecordAsync"/> finds them again.
    /// </summary>
    private async Task InsertAsync(TableInstance instance, MapView view, DateTime now, IReadOnlyCollection<RowWindowValue> values, CancellationToken ct)
    {
        var rows = JsonSerializer.Serialize(values.Select(v => new
        {
            r = v.RowKey,
            e = v.SourceEntityId,
            f = v.SourceField,
            b = Moment(v.FromUtc),
            t = Moment(v.ToUtc),
            c = (byte)v.ComputedBy,
            s = v.ValueSource,
            u = v.SourceUnitSymbol,
            v = v.ValueTarget,
            x = v.ConversionFactor,
            n = v.PointCount,
            g = v.PercentGood,
            a = v.Status.ToString(),
            q = v.ErrorCode,
        }));
        var added = await db.Database
            .SqlQuery<AddedRecord>($"""
                INSERT INTO ext.RowWindowValue
                    (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc, Summary, ComputedBy,
                     ValueSource, SourceUnitSymbol, ValueTarget, TargetUnitId, ConversionFactor, PointCount, PercentGood, Status, ErrorCode, RetrievedAt, IsCurrent)
                OUTPUT inserted.Id, inserted.RowKey
                SELECT {instance.PeriodKeyValue}, {instance.Id}, r.RowKey, {view.Target}, {view.Map.Id}, r.SourceEntityId, r.SourceField, r.FromUtc, r.ToUtc,
                       {(byte)view.Map.Summary}, r.ComputedBy, r.ValueSource, r.SourceUnitSymbol, r.ValueTarget, {view.Map.TargetUnitId},
                       r.ConversionFactor, r.PointCount, r.PercentGood, r.Status, r.ErrorCode, CAST({Moment(now)} AS datetime2(3)), 1
                  FROM OPENJSON({rows})
                       WITH (RowKey nvarchar(100) '$.r', SourceEntityId int '$.e', SourceField nvarchar(200) '$.f', FromUtc datetime2(3) '$.b',
                             ToUtc datetime2(3) '$.t', ComputedBy tinyint '$.c', ValueSource decimal(34, 16) '$.s', SourceUnitSymbol nvarchar(64) '$.u',
                             ValueTarget decimal(34, 16) '$.v', ConversionFactor decimal(34, 16) '$.x', PointCount int '$.n', PercentGood decimal(5, 2) '$.g',
                             Status nvarchar(32) '$.a', ErrorCode varchar(32) '$.q') AS r
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var ids = added.ToDictionary(a => a.RowKey, a => a.Id, StringComparer.Ordinal);
        foreach (var value in values)
        {
            db.Entry(value).Property(v => v.Id).CurrentValue = ids[value.RowKey];
        }

        // Milliseconds, as the columns are.
        static string Moment(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    /// <summary>What <see cref="InsertAsync"/> gets back.</summary>
    private sealed record AddedRecord(long Id, string RowKey);

    private static void Fill(Item item, RowWindowValue value)
        => value.Record(
            item.Status,
            item.Read is { ComputedBy: WindowComputedBy.Server } ? RowWindowComputedBy.Server : RowWindowComputedBy.Local,
            item.Fold?.ValueSource,
            item.Fold?.SourceUnitSymbol,
            item.Fold?.ValueTarget,
            item.Fold?.Factor,
            item.Read?.PointCount ?? 0,
            item.Read?.PercentGood,
            item.ErrorCode);

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Прив'язка з колонками в таблиці екземпляра (B2: для періоду «до X» — колонки старої версії).</summary>
    private sealed record MapView(RowWindowMap Map, int Target, int Start, int End, int? Selector);

    private sealed record CellRead(string RowKey, int ColumnId, DateTime? Date, string? Text, long? EntryId);

    private sealed record RowCells(string Key, Dictionary<int, CellRead> Cells);

    private sealed record RowContext(
        List<RowCells> Rows,
        Dictionary<long, string> EntryCodes,
        Dictionary<(string RowKey, int ColumnId), RowWindowValue> Current);

    /// <summary>A row of a run: settled at once, or by the answer to a question.</summary>
    private sealed record Planned(Item? Item, Question? Question);

    /// <summary>The window of one row that the source is asked for.</summary>
    private sealed record Question(
        RowWindowMap Map, string RowKey, RowWindowSource Source, RowWindowSpan Span, SourceEntity? Entity, DataSource? DataSource, RowWindowValue? Previous)
    {
        /// <summary>What came of it; there for every question after <see cref="AskAsync"/>.</summary>
        public Item? Answer { get; set; }
    }

    /// <summary>Наслідок одного рядка перед записом.</summary>
    private sealed class Item(
        string rowKey,
        int sourceEntityId,
        string sourceField,
        DateTime fromUtc,
        DateTime toUtc,
        RowWindowFold? fold,
        WindowResult? result)
    {
        /// <summary>Мітка «немає меж» для недійсного вікна: колонки провенансу не приймають <c>NULL</c>.</summary>
        public static readonly DateTime Placeholder = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        public string RowKey { get; } = rowKey;

        /// <summary>Сутність джерела провенансу; для «немає джерела» — та, чиє число лишилося в комірці.</summary>
        public int SourceEntityId { get; } = sourceEntityId;

        public string SourceField { get; } = sourceField;

        public DateTime FromUtc { get; } = fromUtc;

        public DateTime ToUtc { get; } = toUtc;

        public RowWindowFold? Fold { get; } = fold;

        public WindowResult? Read { get; } = result;

        /// <summary>Не журналювати: запис комірок відмовлено (період закрили).</summary>
        public bool Abandoned { get; set; }

        /// <summary>Чинний запис провенансу комірки ДО цього прогону; <c>null</c> — не підтягували.</summary>
        public RowWindowValue? Previous { get; set; }

        /// <summary>The value was written, and the row has another window or another run was there: the cell may have a number of the older one.</summary>
        public bool WroteOutdated { get; set; }

        /// <summary>The value was not written because an approved month shows the cell.</summary>
        public ApprovedMonthSkip? Waiting { get; set; }

        public RowWindowValueStatus Status { get; private set; } = fold?.Status ?? RowWindowValueStatus.InvalidWindow;

        public string? ErrorCode { get; private set; } = fold?.ErrorCode;

        public void Override(RowWindowValueStatus status, string? code)
        {
            Status = status;
            ErrorCode = code;
        }

        public static Item Failed(string rowKey, RowWindowSource source, RowWindowSpan span, string code, RowWindowValue? previous)
            => new(rowKey, source.SourceEntityId, source.SourceField, span.FromUtc, span.ToUtc,
                new RowWindowFold(RowWindowValueStatus.SourceError, null, null, null, null, code), null)
            {
                Previous = previous,
            };

        public static Item Invalid(string rowKey, int sourceEntityId, string sourceField, DateTime? start, DateTime? end)
            => new(rowKey, sourceEntityId, sourceField, start ?? end ?? Placeholder, end ?? start ?? Placeholder, null, null);

        /// <summary>Для значення селектора джерела немає; провенанс — на джерело попереднього запису.</summary>
        public static Item NotApplicable(string rowKey, RowWindowValue previous, RowWindowSpan span)
            => new(rowKey, previous.SourceEntityId, previous.SourceField, span.FromUtc, span.ToUtc,
                new RowWindowFold(RowWindowValueStatus.NotApplicable, null, null, null, null, null), null);
    }

    /// <summary>Лічильники прогону (прогрес <c>jobs.rowWindowDone</c>).</summary>
    private sealed class Totals
    {
        public int Fetched { get; set; }

        public int Partial { get; set; }

        public int NoData { get; set; }

        public int KeptManual { get; set; }

        public int Failed { get; set; }

        public int Invalid { get; set; }

        public int NotApplicable { get; set; }
    }
}
