using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Читає комірки з гарячої схеми або з архіву — **прозоро для викликача**.
/// </summary>
/// <remarks>
/// ⚠ Викликач не знає, де лежать дані, і не повинен знати: питання «чи
/// заархівований цей рік» не має жодного стосунку до питання «яке число в
/// комірці». Перекласти вибір на викликача означало б, що кожне місце читання
/// рано чи пізно забуде про архів — і покаже порожній звіт замість
/// торішнього.
/// <para>
/// ⛔ Вибір робиться **за станом проєкту**, а не за датою. «Рік старший за
/// два» — здогадка: проєкт може бути закритий і не заархівований, або
/// заархівований достроково. Стан <c>doc.Project.Status</c> і прогони
/// <c>itg.ArchiveRun</c> кажуть це напевно.
/// </para>
/// </remarks>
public sealed class ArchiveAwareCellReader(EcrDbContext db)
{
    /// <summary>Стеля вибірки одного зрізу.</summary>
    private const int MaxCells = 200_000;

    /// <summary>Чи період уже перенесений в архів.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<bool> IsArchivedAsync(int projectId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⚠ Останній ЗАВЕРШЕНИЙ прогін, що покрив цей період. Провалений
        // прогін не рахується: він міг зупинитися на попередній партиції, і
        // дані цього періоду ще в гарячій схемі.
        var archived = await db.ArchiveRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId
                        && r.Status == "Completed"
                        && r.FromPeriodKey <= periodKey.Value
                        && r.ToPeriodKey >= periodKey.Value)
            .OrderByDescending(r => r.StartedAt)
            .Select(r => r.Direction)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // Напрям ОСТАННЬОГО прогону і вирішує: рік могли заархівувати, потім
        // повернути для перерахунку, потім заархівувати знову.
        return archived == Domain.Entities.Integration.ArchiveRun.ToArchive;
    }

    /// <summary>
    /// Які з екземплярів, знайдених у ГАРЯЧІЙ схемі, за журналом прогонів зараз лежать в архіві
    /// (останній завершений прогін їхнього проєкту й періоду — <c>ToArchive</c>).
    /// </summary>
    /// <param name="tableInstanceIds">Екземпляри з гарячої вибірки.</param>
    /// <param name="periodKeys">Періоди цих екземплярів (для відсікання партицій).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ V8-02 (Z6-01). Гарячий рядок не доводить, що рік уже повернуто: КРОК 1
    /// <c>arc.usp_RestoreYear</c> комітить пакети окремо (екземпляри, рядки, потім комірки), і збій
    /// посередині лишає в <c>doc.*</c> частину року, журнал — <c>Failed</c>, а <c>arc.*</c> — цілим.
    /// Доти читачі переходили на архів лише за порожньою гарячою вибіркою й показували цю частину як
    /// повні дані. Той самий критерій, що <see cref="IsArchivedAsync"/>, — ОДНИМ запитом на весь пакет
    /// (кількість звернень не росте з кількістю таблиць).
    /// </remarks>
    public async Task<IReadOnlySet<long>> ArchivedOfHotInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (tableInstanceIds.Count == 0 || periodKeys.Count == 0)
        {
            return new HashSet<long>();
        }

        var ids = tableInstanceIds.Distinct().ToList();
        var periods = periodKeys.Distinct().ToList();

        var latest = await (
                from t in db.TableInstances.AsNoTracking()
                where periods.Contains(t.PeriodKeyValue) && ids.Contains(t.Id)
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                select new
                {
                    t.Id,
                    Direction = db.ArchiveRuns
                        .Where(r => r.ProjectId == d.ProjectId
                                    && r.Status == "Completed"
                                    && r.FromPeriodKey <= t.PeriodKeyValue
                                    && r.ToPeriodKey >= t.PeriodKeyValue)
                        .OrderByDescending(r => r.StartedAt)
                        .ThenByDescending(r => r.Id)
                        .Select(r => r.Direction)
                        .FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return latest
            .Where(x => x.Direction == Domain.Entities.Integration.ArchiveRun.ToArchive)
            .Select(x => x.Id)
            .ToHashSet();
    }

    /// <summary>Читає комірки періоду звідти, де вони зараз лежать.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyList<CellRecord>> ReadAsync(
        int projectId, long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        if (!await IsArchivedAsync(projectId, periodKey, ct).ConfigureAwait(false))
        {
            return await HotAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        }

        return await ArchivedAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
    }

    /// <summary>Комірки з гарячої схеми.</summary>
    private async Task<List<CellRecord>> HotAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var query =
            from cell in db.CellValues.AsNoTracking()
            join row in db.TableRows.AsNoTracking()
                on new { P = cell.PeriodKeyValue, I = cell.TableRowId }
                equals new { P = row.PeriodKeyValue, I = row.Id }
            where row.TableInstanceId == tableInstanceId && row.PeriodKeyValue == periodKey.Value && !row.IsDeleted
            orderby cell.TableRowId, cell.ColumnDefId
            select new ArchivedCell(
                cell.PeriodKeyValue, cell.TableRowId, cell.ColumnDefId, cell.TableDefId,
                cell.ValueString, cell.ValueNumeric, cell.ValueDate, cell.ValueBool,
                cell.ValueRegistryEntryId, cell.ValueUnitId, cell.IsCalculated, cell.IsEmpty);

        var rows = await query.Take(MaxCells).ToListAsync(ct).ConfigureAwait(false);
        return rows.ConvertAll(Map);
    }

    /// <summary>
    /// Комірки з архіву.
    /// </summary>
    /// <remarks>
    /// Читається сирим SQL: <c>arc.*</c> немає в моделі EF навмисно (різниця
    /// фізична — columnstore і окрема файлова група), і заводити дзеркальні
    /// сутності означало б мати два описи однієї структури, які розійдуться.
    /// <para>
    /// ⛔ <c>ValueRegistryEntryId</c> у <c>arc.CellValue</c> — <c>int</c>, а в
    /// <see cref="ArchivedCell"/> — <c>long?</c>; сирий SQL не розширює тип сам
    /// (<c>InvalidCastException</c> на першій довідниковій комірці), тому
    /// <c>CAST … AS bigint</c> (<c>ArchivedRegistryValueReadTests</c>).
    /// </para>
    /// </remarks>
    private async Task<List<CellRecord>> ArchivedAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<ArchivedCell>($"""
                SELECT TOP ({MaxCells})
                       c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId,
                       c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                       CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId,
                       c.ValueUnitId, c.IsCalculated, c.IsEmpty
                FROM arc.CellValue c
                JOIN arc.TableRow r
                  ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                WHERE r.TableInstanceId = {tableInstanceId}
                  AND r.PeriodKey = {periodKey.Value}
                  AND r.IsDeleted = 0
                ORDER BY c.TableRowId, c.ColumnDefId
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ConvertAll(Map);
    }

    /// <summary>
    /// Комірки зрізу з архіву за самим ідентифікатором екземпляра — без
    /// відомого наперед періоду.
    /// </summary>
    /// <remarks>
    /// ⚠ На відміну від <see cref="ReadAsync"/>, викликач тут (F-13,
    /// <c>NormalizedCellStore.ReadSliceAsync</c>) НЕ знає <c>PeriodKey</c>:
    /// гарячий шлях бере його з <c>doc.TableInstance</c> через join, а той
    /// рядок truncate'ний разом із партицією тим самим
    /// <c>arc.usp_ArchiveYear</c>, що й <c>doc.CellValue</c>. Тому період
    /// читається окремим дешевим запитом до <c>arc.TableInstance</c>, перш
    /// ніж іти в <c>arc.CellValue</c> — а сам запит комірок УЖЕ є
    /// (<see cref="ArchivedAsync"/>), і дублювати його тут не потрібно.
    /// </remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadArchivedSliceAsync(long tableInstanceId, CancellationToken ct)
    {
        var periodKeys = await db.Database
            .SqlQuery<int>($"""
                SELECT TOP (1) PeriodKey AS Value
                FROM arc.TableInstance
                WHERE Id = {tableInstanceId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (periodKeys.Count == 0)
        {
            return [];
        }

        return await ArchivedAsync(tableInstanceId, new PeriodKey(periodKeys[0]), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Те саме кількома екземплярами; екземпляр без жодного рядка в архіві в
    /// результат не потрапляє — той самий контракт, що й у
    /// <c>NormalizedCellStore.ReadSlicesAsync</c>.
    /// </summary>
    /// <remarks>
    /// ✎ P3: ОДИН запит на весь пакет. Доти — <see cref="ReadArchivedSliceAsync"/>
    /// у циклі: <c>SELECT TOP 1 PeriodKey FROM arc.TableInstance</c> і окремий
    /// запит комірок на КОЖЕН екземпляр, тобто 2N звернень
    /// (<c>ArchivedSlicesQueryCountTests</c>: 6 на 3 і 24 на 12 екземплярах).
    /// <para>
    /// ⚠ Результат той самий, що поштучний: період екземпляра — з
    /// <c>arc.TableInstance</c> (<c>MIN</c> — детермінований вибір там, де
    /// поштучний <c>TOP (1)</c> без порядку брав будь-який; <c>Id</c> береться з
    /// послідовності, тож рядок на екземпляр один); ті самі поля й порядок
    /// комірок; стеля <see cref="MaxCells"/> — на КОЖЕН екземпляр
    /// (<c>ROW_NUMBER</c>), як і в поштучного.
    /// </para>
    /// <para>
    /// ⚠ Перелік ідентифікаторів — одним JSON-параметром (<c>OPENJSON</c>), як у
    /// <c>MethodologyStore.GetCalculationFreshnessAsync</c>: ліміту в 2100
    /// параметрів немає, порціонувати нічого.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadArchivedSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        var result = new Dictionary<long, IReadOnlyList<CellRecord>>();
        if (tableInstanceIds.Count == 0)
        {
            return result;
        }

        var idsJson = System.Text.Json.JsonSerializer.Serialize(tableInstanceIds.Distinct());

        var rows = await db.Database
            .SqlQuery<ArchivedSliceCell>($"""
                WITH ti AS (
                    SELECT t.Id, MIN(t.PeriodKey) AS PeriodKey
                    FROM arc.TableInstance t
                    WHERE t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON({idsJson}) AS j)
                    GROUP BY t.Id
                ),
                cells AS (
                    SELECT ti.Id AS TableInstanceId,
                           c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId,
                           c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                           CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId,
                           c.ValueUnitId, c.IsCalculated, c.IsEmpty,
                           ROW_NUMBER() OVER (PARTITION BY ti.Id ORDER BY c.TableRowId, c.ColumnDefId) AS Rn
                    FROM ti
                    JOIN arc.TableRow r
                      ON r.TableInstanceId = ti.Id AND r.PeriodKey = ti.PeriodKey AND r.IsDeleted = 0
                    JOIN arc.CellValue c
                      ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                )
                SELECT TableInstanceId, PeriodKey, TableRowId, ColumnDefId, TableDefId,
                       ValueString, ValueNumeric, ValueDate, ValueBool,
                       ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty
                FROM cells
                WHERE Rn <= {MaxCells}
                ORDER BY TableInstanceId, TableRowId, ColumnDefId
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var byInstance = rows
            .GroupBy(r => r.TableInstanceId)
            .ToDictionary(g => g.Key, g => g.Select(r => Map(r.ToCell())).ToList());

        // Порядок ключів — порядок запиту, як у поштучного циклу.
        foreach (var tableInstanceId in tableInstanceIds)
        {
            if (byInstance.TryGetValue(tableInstanceId, out var cells) && cells.Count > 0)
            {
                result[tableInstanceId] = cells;
            }
        }

        return result;
    }

    /// <summary>Екземпляри таблиць документа з архіву за період.</summary>
    /// <remarks>
    /// ⚠ Сирий SQL, а не LINQ: <c>arc.*</c> немає в моделі EF навмисно (той
    /// самий коментар, що й на <see cref="ArchivedAsync"/>). Джойн на
    /// <c>doc.Document</c>/<c>doc.Project</c>, а не на <c>arc.*</c>-дзеркала
    /// цих таблиць — їх і не існує: документ і проєкт не архівуються, лише
    /// табличні дані (<c>12-archive-tables.sql</c>).
    /// </remarks>
    public async Task<IReadOnlyList<TableInstanceRef>> ReadArchivedTableInstancesAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
        => await db.Database
            .SqlQuery<TableInstanceRef>($"""
                SELECT t.Id AS TableInstanceId, t.DocumentId, t.TableDefId,
                       -- ✎ B74 P2: версія шкали ШАБЛОНУ документа напряму; NULL TemplateId — основний шаблон (як досі).
                       CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, t.PeriodKey)
                            ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, t.PeriodKey) END AS TemplateVersionId,
                       t.PeriodKey, t.SheetCopyId,
                       -- ✎ C-1: архівний період стану помилок формул не має (затверджений аркуш помилок не тримає).
                       CAST(0 AS bit) AS HasFormulaErrors,
                       d.ProjectId, d.CreatedByUserId AS DocumentOwnerUserId
                FROM arc.TableInstance t
                JOIN doc.Document d ON d.Id = t.DocumentId
                WHERE t.DocumentId = {documentId} AND t.PeriodKey = {periodKey.Value}
                ORDER BY t.SheetCopyId, t.Id
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>
    /// ✎ P6b (project-window §7a #5): екземпляри таблиць з архіву за ідентифікаторами — для
    /// <c>RowStore.ResolveTableInstancesAsync</c>, коли гаряча схема екземпляра не має (рік перенесено).
    /// </summary>
    /// <remarks>
    /// Той самий вигляд <see cref="TableInstanceRef"/>, що й <see cref="ReadArchivedTableInstancesAsync"/>; ідентифікатор,
    /// що трапився в кількох періодах архіву, — найменший період (як у <see cref="ReadArchivedSlicesAsync"/>).
    /// Лише читання <c>arc.TableInstance</c>.
    /// </remarks>
    public async Task<IReadOnlyList<TableInstanceRef>> ReadArchivedTableInstancesByIdAsync(
        IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        if (tableInstanceIds.Count == 0)
        {
            return [];
        }

        var idsJson = System.Text.Json.JsonSerializer.Serialize(tableInstanceIds.Distinct());
        return await db.Database
            .SqlQuery<TableInstanceRef>($"""
                WITH ti AS (
                    SELECT t.Id, MIN(t.PeriodKey) AS PeriodKey
                    FROM arc.TableInstance t
                    -- межа вибірки — перелік ідентифікаторів (`where` малими: так його бачить сторож правила 6)
                    where t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON({idsJson}) AS j)
                    GROUP BY t.Id
                )
                SELECT t.Id AS TableInstanceId, t.DocumentId, t.TableDefId,
                       CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, t.PeriodKey)
                            ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, t.PeriodKey) END AS TemplateVersionId,
                       t.PeriodKey, t.SheetCopyId,
                       CAST(0 AS bit) AS HasFormulaErrors,
                       d.ProjectId, d.CreatedByUserId AS DocumentOwnerUserId
                FROM ti
                JOIN arc.TableInstance t ON t.Id = ti.Id AND t.PeriodKey = ti.PeriodKey
                JOIN doc.Document d ON d.Id = t.DocumentId
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Чи має документ хоч один архівний екземпляр таблиці в цьому періоді.</summary>
    /// <remarks>
    /// ⚠ Дешевий <c>EXISTS</c> (<c>TOP (1)</c>), а не повний
    /// <see cref="ReadArchivedTableInstancesAsync"/>: викликач
    /// (<c>RowStore.EnsureTableInstancesAsync</c>) хоче лише «архівовано чи
    /// ні», а не самі рядки.
    /// </remarks>
    public async Task<bool> HasArchivedTableInstancesAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var found = await db.Database
            .SqlQuery<int>($"""
                SELECT TOP (1) 1 AS Value
                FROM arc.TableInstance
                WHERE DocumentId = {documentId} AND PeriodKey = {periodKey.Value}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return found.Count > 0;
    }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 6): чи може в архіві бути щось за цей період. У задачі перерахунку
    /// (<see cref="Application.Ports.CalculationJobCache.Current"/>) — ОДИН <c>EXISTS</c> по <c>arc.TableRow</c> на період за
    /// задачу, а не проба архіву на кожен порожній екземпляр таблиці; поза задачею — <c>true</c> без запиту (як було: кожна
    /// проба питає архів сама).
    /// </summary>
    /// <remarks>
    /// ⚠ Архівують закритий рік цілком (F-13), і перерахунок архівованого періоду не йде одночасно з архівацією, тож відповідь
    /// у межах однієї задачі стала.
    /// </remarks>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<bool> MayHaveArchivedAsync(PeriodKey periodKey, CancellationToken ct)
    {
        if (Application.Ports.CalculationJobCache.Current is not { } job)
        {
            return true;
        }

        return await job.GetOrAddAsync(
                "archive|period|" + periodKey.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                async () => (await db.Database
                        .SqlQuery<int>($"""
                            SELECT TOP (1) 1 AS Value
                            FROM arc.TableRow
                            WHERE PeriodKey = {periodKey.Value}
                            """)
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .Count > 0,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Ключі й ідентифікатори рядків з архіву одного екземпляра таблиці.</summary>
    /// <remarks>
    /// ⚠ Спільна точка для <see cref="ReadArchivedRowVersionsAsync"/> нижче:
    /// той самий перелік рядків із дефолтним значенням замість поля, якого немає
    /// в <c>arc.TableRow</c>. <see cref="ReadArchivedOrphanFlagsAsync"/> читає
    /// власну колонку і тому має свій запит (D4 аудиту).
    /// </remarks>
    public async Task<IReadOnlyList<(string RowKey, long Id)>> ReadArchivedRowIdsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<ArchivedRowIdentity>($"""
                SELECT r.RowKey, r.Id
                FROM arc.TableRow r
                WHERE r.TableInstanceId = {tableInstanceId} AND r.PeriodKey = {periodKey.Value}
                  AND r.IsDeleted = 0
                ORDER BY r.Id
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => (r.RowKey, r.Id))];
    }

    /// <summary>Версії рядків з архіву — завжди порожній рядок.</summary>
    /// <remarks>
    /// ⚠ <c>arc.TableRow</c> НЕ МАЄ колонки <c>RowVersion</c>
    /// (<c>12-archive-tables.sql</c>): архів копіює лише поля, потрібні для
    /// читання даних, а не для оптимістичного блокування запису. Заархівовані
    /// проєкти не редагуються (<c>EditRules.cs</c>,
    /// <c>EditDenyReason.ProjectArchived</c>), тож версії рядка немає кому
    /// звіряти. Порожній рядок — свідомий дефолт, а не забутий стовпець: він
    /// НЕ є валідним Base64 <c>rowversion</c> (той завжди 8 байт і
    /// непорожній), тож звірка <c>baseVersion</c> на архівному рядку
    /// провалиться явно, а не збіжиться випадково.
    /// </remarks>
    public async Task<IReadOnlyList<(string RowKey, string RowVersion)>> ReadArchivedRowVersionsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await ReadArchivedRowIdsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        return [.. rows.Select(r => (r.RowKey, string.Empty))];
    }

    /// <summary>Ознаки «осиротілості» рядків з архіву — ті, що були в момент архівації.</summary>
    /// <remarks>
    /// D4 аудиту: <c>arc.TableRow.IsOrphaned</c> — копія <c>doc.TableRow.IsOrphaned</c>
    /// (<c>usp_ArchiveYear</c>), і розархівація повертає її назад. Раніше колонки не
    /// було і тут стояв жорсткий <c>false</c> — архівний перегляд ховав позначку,
    /// яку гарячий показав би. Нічний <c>OrphanScanJob</c> архіву не торкається,
    /// тож значення «заморожене» на момент архівації.
    /// </remarks>
    public async Task<IReadOnlyList<(long Id, bool IsOrphaned)>> ReadArchivedOrphanFlagsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<ArchivedRowOrphanFlag>($"""
                SELECT r.Id, r.IsOrphaned
                FROM arc.TableRow r
                WHERE r.TableInstanceId = {tableInstanceId} AND r.PeriodKey = {periodKey.Value}
                  AND r.IsDeleted = 0
                ORDER BY r.Id
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => (r.Id, r.IsOrphaned))];
    }

    /// <summary>Приводить рядок будь-якої зі схем до контрактного вигляду.</summary>
    /// <remarks>
    /// ⚠ Одна функція на обидва джерела — саме це й робить читання прозорим.
    /// Дві копії розійшлися б на першому ж новому полі, і архівні числа
    /// почали б відрізнятися від гарячих без жодного повідомлення.
    /// </remarks>
    private static CellRecord Map(ArchivedCell cell)
        => new(
            new CellAddress(new PeriodKey(cell.PeriodKey), cell.TableRowId, cell.ColumnDefId),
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
            });

    /// <summary>Комірка в тому вигляді, в якому вона лежить в обох схемах.</summary>
    public sealed record ArchivedCell(
        int PeriodKey,
        long TableRowId,
        int ColumnDefId,
        int TableDefId,
        string? ValueString,
        decimal? ValueNumeric,
        DateTime? ValueDate,
        bool? ValueBool,
        long? ValueRegistryEntryId,
        int? ValueUnitId,
        bool IsCalculated,
        bool IsEmpty);

    /// <summary>Комірка архівного пакета разом з екземпляром, якому належить.</summary>
    private sealed record ArchivedSliceCell(
        long TableInstanceId,
        int PeriodKey,
        long TableRowId,
        int ColumnDefId,
        int TableDefId,
        string? ValueString,
        decimal? ValueNumeric,
        DateTime? ValueDate,
        bool? ValueBool,
        long? ValueRegistryEntryId,
        int? ValueUnitId,
        bool IsCalculated,
        bool IsEmpty)
    {
        // ⚠ Метод, а не властивість: ad-hoc-тип `SqlQuery` мапить властивості.
        public ArchivedCell ToCell() => new(
            PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
            ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty);
    }

    /// <summary>Ключ і ідентифікатор рядка — форма проєкції архівного <c>arc.TableRow</c>.</summary>
    private sealed record ArchivedRowIdentity(string RowKey, long Id);

    /// <summary>Ідентифікатор рядка й позначка осиротілості — проєкція <c>arc.TableRow</c>.</summary>
    private sealed record ArchivedRowOrphanFlag(long Id, bool IsOrphaned);
}
