// src/Ecr.Infrastructure/Jobs/EditAutoRecalculation.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ D-577 (Q2, рішення людини 26.11: «автоперерахунок методологій після правок — так, тихо»): після успішного проходу
/// <see cref="FormulaRecalculationJob"/> З НАСІННЯМ (правка людини: PATCH, вставка, імпорт, додано/видалено рядок, «з
/// дозволу») — автоперерахунок методологій документа за періоди правки, з відкладенням і злиттям
/// (<see cref="ICalculationTrigger.RequestAfterEditAsync(long, PeriodKey, CancellationToken)"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Доти методології після правки не рахувались ніколи: банер «Calculation results are out of date» стояв увесь час
/// введення, і кожен раз треба було тиснути F9 (13–17 с на Land). Тепер чип показує «у черзі / рахується / актуально».
/// </para>
/// <para>
/// ⚠ Лише документ, у якого є методології (активна прив'язка <c>calc.CalculationBinding</c> до таблиці будь-якого його
/// екземпляра в періодах правки) — одним запитом; документ без методологій не ставить нічого (прогін формул лише повторив
/// би вже зроблене). Прохід лише з міжперіодних джерел (без насіння, його ставить сам перерахунок) сюди не доходить, тож
/// петлі «перерахунок → формули → перерахунок» немає.
/// </para>
/// <para>
/// ✎ Річна розкладка (рішення координатора): правка місячної колонки — свій місяць; правка НЕ-місячної колонки якоря
/// (загальні дані року) — ще й місяці року, що її читають (<c>WithReaderMonthsAsync</c>), тож нічого не лишається
/// застарілим мовчки.
/// </para>
/// <para>
/// ⚠ Аварійний вимикач — <c>Calculations:AutoRecalcAfterEdit:Enabled</c> (типово <c>true</c>). Збій постановки не валить
/// задачу формул (її записи вже закомічено): помилка — у журнал, а застарілість лишається видимою в чипі.
/// </para>
/// </remarks>
public sealed partial class EditAutoRecalculation(
    EcrDbContext db,
    ICalculationTrigger trigger,
    IConfiguration? configuration = null,
    ILogger<EditAutoRecalculation>? logger = null,
    // ⛔ perf («perf max», FormulaJobFixedCostTests): у DI — singleton-кеш прив'язаних таблиць і знімки версій у пам'яті:
    // задача формул документа БЕЗ методологій не звертається до бази взагалі. Без них (ручна збірка в тестах) — запит.
    BoundTablesCache? boundTables = null,
    IMetadataCache? metadata = null,
    // ✎ D-577 (річна розкладка): правка загальних (не-місячних) даних якоря будить місяці-читачі. Без реєстру — лише
    // періоди правки, як доти.
    ITemplateLayoutRegistry? layouts = null,
    // fx-common-column-freshness: the months whose results the edit made out of date; without it nothing is marked.
    ReaderMonthMarks? readerMonths = null)
{
    /// <summary>Ключ аварійного вимикача.</summary>
    public const string EnabledKey = "Calculations:AutoRecalcAfterEdit:Enabled";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Ставить автоперерахунок методологій документа за періоди правки.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Періоди, у які записала правка (насіння й похідні формул).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки періодів поставлено.</returns>
    public async Task<int> OnEditedAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => await OnEditedAsync(documentId, periodKeys, templateVersionIds: null, ct).ConfigureAwait(false);

    /// <summary>Те саме з версіями шаблонів екземплярів правки, уже прочитаними задачею формул (ворота без бази).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Періоди правки.</param>
    /// <param name="templateVersionIds">Версії шаблонів екземплярів у цих періодах; <c>null</c> — невідомо (запит).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки періодів поставлено.</returns>
    public Task<int> OnEditedAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlySet<int>? templateVersionIds, CancellationToken ct)
        => OnEditedAsync(documentId, periodKeys, templateVersionIds, changedColumns: null, ct);

    /// <summary>Те саме з колонками, які змінив прохід формул за періодом (річна розкладка — місяці-читачі якоря).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Періоди правки.</param>
    /// <param name="templateVersionIds">Версії шаблонів екземплярів у цих періодах; <c>null</c> — невідомо (запит).</param>
    /// <param name="changedColumns">Змінені колонки за періодом (насіння й похідні); <c>null</c> — невідомо (без розширення).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки періодів поставлено.</returns>
    public Task<int> OnEditedAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlySet<int>? templateVersionIds,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? changedColumns, CancellationToken ct)
        => OnEditedAsync(
            documentId,
            new EditedPeriods(periodKeys) { TemplateVersionIds = templateVersionIds, ChangedColumns = changedColumns },
            ct);

    /// <summary>Повний варіант: усе, що задача формул знає про правку (<see cref="EditedPeriods"/>).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="edit">Правка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки періодів поставлено.</returns>
    public async Task<int> OnEditedAsync(long documentId, EditedPeriods edit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(edit.PeriodKeys);
        var enabled = configuration?.GetValue(EnabledKey, true) != false;
        if (documentId == 0 || edit.PeriodKeys.Count == 0 || (!enabled && readerMonths is null))
        {
            return 0;
        }

        try
        {
            var keys = edit.PeriodKeys.Distinct().ToList();
            if (boundTables is not null && metadata is not null && edit.TemplateVersionIds is { Count: > 0 } versions)
            {
                var bound = await boundTables.GetAsync(db, ct).ConfigureAwait(false);
                var any = false;
                foreach (var versionId in versions)
                {
                    var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
                    any |= snapshot.Sheets.SelectMany(sheet => sheet.Tables).Any(t => bound.Contains(t.Id));
                }

                if (!any)
                {
                    return 0;
                }
            }
            else
            {
                var withMethodologies = await db.TableInstances
                    .AsNoTracking()
                    .Where(i => i.DocumentId == documentId && keys.Contains(i.PeriodKeyValue)
                                && db.CalculationBindings.Any(b => b.IsActive && b.TableDefId == i.TableDefId))
                    .Select(i => i.PeriodKeyValue)
                    .Distinct()
                    .OrderBy(k => k)
                    .Take(keys.Count)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                // ⚠ Прив'язка — до таблиці, а скрипт методології читає й інші таблиці документа: період без прив'язаної таблиці,
                // але з правкою, рахується, якщо в документі є методології хоч в одному з періодів правки.
                if (withMethodologies.Count == 0)
                {
                    return 0;
                }
            }

            // Read once per year and edit, for the marks and for the automatic recalculation.
            var readers = new Dictionary<int, MethodologyReaders>();
            await MarkReaderMonthsAsync(documentId, keys, edit, readers, ct).ConfigureAwait(false);
            if (!enabled)
            {
                return 0;
            }

            var periods = await WithReaderMonthsAsync(documentId, keys, edit.TemplateVersionIds, edit.ChangedColumns, readers, ct)
                .ConfigureAwait(false);

            // ✎ Огляд H1: період, у який хук документа-джерела вже поставив ВЛАСНИЙ перерахунок (з місяцями правки, D-572), —
            // не ставимо: злиття без місяців розширило б його на весь рік, а другий запит — ще один повний прогін.
            if (edit.Claimed is { Count: > 0 } claimed)
            {
                periods = [.. periods.Where(p => !claimed.Contains(p))];
            }

            // ✎ Огляд H2 (c): важкий документ (рядків за період понад межу) — без автоперерахунку: прогін тримав би лок
            // документа так довго, що проходи формул після кожної правки відкладались би; там лишається «застаріло» + кнопка.
            periods = await WithoutHeavyAsync(documentId, periods, ct).ConfigureAwait(false);

            return await EnqueueAsync(documentId, periods, edit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEnqueueFailed(_logger, documentId, ex);
            return 0;
        }
    }

    /// <summary>Ключ межі рядків документа за період, понад яку автоперерахунку немає (огляд H2 (c)); 0 — без межі.</summary>
    public const string MaxRowsKey = "Calculations:AutoRecalcAfterEdit:MaxRowsPerPeriod";

    /// <summary>
    /// ✎ Огляд H2 (c): типова межа — 20 000 живих рядків документа за період. ⚠ Перед увімкненням на live потрібен вимір на
    /// стенді Land (тривалість прогону місяця й відкладення проходів формул під локом документа); документи понад межу —
    /// лише «застаріло» + «Перерахувати», як доти.
    /// </summary>
    public const int DefaultMaxRowsPerPeriod = 20_000;

    private async Task<List<int>> WithoutHeavyAsync(long documentId, List<int> periods, CancellationToken ct)
    {
        var max = configuration?.GetValue(MaxRowsKey, DefaultMaxRowsPerPeriod) ?? DefaultMaxRowsPerPeriod;
        if (periods.Count == 0 || max <= 0)
        {
            return periods;
        }

        var light = new List<int>(periods.Count);
        foreach (var period in periods)
        {
            // Лічба обірвана на max+1: ціна запиту не росте з розміром документа.
            var rows = await db.TableRows
                .AsNoTracking()
                .Where(r => r.PeriodKeyValue == period && !r.IsDeleted
                            && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.PeriodKeyValue == period
                                                          && i.DocumentId == documentId))
                .Select(r => r.Id)
                .OrderBy(id => id)
                .Take(max + 1)
                .CountAsync(ct)
                .ConfigureAwait(false);
            if (rows > max)
            {
                LogHeavySkipped(_logger, documentId, period, max);
                continue;
            }

            light.Add(period);
        }

        return light;
    }

    /// <summary>
    /// ✎ D-577 (рішення координатора, річна розкладка): правка НЕ-місячної колонки якоря (загальні дані року, D-540) змінює
    /// входи кожного місяця року, що її читає, — такі місяці теж ставляться, інакше вони мовчки лишались застарілими.
    /// </summary>
    /// <remarks>
    /// Читач — за полями, які читає скрипт методологій документа (<c>calc.MethodologyReadField</c>, D-568): поле з кодом зміненої
    /// не-місячної колонки — читає; версія без запису, з маркером «читає будь-що» (<c>*</c>) чи формульна — консервативно
    /// читає. Місяці — ті, де в документа є екземпляри таблиць у році; закриті, не відкриті й затверджені відсіє сама
    /// постановка (<see cref="ICalculationTrigger.RequestAfterEditAsync(long, PeriodKey, CancellationToken)"/>). Звернення до бази — лише коли правка справді
    /// зачепила не-місячну колонку версії річної розкладки (рідко), не на кожну правку.
    /// </remarks>
    internal Task<List<int>> WithReaderMonthsAsync(
        long documentId, List<int> keys, IReadOnlySet<int>? templateVersionIds,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? changedColumns, CancellationToken ct)
        => WithReaderMonthsAsync(documentId, keys, templateVersionIds, changedColumns, [], ct);

    private async Task<List<int>> WithReaderMonthsAsync(
        long documentId, List<int> keys, IReadOnlySet<int>? templateVersionIds,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? changedColumns, Dictionary<int, MethodologyReaders> readers, CancellationToken ct)
    {
        var result = keys.ToHashSet();
        foreach (var (year, names) in await YearlyNamesAsync(keys, templateVersionIds, changedColumns, written: null, ct).ConfigureAwait(false))
        {
            if (names.IsEmpty || (await ReadersAsync(documentId, year, readers, ct).ConfigureAwait(false)).Of(names).Count == 0)
            {
                continue;
            }

            var from = year * 100;
            var to = (year + 1) * 100;
            foreach (var month in await db.TableInstances
                         .AsNoTracking()
                         .Where(i => i.DocumentId == documentId && i.PeriodKeyValue > from && i.PeriodKeyValue < to)
                         .Select(i => i.PeriodKeyValue)
                         .Distinct()
                         .OrderBy(k => k)
                         .Take(100)
                         .ToListAsync(ct)
                         .ConfigureAwait(false))
            {
                result.Add(month);
            }
        }

        return result.Count == keys.Count ? keys : [.. result.Order()];
    }

    /// <summary>
    /// fx-common-column-freshness: the months whose results the formulas of the edit made out of date (<see cref="ReaderMonthMarks"/>),
    /// also when nothing is recalculated. Common columns that were WRITTEN are marked with the edit already (<see cref="AuditWriter"/>).
    /// </summary>
    private async Task MarkReaderMonthsAsync(
        long documentId, List<int> keys, EditedPeriods edit, Dictionary<int, MethodologyReaders> readers, CancellationToken ct)
    {
        if (readerMonths is null || edit.ChangedColumns is not { } changed)
        {
            return;
        }

        try
        {
            // The month of the edit has the edit in its own journal; a month where only a formula wrote has nothing there.
            HashSet<int> edited = edit.SeedColumns?.Keys.ToHashSet() ?? [];
            foreach (var (year, names) in await YearlyNamesAsync(keys, edit.TemplateVersionIds, changed, edit.SeedColumns, ct).ConfigureAwait(false))
            {
                if (!names.IsEmpty)
                {
                    await readerMonths
                        .MarkYearAsync(documentId, year, await ReadersAsync(documentId, year, readers, ct).ConfigureAwait(false), names, edited, ct)
                        .ConfigureAwait(false);
                }
            }

            foreach (var key in keys.Where(k => !edited.Contains(k)))
            {
                var names = await NamesInMonthAsync(edit.TemplateVersionIds, changed.GetValueOrDefault(key), ct).ConfigureAwait(false);
                if (!names.IsEmpty)
                {
                    await readerMonths
                        .MarkMonthAsync(documentId, key, await ReadersAsync(documentId, key / 100, readers, ct).ConfigureAwait(false), names, ct)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogMarkFailed(_logger, documentId, ex);
        }
    }

    private async Task<MethodologyReaders> ReadersAsync(
        long documentId, int year, Dictionary<int, MethodologyReaders> readers, CancellationToken ct)
    {
        if (!readers.TryGetValue(year, out var loaded))
        {
            readers[year] = loaded = await MethodologyReaders.LoadAsync(db, documentId, year, ct).ConfigureAwait(false);
        }

        return loaded;
    }

    /// <summary>
    /// What an edit changed for the OTHER months of each year (year layout only): common columns by code and ✎ огляд M6 - month columns
    /// by the name a script reads them under (link of the template or the usual code).
    /// </summary>
    /// <param name="keys">Months written.</param>
    /// <param name="templateVersionIds">Template versions.</param>
    /// <param name="changedColumns">Changed columns by month.</param>
    /// <param name="written">Common columns to leave out, by month; <c>null</c> - none.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<Dictionary<int, ChangedNames>> YearlyNamesAsync(
        List<int> keys, IReadOnlySet<int>? templateVersionIds, IReadOnlyDictionary<int, IReadOnlySet<int>>? changedColumns,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? written, CancellationToken ct)
    {
        var yearly = new Dictionary<int, ChangedNames>();
        if (layouts is not { HasAny: true } || metadata is null || changedColumns is null || templateVersionIds is null)
        {
            return yearly;
        }

        foreach (var versionId in templateVersionIds.Where(layouts.IsYearVersion))
        {
            var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
            foreach (var key in keys)
            {
                foreach (var columnId in changedColumns.GetValueOrDefault(key) ?? new HashSet<int>())
                {
                    if (!snapshot.ColumnsById.TryGetValue(columnId, out var column))
                    {
                        continue;
                    }

                    if (!yearly.TryGetValue(key / 100, out var names))
                    {
                        yearly[key / 100] = names = new ChangedNames();
                    }

                    if (column.IsMonthColumn)
                    {
                        names.MonthBases.UnionWith(MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column));
                    }
                    else if (written?.GetValueOrDefault(key)?.Contains(columnId) != true)
                    {
                        AddCode(names, snapshot, column);
                    }
                }
            }
        }

        return yearly;
    }

    /// <summary>The names under which the scripts of the month itself read the changed columns, in any layout.</summary>
    private async Task<ChangedNames> NamesInMonthAsync(
        IReadOnlySet<int>? templateVersionIds, IReadOnlySet<int>? columnIds, CancellationToken ct)
    {
        var names = new ChangedNames();
        if (metadata is null || templateVersionIds is null || columnIds is null)
        {
            return names;
        }

        foreach (var versionId in templateVersionIds)
        {
            var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
            foreach (var columnId in columnIds)
            {
                if (snapshot.ColumnsById.TryGetValue(columnId, out var column))
                {
                    AddCode(names, snapshot, column);
                    names.Codes.UnionWith(MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column));
                }
            }
        }

        return names;
    }

    private static void AddCode(
        ChangedNames names, TemplateVersionSnapshot snapshot, ColumnDef column)
    {
        names.Codes.Add(column.Code);
        if (snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
        {
            names.Tables.Add(table.Code);
        }
    }

    private async Task<int> EnqueueAsync(
        long documentId, List<int> keys, EditedPeriods edit, CancellationToken ct)
    {
        var enqueued = 0;
        foreach (var key in keys.Order())
        {
            var approver = edit.ApproverSheets?.GetValueOrDefault(key);

            // ✎ P-1204-ISSUES-ONE-SOURCE (AC-0/AC-3): період, у який людина ЗАПИСАЛА (насіння), — правку дозволено, отже й перерахунок
            // аркушів правки за нього (тригер вирішує за станом: відкритий — як доти, закритий — лише ці аркуші). Live doc 96:
            // правка не-місячної колонки закритого якоря у відкритому році (B24) — без обходу AC-45, тож позначки не було, і
            // закритий січень тригер відкидав мовчки.
            var jobId = edit.SeedColumns?.ContainsKey(key) == true || edit.AdminClosedPeriods?.Contains(key) == true
                ? await trigger.RequestAfterEditInPeriodAsync(
                        documentId, new PeriodKey(key), await EditedSheetsAsync(edit, key, ct).ConfigureAwait(false), approver, ct)
                    .ConfigureAwait(false)
                : approver is { Count: > 0 }
                ? await trigger.RequestAfterEditAsync(documentId, new PeriodKey(key), approver, ct).ConfigureAwait(false)
                : await trigger.RequestAfterEditAsync(documentId, new PeriodKey(key), ct).ConfigureAwait(false);
            if (jobId is not null)
            {
                enqueued++;
            }
        }

        return enqueued;
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE: аркуші, у які людина записала в періоді (колонки насіння → таблиця → аркуш версії); <c>null</c> —
    /// невідомо (тоді закритий період — увесь документ, як обхід AC-45 доти).
    /// </summary>
    private async Task<IReadOnlyCollection<int>?> EditedSheetsAsync(EditedPeriods edit, int periodKey, CancellationToken ct)
    {
        if (metadata is null || edit.SeedColumns?.GetValueOrDefault(periodKey) is not { Count: > 0 } columns
            || edit.TemplateVersionIds is not { Count: > 0 } versions)
        {
            return null;
        }

        var sheets = new SortedSet<int>();
        foreach (var versionId in versions)
        {
            var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
            foreach (var sheet in snapshot.Sheets)
            {
                if (sheet.Tables.Any(t => t.Columns.Any(c => columns.Contains(c.Id))))
                {
                    sheets.Add(sheet.Id);
                }
            }
        }

        return sheets.Count == 0 ? null : sheets;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Автоперерахунок після правки документа {DocumentId} за період {Period} пропущено: рядків понад {Max} (огляд H2).")]
    private static partial void LogHeavySkipped(ILogger logger, long documentId, int period, int max);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The months of document {DocumentId} whose results are out of date after an edit were not marked.")]
    private static partial void LogMarkFailed(ILogger logger, long documentId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Автоперерахунок методологій після правки документа {DocumentId} не поставлено; застарілість видно в чипі.")]
    private static partial void LogEnqueueFailed(ILogger logger, long documentId, Exception exception);
}

/// <summary>
/// ✎ D-577 (Q2, perf): таблиці з активною прив'язкою методології (<c>calc.CalculationBinding</c>) — знімок у пам'яті процесу з
/// TTL <see cref="Lifetime"/>: ворота автоперерахунку після правки без звернення до бази на кожну задачу формул.
/// </summary>
/// <remarks>⚠ Нова прив'язка діє на автоперерахунок щонайпізніше через <see cref="Lifetime"/> (ручне «Перерахувати» — одразу).</remarks>
public sealed class BoundTablesCache
{
    /// <summary>TTL знімка.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private sealed record Entry(IReadOnlySet<int> Tables, long LoadedAtTicks);

    private volatile Entry? _entry;

    /// <summary>Таблиці з активною прив'язкою: з кешу або з бази (кеш порожній чи старший за <see cref="Lifetime"/>).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlySet<int>> GetAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var entry = _entry;
        if (entry is not null && Environment.TickCount64 - entry.LoadedAtTicks < (long)Lifetime.TotalMilliseconds)
        {
            return entry.Tables;
        }

        var started = Environment.TickCount64;
        var tables = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive)
            .Select(b => b.TableDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var set = tables.ToHashSet();
        _entry = new Entry(set, started);
        return set;
    }
}

/// <summary>✎ D-577: що задача формул знає про правку.</summary>
/// <param name="PeriodKeys">Періоди, у які записала правка (насіння й похідні).</param>
public sealed record EditedPeriods(IReadOnlyCollection<int> PeriodKeys)
{
    /// <summary>Версії шаблонів екземплярів у цих періодах; <c>null</c> — невідомо (ворота читають базу).</summary>
    public IReadOnlySet<int>? TemplateVersionIds { get; init; }

    /// <summary>Змінені колонки за періодом; <c>null</c> — невідомо (без розширення на місяці-читачі).</summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>>? ChangedColumns { get; init; }

    /// <summary>✎ M5 (D-442): аркуші правки погоджувача за періодом — автоперерахунок не ставить їм позначку «після подання».</summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>>? ApproverSheets { get; init; }

    /// <summary>
    /// ✎ P-1201-LIMITS: закриті періоди, які правив адміністратор (AC-45), — лише їх автоперерахунок рахує попри закриття.
    /// </summary>
    public IReadOnlySet<int>? AdminClosedPeriods { get; init; }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (AC-3): колонки, які людина ЗАПИСАЛА (насіння), за періодом правки. Період із насінням — правка
    /// там закомічена, тобто дозволена (обхід AC-45, перевідкритий аркуш, якір року B24): перерахунок аркушів цих колонок за
    /// цей період дозволено й у закритому; періоди без насіння (місяці-читачі, похідні) — за звичайним правилом стану.
    /// <c>null</c> — невідомо (як доти: лише <see cref="AdminClosedPeriods"/>).
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>>? SeedColumns { get; init; }

    /// <summary>✎ Огляд H1: періоди, де власний перерахунок уже поставив хук документа-джерела (<see cref="IOwnRecalculationClaims"/>).</summary>
    public IReadOnlySet<int>? Claimed { get; init; }
}

/// <summary>
/// ✎ Огляд H1: хук, що САМ ставить власний перерахунок документа за періоди правки (документ-джерело, з місяцями правки D-572),
/// називає ці періоди, щоб автоперерахунок після правки їх не дублював і не розширював на весь рік.
/// </summary>
public interface IOwnRecalculationClaims
{
    /// <summary>Періоди документа, у які хук поставив (чи злив) власний перерахунок у межах цієї задачі формул.</summary>
    /// <param name="documentId">Документ.</param>
    public IReadOnlySet<int> OwnRecalculationQueued(long documentId);
}
