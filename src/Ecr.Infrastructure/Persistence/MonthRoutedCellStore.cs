using System.Runtime.CompilerServices;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Q-17: декоратор <see cref="ICellStore"/> над <see cref="NormalizedCellStore"/> — читання повертає ЛОГІЧНИЙ зріз
/// таблиць «місяці в колонках» (значення введених комірок беруться з екземпляра-власника).
/// </summary>
/// <remarks>
/// <para>
/// Що саме змінюється: <c>ReadSliceAsync</c>/<c>ReadSlicesAsync</c> (усі чотири форми). Для екземпляра перегляду
/// та колонок, чий власник — інший період (<see cref="IMonthColumnRouter.ForeignColumnsAsync"/>), введені комірки
/// фізичного зрізу відкидаються, а замість них ідуть введені комірки власника, перенесені на <c>TableRow.Id</c>
/// екземпляра перегляду за <c>RowKey</c>. Обчислені комірки (<c>IsCalculated = 1</c>) беруться з екземпляра
/// перегляду — ✎ LAND-YEAR L1: крім обчислюваних колонок версій <c>YearWithMonthColumns</c>: там власник колонки
/// той самий, що й для введеної (місячна <c>C_Mm</c> — період <c>m</c>, не-місячна — якір), копія перегляду затінена,
/// а значення (обчислене чи ручне D-461) береться з власника тим самим перенесенням за <c>RowKey</c>.
/// </para>
/// <para>
/// ⛔ <c>ReadCellsAsync</c>, <c>ApplyAsync</c>, <c>ApplyBatchAsync</c>, <c>LimitLockWaitAsync</c> — ФІЗИЧНІ: адреса в
/// них вже фізична (запис маршрутизує викликач, наступний комміт Q-17).
/// </para>
/// <para>
/// ⛔ Прапор вимкнено → кожен метод — прямий виклик внутрішнього сховища: жодного додаткового звернення до бази,
/// жодної зміни результату. Прапор увімкнено, але в пакеті немає таблиць із чужими власниками → платиться лише
/// пошук ідентичності екземплярів (ОДИН запит на пакет, далі кеш scope).
/// </para>
/// <para>
/// Без N+1: на пакет — 1 запит ідентичності екземплярів, ≤ 1 запит календаря року на (проєкт, рік), 1 запит рядків
/// на період перегляду і 1 запит комірок власників на документ (відбір <c>ColumnDefId IN (…)</c>, ≤ 13 партицій).
/// </para>
/// <para>
/// archived-year-owner-month: an archived year follows the same rule, with the rows and the owners read from the archive
/// (<see cref="ArchivedOwnerCells"/>), outside the session cache.
/// </para>
/// <para>
/// ⚠ Не маршрутизується: рядок власника без рядка з тим самим <c>RowKey</c> в екземплярі перегляду (дзеркальні
/// рядки — окремий комміт Q-17; до них такі значення у зрізі перегляду не видно).
/// </para>
/// </remarks>
public sealed class MonthRoutedCellStore(
    ICellStore inner,
    IMonthColumnRouter router,
    IMetadataCache metadata,
    EcrDbContext db) : ICellStore, IOwnerReadSession
{
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, Dictionary<int, TableDef>> TablesBySnapshot = new();

    // Q-17.4: кеш введених комірок власників на одну задачу перерахунку (див. IOwnerReadSession). null — сесії немає.
    private Dictionary<(long DocumentId, int OwnerPeriod, int TableDefId), OwnerSlot>? _ownerCache;

    // PR3 (AC-7): instances read in the session -> the owner slot that holds their input cells (null: not routed, no slot holds
    // them). Lets a write in the session update or evict exactly its slot; a write to an instance never read clears the cache.
    private Dictionary<long, (long DocumentId, int Period, int TableDefId)?>? _sessionInstances;
    private readonly HashSet<int> _sessionAnchors = [];
    private int _sessionDepth;

    /// <summary>Configuration key of <see cref="OwnerPrefetchMaxCells"/>.</summary>
    public const string OwnerPrefetchMaxCellsKey = "Jobs:Recalculation:OwnerPrefetchMaxCells";

    /// <summary>Fallback of <see cref="OwnerPrefetchMaxCells"/> (equal to appsettings.json, pinned by a test).</summary>
    public const int DefaultOwnerPrefetchMaxCells = 100_000;

    /// <summary>
    /// PR3 review (memory): the most owner input cells a year prefetch may hold. A larger year falls back to per-pair loads
    /// for the rest of the session (the year read stops at the ceiling + 1 row, so it never materialises more).
    /// </summary>
    public int OwnerPrefetchMaxCells { get; init; } = DefaultOwnerPrefetchMaxCells;

    /// <summary>
    /// fx-owner-read-large-month: from so many rows in a viewed table the read first asks how many entered cells there are and
    /// chooses the index by that (<see cref="OwnerCellsOfLargeTableSql"/>). Below it the wrong index costs a few tenths of a second at
    /// most and the question is not asked. It decides only the way of reading, never the result.
    /// </summary>
    internal int LargeTableRows { get; init; } = 1_000;

    /// <summary>
    /// doc-server-paging: reads the stored cells of a page with a pinned plan; <c>null</c> (tests) or no answer from it (empty,
    /// archived) - the inner store reads them.
    /// </summary>
    public PageCellReader? PageCells { get; init; }

    /// <summary>Year prefetches made (tests: a plain session never prefetches the year).</summary>
    internal int OwnerYearPrefetches { get; private set; }

    // PR3 review: open year sessions (multi-period passes); a plain session inside one keeps the year mode.
    private int _yearSessions;

    // Documents whose owner year exceeded the ceiling — per-pair loads for them. ✎ PR5 (review #1357 LOW): kept across
    // sessions of this store (one job execution, all steps of a press): an oversized year is not probed again each month.
    private readonly HashSet<long> _yearTooLarge = [];

    /// <inheritdoc />
    public IDisposable BeginOwnerReadSession() => BeginOwnerReadSession(prefetchYear: false);

    /// <inheritdoc />
    public IDisposable BeginOwnerReadSession(bool prefetchYear)
    {
        _sessionDepth++;
        if (prefetchYear)
        {
            _yearSessions++;
        }

        _ownerCache ??= [];
        _sessionInstances ??= [];
        return new OwnerSession(this, prefetchYear);
    }

    /// <summary>Скільки разів сесія ходила до бази за комірками власників (для тестів/діагностики).</summary>
    public int OwnerQueryCount { get; private set; }

    /// <summary>✎ LAND-YEAR L1: скільки разів читалися обчислені комірки власників (поза річною розкладкою — 0).</summary>
    public int OwnerComputedQueryCount { get; private set; }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, CancellationToken ct)
    {
        var physical = await inner.ReadSliceAsync(tableInstanceId, ct).ConfigureAwait(false);
        return await RouteOneAsync(tableInstanceId, physical, period: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellRecord>> ReadSliceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var physical = await inner.ReadSliceAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        return await RouteOneAsync(tableInstanceId, physical, periodKey, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>✎ perf-doc93: фізичні комірки — лише цих рядків; маршрутизовані — ті самі, що й для всього зрізу, лише цих рядків.</remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadSliceOfRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var physical = (PageCells is null || rowIds.Count == 0
                ? null
                : await PageCells.ReadAsync(tableInstanceId, periodKey, rowIds, ct).ConfigureAwait(false))
            ?? await inner.ReadSliceOfRowsAsync(tableInstanceId, periodKey, rowIds, ct).ConfigureAwait(false);
        if (!router.Enabled)
        {
            return physical;
        }

        // Комірки власників читаються лише для цих рядків (за RowKey) — не для всієї таблиці × 12 періодів.
        var routed = await RouteAsync(
                new Dictionary<long, IReadOnlyList<CellRecord>> { [tableInstanceId] = physical },
                [tableInstanceId], periodKey, ct, rowIds)
            .ConfigureAwait(false);
        var cells = routed.TryGetValue(tableInstanceId, out var found) ? found : physical;
        return [.. cells.Where(c => rowIds.Contains(c.Address.TableRowId))];
    }

    /// <summary>
    /// doc-server-paging PR 4: routes the already read cells of a few columns of one instance (<c>TableQueryCellReader</c>):
    /// the plan, shadowing and overlay of a slice, restricted to these columns. The result is the logical slice filtered by
    /// <paramref name="columnDefIds"/>, without reading the rest of the table.
    /// </summary>
    /// <param name="tableInstanceId">View instance.</param>
    /// <param name="periodKey">Its period.</param>
    /// <param name="physical">Cells of the columns stored in the view instance.</param>
    /// <param name="columnDefIds">The columns.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Logical cells of the columns.</returns>
    public async Task<IReadOnlyList<CellRecord>> RouteColumnsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyList<CellRecord> physical, IReadOnlySet<int> columnDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(physical);
        ArgumentNullException.ThrowIfNull(columnDefIds);
        var routed = await RouteAsync(
                new Dictionary<long, IReadOnlyList<CellRecord>> { [tableInstanceId] = physical },
                [tableInstanceId], periodKey, ct, columnFilter: columnDefIds)
            .ConfigureAwait(false);
        return routed.TryGetValue(tableInstanceId, out var cells) ? cells : physical;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, CancellationToken ct)
    {
        var physical = await inner.ReadSlicesAsync(tableInstanceIds, ct).ConfigureAwait(false);
        return await RouteAsync(physical, tableInstanceIds, period: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        var physical = await inner.ReadSlicesAsync(tableInstanceIds, periodKey, ct).ConfigureAwait(false);
        return await RouteAsync(physical, tableInstanceIds, periodKey, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>The rows of the owners are read by the keys of these rows, once for all the tables of a document.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesOfRowsAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var physical = await inner.ReadSlicesOfRowsAsync(tableInstanceIds, periodKey, rowIds, ct).ConfigureAwait(false);
        var routed = await RouteAsync(physical, tableInstanceIds, periodKey, ct, rowIds).ConfigureAwait(false);
        return routed.ToDictionary(t => t.Key, t => (IReadOnlyList<CellRecord>)[.. t.Value.Where(c => rowIds.Contains(c.Address.TableRowId))]);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => inner.ReadCellsAsync(addresses, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsOfPeriodsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => inner.ReadCellsOfPeriodsAsync(addresses, ct);

    /// <inheritdoc />
    /// <remarks>PR3: a write in an owner-read session also updates (or evicts) the session cache — see <see cref="OnWritten"/>.</remarks>
    public async Task<IReadOnlyDictionary<long, string>> ApplyAsync(CellChangeSet changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        try
        {
            return await inner.ApplyAsync(changes, ct).ConfigureAwait(false);
        }
        finally
        {
            OnWritten(changes);
        }
    }

    /// <inheritdoc />
    /// <remarks>PR3: a write in an owner-read session also updates (or evicts) the session cache — see <see cref="OnWritten"/>.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> ApplyBatchAsync(
        IReadOnlyCollection<CellChangeSet> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        try
        {
            return await inner.ApplyBatchAsync(changes, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var change in changes)
            {
                OnWritten(change);
            }
        }
    }

    /// <inheritdoc />
    public Task LimitLockWaitAsync(CancellationToken ct) => inner.LimitLockWaitAsync(ct);

    /// <inheritdoc />
    public void PlanRows(IEnumerable<(int Period, long RowId)> rows, bool forEdit) => inner.PlanRows(rows, forEdit);

    /// <summary>
    /// Введені комірки власників для колонок із чужим власником — ОДИН запит на документ.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ власників.</param>
    /// <param name="ownerPeriods">Періоди-власники (≤ 13 партицій).</param>
    /// <param name="tableDefIds">Таблиці, що читаються.</param>
    /// <param name="anchorPeriods">
    /// <param name="rowKeys">✎ perf-doc93: лише рядки з цими ключами (перший екран); <c>null</c> — усі.</param>
    /// Підмножина <paramref name="ownerPeriods"/>, що є ЯКОРЕМ року (власник не-місячних введених колонок).
    /// </param>
    /// <returns>Незавершений запит без відстеження.</returns>
    /// <remarks>
    /// ⛔ Ключ партиції — у предикаті КОЖНОЇ з трьох таблиць (<c>WR-05</c>, <c>PartitionKeyQueryTests</c>). Лише
    /// введені комірки (<c>IsCalculated = 0</c>): обчислені належать екземпляру перегляду. Видалені рядки відсікаються.
    /// <para>
    /// ⚠ Q-17 перф (замір на копії Land, GetTableSlice 5–9× повільніший за прапора): відбір колонок списком
    /// <c>ColumnDefId IN (≈200 параметрів)</c> коштував двічі — оптимізатор розкладав його у 200 пошуків на КОЖЕН
    /// рядок власника (~616 тис. логічних читань), а решта CPU йшла на лінійну перевірку 200 значень на кожну комірку
    /// (+ ~0,5 с компіляції плану на таке число параметрів). Тому власника колонки визначає сам запит через
    /// <c>cfg.ColumnDef</c> (поєднання за PK): місячна колонка читається лише в періоді свого місяця
    /// (<c>MonthNumber = PeriodKey % 100</c>), не-місячна — лише в якорі. Це НАДМНОЖИНА того, що потрібно роутеру
    /// (календар року може зробити власником сам період перегляду); остаточний відбір — точний, у пам'яті,
    /// за <see cref="ForeignColumn.OwnerPeriod"/> (<c>OverlayDocumentAsync</c>).
    /// </para>
    /// <para>The product reads by <see cref="OwnerCellsOfDocumentAsync"/> and <see cref="OwnedCellsOfDocumentAsync"/>; the tests compare them with this query.</para>
    /// </remarks>
    public static IQueryable<MonthOwnerCellRow> OwnerCellsQuery(
        EcrDbContext db,
        long documentId,
        IReadOnlyCollection<int> ownerPeriods,
        IReadOnlyCollection<int> tableDefIds,
        IReadOnlyCollection<int> anchorPeriods,
        IReadOnlyCollection<string>? rowKeys = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ownerPeriods);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        ArgumentNullException.ThrowIfNull(anchorPeriods);

        // ⛔ L6 перф (замір на копії Land, правка комірки січня у звіті S07: 12 читачів «місяці в колонках»).
        // Колишній відбір `anchor OR EXISTS(ColumnDef …)` на кожній комірці ВСІХ таблиць × 12 періодів SQL Server
        // виконував через Table Spool (~111 тис. логічних читань робочої таблиці, 125 тис. разом, 150–3400 мс на запит,
        // паралельний план DOP 12 — під навантаженням машини хвіст найповільнішого потоку). Тепер дві гілки UNION ALL:
        // якір — усі введені комірки періоду-якоря; решта — ЗВИЧАЙНЕ з'єднання за PK `cfg.ColumnDef` (місячна колонка
        // лише в періоді свого місяця). Гілки не перетинаються (друга виключає якорі), тож рядки ті самі, що й з OR
        // (`OwnerCellsQuery…EquivalenceTests`), а читань ~12 тис. і план послідовний.
        // ✎ perf-doc93: з ключами рядків — лише ці рядки (перший екран). ⚠ Той самий замикач, що й решта запиту: EF ділить
        // параметри періодів між гілками (окремий метод-помічник подвоював їх).
        var liveRows = db.TableRows.AsNoTracking().Where(r => ownerPeriods.Contains(r.PeriodKeyValue) && !r.IsDeleted);
        if (rowKeys is not null)
        {
            liveRows = liveRows.Where(r => rowKeys.Contains(r.RowKeyValue));
        }

        var instancesRows =
            from instance in db.TableInstances.AsNoTracking().OriginalOnly()   // RS: Q-17 — лише оригінали
            where instance.DocumentId == documentId
                  && ownerPeriods.Contains(instance.PeriodKeyValue)
                  && tableDefIds.Contains(instance.TableDefId)
            join row in liveRows
                on new { P = instance.PeriodKeyValue, I = instance.Id }
                equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
            select new { row.PeriodKeyValue, row.Id, row.RowKeyValue };

        var inputCells = db.CellValues.AsNoTracking()
            .Where(c => ownerPeriods.Contains(c.PeriodKeyValue) && !c.IsCalculated);

        var anchorBranch =
            from row in instancesRows
            join cell in inputCells.Where(c => anchorPeriods.Contains(c.PeriodKeyValue))
                on new { P = row.PeriodKeyValue, R = row.Id }
                equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
            select new MonthOwnerCellRow
            {
                OwnerPeriodKey = cell.PeriodKeyValue,
                RowId = row.Id,
                RowKey = row.RowKeyValue,
                ColumnDefId = cell.ColumnDefId,
                TableDefId = cell.TableDefId,
                ValueString = cell.ValueString,
                ValueNumeric = cell.ValueNumeric,
                ValueDate = cell.ValueDate,
                ValueBool = cell.ValueBool,
                ValueRegistryEntryId = cell.ValueRegistryEntryId,
                ValueUnitId = cell.ValueUnitId,
                IsEmpty = cell.IsEmpty,
            };

        var monthBranch =
            from row in instancesRows
            join cell in inputCells.Where(c => !anchorPeriods.Contains(c.PeriodKeyValue))
                on new { P = row.PeriodKeyValue, R = row.Id }
                equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
            join column in db.ColumnDefs.AsNoTracking()
                on cell.ColumnDefId equals column.Id
            where column.IsMonthColumn && column.MonthNumber == cell.PeriodKeyValue % 100
            select new MonthOwnerCellRow
            {
                OwnerPeriodKey = cell.PeriodKeyValue,
                RowId = row.Id,
                RowKey = row.RowKeyValue,
                ColumnDefId = cell.ColumnDefId,
                TableDefId = cell.TableDefId,
                ValueString = cell.ValueString,
                ValueNumeric = cell.ValueNumeric,
                ValueDate = cell.ValueDate,
                ValueBool = cell.ValueBool,
                ValueRegistryEntryId = cell.ValueRegistryEntryId,
                ValueUnitId = cell.ValueUnitId,
                IsEmpty = cell.IsEmpty,
            };

        return anchorBranch.Concat(monthBranch);
    }

    /// <summary>The statement of <see cref="OwnerCellsOfDocumentAsync"/>: one batch, one round trip.</summary>
    /// <remarks>
    /// <para>
    /// perf-owner-prefetch-plan: <see cref="OwnerCellsQuery"/> leaves the join order to the optimizer. With <c>TOP</c> and <c>ORDER BY</c>
    /// on the key of the rows it sometimes read <c>doc.TableRow</c> in key order: the rows of EVERY document of the period (2 451 ms
    /// CPU per call; 69 ms with the other plan). Here the document comes first: its instances go into <c>@i</c>, and
    /// <c>INNER LOOP JOIN</c> fixes the order instance → rows → cells, each step by an equality on the leading key columns.
    /// </para>
    /// <para>
    /// The hints of this statement name no index on purpose (that of a large table does, see <see cref="OwnerCellsOfLargeTableSql"/>). If an index is renamed or dropped, the statement still runs and still visits one
    /// instance and one row at a time; it only gets slower (<c>MonthOwnerPrefetchReadsTests</c> fails then). <c>FORCESEEK, INDEX(…)</c> would
    /// fail with an error instead. No <c>ORDER BY</c>: the caller sorts, so <c>TOP</c> has no key order to prefer.
    /// </para>
    /// <para>
    /// ⚠ No <c>SET NOCOUNT ON</c>: it would stay on the open connection and hide the row counts of the writes that follow.
    /// </para>
    /// <para>
    /// A month column counts in the period of its month, any column in the anchor of the year. The column is looked up per cell read
    /// outside the anchor: a document has far fewer entered cells there than its tables have columns.
    /// </para>
    /// <para>
    /// The model's conversions do not apply to a SQL text: <c>ValueRegistryEntryId</c> is <c>int</c> in the table and <c>long</c> in
    /// <see cref="MonthOwnerCellRow"/>, hence the <c>CAST</c>. <c>MAXDOP 1</c> is written here because
    /// <see cref="RecalcQueryHintInterceptor"/> leaves batches alone; a read by keys gains nothing from a parallel plan.
    /// </para>
    /// </remarks>
    internal const string OwnerCellsSql = OwnerInstancesSql + OwnerCellsSelect;

    /// <summary>The first part of the owner statements: the instances of the document into <c>@i</c>; ends with a line break.</summary>
    private const string OwnerInstancesSql = """
        DECLARE @i TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, TableDefId int NOT NULL, IsAnchor bit NOT NULL,
                          PRIMARY KEY (PeriodKey, Id));
        INSERT @i (PeriodKey, Id, TableDefId, IsAnchor)
        SELECT i.PeriodKey, i.Id, i.TableDefId, w.a
          FROM OPENJSON(@periods) WITH (p int '$.p', a bit '$.a') AS w
         INNER LOOP JOIN doc.TableInstance AS i ON i.PeriodKey = w.p AND i.DocumentId = @documentId AND i.SheetCopyId IS NULL
         WHERE i.TableDefId IN (SELECT CAST([value] AS int) FROM OPENJSON(@tables));

        """;

    /// <summary>The second part: the entered cells of the instances in <c>@i</c>.</summary>
    private const string OwnerCellsSelect = """
        SELECT TOP (@top)
               c.PeriodKey AS [OwnerPeriodKey], r.Id AS RowId, r.RowKey, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric,
               c.ValueDate, c.ValueBool, CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId, c.ValueUnitId, c.IsEmpty,
               CAST(0 AS bit) AS IsCalculated
          FROM @i AS i
         INNER LOOP JOIN doc.TableRow AS r
            ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
         INNER LOOP JOIN doc.CellValue AS c
            ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsCalculated = 0
          LEFT LOOP JOIN cfg.ColumnDef AS k
            ON i.IsAnchor = 0 AND k.Id = c.ColumnDefId AND k.IsMonthColumn = 1 AND k.MonthNumber = c.PeriodKey % 100
         WHERE i.IsAnchor = 1 OR k.Id IS NOT NULL
        OPTION (MAXDOP 1);
        """;

    /// <summary>
    /// The statement of <see cref="OwnerCellsOfDocumentAsync"/> for a table of many rows: the same rows, read in the way that is
    /// cheaper for the number of entered cells.
    /// </summary>
    /// <remarks>
    /// <para>
    /// fx-owner-read-large-month: <c>IX_CellValue_Fill</c> holds only the entered cells but not their values, so every entered cell
    /// needs a second lookup. The primary key has the values but also all calculated cells. The number of rows does not decide (317 to
    /// 6 430 rows of a copy: the same form won at every size), the entered and the calculated cells per row do.
    /// CPU in ms for 500 rows, least of 20 calls, index / primary key (23.12.2026, a table of its own):
    /// </para>
    /// <code>
    /// entered per row   calculated: 0    30        100       300
    ///  1                5 / 4       5 / 9     5 / 20    5 / 44
    ///  2                8 / 5       8 / 10    8 / 19    8 / 43
    ///  5               17 / 6      19 / 11   18 / 21   18 / 56
    /// 10               32 / 8      31 / 12   33 / 19   35 / 47
    /// 22               56 / 9      61 / 17   62 / 28   61 / 54
    /// </code>
    /// <para>
    /// One entered cell costs about as much as 16 calculated ones, so the primary key is taken from one entered cell per row and per 16
    /// columns of the table. The columns stand for the cells of a row, because counting the cells would cost as much as reading them;
    /// a table with few stored cells may keep the index for nothing. The entered cells are counted in about 250 rows spread over the
    /// table, and the count stops at that number: asked of every row it doubled the read where the answer is «few». Deleted rows count too: leaving them out costs a lookup a row. Rows that differ
    /// from the counted ones can cost the slower way, never another result.
    /// </para>
    /// <para>
    /// Both answers name their index: the server's own choice follows the average of the whole cell table, not this one, and was the
    /// wrong one in both directions. <c>IsCalculated ^ 1 = 1</c> is <c>IsCalculated = 0</c> written so that the filtered index can't
    /// answer it; the column is never null. ⚠ Without <c>IX_CellValue_Fill</c> (dropped, disabled or renamed) this statement fails; the
    /// notes for the DBA in <c>docs/admin/operations-runbook.md</c> (4.2) say so.
    /// </para>
    /// </remarks>
    internal static readonly string OwnerCellsOfLargeTableSql = OwnerInstancesSql + """
        DECLARE @step bigint, @need bigint, @entered bigint;
        SELECT @step = COUNT_BIG(*) / 250 + 1
          FROM @i AS i
         INNER LOOP JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
        OPTION (MAXDOP 1);
        DECLARE @s TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, TableDefId int NOT NULL);
        INSERT @s (PeriodKey, Id, TableDefId)
        SELECT r.PeriodKey, r.Id, i.TableDefId
          FROM @i AS i
         INNER LOOP JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
         WHERE r.Id % @step = 0
        OPTION (MAXDOP 1);
        SELECT @need = COALESCE(SUM(t.RowsOfTable * CASE WHEN k.ColumnsOfTable > 16 THEN k.ColumnsOfTable ELSE 16 END) / 16, 0)
          FROM (SELECT TableDefId, COUNT_BIG(*) AS RowsOfTable FROM @s GROUP BY TableDefId) AS t
         CROSS APPLY (SELECT COUNT_BIG(*) AS ColumnsOfTable FROM cfg.ColumnDef AS cd WHERE cd.TableDefId = t.TableDefId) AS k
        OPTION (MAXDOP 1);
        SELECT @entered = COUNT_BIG(*)
          FROM (SELECT TOP (@need) c.ColumnDefId
                  FROM @s AS s
                 INNER LOOP JOIN doc.CellValue AS c
                    ON c.PeriodKey = s.PeriodKey AND c.TableRowId = s.Id AND c.IsCalculated = 0) AS e
        OPTION (MAXDOP 1);
        IF @entered = @need AND @need > 0

        """ + OwnerCellsSelect.Replace("c.IsCalculated = 0", "c.IsCalculated ^ 1 = 1", StringComparison.Ordinal) + """

        ELSE

        """ + OwnerCellsSelect.Replace(
            "doc.CellValue AS c", "doc.CellValue AS c WITH (FORCESEEK (IX_CellValue_Fill (PeriodKey, TableRowId)))", StringComparison.Ordinal);

    /// <summary>
    /// The rows of <see cref="OwnerCellsQuery"/> (without row keys), sorted by period, row and column. The read starts from the
    /// table instances of the document, so its cost does not depend on other documents or on the plan the server compiled.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document of the owners.</param>
    /// <param name="ownerPeriods">Owner periods.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="anchorPeriods">Anchors of the year among <paramref name="ownerPeriods"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="maxCells">
    /// Stop after so many cells; which ones is not defined, so a caller that gets this many must not use them. Default: all.
    /// </param>
    /// <param name="largeTable">Choose the index by the number of entered cells (<see cref="OwnerCellsOfLargeTableSql"/>); the result is the same.</param>
    internal static async Task<List<MonthOwnerCellRow>> OwnerCellsOfDocumentAsync(
        EcrDbContext db,
        long documentId,
        IReadOnlyCollection<int> ownerPeriods,
        IReadOnlyCollection<int> tableDefIds,
        IReadOnlyCollection<int> anchorPeriods,
        CancellationToken ct,
        int maxCells = int.MaxValue,
        bool largeTable = false)
    {
        var cells = await db.Database
            .SqlQueryRaw<MonthOwnerCellRow>(
                largeTable ? OwnerCellsOfLargeTableSql : OwnerCellsSql,
                [.. OwnerParameters(documentId, ownerPeriods, tableDefIds, anchorPeriods), new SqlParameter("@top", maxCells)])
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. cells.OrderBy(c => c.OwnerPeriodKey).ThenBy(c => c.RowId).ThenBy(c => c.ColumnDefId)];
    }

    /// <summary>The statement of <see cref="OwnedCellsOfDocumentAsync"/>: one batch, one round trip.</summary>
    /// <remarks>
    /// <para>
    /// The order document -> rows -> cells, the <c>CAST</c> and <c>MAXDOP 1</c> are those of <see cref="OwnerCellsSql"/>, for the same
    /// reasons. Only instances that own a wanted column are read: most tables have no calculated column of the month. The columns are
    /// a hash join, because a yearly document may have tens of thousands of calculated cells and a lookup per cell costs more.
    /// </para>
    /// <para>
    /// The columns come from the caller, who has them from the metadata of the version. The statement must not look for them in
    /// <c>cfg.ColumnDef</c>: a recalculation calls it for every step, and each call read about 39,000 pages there (every column of the
    /// tables plus the inserts into a table variable), 142 s of CPU in 1,450 calls.
    /// </para>
    /// <para>
    /// A value typed by hand into a calculated column is not calculated, so <c>IsCalculated</c> is returned, not filtered.
    /// </para>
    /// </remarks>
    internal const string OwnerComputedCellsSql = OwnedInstances + OwnedCells + RowsOfInstance + CellsOfRow + OwnedCellsEnd;

    /// <summary>The same read without the calculated cells.</summary>
    private const string OwnerEnteredCellsSql = OwnedInstances + OwnedCells + RowsOfInstance + CellsOfRow + EnteredOnly + OwnedCellsEnd;

    private const string OwnerCellsOfRowsSql = OwnerKeys + OwnedInstances + OwnedCells + RowsOfKeys + CellsOfRow + OwnedCellsEnd;

    private const string OwnerEnteredCellsOfRowsSql =
        OwnerKeys + OwnedInstances + OwnedCells + RowsOfKeys + CellsOfRow + EnteredOnly + OwnedCellsEnd;

    private const string EnteredOnly = " AND c.IsCalculated = 0";

    /// <summary>With <see cref="RowsOfKeys"/>, the same read of a few rows: a seek per owner instance and row key.</summary>
    private const string OwnerKeys = """
        DECLARE @k TABLE (RowKey nvarchar(100) NOT NULL PRIMARY KEY);
        INSERT @k (RowKey) SELECT DISTINCT CAST([value] AS nvarchar(100)) COLLATE DATABASE_DEFAULT FROM OPENJSON(@keys);

        """;

    private const string RowsOfKeys = """
        @i AS i
                          CROSS JOIN @k AS x
                          INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                             ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = x.RowKey AND r.IsDeleted = 0
        """;

    private const string RowsOfInstance = """
        @i AS i
                          INNER LOOP JOIN doc.TableRow AS r
                             ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
        """;

    private const string OwnedInstances = """
        DECLARE @i TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
        INSERT @i (PeriodKey, Id)
        SELECT i.PeriodKey, i.Id
          FROM OPENJSON(@owners) WITH (p int '$.p', t nvarchar(max) '$.t' AS JSON) AS w
         CROSS APPLY OPENJSON(w.t) AS t
         INNER LOOP JOIN doc.TableInstance AS i
            ON i.PeriodKey = w.p AND i.DocumentId = @documentId AND i.TableDefId = CAST(t.[value] AS int) AND i.SheetCopyId IS NULL
        OPTION (MAXDOP 1);

        """;

    private const string OwnedCells = """

        SELECT c.PeriodKey AS [OwnerPeriodKey], CAST(0 AS bigint) AS RowId, r.RowKey, c.ColumnDefId, c.TableDefId, c.ValueString,
               c.ValueNumeric, c.ValueDate, c.ValueBool, CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId, c.ValueUnitId,
               c.IsEmpty, c.IsCalculated
          FROM (SELECT w.p AS PeriodKey, CAST(x.[value] AS int) AS ColumnDefId
                  FROM OPENJSON(@owners) WITH (p int '$.p', c nvarchar(max) '$.c' AS JSON) AS w
                 CROSS APPLY OPENJSON(w.c) AS x) AS k
         INNER HASH JOIN (
        """;

    private const string CellsOfRow = """

                          INNER LOOP JOIN doc.CellValue AS c
                             ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
        """;

    private const string OwnedCellsEnd = """
        )
            ON k.ColumnDefId = c.ColumnDefId AND k.PeriodKey = c.PeriodKey
        OPTION (MAXDOP 1);
        """;

    /// <summary>
    /// The stored cells of the given columns, each in the period that owns it. The read starts from the table instances
    /// of the document, so its cost does not depend on other documents or on the plan the server compiled.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document of the owners.</param>
    /// <param name="columns">Columns with their owner periods; repeated pairs count once.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="rowKeys">Only rows with these keys (a page of the table); <c>null</c> - all.</param>
    /// <param name="enteredOnly">Without the calculated cells: the columns are entered ones (<see cref="ForeignColumn.OwnerComputes"/> is not set).</param>
    internal static Task<List<MonthOwnerCellRow>> OwnedCellsOfDocumentAsync(
        EcrDbContext db, long documentId, IEnumerable<ForeignColumn> columns, CancellationToken ct,
        IReadOnlyCollection<string>? rowKeys = null, bool enteredOnly = false)
    {
        var owners = columns
            .GroupBy(f => f.OwnerPeriod.Value)
            .Select(g => new
            {
                p = g.Key,
                t = g.Select(f => f.Column.TableDefId).Distinct(),
                c = g.Select(f => f.Column.Id).Distinct(),
            });
        var parameters = new List<SqlParameter> { new("@documentId", documentId), Json("@owners", owners) };
        if (rowKeys is not null)
        {
            parameters.Add(Json("@keys", rowKeys));
        }

        return db.Database
            .SqlQueryRaw<MonthOwnerCellRow>(
                (rowKeys is not null, enteredOnly) switch
                {
                    (true, true) => OwnerEnteredCellsOfRowsSql,
                    (true, false) => OwnerCellsOfRowsSql,
                    (false, true) => OwnerEnteredCellsSql,
                    (false, false) => OwnerComputedCellsSql,
                },
                [.. parameters])
            .ToListAsync(ct);

        static SqlParameter Json(string name, object value)
            => new(name, System.Data.SqlDbType.NVarChar, -1) { Value = System.Text.Json.JsonSerializer.Serialize(value) };
    }

    /// <summary>The document, its owner periods (with the mark of an anchor) and tables, as <see cref="OwnerCellsSql"/> takes them.</summary>
    private static SqlParameter[] OwnerParameters(
        long documentId, IReadOnlyCollection<int> ownerPeriods, IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<int> anchorPeriods)
        =>
        [
            new("@documentId", documentId),
            new("@periods", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = System.Text.Json.JsonSerializer.Serialize(
                    ownerPeriods.Distinct().Select(p => new { p, a = anchorPeriods.Contains(p) })),
            },
            new("@tables", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = System.Text.Json.JsonSerializer.Serialize(tableDefIds.Distinct()),
            },
        ];

    private async Task<IReadOnlyList<CellRecord>> RouteOneAsync(
        long tableInstanceId, IReadOnlyList<CellRecord> physical, PeriodKey? period, CancellationToken ct)
    {
        if (!router.Enabled)
        {
            return physical;
        }

        var routed = await RouteAsync(
                new Dictionary<long, IReadOnlyList<CellRecord>> { [tableInstanceId] = physical },
                [tableInstanceId], period, ct)
            .ConfigureAwait(false);

        return routed.TryGetValue(tableInstanceId, out var cells) ? cells : physical;
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> RouteAsync(
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> physical,
        IReadOnlyCollection<long> requestedIds,
        PeriodKey? period,
        CancellationToken ct,
        IReadOnlySet<long>? rowFilter = null,
        IReadOnlySet<int>? columnFilter = null)
    {
        if (!router.Enabled || requestedIds.Count == 0)
        {
            return physical;
        }

        var instances = await router.ResolveInstancesAsync(requestedIds, period, ct).ConfigureAwait(false);
        if (_sessionInstances is not null)
        {
            foreach (var id in requestedIds)
            {
                _sessionInstances[id] = instances.TryGetValue(id, out var resolved)
                    ? (resolved.Document.DocumentId, resolved.PeriodKey.Value, resolved.TableDefId)
                    : null;
            }
        }

        if (instances.Count == 0)
        {
            return physical;
        }

        // ── План: які екземпляри мають колонки з чужим власником ─────────
        var plan = new List<Entry>();
        foreach (var byVersion in instances.Values.GroupBy(i => i.Document.TemplateVersionId))
        {
            var snapshot = await metadata.GetAsync(byVersion.Key, ct).ConfigureAwait(false);
            var tables = TablesOf(snapshot);

            foreach (var instance in byVersion)
            {
                if (!tables.TryGetValue(instance.TableDefId, out var table) || !router.AppliesToTable(table))
                {
                    continue;
                }

                var foreign = await router
                    .ForeignColumnsAsync(instance.Document, table, instance.PeriodKey, ct)
                    .ConfigureAwait(false);
                if (columnFilter is not null)
                {
                    foreign = [.. foreign.Where(f => columnFilter.Contains(f.Column.Id))];
                }

                if (foreign.Count > 0)
                {
                    // ✎ LAND-YEAR L1: обчислювані колонки бувають чужими лише у версії YearWithMonthColumns
                    // (`IMonthColumnRouter.RoutesComputedVersion`); для решти версій `ForeignComputed` порожній.
                    plan.Add(new Entry(
                        instance,
                        foreign.ToDictionary(f => f.Column.Id),
                        foreign.Where(f => !f.OwnerComputes).ToDictionary(f => f.Column.Id),
                        foreign.Where(f => f.OwnerComputes).ToDictionary(f => f.Column.Id)));
                }
            }
        }

        if (plan.Count == 0)
        {
            return physical;
        }

        var result = new Dictionary<long, List<CellRecord>>();
        foreach (var entry in plan)
        {
            var cells = physical.TryGetValue(entry.Instance.TableInstanceId, out var own) ? own : [];

            // Введені комірки колонок з чужим власником у екземплярі перегляду «затінені» власником.
            // ✎ LAND-YEAR L1: у чужій ОБЧИСЛЮВАНІЙ колонці (лише YearWithMonthColumns) затінено ВСЕ — і обчислену
            // копію перегляду (старий результат «по періодах» лишається в базі, D-67, але не видно).
            result[entry.Instance.TableInstanceId] =
            [
                .. cells.Where(c => !entry.ForeignColumns.TryGetValue(c.Address.ColumnDefId, out var foreign)
                                    || (c.Value.IsCalculated && !foreign.OwnerComputes)),
            ];
        }

        foreach (var byDocument in plan.GroupBy(e => (e.Instance.Document.DocumentId, e.Instance.Archived)))
        {
            await OverlayDocumentAsync([.. byDocument], result, ct, rowFilter, columnFilter).ConfigureAwait(false);
        }

        var merged = new Dictionary<long, IReadOnlyList<CellRecord>>(physical);
        foreach (var (id, cells) in result)
        {
            if (cells.Count > 0 || merged.ContainsKey(id))
            {
                merged[id] = cells;
            }
        }

        return merged;
    }

    private async Task OverlayDocumentAsync(
        List<Entry> entries, Dictionary<long, List<CellRecord>> result, CancellationToken ct,
        IReadOnlySet<long>? rowFilter = null, IReadOnlySet<int>? columnFilter = null)
    {
        var documentId = entries[0].Instance.Document.DocumentId;
        var archived = entries[0].Instance.Archived;

        // Рядки екземплярів перегляду: RowKey → TableRow.Id — один запит на період перегляду.
        var viewRows = new Dictionary<long, Dictionary<string, long>>();
        foreach (var byPeriod in entries.GroupBy(e => e.Instance.PeriodKey))
        {
            IReadOnlyList<long> ids = [.. byPeriod.Select(e => e.Instance.TableInstanceId)];
            var rows = archived
                ? await ArchivedOwnerCells.RowsAsync(db, [.. byPeriod.Select(e => e.Instance)], ct).ConfigureAwait(false)
                : await RowStore.RowsBatchQuery(db, ids, byPeriod.Key)
                    .Select(r => new OwnerViewRow(r.TableInstanceId, r.Id, r.RowKeyValue))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            foreach (var row in rows)
            {
                // ✎ perf-doc93: перший екран — лише рядки зрізу, що їх просили.
                if (rowFilter is not null && !rowFilter.Contains(row.Id))
                {
                    continue;
                }

                if (!viewRows.TryGetValue(row.TableInstanceId, out var map))
                {
                    viewRows[row.TableInstanceId] = map = new Dictionary<string, long>(StringComparer.Ordinal);
                }

                map.TryAdd(row.RowKey, row.Id);
            }
        }

        IReadOnlyCollection<string>? rowKeys = rowFilter is null
            ? null
            : [.. viewRows.Values.SelectMany(m => m.Keys).Distinct(StringComparer.Ordinal)];
        if (archived)
        {
            var cells = await ArchivedOwnerCells
                .CellsAsync(db, documentId, [.. entries.SelectMany(e => e.ForeignColumns.Values)], rowKeys, ct)
                .ConfigureAwait(false);
            AddComputed(entries, viewRows, result, cells);
            AddInputs(entries, viewRows, result, cells.Where(c => !c.IsCalculated));
            return;
        }

        // ✎ LAND-YEAR L1: записи без чужих ВВЕДЕНИХ колонок у запит введених комірок не йдуть (у спадковому режимі
        // таких записів немає — набір і запит ті самі, що до L1).
        var inputEntries = entries.Where(e => e.ForeignInputs.Count > 0).ToList();
        // The rows of the viewed months are known here; a table has about as many in its other months.
        var largeTable = inputEntries.Exists(e =>
            viewRows.TryGetValue(e.Instance.TableInstanceId, out var rows) && rows.Count >= LargeTableRows);
        var ownerCells = inputEntries.Count == 0
            ? []
            : await LoadOwnerCellsAsync(documentId, inputEntries, largeTable, ct, rowKeys, columnFilter).ConfigureAwait(false);

        await OverlayComputedAsync(documentId, entries, viewRows, result, ct, rowKeys).ConfigureAwait(false);

        if (ownerCells.Count == 0)
        {
            return;
        }

        AddInputs(inputEntries, viewRows, result, ownerCells);
    }

    /// <summary>Puts the entered cells of the owner months on the rows of the opened month.</summary>
    private static void AddInputs(
        IReadOnlyCollection<Entry> inputEntries,
        Dictionary<long, Dictionary<string, long>> viewRows,
        Dictionary<long, List<CellRecord>> result,
        IEnumerable<MonthOwnerCellRow> ownerCells)
    {
        var byTable = ownerCells.ToLookup(c => c.TableDefId);
        foreach (var entry in inputEntries)
        {
            if (!viewRows.TryGetValue(entry.Instance.TableInstanceId, out var rowIds))
            {
                continue;
            }

            var target = result[entry.Instance.TableInstanceId];

            // Q-17 (дзеркало вʼюхи MonthsInColumns): значення = COALESCE(власна обчислена, що НЕСЕ значення у слоті типу
            // колонки; власник). Обчислена зі значенням приховує власника; порожня обчислена (IsEmpty / NULL у слоті,
            // у т.ч. помилка в чужому слоті) — ні: її замінює комірка власника. Завжди ОДНА комірка на адресу.
            var calculatedAt = new Dictionary<(long Row, int Column), CellRecord>();
            foreach (var c in target.Where(c => c.Value.IsCalculated))
            {
                calculatedAt[(c.Address.TableRowId, c.Address.ColumnDefId)] = c;
            }

            foreach (var cell in byTable[entry.Instance.TableDefId])
            {
                if (!entry.ForeignInputs.TryGetValue(cell.ColumnDefId, out var foreign)
                    || foreign.OwnerPeriod.Value != cell.OwnerPeriodKey
                    || !rowIds.TryGetValue(cell.RowKey, out var viewRowId))
                {
                    continue;
                }

                if (calculatedAt.TryGetValue((viewRowId, cell.ColumnDefId), out var own))
                {
                    if (CarriesValue(own.Value, foreign.Column.DataType))
                    {
                        continue;
                    }

                    target.Remove(own);
                    calculatedAt.Remove((viewRowId, cell.ColumnDefId));
                }

                target.Add(new CellRecord(
                    new CellAddress(entry.Instance.PeriodKey, viewRowId, cell.ColumnDefId),
                    cell.TableDefId,
                    new CellValueData
                    {
                        ValueString = cell.ValueString,
                        ValueNumeric = cell.ValueNumeric,
                        ValueDate = cell.ValueDate,
                        ValueBool = cell.ValueBool,
                        ValueRegistryEntryId = cell.ValueRegistryEntryId,
                        ValueUnitId = cell.ValueUnitId,
                        IsCalculated = false,
                        IsEmpty = cell.IsEmpty,
                    }));
            }
        }
    }

    /// <summary>
    /// ✎ LAND-YEAR L1: комірки чужих ОБЧИСЛЮВАНИХ колонок (лише версії YearWithMonthColumns) — з екземпляра-власника,
    /// за <c>RowKey</c>, з тим самим <c>IsCalculated</c>, що у власника (ручне значення D-461 лишається ручним).
    /// </summary>
    /// <remarks>
    /// Немає жодної такої колонки (усі версії, крім річної) — НУЛЬ запитів. Є — ОДИН запит на документ, без кешу сесії:
    /// прохід перерахунку пише ці комірки сам (період <c>m</c> — <c>C_Mm</c>), і наступний період-читач мусить бачити
    /// щойно записане. Видимість власної копії перегляду (затінення) — у <see cref="RouteAsync"/>.
    /// </remarks>
    private async Task OverlayComputedAsync(
        long documentId,
        List<Entry> entries,
        Dictionary<long, Dictionary<string, long>> viewRows,
        Dictionary<long, List<CellRecord>> result,
        CancellationToken ct,
        IReadOnlyCollection<string>? rowKeys = null)
    {
        var computedEntries = entries.Where(e => e.ForeignComputed.Count > 0).ToList();
        if (computedEntries.Count == 0)
        {
            return;
        }

        OwnerComputedQueryCount++;
        var ownerPeriods = computedEntries.SelectMany(e => e.ForeignComputed.Values.Select(f => f.OwnerPeriod.Value)).Distinct().ToList();
        var tableDefIds = computedEntries.Select(e => e.Instance.TableDefId).Distinct().ToList();
        var rows = await OwnedCellsOfDocumentAsync(
                db, documentId, computedEntries.SelectMany(e => e.ForeignComputed.Values), ct, rowKeys)
            .ConfigureAwait(false);

        // integ-recalc-atomic-visibility (review MED-4): inside a recalculation step an owner's computed cells may be computed
        // but not written yet - the formula layer takes precedence over the stored values, as in the port's slice reads.
        var pending = Application.Recalculation.FormulaOverlay.PendingIn(ownerPeriods, tableDefIds);
        if (pending.Count > 0)
        {
            rows = await WithPendingOwnerCellsAsync(documentId, rows, pending, rowKeys, ct).ConfigureAwait(false);
        }

        AddComputed(computedEntries, viewRows, result, rows);
    }

    /// <summary>Puts the cells of the computed columns, as the owner months hold them, on the rows of the opened month.</summary>
    private static void AddComputed(
        IReadOnlyCollection<Entry> computedEntries,
        Dictionary<long, Dictionary<string, long>> viewRows,
        Dictionary<long, List<CellRecord>> result,
        IEnumerable<MonthOwnerCellRow> rows)
    {
        var byTable = rows.ToLookup(c => c.TableDefId);
        foreach (var entry in computedEntries)
        {
            if (!viewRows.TryGetValue(entry.Instance.TableInstanceId, out var rowIds))
            {
                continue;
            }

            var target = result[entry.Instance.TableInstanceId];
            foreach (var cell in byTable[entry.Instance.TableDefId])
            {
                if (!entry.ForeignComputed.TryGetValue(cell.ColumnDefId, out var foreign)
                    || foreign.OwnerPeriod.Value != cell.OwnerPeriodKey
                    || !rowIds.TryGetValue(cell.RowKey, out var viewRowId))
                {
                    continue;
                }

                target.Add(new CellRecord(
                    new CellAddress(entry.Instance.PeriodKey, viewRowId, cell.ColumnDefId),
                    cell.TableDefId,
                    new CellValueData
                    {
                        ValueString = cell.ValueString,
                        ValueNumeric = cell.ValueNumeric,
                        ValueDate = cell.ValueDate,
                        ValueBool = cell.ValueBool,
                        ValueRegistryEntryId = cell.ValueRegistryEntryId,
                        ValueUnitId = cell.ValueUnitId,
                        IsCalculated = cell.IsCalculated,
                        IsEmpty = cell.IsEmpty,
                    }));
            }
        }
    }

    /// <summary>
    /// integ-recalc-atomic-visibility (review MED-4): stored owner cells with the formula layer applied - a layer cell of an
    /// original owner row of the document replaces the stored cell at the same (owner period, row key, column) or is added
    /// (first evaluation). Which owner and column a cell may come from is decided by the caller, as for stored cells.
    /// </summary>
    /// <param name="documentId">Document of the owners.</param>
    /// <param name="rows">Stored owner cells.</param>
    /// <param name="pending">Layer cells of the owner periods and tables.</param>
    /// <param name="rowKeys">Only rows with these keys; <c>null</c> - all.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The merged cells.</returns>
    private async Task<List<MonthOwnerCellRow>> WithPendingOwnerCellsAsync(
        long documentId,
        List<MonthOwnerCellRow> rows,
        IReadOnlyList<CellRecord> pending,
        IReadOnlyCollection<string>? rowKeys,
        CancellationToken ct)
    {
        var periods = pending.Select(c => c.Address.PeriodKey.Value).Distinct().ToList();
        var rowIds = pending.Select(c => c.Address.TableRowId).Distinct().ToList();
        var ownerRows = await (
                from row in db.TableRows.AsNoTracking()
                where periods.Contains(row.PeriodKeyValue) && rowIds.Contains(row.Id) && !row.IsDeleted
                join instance in db.TableInstances.AsNoTracking().OriginalOnly()
                    on new { P = row.PeriodKeyValue, I = row.TableInstanceId }
                    equals new { P = instance.PeriodKeyValue, I = instance.Id }
                where instance.DocumentId == documentId
                select new { row.PeriodKeyValue, row.Id, row.RowKeyValue })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var keyOfRow = ownerRows.ToDictionary(r => (r.PeriodKeyValue, r.Id), r => r.RowKeyValue);

        var merged = new Dictionary<(int Period, string RowKey, int ColumnDefId), MonthOwnerCellRow>();
        foreach (var row in rows)
        {
            merged[(row.OwnerPeriodKey, row.RowKey, row.ColumnDefId)] = row;
        }

        foreach (var cell in pending)
        {
            if (!keyOfRow.TryGetValue((cell.Address.PeriodKey.Value, cell.Address.TableRowId), out var rowKey)
                || (rowKeys is not null && !rowKeys.Contains(rowKey)))
            {
                continue;
            }

            var value = cell.Value;
            merged[(cell.Address.PeriodKey.Value, rowKey, cell.Address.ColumnDefId)] = new MonthOwnerCellRow
            {
                OwnerPeriodKey = cell.Address.PeriodKey.Value,
                RowId = cell.Address.TableRowId,
                RowKey = rowKey,
                ColumnDefId = cell.Address.ColumnDefId,
                TableDefId = cell.TableDefId,
                ValueString = value.ValueString,
                ValueNumeric = value.ValueNumeric,
                ValueDate = value.ValueDate,
                ValueBool = value.ValueBool,
                ValueRegistryEntryId = value.ValueRegistryEntryId,
                ValueUnitId = value.ValueUnitId,
                IsEmpty = value.IsEmpty,
                IsCalculated = value.IsCalculated,
            };
        }

        return [.. merged.Values];
    }

    /// <summary>
    /// ✎ LAND-YEAR L1: комірки ОБЧИСЛЮВАНИХ колонок (<c>Formula</c>/<c>Calculated</c>) у їхніх власниках — ОДИН запит на
    /// документ: місячна колонка — лише в періоді свого місяця, не-місячна — лише в якорі.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ власників.</param>
    /// <param name="ownerPeriods">Періоди-власники (≤ 13 партицій).</param>
    /// <param name="tableDefIds">Таблиці, що читаються.</param>
    /// <param name="anchorPeriods">Підмножина <paramref name="ownerPeriods"/> — якорі року (власники не-місячних).</param>
    /// <param name="rowKeys">✎ perf-doc93: лише рядки з цими ключами (перший екран); <c>null</c> — усі.</param>
    /// <param name="columnDefIds">
    /// The wanted columns, as the caller knows them (<see cref="ForeignColumn.OwnerComputes"/>: also entered ones that a formula writes into),
    /// with all their cells; <c>null</c> - every Formula and Calculated column. Compared with <c>cfg.ColumnDef</c>, not with the cell: a
    /// list on the cells costs a seek per column and row.
    /// </param>
    /// <returns>Незавершений запит без відстеження.</returns>
    /// <remarks>
    /// ⛔ Ключ партиції — у предикаті кожної з трьох таблиць документа (як <see cref="OwnerCellsQuery"/>). Власника
    /// колонки визначає з'єднання за PK <c>cfg.ColumnDef</c>, а не список колонок (див. перф-примітку там). Надмножина
    /// (календар може зробити власником сам перегляд) — остаточний відбір у пам'яті за <see cref="ForeignColumn.OwnerPeriod"/>.
    /// The product reads by <see cref="OwnedCellsOfDocumentAsync"/>; the tests compare it with this query.
    /// </remarks>
    public static IQueryable<MonthOwnerCellRow> OwnerComputedCellsQuery(
        EcrDbContext db,
        long documentId,
        IReadOnlyCollection<int> ownerPeriods,
        IReadOnlyCollection<int> tableDefIds,
        IReadOnlyCollection<int> anchorPeriods,
        IReadOnlyCollection<string>? rowKeys = null,
        IReadOnlyCollection<int>? columnDefIds = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ownerPeriods);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        ArgumentNullException.ThrowIfNull(anchorPeriods);

        var columns = columnDefIds is null
            ? db.ColumnDefs.AsNoTracking().Where(c => c.DataType == CellDataType.Formula || c.DataType == CellDataType.Calculated)
            : db.ColumnDefs.AsNoTracking().Where(c => columnDefIds.Contains(c.Id));
        var liveRows = db.TableRows.AsNoTracking().Where(r => ownerPeriods.Contains(r.PeriodKeyValue) && !r.IsDeleted);
        if (rowKeys is not null)
        {
            liveRows = liveRows.Where(r => rowKeys.Contains(r.RowKeyValue));
        }

        return from instance in db.TableInstances.AsNoTracking().OriginalOnly()
               where instance.DocumentId == documentId
                     && ownerPeriods.Contains(instance.PeriodKeyValue)
                     && tableDefIds.Contains(instance.TableDefId)
               join row in liveRows
                   on new { P = instance.PeriodKeyValue, I = instance.Id }
                   equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
               join cell in db.CellValues.AsNoTracking().Where(c => ownerPeriods.Contains(c.PeriodKeyValue))
                   on new { P = row.PeriodKeyValue, R = row.Id }
                   equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
               join column in columns
                   on cell.ColumnDefId equals column.Id
               where ((column.IsMonthColumn && column.MonthNumber == cell.PeriodKeyValue % 100)
                         || (!column.IsMonthColumn && anchorPeriods.Contains(cell.PeriodKeyValue)))
               select new MonthOwnerCellRow
               {
                   OwnerPeriodKey = cell.PeriodKeyValue,
                   RowKey = row.RowKeyValue,
                   ColumnDefId = cell.ColumnDefId,
                   TableDefId = cell.TableDefId,
                   ValueString = cell.ValueString,
                   ValueNumeric = cell.ValueNumeric,
                   ValueDate = cell.ValueDate,
                   ValueBool = cell.ValueBool,
                   ValueRegistryEntryId = cell.ValueRegistryEntryId,
                   ValueUnitId = cell.ValueUnitId,
                   IsEmpty = cell.IsEmpty,
                   IsCalculated = cell.IsCalculated,
               };
    }

    /// <summary>Чи несе обчислена комірка значення у слоті типу колонки (так само, як COALESCE у вʼюсі).</summary>
    private static bool CarriesValue(CellValueData v, CellDataType type) => type switch
    {
        CellDataType.String => v.ValueString is not null,
        CellDataType.Bool => v.ValueBool is not null,
        CellDataType.Date => v.ValueDate is not null,
        CellDataType.Lookup => v.ValueRegistryEntryId is not null,
        CellDataType.Unit => v.ValueUnitId is not null,
        _ => v.ValueNumeric is not null,
    };

    /// <summary>
    /// Введені комірки власників для записів плану: без сесії — один запит на документ (як і було); у сесії
    /// перерахунку — лише те, чого ще немає в кеші (документ × період-власник × таблиця).
    /// </summary>
    private async Task<IReadOnlyList<MonthOwnerCellRow>> LoadOwnerCellsAsync(
        long documentId, List<Entry> entries, bool largeTable, CancellationToken ct, IReadOnlyCollection<string>? rowKeys = null,
        IReadOnlySet<int>? columnFilter = null)
    {
        // ✎ perf-doc93: фільтр рядків — лише без сесії перерахунку (кеш сесії тримає таблиці цілими).
        if (_ownerCache is null)
        {
            OwnerQueryCount++;
            if (rowKeys is not null || columnFilter is not null)
            {
                // A page of rows or a few columns (the plan holds only the wanted ones): the owners are known, nothing else is read.
                return await OwnedCellsOfDocumentAsync(
                        db, documentId, entries.SelectMany(e => e.ForeignInputs.Values), ct, rowKeys, enteredOnly: true)
                    .ConfigureAwait(false);
            }

            var ownerPeriods = entries.SelectMany(e => e.ForeignInputs.Values.Select(f => f.OwnerPeriod.Value)).Distinct().ToList();
            var tableDefIds = entries.Select(e => e.Instance.TableDefId).Distinct().ToList();
            var anchors = entries
                .SelectMany(e => e.ForeignInputs.Values.Where(f => !f.Column.IsMonthColumn).Select(f => f.OwnerPeriod.Value))
                .Distinct().ToList();
            return await OwnerCellsOfDocumentAsync(db, documentId, ownerPeriods, tableDefIds, anchors, ct, largeTable: largeTable)
                .ConfigureAwait(false);
        }

        // Що потрібно: (період-власник, таблиця) → колонки з цим власником.
        var needs = new Dictionary<(int OwnerPeriod, int TableDefId), HashSet<int>>();
        foreach (var entry in entries)
        {
            foreach (var foreign in entry.ForeignInputs.Values)
            {
                if (!foreign.Column.IsMonthColumn)
                {
                    _sessionAnchors.Add(foreign.OwnerPeriod.Value);
                }

                var key = (foreign.OwnerPeriod.Value, entry.Instance.TableDefId);
                if (!needs.TryGetValue(key, out var columns))
                {
                    needs[key] = columns = [];
                }

                columns.Add(foreign.Column.Id);
            }
        }

        var missing = needs.Keys.Where(k => !_ownerCache.ContainsKey((documentId, k.OwnerPeriod, k.TableDefId))).ToList();
        if (missing.Count > 0 && _yearSessions > 0 && !_yearTooLarge.Contains(documentId))
        {
            // PR3 (AC-7 prefetch), multi-period pass: one set-based read of the WHOLE owner year of the document — every
            // calendar period of the years involved x every routed table of its versions — instead of one read per newly
            // seen (period, table) set. Bounded by OwnerPrefetchMaxCells: the read stops at the ceiling + 1 row.
            var (periods, tables) = await OwnerYearScopeAsync(entries, needs.Keys, ct).ConfigureAwait(false);

            OwnerQueryCount++;
            var fetched = await OwnerCellsOfDocumentAsync(
                    db, documentId, periods, tables, [.. _sessionAnchors], ct, OwnerPrefetchMaxCells + 1, largeTable)
                .ConfigureAwait(false);

            // Over the ceiling nothing of this read is used: the needed pairs are read below, without a limit.
            if (fetched.Count > OwnerPrefetchMaxCells)
            {
                _yearTooLarge.Add(documentId);
            }
            else
            {
                OwnerYearPrefetches++;
                FillSlots(documentId, periods, tables, fetched);
                missing.Clear();
            }
        }

        if (missing.Count > 0)
        {
            // A single-period pass (the formula pass after one edit) or an oversized year: only the missing pairs.
            List<int> periods = [.. missing.Select(k => k.OwnerPeriod).Distinct()];
            List<int> tables = [.. missing.Select(k => k.TableDefId).Distinct()];

            OwnerQueryCount++;
            var fetched = await OwnerCellsOfDocumentAsync(
                    db, documentId, periods, tables, [.. _sessionAnchors], ct, largeTable: largeTable)
                .ConfigureAwait(false);
            FillSlots(documentId, periods, tables, fetched);
        }

        var result = new List<MonthOwnerCellRow>();
        foreach (var (key, columns) in needs)
        {
            result.AddRange(_ownerCache[(documentId, key.OwnerPeriod, key.TableDefId)].Cells.Values
                .Where(c => columns.Contains(c.ColumnDefId)));
        }

        return result;
    }

    /// <summary>Puts every (period, table) of a read into the cache — an absent pair is an empty slot (nothing to read).</summary>
    private void FillSlots(long documentId, List<int> periods, List<int> tables, List<MonthOwnerCellRow> fetched)
    {
        var byKey = fetched.ToLookup(c => (c.OwnerPeriodKey, c.TableDefId));
        foreach (var ownerPeriod in periods)
        {
            foreach (var tableDefId in tables)
            {
                _ownerCache![(documentId, ownerPeriod, tableDefId)] = new OwnerSlot(
                    byKey[(ownerPeriod, tableDefId)].ToDictionary(c => (c.RowId, c.ColumnDefId)));
            }
        }
    }

    private void EndOwnerReadSession(bool prefetchYear)
    {
        if (prefetchYear && _yearSessions > 0)
        {
            _yearSessions--;
        }

        if (--_sessionDepth <= 0)
        {
            _sessionDepth = 0;
            _yearSessions = 0;
            _ownerCache = null;
            _sessionInstances = null;
            _sessionAnchors.Clear();
        }
    }

    /// <summary>
    /// PR3: the owner scope of one session read — the needed (owner period, table) pairs widened to every calendar period of
    /// their years and every routed table of the entries' template versions. Year anchors join <c>_sessionAnchors</c>.
    /// </summary>
    private async Task<(List<int> Periods, List<int> Tables)> OwnerYearScopeAsync(
        List<Entry> entries, IEnumerable<(int OwnerPeriod, int TableDefId)> needed, CancellationToken ct)
    {
        var document = entries[0].Instance.Document;
        var periods = new HashSet<int>();
        var tables = new HashSet<int>();
        foreach (var (ownerPeriod, tableDefId) in needed)
        {
            periods.Add(ownerPeriod);
            tables.Add(tableDefId);
        }

        foreach (var year in periods.Select(p => new PeriodKey(p).Year).Distinct().ToList())
        {
            periods.UnionWith(await router.YearPeriodKeysAsync(document.ProjectId, year, ct).ConfigureAwait(false));
            if (await router.AnchorOfAsync(document.ProjectId, year, ct).ConfigureAwait(false) is { } anchor)
            {
                _sessionAnchors.Add(anchor.Value);
            }
        }

        foreach (var versionId in entries.Select(e => e.Instance.Document.TemplateVersionId).Distinct())
        {
            var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
            tables.UnionWith(TablesOf(snapshot).Values.Where(router.AppliesToTable).Select(t => t.Id));
        }

        return ([.. periods], [.. tables]);
    }

    /// <summary>
    /// PR3: keeps the session cache equal to the database after a write of the session (the job's own writes). The cache holds
    /// INPUT cells of owners only: a calculated cell written over a cached input address removes it (the owner query would no
    /// longer return it), a deleted cell is removed, an input value replaces the cached one in place. An input cell new to the
    /// slot evicts the slot (whether the owner query returns it depends on the month/anchor rule — the next read reloads).
    /// A write to an instance never read in the session clears the whole cache.
    /// </summary>
    /// <remarks>
    /// Formula results themselves are never cached here (view cells come from the physical read, computed owner cells from
    /// <see cref="OwnerComputedCellsQuery"/> on every read), so period k+1 always sees what period k wrote.
    /// </remarks>
    private void OnWritten(CellChangeSet changes)
    {
        if (_ownerCache is not { Count: > 0 } cache || _sessionInstances is null)
        {
            return;
        }

        if (!_sessionInstances.TryGetValue(changes.TableInstanceId, out var key))
        {
            cache.Clear();
            return;
        }

        if (key is not { } slotKey || !cache.TryGetValue(slotKey, out var slot))
        {
            return;
        }

        foreach (var address in changes.Deletes)
        {
            slot.Cells.Remove((address.TableRowId, address.ColumnDefId));
        }

        foreach (var upsert in changes.Upserts)
        {
            var at = (upsert.Address.TableRowId, upsert.Address.ColumnDefId);
            if (upsert.Value.IsCalculated)
            {
                slot.Cells.Remove(at);
                continue;
            }

            if (!slot.Cells.TryGetValue(at, out var cached))
            {
                cache.Remove(slotKey);
                return;
            }

            slot.Cells[at] = new MonthOwnerCellRow
            {
                OwnerPeriodKey = cached.OwnerPeriodKey,
                RowId = cached.RowId,
                RowKey = cached.RowKey,
                ColumnDefId = cached.ColumnDefId,
                TableDefId = cached.TableDefId,
                ValueString = upsert.Value.ValueString,
                ValueNumeric = upsert.Value.ValueNumeric,
                ValueDate = upsert.Value.ValueDate,
                ValueBool = upsert.Value.ValueBool,
                ValueRegistryEntryId = upsert.Value.ValueRegistryEntryId,
                ValueUnitId = upsert.Value.ValueUnitId,
                IsEmpty = upsert.Value.IsEmpty,
            };
        }
    }

    /// <summary>PR3: input cells of one owner period x table, by (TableRow.Id, ColumnDefId); all columns of the slot.</summary>
    private sealed record OwnerSlot(Dictionary<(long RowId, int ColumnDefId), MonthOwnerCellRow> Cells);

    private sealed class OwnerSession(MonthRoutedCellStore store, bool prefetchYear) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                store.EndOwnerReadSession(prefetchYear);
            }
        }
    }

    private static Dictionary<int, TableDef> TablesOf(TemplateVersionSnapshot snapshot)
        => TablesBySnapshot.GetValue(
            snapshot,
            s =>
            {
                var index = new Dictionary<int, TableDef>();
                foreach (var sheet in s.Sheets.Where(sh => !sh.IsDeleted))
                {
                    foreach (var table in sheet.Tables)
                    {
                        index.TryAdd(table.Id, table);
                    }
                }

                return index;
            });

    /// <param name="Instance">Екземпляр перегляду.</param>
    /// <param name="ForeignColumns">Усі колонки з чужим власником (затінення).</param>
    /// <param name="ForeignInputs">З них введені — значення з введених комірок власника (кешуються сесією).</param>
    /// <param name="ForeignComputed">
    /// ✎ LAND-YEAR L1: з них обчислювані (лише YearWithMonthColumns) — значення з комірок власника будь-якого виду
    /// (<see cref="OwnerComputedCellsQuery"/>), НЕ кешуються: перерахунок пише їх у тому самому проході.
    /// </param>
    private sealed record Entry(
        MonthRoutingInstance Instance,
        Dictionary<int, ForeignColumn> ForeignColumns,
        Dictionary<int, ForeignColumn> ForeignInputs,
        Dictionary<int, ForeignColumn> ForeignComputed);
}

/// <summary>Введена комірка екземпляра-власника — рядок результату <see cref="MonthRoutedCellStore.OwnerCellsQuery"/>.</summary>
public sealed class MonthOwnerCellRow
{
    /// <summary>Період власника (ключ партиції).</summary>
    public int OwnerPeriodKey { get; init; }

    /// <summary>PR3: <c>TableRow.Id</c> of the owner row (the session cache is updated by the job's own writes by address).</summary>
    public long RowId { get; init; }

    /// <summary>Бізнес-ключ рядка — за ним значення переносяться на рядок екземпляра перегляду.</summary>
    public string RowKey { get; init; } = string.Empty;

    /// <summary>Колонка.</summary>
    public int ColumnDefId { get; init; }

    /// <summary>Таблиця.</summary>
    public int TableDefId { get; init; }

    /// <summary>Рядкове значення.</summary>
    public string? ValueString { get; init; }

    /// <summary>Числове значення.</summary>
    public decimal? ValueNumeric { get; init; }

    /// <summary>Значення-дата.</summary>
    public DateTime? ValueDate { get; init; }

    /// <summary>Логічне значення.</summary>
    public bool? ValueBool { get; init; }

    /// <summary>Запис реєстру.</summary>
    public long? ValueRegistryEntryId { get; init; }

    /// <summary>Одиниця вимірювання.</summary>
    public int? ValueUnitId { get; init; }

    /// <summary>Явна порожнеча.</summary>
    public bool IsEmpty { get; init; }

    /// <summary>
    /// ✎ LAND-YEAR L1: обчислена комірка власника (лише <see cref="MonthRoutedCellStore.OwnerComputedCellsQuery"/>;
    /// запит введених комірок читає тільки <c>IsCalculated = 0</c> і поле не заповнює).
    /// </summary>
    public bool IsCalculated { get; init; }
}
