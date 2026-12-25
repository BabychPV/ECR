using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Q-17: хто володіє коміркою таблиці «місяці в колонках» місячного проєкту
/// (<see cref="IMonthColumnRouter"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Прапор <c>Collection:MonthColumnRouting</c> (за замовчуванням <c>false</c>) читається ОДИН раз на життя
/// роутера (scope = запит/задача). Вимкнено — жоден метод не ходить до бази: <see cref="GetDocumentAsync(long, CancellationToken)"/> і
/// <see cref="ResolveInstancesAsync"/> повертають «не застосовується», а <see cref="ForeignColumnsAsync"/> — порожнє.
/// Це головна гарантія безпеки: до ввімкнення прапора поведінка сховища не відрізняється від попередньої.
/// </para>
/// <para>
/// ⚠ Кеші (документ, екземпляр, календар року) живуть у scope і НЕ інвалідуються: ідентичність екземпляра
/// незмінна, а календар року (рядки <c>doc.Period</c>) у межах одного запиту не змінюється. Значення комірок тут не
/// кешуються — кеш значень власників має інвалідуватися записом (комміт запису Q-17).
/// </para>
/// <para>
/// ✎ B2 L4 (A-2): версія маршрутизованого документа й екземпляра — версія ПЕРІОДУ (після переносу «з місяця X» періоди
/// &lt; X на старій версії з іншими Id колонок); виклик без періоду віддає чинну версію пари і лишений для читань, де періоду
/// немає за змістом.
/// </para>
/// </remarks>
public sealed class MonthColumnRouter : IMonthColumnRouter
{
    /// <summary>Ключ прапора в конфігурації.</summary>
    public const string EnabledKey = "Collection:MonthColumnRouting";

    private readonly EcrDbContext _db;
    private readonly ITemplateLayoutRegistry? _registry;
    private readonly bool _allVersions;
    private readonly Dictionary<long, MonthRoutingDocument?> _documents = [];
    // ✎ B2 L4 (A-2): версія документа залежить від ПЕРІОДУ (перенос «з місяця X»), тож кеш — за парою (документ, період).
    private readonly Dictionary<(long DocumentId, int PeriodKey), MonthRoutingDocument?> _periodDocuments = [];
    private readonly Dictionary<long, MonthRoutingInstance?> _instances = [];
    private readonly Dictionary<(int ProjectId, int Year), YearCalendar> _calendars = [];

    /// <summary>Створює роутер; прапор фіксується на життя об'єкта.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="configuration">Конфігурація (прапор <see cref="EnabledKey"/>).</param>
    public MonthColumnRouter(EcrDbContext db, IConfiguration configuration)
        : this(db, configuration, registry: null)
    {
    }

    /// <summary>Створює роутер із реєстром розкладок версій (D-474).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="configuration">Конфігурація (прапор <see cref="EnabledKey"/>).</param>
    /// <param name="registry">
    /// Версії з розкладкою <see cref="TemplateLayout.YearWithMonthColumns"/>; <c>null</c> — лише прапор (як до D-474).
    /// </param>
    public MonthColumnRouter(EcrDbContext db, IConfiguration configuration, ITemplateLayoutRegistry? registry)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(configuration);

        _db = db;
        _registry = registry;
        // ⚠ Лише `true`/`True` вмикає; будь-що інше (порожньо, опечатка, підмінена конфігурація тестів) — вимкнено.
        // Формат ключа перевіряє `EcrConfigurationValidation.Booleans` на старті.
        _allVersions = bool.TryParse(configuration["Collection:MonthColumnRouting"], out var enabled) && enabled;
    }

    /// <inheritdoc />
    /// <remarks>
    /// D-474: прапор маршрутизує ВСІ версії (спадковий режим); без прапора — лише версії з річною розкладкою, і
    /// «увімкнено» означає «така версія є». Чи стосується це конкретного документа чи таблиці — відповідають
    /// <see cref="GetDocumentAsync(long, CancellationToken)"/>, <see cref="ResolveInstancesAsync"/> і <see cref="AppliesToTable"/>.
    /// </remarks>
    public bool Enabled => _allVersions || _registry is { HasAny: true };

    /// <inheritdoc />
    public bool AllVersions => _allVersions;

    /// <inheritdoc />
    public bool AppliesToTable(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.IsDeleted)
        {
            return false;
        }

        // ✎ b14 document-move P2 (H4): «екземпляр на період» у версії «рік + місячні колонки» — теж ОДНА копія на рік
        // (D-474): усі її комірки належать якорю року, як немісячний ввід MonthsInColumns. Лише за реєстром розкладок —
        // спадковий прапор «усі версії» таблиць PerPeriodInstance не чіпає (Land 1.0.16.0 і подібні — як до b14).
        return table.LayoutKind switch
        {
            TableLayoutKind.MonthsInColumns => _allVersions || _registry?.IsYearSheet(table.SheetDefId) == true,
            TableLayoutKind.PerPeriodInstance => _registry?.IsYearSheet(table.SheetDefId) == true,
            _ => false,
        };
    }

    private bool RoutesVersion(int templateVersionId)
        => _allVersions || _registry?.IsYearVersion(templateVersionId) == true;

    /// <inheritdoc />
    /// <remarks>⛔ Лише реєстр розкладок; прапор «усі версії» тут не діє (див. <see cref="IMonthColumnRouter"/>).</remarks>
    public bool RoutesComputedVersion(int templateVersionId) => _registry?.IsYearVersion(templateVersionId) == true;

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Версія — ЧИННА версія пари (без періоду). Для рішень про колонки періоду — перевантаження з періодом
    /// (<see cref="GetDocumentAsync(long, PeriodKey, CancellationToken)"/>).
    /// </remarks>
    public async Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, CancellationToken ct)
    {
        if (!Enabled)
        {
            return null;
        }

        if (_documents.TryGetValue(documentId, out var cached))
        {
            return cached;
        }

        var found = await CurrentVersionOf(_db.Documents.AsNoTracking().Where(d => d.Id == documentId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is not null && !RoutesVersion(found.TemplateVersionId))
        {
            found = null;
        }

        _documents[documentId] = found;
        return found;
    }

    /// <inheritdoc />
    public async Task PrimeDocumentsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var missing = Enabled ? documentIds.Where(id => !_documents.ContainsKey(id)).Distinct().ToList() : [];
        if (missing.Count < 2)
        {
            return;
        }

        var found = await CurrentVersionOf(_db.Documents.AsNoTracking().Where(d => missing.Contains(d.Id)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var id in missing)
        {
            _documents[id] = null;
        }

        foreach (var document in found.Where(d => RoutesVersion(d.TemplateVersionId)))
        {
            _documents[document.DocumentId] = document;
        }
    }

    private IQueryable<MonthRoutingDocument> CurrentVersionOf(IQueryable<Domain.Entities.Documents.Document> documents)
        => from d in documents
           join p in _db.Projects.AsNoTracking() on d.ProjectId equals p.Id
           where p.PeriodKind == PeriodKind.Monthly
           // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа; без пари — версія проєкту, як доти.
           select new MonthRoutingDocument(
               d.Id,
               p.Id,
               _db.ProjectTemplates
                   .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                   .Select(pt => (int?)pt.CurrentTemplateVersionId)
                   .FirstOrDefault() ?? p.TemplateVersionId);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ B2 L4 (A-2): версія періоду — <c>doc.fn_TemplateVersionOf</c> (документ приєднаного шаблону) або
    /// <c>doc.fn_VersionOf</c> (основний шаблон) у тому самому запиті, що й проєкт. Невалідний період — як виклик без періоду.
    /// </remarks>
    public async Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, PeriodKey period, CancellationToken ct)
    {
        if (!Enabled)
        {
            return null;
        }

        if (!period.IsValid)
        {
            return await GetDocumentAsync(documentId, ct).ConfigureAwait(false);
        }

        var periodValue = period.Value;
        if (_periodDocuments.TryGetValue((documentId, periodValue), out var cached))
        {
            return cached;
        }

        var row = await (
                from d in _db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in _db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where p.PeriodKind == PeriodKind.Monthly
                select new
                {
                    d.Id,
                    ProjectId = p.Id,
                    TemplateVersionId = d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, periodValue)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodValue),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return Remember(documentId, periodValue, row?.ProjectId, row?.TemplateVersionId ?? 0);
    }

    /// <summary>Keeps the document of the period, or that there is none: no monthly project, or its version is not routed.</summary>
    private MonthRoutingDocument? Remember(long documentId, int periodKey, int? projectId, int templateVersionId)
        => _periodDocuments[(documentId, periodKey)] = projectId is { } project && RoutesVersion(templateVersionId)
            ? new MonthRoutingDocument(documentId, project, templateVersionId)
            : null;

    /// <inheritdoc />
    public async Task PrimeDocumentsAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        var missing = Enabled ? periodKeys.Where(p => !_periodDocuments.ContainsKey((documentId, p))).Distinct().ToList() : [];
        if (missing.Count < 2)
        {
            return;
        }

        var rows = await (
                from d in _db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in _db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where p.PeriodKind == PeriodKind.Monthly
                join period in _db.Periods.AsNoTracking() on p.Id equals period.ProjectId
                where missing.Contains(period.PeriodKeyValue)
                select new
                {
                    ProjectId = p.Id,
                    period.PeriodKeyValue,
                    TemplateVersionId = d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, period.PeriodKeyValue)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, period.PeriodKeyValue),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var row in rows)
        {
            _ = Remember(documentId, row.PeriodKeyValue, row.ProjectId, row.TemplateVersionId);
        }
    }

    /// <inheritdoc />
    public void RememberUnrouted(IEnumerable<TableInstanceRef> instances)
    {
        ArgumentNullException.ThrowIfNull(instances);
        if (!Enabled)
        {
            return;
        }

        foreach (var instance in instances.Where(i => !RoutesVersion(i.TemplateVersionId)))
        {
            _ = _instances.TryAdd(instance.TableInstanceId, null);
            _ = _periodDocuments.TryAdd((instance.DocumentId, instance.PeriodKey), null);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, MonthRoutingInstance>> ResolveInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey? periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        var result = new Dictionary<long, MonthRoutingInstance>();
        if (!Enabled || tableInstanceIds.Count == 0)
        {
            return result;
        }

        var missing = tableInstanceIds.Distinct().Where(id => !_instances.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            Func<IQueryable<Domain.Entities.Documents.TableInstance>, IQueryable<InstanceRow>> shape = instances =>
                from instance in instances
                join document in _db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
                join project in _db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new InstanceRow
                {
                    // RS: копії аркушів Q-17 не підтримують — не «маршрутизовані». A flag, not a filter: a live table left out here
                    // would be looked for in the archive.
                    Applies = project.PeriodKind == PeriodKind.Monthly && instance.SheetCopyId == null,
                    Id = instance.Id,
                    DocumentId = document.Id,
                    ProjectId = project.Id,
                    // ✎ B2 L4 (A-2): версія ПЕРІОДУ екземпляра (шкала пари проєкт × шаблон документа; без шаблону — основна),
                    // а не чинна: екземпляр старого періоду лежить на таблиці СТАРОЇ версії.
                    TemplateVersionId = document.TemplateId == null
                        ? EcrDbContext.VersionOf(document.ProjectId, instance.PeriodKeyValue)
                        : EcrDbContext.TemplateVersionOf(document.ProjectId, document.TemplateId.Value, instance.PeriodKeyValue),
                    TableDefId = instance.TableDefId,
                    PeriodKeyValue = instance.PeriodKeyValue,
                    // archived-year-owner-month: the source of ArchiveAwareCellReader.ArchivedOfHotInstancesAsync, in the same command.
                    LastArchiveDirection = _db.ArchiveRuns
                        .Where(r => r.ProjectId == document.ProjectId && r.Status == "Completed"
                                    && r.FromPeriodKey <= instance.PeriodKeyValue && r.ToPeriodKey >= instance.PeriodKeyValue)
                        .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
                        .Select(r => r.Direction)
                        .FirstOrDefault(),
                };

            // ⚠ Той самий вибір запиту, що й у NormalizedCellStore: період відомий — один seek у партиції;
            // невідомий один екземпляр — seek по періодах календаря; невідомий пакет — скан без ключа
            // (замір O3b: пакет на 90 Id через ключ дорожчий за скан).
            List<InstanceRow> rows;
            if (periodKey is { } known)
            {
                rows = await shape(RowStore.TableInstancesInPeriodQuery(_db, missing, known))
                    .ToListAsync(ct).ConfigureAwait(false);
            }
            else if (missing.Count == 1)
            {
                rows = await RowStore.FindTableInstancesAsync(_db, missing, shape, r => r.Id, ct).ConfigureAwait(false);
            }
            else
            {
                rows = await shape(_db.TableInstances.AsNoTracking().Where(t => missing.Contains(t.Id)))
                    .ToListAsync(ct).ConfigureAwait(false);
            }

            foreach (var id in missing)
            {
                _instances[id] = null;
            }

            foreach (var row in rows.Where(r => r.Applies && RoutesVersion(r.TemplateVersionId)))
            {
                var document = new MonthRoutingDocument(row.DocumentId, row.ProjectId, row.TemplateVersionId);
                _periodDocuments.TryAdd((row.DocumentId, row.PeriodKeyValue), document);
                _instances[row.Id] = new MonthRoutingInstance(row.Id, document, row.TableDefId, new PeriodKey(row.PeriodKeyValue));
            }

            // Not among the live tables, or only a part a stopped return left there: the archive has them. A live year asks nothing here.
            var toArchive = Domain.Entities.Integration.ArchiveRun.ToArchive;
            await ResolveArchivedAsync(
                    [.. missing.Except(rows.Where(r => r.LastArchiveDirection != toArchive).Select(r => r.Id))], ct)
                .ConfigureAwait(false);
        }

        foreach (var id in tableInstanceIds)
        {
            if (_instances.TryGetValue(id, out var instance) && instance is not null)
            {
                result[id] = instance;
            }
        }

        return result;
    }

    /// <summary>archived-year-owner-month: the same answer for instances whose year has gone to the archive.</summary>
    private async Task ResolveArchivedAsync(List<long> tableInstanceIds, CancellationToken ct)
    {
        var archived = await new ArchiveAwareCellReader(_db).ReadArchivedTableInstancesByIdAsync(tableInstanceIds, ct).ConfigureAwait(false);
        foreach (var row in archived)
        {
            if (row.SheetCopyId is not null || row.ProjectId is not { } projectId || !RoutesVersion(row.TemplateVersionId))
            {
                continue;
            }

            var period = new PeriodKey(row.PeriodKey);
            var calendar = await CalendarAsync(projectId, period.Year, ct).ConfigureAwait(false);
            if (calendar.Monthly && Remember(row.DocumentId, row.PeriodKey, projectId, row.TemplateVersionId) is { } document)
            {
                _instances[row.TableInstanceId] = new MonthRoutingInstance(
                    row.TableInstanceId, document, row.TableDefId, period, Archived: true);
            }
        }
    }

    /// <inheritdoc />
    public async Task<PeriodKey?> AnchorOfAsync(int projectId, int year, CancellationToken ct)
    {
        if (!Enabled)
        {
            return null;
        }

        var calendar = await CalendarAsync(projectId, year, ct).ConfigureAwait(false);
        return calendar.Anchor;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> YearPeriodKeysAsync(int projectId, int year, CancellationToken ct)
    {
        if (!Enabled)
        {
            return [];
        }

        var calendar = await CalendarAsync(projectId, year, ct).ConfigureAwait(false);
        return [.. calendar.Keys.Order()];
    }

    /// <inheritdoc />
    public async Task<PeriodKey> OwnerPeriodAsync(
        MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(column);

        if (!AppliesToTable(table))
        {
            return viewPeriod;
        }

        var calendar = await CalendarAsync(document.ProjectId, viewPeriod.Year, ct).ConfigureAwait(false);
        return OwnerOf(column, viewPeriod, calendar, RoutesComputedVersion(document.TemplateVersionId));
    }

    /// <inheritdoc />
    public async Task<bool> HasForeignOwnerAsync(
        MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct)
        => await OwnerPeriodAsync(document, table, column, viewPeriod, ct).ConfigureAwait(false) != viewPeriod;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ForeignColumn>> ForeignColumnsAsync(
        MonthRoutingDocument document, TableDef table, PeriodKey viewPeriod, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(table);

        if (!AppliesToTable(table))
        {
            return [];
        }

        var calendar = await CalendarAsync(document.ProjectId, viewPeriod.Year, ct).ConfigureAwait(false);
        if (!calendar.Keys.Contains(viewPeriod.Value))
        {
            // Перегляд поза календарем (немає рядка періоду, ECR-PRD-0422) — старе зберігання.
            return [];
        }

        return ForeignOf(table, viewPeriod, calendar, RoutesComputedVersion(document.TemplateVersionId));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ForeignColumn>> ForeignColumnsOfTableAsync(
        int projectId, TableDef table, PeriodKey viewPeriod, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (!AppliesToTable(table))
        {
            return [];
        }

        var calendar = await CalendarAsync(projectId, viewPeriod.Year, ct).ConfigureAwait(false);
        return calendar.Monthly && calendar.Keys.Contains(viewPeriod.Value)
            ? ForeignOf(table, viewPeriod, calendar, _registry?.IsYearSheet(table.SheetDefId) == true)
            : [];
    }

    private static List<ForeignColumn> ForeignOf(TableDef table, PeriodKey viewPeriod, YearCalendar calendar, bool computed)
    {
        var foreign = new List<ForeignColumn>();
        var written = computed ? Application.Recalculation.FormulaOutputs.ColumnsOf(table) : null;
        foreach (var column in table.Columns)
        {
            if (column.IsDeleted)
            {
                continue;
            }

            var owner = OwnerOf(column, viewPeriod, calendar, computed);
            if (owner != viewPeriod)
            {
                foreign.Add(new ForeignColumn(column, owner, written?.Contains(column.Id) == true));
            }
        }

        return foreign;
    }

    /// <summary>
    /// Власник комірок колонки для перегляду: чиста функція від календаря (див. <see cref="IMonthColumnRouter"/>).
    /// </summary>
    /// <param name="column">Колонка.</param>
    /// <param name="viewPeriod">Період перегляду.</param>
    /// <param name="calendar">Календар року.</param>
    /// <param name="routesComputed">
    /// ✎ LAND-YEAR L1: версія з розкладкою <c>YearWithMonthColumns</c> — обчислюваний стовпець має власника за тим самим
    /// правилом, що й введений (місячний <c>m</c> → період <c>m</c>, не-місячний → якір). Інакше — перегляд, як до L1.
    /// </param>
    private static PeriodKey OwnerOf(ColumnDef column, PeriodKey viewPeriod, YearCalendar calendar, bool routesComputed)
    {
        if (column.IsDeleted || (column.IsComputed && !routesComputed) || !calendar.Keys.Contains(viewPeriod.Value))
        {
            return viewPeriod;
        }

        if (column.IsMonthColumn)
        {
            if (column.MonthNumber is null or < 1 or > PeriodCalendar.MonthsInYear)
            {
                return viewPeriod;
            }

            var monthKey = PeriodKey.Create(viewPeriod.Year, column.MonthNumber.Value);
            return calendar.Keys.Contains(monthKey.Value) ? monthKey : viewPeriod;
        }

        return calendar.Anchor ?? viewPeriod;
    }

    private async Task<YearCalendar> CalendarAsync(int projectId, int year, CancellationToken ct)
    {
        if (_calendars.TryGetValue((projectId, year), out var cached))
        {
            return cached;
        }

        // Whether the project goes by months: in the same command.
        var monthly = _db.Projects.AsNoTracking().Where(p => p.Id == projectId && p.PeriodKind == PeriodKind.Monthly);
        var rows = await PeriodCalendar.YearPeriods(_db, projectId, year)
            .Select(p => new { p.PeriodKeyValue, Monthly = monthly.Any() })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var keys = rows.ConvertAll(r => r.PeriodKeyValue);

        var anchor = PeriodCalendar.AnchorOf(keys);
        var calendar = new YearCalendar([.. keys], anchor is { } a ? new PeriodKey(a) : null, rows.Exists(r => r.Monthly));
        _calendars[(projectId, year)] = calendar;
        return calendar;
    }

    private sealed record YearCalendar(HashSet<int> Keys, PeriodKey? Anchor, bool Monthly);

    private sealed class InstanceRow
    {
        public long Id { get; init; }
        public bool Applies { get; init; }
        public long DocumentId { get; init; }
        public int ProjectId { get; init; }
        public int TemplateVersionId { get; init; }
        public int TableDefId { get; init; }
        public int PeriodKeyValue { get; init; }
        public string? LastArchiveDirection { get; init; }
    }
}
