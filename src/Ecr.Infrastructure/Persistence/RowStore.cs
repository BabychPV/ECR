using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Доступ до рядків таблиці документа.
/// </summary>
/// <remarks>
/// Окремий порт, а не узагальнений репозиторій: усе тут упирається в
/// партиційний ключ, і кожен метод має отримати <c>PeriodKey</c>, інакше запит
/// піде по всіх партиціях.
///
/// ⚠ Файла немає в дереві `05-skeleton.md` §1: порт уведений `Q-032`,
/// реалізація — `Q-050`.
/// </remarks>
public sealed class RowStore(
    EcrDbContext db, BulkCellLoader bulk, Domain.Abstractions.IClock clock, ArchiveAwareCellReader? archive = null,
    ISheetEditGate? structureGate = null,
    Microsoft.Extensions.Logging.ILogger<RowStore>? log = null,
    Application.Permits.Bindings.IPermitBindingService? permits = null,
    IBackgroundJobScheduler? jobs = null,
    IMonthColumnRouter? monthRouter = null)
    : IRowStore
{
    // ⚠ Q-17: `monthRouter` необов'язковий (RowStore будують напряму десятки тестів); `null` або вимкнений прапор
    // `Collection:MonthColumnRouting` = дзеркал рядків якоря немає, поведінка до Q-17.
    // ⚠ PM-10b: `jobs` - необов'язковий з тієї ж причини, що й `permits`; `null` - перерахунок після рядків з дозволу
    // не ставиться (поведінка до PM-10b).

    // ⚠ PM-10: `permits` - необов'язковий з тієї ж причини, що й `archive`/`structureGate`: RowStore будують напряму
    // десятки тестів. `null` - рядків з дозволу немає (поведінка до PM-10); у DI сервіс зареєстровано.
    // ⚠ F-13. `archive` — необов'язковий параметр, а не звичайна залежність:
    // десятки тестів у Ecr.Infrastructure.Tests/Ecr.Adapters.Tests
    // конструюють `RowStore` напряму трьома аргументами (db, bulk, clock), і
    // жоден із них не входить у список файлів цього фіксу — робити параметр
    // обов'язковим означало б правити їх усі заради архівного фолбеку, якого
    // ці тести не перевіряють. У DI (`DependencyInjection.cs`) реєстрація
    // звичайна, `archive` завжди резолвиться. `null` тут означає «викликач
    // свідомо не дає архівного читача» — фолбек тоді просто вимкнений
    // (поведінка та сама, що й до цього фіксу), а не падіння з NRE.
    //
    // ⚠ L6-02: `structureGate` — з тієї ж причини необов'язковий; `null` означає «замок структури
    // документа бере `new SheetEditGate(db)` з типовою політикою очікування» (у DI — зареєстрований
    // `ISheetEditGate` із налаштованим тайм-аутом).
    /// <inheritdoc />
    /// <remarks>
    /// <c>WR-05</c>/O3: пошук за <c>Id</c> іде через
    /// <see cref="TableInstancesByIdQuery"/> — див. там, чому це seek, а не
    /// скан усіх партицій, хоч період викликачеві невідомий.
    /// </remarks>
    public async Task<TableInstanceRef> ResolveTableInstanceAsync(long tableInstanceId, CancellationToken ct)
        => (await ResolveTableInstancesAsync([tableInstanceId], ct).ConfigureAwait(false))[tableInstanceId];

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ P8: єдина реалізація і для одного екземпляра
    /// (<see cref="ResolveTableInstanceAsync"/>), і для книги імпорту.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, TableInstanceRef>> ResolveTableInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        var ids = tableInstanceIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<long, TableInstanceRef>();
        }

        // Один запит через увесь ланцюг: екземпляр → документ → проєкт.
        // TemplateVersionId живе на проєкті, і без нього use-case не знає,
        // яку структуру брати з кешу метаданих.
        var found = (await FindTableInstancesAsync(
                db,
                ids,
                instances =>
                    from instance in instances
                    join document in db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
                    join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                    select new TableInstanceRef(
                        instance.Id, instance.DocumentId, instance.TableDefId,
                        // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
                        document.TemplateId == null
                            ? EcrDbContext.VersionOf(document.ProjectId, instance.PeriodKeyValue)
                            : EcrDbContext.TemplateVersionOf(document.ProjectId, document.TemplateId.Value, instance.PeriodKeyValue),
                        instance.PeriodKeyValue,
                        instance.SheetCopyId,

                        // ✎ C-1: прапорець «є стан помилок формул» — EXISTS у тій самій команді (нуль нових звернень).
                        db.FormulaErrors.Any(e => e.PeriodKey == instance.PeriodKeyValue && e.TableInstanceId == instance.Id),
                        document.ProjectId,
                        document.CreatedByUserId)
                    {
                        // The same for late columns: the page of the table asks for them only where an approval has some. The whole year:
                        // a page that serves it goes by the approvals of all its months. Any copy of the sheet: LateColumnReader decides.
                        HasLateColumns = (
                                from approval in db.ApprovalStates
                                join table in db.TableDefs on approval.SheetDefId equals table.SheetDefId
                                where table.Id == instance.TableDefId
                                      && approval.DocumentId == instance.DocumentId
                                      && approval.PeriodKey >= instance.PeriodKeyValue / 100 * 100
                                      && approval.PeriodKey < (instance.PeriodKeyValue / 100 * 100) + 100
                                      && db.ApprovedLateColumns.Any(late => late.ApprovalStateId == approval.Id)
                                select approval.Id)
                            .Any(),
                        HasApprovedSheet = db.ApprovalStates.Any(
                            a => a.DocumentId == instance.DocumentId && a.PeriodKey == instance.PeriodKeyValue && a.SheetCopyId == null
                                 && a.Status == Domain.Enums.DocumentStatus.Approved),
                    },
                r => r.TableInstanceId,
                ct).ConfigureAwait(false))
            .ToDictionary(r => r.TableInstanceId);

        // ✎ P6b (§7a #5): рік перенесено — екземпляр лише в arc.TableInstance. Запит — тільки на відсутні в гарячій
        // схемі (гарячий шлях без змін). Читання далі бере рядки й комірки з архіву (F-13); запис відмовляє
        // ProjectArchived (EditRules), бо перенесений рік належить архівованому проєкту.
        if (archive is not null && found.Count < ids.Count)
        {
            var missingIds = ids.Where(id => !found.ContainsKey(id)).ToList();
            foreach (var archived in await archive.ReadArchivedTableInstancesByIdAsync(missingIds, ct).ConfigureAwait(false))
            {
                found[archived.TableInstanceId] = archived;
            }
        }

        // ⛔ Відсутній — відмова, а не пропуск: словник без запису викликач
        // міг би прочитати як «такого екземпляра не просили».
        //
        // ⚠ Ідентифікатор їде в `Details` РЯДКОМ: `ResolveGenericMessageAsync`
        // підставляє лише поля типу `string`, тож `long` лишився б у тексті
        // незаміненим плейсхолдером (`Q-341`).
        foreach (var missing in ids.Where(id => !found.ContainsKey(id)))
        {
            throw new NotFoundException(
                "ECR-DOC-0404",
                $"Екземпляра таблиці {missing} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.tableInstance",
                    ["tableInstanceId"] = missing.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        return found;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>RowVersion</c> віддається рядком у Base64: саме в такому вигляді він
    /// їде клієнтові в <c>baseVersion</c> і повертається назад. Порівнювати
    /// байти на рівні застосунку не потрібно — потрібне точне зіставлення
    /// «те саме чи ні».
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, string>> GetRowVersionsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await RowsQuery(db, tableInstanceId, periodKey)
            .Select(r => new { r.RowKeyValue, r.RowVersion })
            .ToListAsync(ct).ConfigureAwait(false);

        if (rows.Count > 0 || archive is null || !await archive.MayHaveArchivedAsync(periodKey, ct).ConfigureAwait(false))
        {
            return rows.ToDictionary(
                r => r.RowKeyValue, r => Convert.ToBase64String(r.RowVersion), StringComparer.Ordinal);
        }

        // Гарячий запит порожній — період міг бути заархівований
        // (`arc.usp_ArchiveYear` truncate'ить партицію `doc.TableRow`
        // цілком, F-13). `archive is null` — виклик поза DI (тести); там
        // фолбек не потрібен (перевірено вище).
        var archived = await archive.ReadArchivedRowVersionsAsync(tableInstanceId, periodKey, ct)
            .ConfigureAwait(false);
        return archived.ToDictionary(r => r.RowKey, r => r.RowVersion, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, long>> GetRowIdsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await RowsQuery(db, tableInstanceId, periodKey)
            .Select(r => new { r.RowKeyValue, r.Id })
            .ToListAsync(ct).ConfigureAwait(false);

        if (rows.Count > 0 || archive is null || !await archive.MayHaveArchivedAsync(periodKey, ct).ConfigureAwait(false))
        {
            return rows.ToDictionary(r => r.RowKeyValue, r => r.Id, StringComparer.Ordinal);
        }

        // Гарячий запит порожній — той самий слід архівації, що й вище.
        var archived = await archive.ReadArchivedRowIdsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        return archived.ToDictionary(r => r.RowKey, r => r.Id, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ P8: поштучний метод — це <see cref="GetRowsBatchAsync"/> з одним
    /// екземпляром. Предикат — <see cref="RowsBatchQuery"/> (<c>PeriodKey</c> +
    /// <c>TableInstanceId IN (…)</c>), і сторож <c>WR-05</c>
    /// (<c>PartitionKeyQueryTests</c>) бере його як будь-яку публічну фабрику.
    ///
    /// The archive (F-13) is asked only when no live row was found: one more command.
    /// </remarks>
    public async Task<IReadOnlyList<RowState>> GetRowsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => (await GetRowsBatchAsync([tableInstanceId], periodKey, ct).ConfigureAwait(false))
            .TryGetValue(tableInstanceId, out var rows)
            ? rows
            : [];

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Архівний фолбек — на порожньому гарячому результаті для ВСІХ
    /// екземплярів, як у <see cref="GetRowIdsBatchAsync"/>: архівується
    /// партиція періоду цілком, тож «частина таблиць у гарячій, частина в
    /// архіві» для одного періоду не буває.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<RowState>>> GetRowsBatchAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        if (tableInstanceIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<RowState>>();
        }

        var rows = await RowsBatchQuery(db, tableInstanceIds, periodKey)
            .Select(r => new { r.TableInstanceId, r.RowKeyValue, r.Id, r.RowVersion, r.IsOrphaned })
            .ToListAsync(ct).ConfigureAwait(false);

        if (rows.Count > 0 || archive is null || !await archive.MayHaveArchivedAsync(periodKey, ct).ConfigureAwait(false))
        {
            return rows
                .GroupBy(r => r.TableInstanceId)
                .ToDictionary(
                    g => g.Key,
                    IReadOnlyList<RowState> (g) => [.. g.Select(r => new RowState(
                        r.RowKeyValue, r.Id, Convert.ToBase64String(r.RowVersion), r.IsOrphaned))]);
        }

        // The archive keeps no version of a row: an empty text, which matches nothing that is sent for an edit.
        var archived = await archive.ReadArchivedRowsAsync(tableInstanceIds, periodKey, ct).ConfigureAwait(false);
        return tableInstanceIds
            .Distinct()
            .Where(archived.Contains)
            .ToDictionary(
                id => id,
                IReadOnlyList<RowState> (id) =>
                    [.. archived[id].Select(r => new RowState(r.RowKey, r.Id, string.Empty, r.IsOrphaned))]);
    }

    /// <summary>The archived rows of one month by table and key; the tables in the order they were asked for, one without rows is left out.</summary>
    private static Dictionary<long, IReadOnlyDictionary<string, T>> ArchivedByKey<T>(
        ILookup<(int PeriodKey, long TableInstanceId), ArchivedRowKey> archived, int period, IEnumerable<long> tableInstanceIds, Func<ArchivedRowKey, T> value)
        => tableInstanceIds
            .Distinct()
            .Where(id => archived.Contains((period, id)))
            .ToDictionary(
                id => id,
                IReadOnlyDictionary<string, T> (id) => archived[(period, id)].ToDictionary(r => r.RowKey, value, StringComparer.Ordinal));

    /// <summary>Of months without live rows, those the archive may hold (<see cref="ArchiveAwareCellReader.MayHaveArchivedAsync"/>).</summary>
    private static async Task<List<int>> MonthsOfArchiveAsync(ArchiveAwareCellReader archive, IEnumerable<int> periods, CancellationToken ct)
    {
        var result = new List<int>();
        foreach (var period in periods)
        {
            if (await archive.MayHaveArchivedAsync(new PeriodKey(period), ct).ConfigureAwait(false))
            {
                result.Add(period);
            }
        }

        return result;
    }

    /// <summary>Живі рядки одного екземпляра таблиці в його періоді.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <returns>Незавершений запит; проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⚠ Три методи порту питають ОДНЕ й те саме, різняться лише проєкцією
    /// (<c>RowVersion</c>, <c>Id</c>, <c>IsOrphaned</c>). Три копії предиката
    /// розійшлися б до першої правки одного з них — і розійшлися б тихо: на
    /// малій таблиці різниці не видно, а на партиціонованій ціна помилки —
    /// повний скан (див. <see cref="TouchRowsAsync"/>).
    ///
    /// ⚠ <b>public static</b>: сторож <c>WR-05</c>
    /// (<c>Ecr.Architecture.Tests/PartitionKeyQueryTests</c>) перевіряє
    /// <c>ToQueryString()</c> саме цього запиту, а не його копії в тесті.
    /// </remarks>
    public static IQueryable<TableRow> RowsQuery(EcrDbContext db, long tableInstanceId, PeriodKey periodKey)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value
                        && r.TableInstanceId == tableInstanceId
                        && !r.IsDeleted);
    }

    /// <summary>Живі рядки кількох екземплярів таблиць одного періоду.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceIds">Екземпляри таблиць.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <returns>Незавершений запит; проєкцію добирає викликач.</returns>
    public static IQueryable<TableRow> RowsBatchQuery(
        EcrDbContext db, IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        return db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value
                        && tableInstanceIds.Contains(r.TableInstanceId)
                        && !r.IsDeleted);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> GetRowIdsBatchAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        if (tableInstanceIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyDictionary<string, long>>();
        }

        var rows = await RowsBatchQuery(db, tableInstanceIds, periodKey)
            .Select(r => new { r.TableInstanceId, r.RowKeyValue, r.Id })
            .ToListAsync(ct).ConfigureAwait(false);

        if (rows.Count > 0 || archive is null || !await archive.MayHaveArchivedAsync(periodKey, ct).ConfigureAwait(false))
        {
            return rows
                .GroupBy(r => r.TableInstanceId)
                .ToDictionary(
                    g => g.Key,
                    IReadOnlyDictionary<string, long> (g) =>
                        g.ToDictionary(r => r.RowKeyValue, r => r.Id, StringComparer.Ordinal));
        }

        // No live row of any of the tables: the month may be archived (F-13).
        var archived = await archive.ReadArchivedRowKeysAsync(tableInstanceIds.Select(id => (periodKey.Value, id)), ct).ConfigureAwait(false);
        return ArchivedByKey(archived, periodKey.Value, tableInstanceIds, r => r.Id);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> GetRowVersionsBatchAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        if (tableInstanceIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyDictionary<string, string>>();
        }

        var rows = await RowsBatchQuery(db, tableInstanceIds, periodKey)
            .Select(r => new { r.TableInstanceId, r.RowKeyValue, r.RowVersion })
            .ToListAsync(ct).ConfigureAwait(false);

        if (rows.Count > 0 || archive is null || !await archive.MayHaveArchivedAsync(periodKey, ct).ConfigureAwait(false))
        {
            return rows
                .GroupBy(r => r.TableInstanceId)
                .ToDictionary(
                    g => g.Key,
                    IReadOnlyDictionary<string, string> (g) =>
                        g.ToDictionary(
                            r => r.RowKeyValue, r => Convert.ToBase64String(r.RowVersion), StringComparer.Ordinal));
        }

        // As in GetRowIdsBatchAsync; the archive keeps no version of a row.
        var archived = await archive.ReadArchivedRowKeysAsync(tableInstanceIds.Select(id => (periodKey.Value, id)), ct).ConfigureAwait(false);
        return ArchivedByKey(archived, periodKey.Value, tableInstanceIds, _ => string.Empty);
    }

    /// <inheritdoc />
    public async Task<int> GetMaxOrdinalAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⚠ ВСІ рядки, включно з видаленими (див. порт): навмисно без `!IsDeleted`.
        var max = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value && r.TableInstanceId == tableInstanceId)
            .MaxAsync(r => (int?)r.Ordinal, ct)
            .ConfigureAwait(false);

        return max ?? 0;
    }

    /// <inheritdoc />
    public Task<LiveRowRef?> FindLiveRowAsync(
        long tableInstanceId, PeriodKey periodKey, string rowKey, CancellationToken ct)
        => RowsQuery(db, tableInstanceId, periodKey)
            .Where(r => r.RowKeyValue == rowKey)
            .Select(r => new LiveRowRef(
                r.Id, r.Ordinal, r.RowDefId,
                // Рядок, який веде синхронізація подій джерела: ручне видалення зламало б її (ключ зайнятий).
                db.SourceEventLinks.Any(l => l.TableInstanceId == r.TableInstanceId
                                             && l.PeriodKey == r.PeriodKeyValue
                                             && l.RowKey == r.RowKeyValue)))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Деградація (D-264, як `AuditReader.WithArchiveFallbackAsync`): службовий акаунт може не мати `SELECT` на
    /// `arc.AuditCellChange` (DBA дає лише `EXECUTE` на `arc.usp_*`) — відмова 229/230 повторює запит ЛИШЕ по
    /// гарячому `aud.CellChange` + попередження в журналі, а не 500 на кожне видалення рядка.
    /// ⚠ Напрям не змінено: при деградації машинне походження міряється лише за гарячим журналом, тож рядок, чия
    /// остання машинна зміна — в архіві, а права на архів немає, видалити МОЖНА (fail-open саме для архіву). Це
    /// прийнятно: перенесена в архів зміна старша за вікно гарячого журналу, а блок — захист від «відродження»
    /// свіжих машинних даних.
    /// </remarks>
    public Task<bool> HasMachineOriginAsync(long documentId, PeriodKey periodKey, long rowId, CancellationToken ct)
        => AuditReader.WithArchiveFallbackAsync(
            withArchive => QueryMachineOriginAsync(documentId, periodKey, rowId, withArchive, ct), log);

    private async Task<bool> QueryMachineOriginAsync(
        long documentId, PeriodKey periodKey, long rowId, bool withArchive, CancellationToken ct)
    {
        // ⚠ Журнал не є сутністю EF; `IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)`.
        // Береться ОСТАННЯ зміна кожної комірки, окрім перерахунку (він міняє похідне, а не вхід).
        // Машинні походження: збір (Integration) і дозвіл (Permit, PM-10).
        var query = withArchive
            ? db.Database
                .SqlQuery<int>($"""
                    SELECT TOP (1) 1 AS Value
                    FROM (
                        SELECT u.Origin,
                               ROW_NUMBER() OVER (PARTITION BY u.ColumnDefId ORDER BY u.ChangedAt DESC, u.Id DESC) AS Rn
                        FROM (
                            SELECT c.Id, c.ChangedAt, c.ColumnDefId, c.Origin
                            FROM aud.CellChange c
                            WHERE c.DocumentId = {documentId} AND c.TableRowId = {rowId} AND c.PeriodKey = {periodKey.Value}
                            UNION ALL
                            SELECT a.Id, a.ChangedAt, a.ColumnDefId, a.Origin
                            FROM arc.AuditCellChange a
                            WHERE a.DocumentId = {documentId} AND a.TableRowId = {rowId} AND a.PeriodKey = {periodKey.Value}
                        ) u
                        WHERE u.Origin NOT IN ({CellChangeOrigins.Recalculation}, {CellChangeOrigins.CalcError}, {CellChangeOrigins.CalcErrorResolved})
                    ) x
                    WHERE x.Rn = 1 AND x.Origin IN ({CellChangeOrigins.Integration}, {CellChangeOrigins.Permit})
                    """)
            : db.Database
                .SqlQuery<int>($"""
                    SELECT TOP (1) 1 AS Value
                    FROM (
                        SELECT c.Origin,
                               ROW_NUMBER() OVER (PARTITION BY c.ColumnDefId ORDER BY c.ChangedAt DESC, c.Id DESC) AS Rn
                        FROM aud.CellChange c
                        WHERE c.DocumentId = {documentId} AND c.TableRowId = {rowId} AND c.PeriodKey = {periodKey.Value}
                          AND c.Origin NOT IN ({CellChangeOrigins.Recalculation}, {CellChangeOrigins.CalcError}, {CellChangeOrigins.CalcErrorResolved})
                    ) x
                    WHERE x.Rn = 1 AND x.Origin IN ({CellChangeOrigins.Integration}, {CellChangeOrigins.Permit})
                    """);

        var found = await query.ToListAsync(ct).ConfigureAwait(false);

        return found.Count > 0;
    }
    /// <inheritdoc />
    public async Task<bool> SoftDeleteRowAsync(long rowId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⚠ З ключем партиції (`PeriodKey`) і лише ЖИВИЙ: повторне видалення — `false`, не помилка бази.
        var row = await db.TableRows
            .FirstOrDefaultAsync(r => r.PeriodKeyValue == periodKey.Value && r.Id == rowId && !r.IsDeleted, ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return false;
        }

        row.SoftDelete(clock.UtcNow);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>Id</c> береться з <c>SEQUENCE</c> ДО вставки (B02 §2.3): так рядок і
    /// його комірки можна завантажити одним проходом, без другого кроку з
    /// <c>OUTPUT</c>, який на таблиці з тригером недоступний.
    /// </remarks>
    /// <exception cref="BusinessRuleException">
    /// Ключ рядка вже існує (<c>ECR-ROW-0409</c>) — той самий код, що й у
    /// перевірці «до запису», перетворений із конфлікту БАЗИ (див. коментар
    /// <see cref="IsRowKeyConflict"/>).
    /// </exception>
    public async Task<long> CreateRowAsync(
        long tableInstanceId, PeriodKey periodKey, RowKey rowKey, int ordinal, CancellationToken ct)
    {
        var id = await bulk.ReserveIdsAsync("doc.TableRowSeq", 1, ct).ConfigureAwait(false);
        // ⚠ Час — через IClock, а не DateTime.UtcNow: інакше поведінку на
        // межі періоду неможливо відтворити в тесті (правило 1 із
        // ForbiddenApiTests, ФВ-1.10a).
        var row = new TableRow(periodKey, id, tableInstanceId, rowKey, ordinal, clock.UtcNow);

        db.TableRows.Add(row);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsRowKeyConflict(ex))
        {
            throw DuplicateRowKeyException([rowKey.Value]);
        }

        return id;
    }

    /// <inheritdoc />
    /// <exception cref="BusinessRuleException">
    /// Хоч би один ключ уже існує (<c>ECR-ROW-0409</c>) — див.
    /// <see cref="CreateRowAsync"/>.
    /// </exception>
    public async Task<IReadOnlyList<long>> CreateRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyList<RowKey> rowKeys, int ordinal, CancellationToken ct)
        => (await CreateRowsBatchAsync(
            [new RowCreationBatch(tableInstanceId, periodKey, rowKeys, ordinal)], ct).ConfigureAwait(false))[0];

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ P8: єдина реалізація і для одного екземпляра (<see cref="CreateRowsAsync"/>),
    /// і для книги імпорту — ОДИН діапазон <c>SEQUENCE</c> на всі набори в
    /// порядку входу, ОДИН <c>SaveChangesAsync</c>.
    /// </remarks>
    /// <exception cref="BusinessRuleException">
    /// Ключ уже існує (<c>ECR-ROW-0409</c>) — див. <see cref="DuplicateRowKeyException"/>
    /// і <see cref="BlameDuplicateAsync"/>.
    /// </exception>
    public async Task<IReadOnlyList<IReadOnlyList<long>>> CreateRowsBatchAsync(
        IReadOnlyList<RowCreationBatch> batches, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batches);

        var total = batches.Sum(b => b.RowKeys.Count);
        if (total == 0)
        {
            return [.. batches.Select(IReadOnlyList<long> (_) => [])];
        }

        var nextId = await bulk.ReserveIdsAsync("doc.TableRowSeq", total, ct).ConfigureAwait(false);
        var utcNow = clock.UtcNow;
        var result = new List<IReadOnlyList<long>>(batches.Count);

        foreach (var batch in batches)
        {
            var ids = new List<long>(batch.RowKeys.Count);
            foreach (var rowKey in batch.RowKeys)
            {
                ids.Add(nextId);
                db.TableRows.Add(new TableRow(
                    batch.PeriodKey, nextId++, batch.TableInstanceId, rowKey, batch.Ordinal, utcNow));
            }

            result.Add(ids);
        }

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsRowKeyConflict(ex))
        {
            var nonEmpty = batches.Where(b => b.RowKeys.Count > 0).ToList();
            if (nonEmpty.Count == 1)
            {
                // Один набір — рівно та відмова, що була в поштучного
                // (без додаткового запиту й без поля екземпляра).
                throw DuplicateRowKeyException([.. nonEmpty[0].RowKeys.Select(k => k.Value)]);
            }

            throw await BlameDuplicateAsync(nonEmpty, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Та сама відмова <c>ECR-ROW-0409</c>, що дав би поштучний виклик на
    /// ПЕРШОМУ (у порядку входу) наборі, де ключ зайнятий, плюс поле
    /// <c>tableInstanceId</c> (як у <c>ExcelImporter.Blame</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ P8 (DAT-05): відмова без адреси на книзі з ~91 таблиці змушувала б
    /// шукати винну таблицю перебором. Конфлікт бази називає лише «якийсь ключ
    /// зайнятий», тож винного знаходить один запит уже на шляху збою: EF
    /// відкотив свою вставку (власна транзакція або точка збереження у
    /// ширшій), і з'єднання придатне. Зайнятим вважається і ключ, який
    /// повторюється у САМОМУ пакеті (поштучний виклик другого набору впав би
    /// на ключі першого). Винного не знайдено (гонитву вже прибрали) — відмова
    /// з усіма ключами, без екземпляра.
    /// </remarks>
    private async Task<BusinessRuleException> BlameDuplicateAsync(
        IReadOnlyList<RowCreationBatch> batches, CancellationToken ct)
    {
        var instanceIds = batches.Select(b => b.TableInstanceId).Distinct().ToList();
        var periods = batches.Select(b => b.PeriodKey.Value).Distinct().ToList();
        var keys = batches.SelectMany(b => b.RowKeys).Select(k => k.Value).Distinct().ToList();

        // ⚠ Без фільтра IsDeleted: UQ_TableRow_Key його теж не має.
        var existing = await db.TableRows.AsNoTracking()
            .Where(r => periods.Contains(r.PeriodKeyValue)
                        && instanceIds.Contains(r.TableInstanceId)
                        && keys.Contains(r.RowKeyValue))
            .Select(r => new { r.PeriodKeyValue, r.TableInstanceId, r.RowKeyValue })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var taken = existing.Select(r => (r.PeriodKeyValue, r.TableInstanceId, r.RowKeyValue)).ToHashSet();

        foreach (var batch in batches)
        {
            var batchKeys =batch.RowKeys.Select(k => k.Value).ToArray();
            var collides = false;
            foreach (var key in batchKeys)
            {
                collides |= !taken.Add((batch.PeriodKey.Value, batch.TableInstanceId, key));
            }

            if (collides)
            {
                var single = DuplicateRowKeyException(batchKeys);
                var details = new Dictionary<string, object?>(single.Details!, StringComparer.Ordinal)
                {
                    ["tableInstanceId"] = batch.TableInstanceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                return new BusinessRuleException(single.ErrorCode, single.Message, details);
            }
        }

        return DuplicateRowKeyException([.. keys]);
    }

    /// <summary>
    /// Q-245. Конфлікт <c>UQ_TableRow_Key</c> — той самий клас дефекту, що
    /// вже виправлений як Q-241 (TOCTOU без атомарності): і
    /// <c>CreateRowHandler</c>, і <c>PatchCellsHandler.EnforceRowCreationRules</c>
    /// перевіряють дублікат ключа проти знімка, прочитаного на ПОЧАТКУ
    /// обробки запиту, а не проти стану бази в момент запису. Індекс
    /// <c>UQ_TableRow_Key</c> реально не пускає дублікат у дані — але без
    /// цього перехоплення другий із двох одночасних запитів на ТОЙ САМИЙ
    /// ключ падав необробленим <c>DbUpdateException</c> аж до
    /// <c>ExceptionHandlingMiddleware</c>, де немає гілки ні на
    /// <c>DbUpdateException</c>, ні на <c>SqlException</c> — і отримував
    /// голий <c>500</c> замість того самого чистого <c>409 ECR-ROW-0409</c>,
    /// який та сама перевірка вже дає в нераситовому випадку.
    /// </summary>
    /// <remarks>
    /// ⛔ Перевірка «це дублікат ключа?» винесена в <see cref="SqlConflict"/>
    /// (integration-pending фікс необроблених `500` на дублікаті ролі/проєкту/
    /// запису довідника, той самий клас дефекту за межами `doc.TableRow`):
    /// три нові виклики (<c>UserStore.AddRoleAsync</c>,
    /// <c>UnitOfWork.SaveChangesAsync</c>) читають РІВНО ту саму умову, і три
    /// копії магічних чисел 2601/2627 розійшлися б до першої правки одного з
    /// примірників.
    /// </remarks>
    private static bool IsRowKeyConflict(DbUpdateException ex)
        => SqlConflict.IsUniqueConstraintViolation(ex);

    private static BusinessRuleException DuplicateRowKeyException(string[] rowKeys)
        => new(
            "ECR-ROW-0409",
            rowKeys.Length == 1
                ? $"Рядок із ключем {rowKeys[0]} у цій таблиці вже існує."
                // ⚠ «Принаймні один», не «усі»: конфлікт бази називає лише те,
                // що ЯКИЙСЬ ключ із батчу зайнятий — SaveChanges падає одним
                // винятком на весь батч, і без додаткового запиту неможливо
                // сказати, котрий саме (а зайвий запит під час обробки збою
                // конкурентного запису — саме те зайве ускладнення, якого
                // це виправлення уникає).
                : $"Принаймні один ключ уже існує серед: {string.Join(", ", rowKeys)}.",
            // ⚠ Той самий факт, що вже несуть CreateRowHandler/PatchCellsHandler
            // (перевірка ДО запису): тут — програна гонитва проти бази, той
            // самий код і ті самі ключі каталогу.
            rowKeys.Length == 1
                ? new Dictionary<string, object?>
                {
                    ["rowKeys"] = rowKeys,
                    ["messageKey"] = "err.ECR-ROW-0409.rowKeyExists",
                    ["rowKey"] = rowKeys[0],
                }
                : new Dictionary<string, object?>
                {
                    ["rowKeys"] = rowKeys,
                    ["messageKey"] = "err.ECR-ROW-0409.rowKeysExist",
                });

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Без цього «дотику» <c>RowVersion</c> не піднімається, і оптимістичне
    /// блокування тихо не працює: двоє правлять ті самі комірки, обидва бачать
    /// незмінену версію рядка, і другий перезаписує першого (B04 §2.4).
    ///
    /// ⛔ Фільтр тут — тільки <c>Id</c>, і це НЕ недогляд, хоча саме такий
    /// фільтр був половиною тихого lost update. Предикат на <c>RowVersion</c>
    /// належить не сюди: «підняти <c>ModifiedAt</c>» — наслідок уже ухваленого
    /// рішення, а не саме рішення. Звірка версії робиться атомарно раніше й у
    /// ТІЙ САМІЙ транзакції — <c>NormalizedCellStore.ClaimRowsAsync</c>
    /// (<c>UPDATE … WHERE RowVersion = …</c>), який заразом бере на ці рядки
    /// ексклюзивне блокування до кінця батчу. Тобто коли керування доходить
    /// сюди, рядки вже наші, і другий предикат на версію не просто зайвий — він
    /// не збігся б НІКОЛИ, бо захоплення саме цю версію вже й змінило.
    ///
    /// ⚠ Додати сюди звірку «про всяк випадок» = зламати запис: див. рядок вище.
    ///
    /// ⛔ А ось <c>PeriodKey</c> у фільтрі — обов'язковий, і його відсутність
    /// БУЛА недоглядом. Кластерний ключ <c>doc.TableRow</c> — <c>(PeriodKey,
    /// Id)</c>, таблиця лежить на <c>ps_ByPeriodKey</c>, і жодного індексу з
    /// <c>Id</c> попереду немає й бути не може: <c>07-partition-tables.sql</c>
    /// вирівнює КОЖЕН індекс цих таблиць по схемі партиціонування й падає
    /// (<c>THROW 50031</c>), якщо хоч один лишився поза нею. Тобто «додати
    /// індекс під <c>Id</c>» тут не варіант у принципі — невирівняний індекс
    /// заборонений розгортанням, бо ламає <c>SWITCH PARTITION</c> архівації
    /// (<c>D-23</c>), а вирівняний однаково не дав би засічки без ключа
    /// партиції.
    ///
    /// Заміряно на 4.8 млн рядків / 24 партиції: без <c>PeriodKey</c> —
    /// <c>Index Scan</c>, scan count 25, 34 308 логічних читань; із ним —
    /// <c>Clustered Index Seek</c> з <c>RangePartitionNew</c>, 60 читань.
    /// І це всередині транзакції запису, під блокуваннями, на найгарячішому
    /// шляху системи.
    /// </remarks>
    public async Task TouchRowsAsync(
        IReadOnlyList<long> rowIds, PeriodKey periodKey, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        if (rowIds.Count == 0)
        {
            return;
        }

        await TouchRowsQuery(db, rowIds, periodKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ModifiedAt, utcNow), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Рядки, яких торкається «дотик», — за ідентифікаторами в межах періоду.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="rowIds">Ідентифікатори рядків.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <returns>Незавершений запит; оновлення добирає викликач.</returns>
    /// <remarks>
    /// ⚠ Запит винесений, щоб сторож <c>WR-05</c> бачив саме його: це той
    /// самий предикат, чия відсутність коштувала 34 308 логічних читань проти
    /// 60 (див. <see cref="TouchRowsAsync"/>), і єдина причина, чому він зараз
    /// правильний, — що колись за це заплатили. Без сторожа ніщо не заважає
    /// заплатити вдруге.
    /// </remarks>
    public static IQueryable<TableRow> TouchRowsQuery(
        EcrDbContext db, IReadOnlyList<long> rowIds, PeriodKey periodKey)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(rowIds);

        return db.TableRows
            .Where(r => r.PeriodKeyValue == periodKey.Value && rowIds.Contains(r.Id));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Прапорець читається, а не обчислюється: обчислення «чи чинний ще запис
    /// реєстру» на кожен зріз убило б бюджет 400 мс. Його ставить нічна
    /// перевірка інваріантів (ФВ-7.7, D-98).
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, bool>> GetOrphanFlagsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await RowsQuery(db, tableInstanceId, periodKey)
            .Select(r => new { r.Id, r.IsOrphaned })
            .ToListAsync(ct).ConfigureAwait(false);

        if (rows.Count > 0 || archive is null || !await archive.MayHaveArchivedAsync(periodKey, ct).ConfigureAwait(false))
        {
            return rows.ToDictionary(r => r.Id, r => r.IsOrphaned);
        }

        // Гарячий запит порожній — той самий слід архівації (F-13). Значення
        // завжди `false`: `OrphanScanJob` архіву не торкається.
        var archived = await archive.ReadArchivedOrphanFlagsAsync(tableInstanceId, periodKey, ct)
            .ConfigureAwait(false);
        return archived.ToDictionary(r => r.Id, r => r.IsOrphaned);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Asked from the hot rows first: an answer as long as the table is not needed for a few rows. A table without hot rows may be
    /// archived, and the archive keeps the flag (audit D4): then the flags are read as the slice reads them.
    /// </remarks>
    public async Task<IReadOnlyList<long>> GetOrphanedRowIdsOfTableAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var hot = RowsQuery(db, tableInstanceId, periodKey);
        var lost = await hot.Where(r => r.IsOrphaned).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
        return lost.Count > 0 || archive is null || await hot.AnyAsync(ct).ConfigureAwait(false)
            ? lost
            : [.. (await GetOrphanFlagsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false)).Where(r => r.Value).Select(r => r.Key)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ F-13. Якщо гарячий запит повернув порожній список — фолбек на
    /// <c>arc.TableInstance</c>: період міг бути заархівований
    /// (`arc.usp_ArchiveYear` truncate'ить `doc.TableInstance` разом із
    /// рештою партиції), а не просто «документ ще не відкривали».
    /// </remarks>
    public async Task<IReadOnlyList<TableInstanceRef>> GetTableInstancesAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // RS: копії аркушів теж тут (з SheetCopyId), але ПІСЛЯ оригіналів (NULL першим): споживач, що шукає «перший
        // екземпляр таблиці», отримує оригінал.
        var hot = await LiveTableInstancesAsync(
                documentId,
                """
                DECLARE @approved bit = CASE WHEN EXISTS (
                    SELECT 1 FROM [wf].[ApprovalState] AS a
                     WHERE a.DocumentId = @doc AND a.PeriodKey = @period AND a.SheetCopyId IS NULL AND a.Status = @status) THEN 1 ELSE 0 END;
                """,
                "@approved",
                "t.PeriodKey = @period",
                new Microsoft.Data.SqlClient.SqlParameter("@period", periodKey.Value),
                ct)
            .ConfigureAwait(false);

        if (hot.Count > 0 || archive is null)
        {
            return hot;
        }

        return await archive.ReadArchivedTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);
    }

    /// <summary>The live tables of a document, in the order: month, original before the copies, id.</summary>
    /// <remarks>
    /// Whether a month has an approved sheet is read before the tables, in the same command. Asked in the query of the tables, in whatever
    /// form, the server may ask it again for each of them: it chose so by the statistics (9 -> 450 pages for 150 tables).
    /// </remarks>
    private async Task<List<TableInstanceRef>> LiveTableInstancesAsync(
        long documentId, string approvedFirst, string approved, string ofPeriods, Microsoft.Data.SqlClient.SqlParameter periods, CancellationToken ct)
    {
        // Only constants are put together here; the values are parameters.
        var sql = approvedFirst + $"""

            SELECT t.Id AS TableInstanceId, t.DocumentId, t.TableDefId,
                   -- B74 P2: the versions of the template of the document; without one - of the main template.
                   CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, t.PeriodKey)
                        ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, t.PeriodKey) END AS TemplateVersionId,
                   t.PeriodKey, t.SheetCopyId,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM calc.FormulaError AS e WHERE e.PeriodKey = t.PeriodKey AND e.TableInstanceId = t.Id)
                             THEN 1 ELSE 0 END AS bit) AS HasFormulaErrors,
                   d.ProjectId, d.CreatedByUserId AS DocumentOwnerUserId, {approved} AS HasApprovedSheet
              FROM [doc].[TableInstance] AS t
              JOIN doc.Document AS d ON d.Id = t.DocumentId
             WHERE {ofPeriods} AND t.DocumentId = @doc
             ORDER BY t.PeriodKey, t.SheetCopyId, t.Id;
            """;
        var rows = await db.Database
            .SqlQueryRaw<LiveTableInstance>(
                sql,
                new Microsoft.Data.SqlClient.SqlParameter("@doc", documentId),
                new Microsoft.Data.SqlClient.SqlParameter("@status", System.Data.SqlDbType.TinyInt) { Value = (byte)Domain.Enums.DocumentStatus.Approved },
                periods)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. rows.Select(r => new TableInstanceRef(
                r.TableInstanceId, r.DocumentId, r.TableDefId, r.TemplateVersionId, r.PeriodKey, r.SheetCopyId, r.HasFormulaErrors, r.ProjectId,
                r.DocumentOwnerUserId) { HasApprovedSheet = r.HasApprovedSheet }),
        ];
    }

    /// <summary>One row of <see cref="LiveTableInstancesAsync"/>.</summary>
    private sealed record LiveTableInstance(
        long TableInstanceId, long DocumentId, int TableDefId, int TemplateVersionId, int PeriodKey, long? SheetCopyId, bool HasFormulaErrors,
        int ProjectId, int? DocumentOwnerUserId, bool HasApprovedSheet);

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: той самий гарячий запит, що й у <see cref="GetTableInstancesAsync"/> (порядок: копія, Id; стеля на
    /// період), але на всі періоди разом; період без гарячих екземплярів — з архіву.
    /// The months of the archive are one more command, however many there are (F116).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>> GetTableInstancesOfPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var keys = periodKeys.Distinct().ToList();
        var result = new Dictionary<int, IReadOnlyList<TableInstanceRef>>();
        if (keys.Count == 0)
        {
            return result;
        }

        var hot = await LiveTableInstancesAsync(
                documentId,
                """
                DECLARE @approved TABLE (PeriodKey int NOT NULL PRIMARY KEY);
                INSERT @approved (PeriodKey)
                SELECT DISTINCT a.PeriodKey FROM [wf].[ApprovalState] AS a
                 WHERE a.DocumentId = @doc AND a.SheetCopyId IS NULL AND a.Status = @status;
                """,
                "CAST(CASE WHEN EXISTS (SELECT 1 FROM @approved AS a WHERE a.PeriodKey = t.PeriodKey) THEN 1 ELSE 0 END AS bit)",
                "t.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)",
                new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(keys)),
                ct)
            .ConfigureAwait(false);

        var live = hot.ToLookup(r => r.PeriodKey);
        var cold = keys.Where(key => !live.Contains(key)).ToList();
        var archived = (archive is null ? [] : await archive.ReadArchivedTableInstancesOfPeriodsAsync(documentId, cold, ct).ConfigureAwait(false))
            .ToLookup(r => r.PeriodKey);
        foreach (var key in keys)
        {
            result[key] = [.. live.Contains(key) ? live[key] : archived[key]];
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: той самий запит, що й <see cref="GetTableInstancesOfTableInYearAsync"/>, але для кількох таблиць разом;
    /// порядок у таблиці — за ключем періоду.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>> GetTableInstancesOfTablesInYearAsync(
        long documentId, IReadOnlyCollection<int> tableDefIds, int year, CancellationToken ct)
    {
        var tables = tableDefIds.Distinct().ToList();
        var result = tables.ToDictionary(t => t, _ => (IReadOnlyList<TableInstanceRef>)[]);
        if (tables.Count == 0)
        {
            return result;
        }

        var first = year * 100;
        var instances = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                where t.DocumentId == documentId
                      && tables.Contains(t.TableDefId)
                      && t.PeriodKeyValue > first
                      && t.PeriodKeyValue <= first + PeriodCalendar.MonthsInYear
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                orderby t.PeriodKeyValue
                select new
                {
                    t.Id, t.DocumentId, t.TableDefId,
                    TemplateVersionId = d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, t.PeriodKeyValue)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, t.PeriodKeyValue),
                    t.PeriodKeyValue,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var group in instances.GroupBy(i => i.TableDefId))
        {
            result[group.Key] =
                [.. group.Select(i => new TableInstanceRef(i.Id, i.DocumentId, i.TableDefId, i.TemplateVersionId, i.PeriodKeyValue))];
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: ті самі живі рядки, що й <see cref="GetRowIdsBatchAsync"/>, але для всіх періодів разом (ключ
    /// партиції — у предикаті); період, у якому гарячих рядків немає, — з архіву.
    /// The months of the archive are one more command, however many tables and months there are (F116).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>> GetRowIdsOfPeriodsAsync(
        IReadOnlyDictionary<int, IReadOnlyList<long>> tableInstanceIdsByPeriod, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>();
        var periods = tableInstanceIdsByPeriod.Where(p => p.Value.Count > 0).Select(p => p.Key).ToList();
        foreach (var empty in tableInstanceIdsByPeriod.Where(p => p.Value.Count == 0))
        {
            result[empty.Key] = new Dictionary<long, IReadOnlyDictionary<string, long>>();
        }

        if (periods.Count == 0)
        {
            return result;
        }

        var ids = tableInstanceIdsByPeriod.Where(p => p.Value.Count > 0).SelectMany(p => p.Value).Distinct().ToList();
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => periods.Contains(r.PeriodKeyValue) && ids.Contains(r.TableInstanceId) && !r.IsDeleted)
            .Select(r => new { r.PeriodKeyValue, r.TableInstanceId, r.RowKeyValue, r.Id })
            .ToListAsync(ct).ConfigureAwait(false);

        var cold = new List<int>();
        foreach (var period in periods)
        {
            var wanted = tableInstanceIdsByPeriod[period].ToHashSet();
            var own = rows.Where(r => r.PeriodKeyValue == period && wanted.Contains(r.TableInstanceId)).ToList();
            if (own.Count == 0)
            {
                cold.Add(period);
            }

            result[period] = own
                .GroupBy(r => r.TableInstanceId)
                .ToDictionary(
                    g => g.Key,
                    IReadOnlyDictionary<string, long> (g) =>
                        g.ToDictionary(r => r.RowKeyValue, r => r.Id, StringComparer.Ordinal));
        }

        if (archive is not null && cold.Count > 0)
        {
            cold = await MonthsOfArchiveAsync(archive, cold, ct).ConfigureAwait(false);
            var archived = await archive
                .ReadArchivedRowKeysAsync(cold.SelectMany(period => tableInstanceIdsByPeriod[period].Select(id => (period, id))), ct)
                .ConfigureAwait(false);
            foreach (var period in cold)
            {
                result[period] = ArchivedByKey(archived, period, tableInstanceIdsByPeriod[period], r => r.Id);
            }
        }

        return result;
    }

    /// <summary>The statement of <see cref="GetRowIdsOfKeysAsync"/> (the parameter <c>@wanted</c> is the JSON array of triples).</summary>
    internal const string WantedRowsSql = """
        SELECT r.PeriodKey, r.TableInstanceId, r.RowKey, r.Id
          FROM OPENJSON(@wanted) WITH (p int '$.p', i bigint '$.i', k nvarchar(100) '$.k') AS w
          JOIN doc.TableRow AS r WITH (FORCESEEK, INDEX(UQ_TableRow_Key))
            ON r.PeriodKey = w.p AND r.TableInstanceId = w.i AND r.RowKey = w.k
         WHERE r.IsDeleted = 0
        """;

    /// <summary>One hot row found by <see cref="GetRowIdsOfKeysAsync"/>.</summary>
    private sealed record WantedRowHit(int PeriodKey, long TableInstanceId, string RowKey, long Id);

    /// <summary>
    /// The live rows of the wanted (period, instance, row key) triples: the triples travel as ONE JSON parameter and are joined to
    /// <c>doc.TableRow</c> on its unique key (<c>PeriodKey, TableInstanceId, RowKey</c>), so the cost follows the wanted keys, not the
    /// rows of the document.
    /// </summary>
    /// <remarks>
    /// The archive fallback keeps the meaning of <see cref="GetRowIdsOfPeriodsAsync"/>: it is taken only for a period in which NONE of
    /// the document instances has a hot live row. "No hot row with the wanted key" is never read as "no hot rows in the period".
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>> GetRowIdsOfKeysAsync(
        IReadOnlyDictionary<int, IReadOnlyList<long>> tableInstanceIdsByPeriod,
        IReadOnlyCollection<RowKeyWant> wanted,
        CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>();
        foreach (var period in tableInstanceIdsByPeriod.Keys)
        {
            result[period] = new Dictionary<long, IReadOnlyDictionary<string, long>>();
        }

        var live = tableInstanceIdsByPeriod.Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => p.Value);
        // A key longer than the column cannot exist; it is not sent, so the JSON column width cannot truncate it into a false match.
        var asked = wanted.Where(w => live.ContainsKey(w.PeriodKey) && w.RowKey.Length <= 100).Distinct().ToList();
        if (asked.Count == 0)
        {
            return result;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(asked.Select(w => new { p = w.PeriodKey, i = w.TableInstanceId, k = w.RowKey }));
        var hits = await db.Database
            .SqlQueryRaw<WantedRowHit>(WantedRowsSql, new Microsoft.Data.SqlClient.SqlParameter("@wanted", json))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wantedOf = asked.GroupBy(w => w.PeriodKey)
            .ToDictionary(g => g.Key, g => g.Select(w => (w.TableInstanceId, w.RowKey)).ToHashSet());

        // SQL matches keys with the column collation, so two spellings of one key return the same row twice: keep one hit per row.
        var found = hits.DistinctBy(h => (h.PeriodKey, h.TableInstanceId, h.Id)).ToLookup(h => h.PeriodKey);
        foreach (var month in found)
        {
            result[month.Key] = month
                .GroupBy(h => h.TableInstanceId)
                .ToDictionary(
                    g => g.Key,
                    IReadOnlyDictionary<string, long> (g) => g.ToDictionary(h => h.RowKey, h => h.Id, StringComparer.Ordinal));
        }

        var missed = wantedOf.Keys.Where(period => !found.Contains(period)).ToList();
        if (archive is null || missed.Count == 0)
        {
            return result;
        }

        // No live row of any table of the month: it may be archived. Only the tables with a wanted key are read there.
        missed = await MonthsOfArchiveAsync(archive, missed, ct).ConfigureAwait(false);
        var alive = await MonthsWithLiveRowsAsync(missed.SelectMany(period => live[period].Select(id => (period, id))), ct).ConfigureAwait(false);
        var cold = missed
            .Where(period => !alive.Contains(period))
            .ToDictionary(period => period, period => live[period].Intersect(wantedOf[period].Select(k => k.TableInstanceId)).ToList());
        var archived = await archive
            .ReadArchivedRowKeysAsync(cold.SelectMany(month => month.Value.Select(id => (month.Key, id))), ct)
            .ConfigureAwait(false);
        foreach (var (period, ids) in cold)
        {
            result[period] = ids
                .Select(id => (Id: id, Rows: archived[(period, id)].Where(r => wantedOf[period].Contains((id, r.RowKey))).ToList()))
                .Where(table => table.Rows.Count > 0)
                .ToDictionary(
                    table => table.Id,
                    IReadOnlyDictionary<string, long> (table) => table.Rows.ToDictionary(r => r.RowKey, r => r.Id, StringComparer.Ordinal));
        }

        return result;
    }

    /// <summary>The months in which at least one of the tables has a live row: one command, a seek for each table up to its first row.</summary>
    private async Task<IReadOnlySet<int>> MonthsWithLiveRowsAsync(IEnumerable<(int PeriodKey, long TableInstanceId)> tables, CancellationToken ct)
    {
        var asked = tables.Select(t => new { p = t.PeriodKey, i = t.TableInstanceId }).ToList();
        if (asked.Count == 0)
        {
            return new HashSet<int>();
        }

        var json = System.Text.Json.JsonSerializer.Serialize(asked);
        var months = await db.Database
            .SqlQuery<int>($"""
                SELECT DISTINCT asked.p AS [Value]
                  FROM OPENJSON({json}) WITH (p int '$.p', i bigint '$.i') AS asked
                 CROSS APPLY (SELECT TOP (1) 1 AS One FROM doc.TableRow AS r WITH (FORCESEEK, INDEX(UQ_TableRow_Key))
                               WHERE r.PeriodKey = asked.p AND r.TableInstanceId = asked.i AND r.IsDeleted = 0) AS live
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return months.ToHashSet();
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ L6-02 / N1-04. Створення екземплярів — це ЗАПИС структури документа, а не читання.
    /// Доти метод писав без жодного замка й поза транзакцією: у вікні переносу версії шаблону
    /// (<c>MigrateDocumentVersionHandler</c> бере <c>doc-structure</c> винятково) він вставляв
    /// екземпляри таблиць СТАРОЇ версії — <c>ECR-TMPL-0404</c> на читанні й подвоєна структура.
    ///
    /// ⚠ Швидкий шлях лишився без транзакції й замка: повторне відкриття за наявними екземплярами
    /// (абсолютна більшість викликів — GET таблиць, експорт, перегляд імпорту) нічого не пише, і
    /// платити за нього замком не варто. Замок і транзакція — лише коли є що створювати; тоді
    /// аркуші, таблиці й наявні екземпляри ПЕРЕЧИТУЮТЬСЯ вже під спільним <c>doc-structure</c>
    /// (окремими операторами: під RCSI знімок береться на початку оператора, тож вони бачать
    /// перенос, що зафіксувався, поки чекали на замок).
    ///
    /// ⚠ Якщо викликач уже тримає транзакцію — замок береться в ній (її коміт належить йому).
    /// </remarks>
    public async Task<int> EnsureTableInstancesAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // Швидкий шлях: нічого створювати — нічого блокувати.
        if ((await FindMissingTableDefsAsync(documentId, periodKey, ct).ConfigureAwait(false)).Count == 0)
        {
            return 0;
        }

        // ✎ project-window (етап 7, §10.6 п. 3): документ АРХІВОВАНОГО проєкту (чи того, що архівується) лише читається —
        // відкриття ще не відкритого документа не створює жодного запису: порожні екземпляри в гарячих партиціях
        // архівованого року лягли б поверх перенесеного (чи того, що переноситься) і зламали б повторну архівацію.
        // Перевірка — лише коли є що створювати: звичайне повторне відкриття зайвого звернення не платить.
        if (await ProjectIsArchivedAsync(documentId, ct).ConfigureAwait(false))
        {
            return 0;
        }

        var created = 0;
        Application.Permits.Bindings.PermitMaterialization? materialized = null;

        try
        {
            // ⚠ `UnitOfWork` — той самий, що й в обробників: повтор стратегії виконання відчіплює
            // сутності, додані невдалою спробою, а власну транзакцію відкрито ЛИШЕ тоді, коли
            // зовнішньої немає. Конструюється тут, а не вводиться: `RowStore` будують напряму
            // десятки тестів.
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async token =>
                {
                    created = 0;
                    materialized = null;
                    await (structureGate ?? new SheetEditGate(db))
                        .EnterStructureAsync(documentId, exclusive: false, token)
                        .ConfigureAwait(false);

                    // F328: the question above was asked without a lock; the year may have been archived since.
                    if (await ArchivedProjectLock.IsArchivedAsync(db, documentId, token).ConfigureAwait(false))
                    {
                        return;
                    }

                    (created, materialized) = await CreateMissingTableInstancesAsync(documentId, periodKey, token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch (InstancesCreatedConcurrently)
        {
            // Переможець створив усе; наша транзакція відкочена, трекер уже очищено.
            return 0;
        }

        // ⛔ PM-10b: рядки й ліміти з дозволу вже закомічені - формули, що від них залежать, перераховуються (одна
        // coalesced-задача на відкриття; нічого не створено - нічого не ставиться). Збій постановки відкриття не ламає.
        await PermitMaterializationRecalculation
            .EnqueueAsync(jobs, log, documentId, periodKey, materialized, permits, ct)
            .ConfigureAwait(false);

        return created;
    }

    /// <summary>Проєкт документа архівований або архівується (✎ project-window, етап 7, §10.6 п. 3).</summary>
    private Task<bool> ProjectIsArchivedAsync(long documentId, CancellationToken ct)
        => (from d in db.Documents.AsNoTracking()
            where d.Id == documentId
            join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
            select p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Екземпляр, який треба створити: таблиця і копія аркуша (<c>null</c> — оригінал, RS).
    /// </summary>
    /// <param name="TableDefId">Таблиця шаблону.</param>
    /// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    private readonly record struct InstanceTarget(int TableDefId, long? SheetCopyId);

    /// <summary>
    /// Табличні описи документа за період, для яких екземпляра ще немає — для оригіналу і для КОЖНОЇ копії аркуша
    /// (RS: копія існує в усіх періодах, зокрема минулих, і створюється при першому відкритті); порожній перелік —
    /// нічого створювати (або період заархівовано).
    /// </summary>
    private async Task<List<InstanceTarget>> FindMissingTableDefsAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⚠ Аркуші документа — це і є перелік того, що в ньому заповнюють
        // (ФВ-3.2). Таблиці беруться з тих аркушів, а не з усього шаблону:
        // документ навмисно може містити частину.
        // ✎ RPT-STABLE Part B: склад документа не залежить від періоду, а структура - залежить. Один запит дає склад і версію
        // ПЕРІОДУ (шкала; свіжо з бази - писар уже тримає замок): аркуші складу з ІНШОЇ версії замінюються однойменними аркушами
        // версії періоду. Зайвих звернень на звичайному шляху немає.
        var period = periodKey.Value;
        var docSheets = await (
                from s in db.DocumentSheets.AsNoTracking()
                where s.DocumentId == documentId
                join sd in db.SheetDefs.AsNoTracking() on s.SheetDefId equals sd.Id
                select new
                {
                    Id = sd.Id,
                    sd.Code,
                    sd.TemplateVersionId,
                    // RS: рядок копії має той самий SheetDefId, що й оригінал; копія — це Id рядка складу.
                    CopyId = s.CopyOfId == null ? (long?)null : s.Id,
                    PeriodVersion = db.Documents.Where(d => d.Id == documentId)
                        // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
                        .Select(d => d.TemplateId == null
                            ? EcrDbContext.VersionOf(d.ProjectId, period)
                            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, period)).FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (docSheets.Count == 0)
        {
            return [];
        }

        // Аркуш версії періоду → копії цього аркуша (оригінал — null) у складі документа.
        var periodVersion = docSheets[0].PeriodVersion;
        var copiesOfSheet = docSheets.Where(s => s.TemplateVersionId == periodVersion)
            .Select(s => (SheetId: s.Id, s.CopyId))
            .ToList();
        if (docSheets.Any(s => s.TemplateVersionId != periodVersion))
        {
            var foreignCodes = docSheets.Where(s => s.TemplateVersionId != periodVersion).Select(s => s.Code).Distinct().ToList();
            var mapped = await db.SheetDefs
                .AsNoTracking()
                .Where(s => s.TemplateVersionId == periodVersion && foreignCodes.Contains(s.Code))
                .Select(s => new { s.Id, s.Code })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            copiesOfSheet.AddRange(
                from s in docSheets
                where s.TemplateVersionId != periodVersion
                join m in mapped on s.Code equals m.Code
                select (m.Id, s.CopyId));
        }

        var sheetIds = copiesOfSheet.Select(s => s.SheetId).Distinct().ToList();
        var tables = await db.TableDefs
            .AsNoTracking()
            .Where(t => sheetIds.Contains(t.SheetDefId) && !t.IsDeleted)
            .Select(t => new { t.Id, t.SheetDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var targets = (
                from t in tables
                join s in copiesOfSheet on t.SheetDefId equals s.SheetId
                select new InstanceTarget(t.Id, s.CopyId))
            .Distinct()
            .ToList();

        var existing = (await TableInstancesQuery(db, documentId, periodKey)
                .Select(t => new { t.TableDefId, t.SheetCopyId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(t => new InstanceTarget(t.TableDefId, t.SheetCopyId))
            .ToList();

        // ⚠ F-13. `existing` порожній має ДВА зовсім різних читання: «період
        // ще не відкривали» (тоді нижче треба матеріалізувати) і «період
        // заархівовано» (`arc.usp_ArchiveYear` truncate'ить
        // `doc.TableInstance` разом із рештою партиції — і без цієї
        // перевірки метод мовчки фабрикував би НОВІ порожні екземпляри з
        // НОВИМИ Id замість архівних даних, ГОЛОВНИЙ баг F-13). Різницю
        // видає лише запит до `arc.*`.
        //
        // ⚠ RS (Q3): у заархівованому році копій не заводять — та сама перевірка повертає порожній перелік і для них.
        if (existing.Count == 0 && targets.Count > 0 && archive is not null
            && await archive.HasArchivedTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false))
        {
            return [];
        }

        return [.. targets.Except(existing).OrderBy(t => t.SheetCopyId).ThenBy(t => t.TableDefId)];
    }

    /// <summary>
    /// Створює відсутні екземпляри; викликається ПІД спільним <c>doc-structure</c> і в транзакції.
    /// </summary>
    /// <exception cref="InstancesCreatedConcurrently">
    /// Паралельне перше відкриття випередило: програш на <c>UQ_TableInstance</c>.
    /// </exception>
    private async Task<(int Created, Application.Permits.Bindings.PermitMaterialization? Materialized)>
        CreateMissingTableInstancesAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⛔ L6-02: читати ПІСЛЯ блокування — те, що знайшов швидкий шлях, могло бути структурою
        // версії, з якої документ уже перенесено.
        var missing = await FindMissingTableDefsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        return await CreateInstancesCoreAsync(documentId, periodKey, missing, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Створює екземпляри <paramref name="missing"/> (Fixed-рядки, за прапором Q-17 — дзеркала рядків якоря, рядки з
    /// дозволу); під спільним <c>doc-structure</c> і в транзакції викликача.
    /// </summary>
    /// <remarks>
    /// RS: екземпляр КОПІЇ аркуша отримує лише Fixed-рядки шаблону й порожні комірки — без дзеркал якоря Q-17 і без
    /// рядків із дозволу (Q5: інтеграція й дозволи пишуть лише в оригінал).
    /// </remarks>
    private async Task<(int Created, Application.Permits.Bindings.PermitMaterialization? Materialized)>
        CreateInstancesCoreAsync(long documentId, PeriodKey periodKey, List<InstanceTarget> missing, CancellationToken ct)
    {
        if (missing.Count == 0)
        {
            return (0, null);
        }

        // ⛔ L6-05: період мусить належати проєкту документа. Доти перевірявся
        // лише формат ключа, і `GET …/tables?periodKey=999999` створював
        // екземпляри (і рядки) таблиць для періоду, якого в календарі немає.
        // Перевірка — лише коли є що створювати: повторне відкриття за наявними
        // екземплярами зайвого запиту не платить.
        var periodBelongs = await db.Periods
            .AsNoTracking()
            .AnyAsync(p => p.PeriodKeyValue == periodKey.Value
                           && db.Documents.Any(d => d.Id == documentId && d.ProjectId == p.ProjectId), ct)
            .ConfigureAwait(false);

        if (!periodBelongs)
        {
            throw new BusinessRuleException(
                Domain.Errors.ErrorCodes.PeriodOutOfProject,
                $"Період {periodKey.Value} не належить проєкту документа {documentId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.periodNotInProjectOfDocument",
                    ["periodKey"] = periodKey.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // fx-permit-rows-year-locks: before the first number and before the locks of the mirrored rows, in one pass.
        var originals = missing.Where(m => m.SheetCopyId is null).Select(m => m.TableDefId).Order().ToList();
        var hasPermits = permits is not null
                         && await permits.EnterMonthsAsync(documentId, periodKey, originals, ct).ConfigureAwait(false);

        // ⚠ Ідентифікатори — з SEQUENCE і ОДНИМ діапазоном на весь набір:
        // дев'яносто окремих звернень до послідовності коштували б дорожче за
        // саму вставку (B02 §2.3).
        var first = await bulk
            .ReserveIdsAsync("doc.TableInstanceSeq", missing.Count, ct)
            .ConfigureAwait(false);

        var utcNow = clock.UtcNow;

        // Оригінали: TableDefId → екземпляр (дзеркала якоря, рядки з дозволу); усі: (таблиця, екземпляр) — Fixed-рядки.
        var created = new Dictionary<int, long>(missing.Count);
        var all = new List<(int TableDefId, long InstanceId)>(missing.Count);

        for (var i = 0; i < missing.Count; i++)
        {
            var target = missing[i];
            all.Add((target.TableDefId, first + i));
            if (target.SheetCopyId is null)
            {
                created[target.TableDefId] = first + i;
            }

            db.TableInstances.Add(new TableInstance(periodKey, first + i, documentId, target.TableDefId, utcNow, target.SheetCopyId));
        }

        await MaterializeFixedRowsAsync(all, periodKey, utcNow, ct).ConfigureAwait(false);
        await MirrorAnchorRowsAsync(documentId, periodKey, created, utcNow, ct).ConfigureAwait(false);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "UQ_TableInstance"))
        {
            // ⛔ L6-05: два одночасні перші відкриття — звичайна річ (див. опис
            // порту). Друге програє на `UQ_TableInstance` і доти віддавало 500;
            // переможець уже створив і екземпляри, і рядки, тож тут лишається
            // відпустити свої незбережені й відповісти «нічого не створено».
            //
            // ⚠ Транзакція, у якій це сталося, відкочується (виняток виходить із
            // `ExecuteInTransactionAsync`): невдалий пакет міг устигнути вставити частину рядків, а
            // доти їх відкочував неявний відкат самого `SaveChanges`.
            foreach (var entry in db.ChangeTracker.Entries()
                         .Where(e => e.State == EntityState.Added && (e.Entity is TableInstance or TableRow))
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }

            throw new InstancesCreatedConcurrently();
        }

        // ⛔ PM-10: рядки й заблоковані ліміти з дозволу - для ЩОЙНО створених екземплярів, у цій самій транзакції й під
        // тим самим замком структури. Програш гонитви вийшов вище (`InstancesCreatedConcurrently`), тож тут рядки
        // створює рівно один переможець. Без прив'язки до таблиць - один дешевий запит у сервісі, швидкий шлях
        // (`EnsureTableInstancesAsync`) не змінено. Збій ПЛАНУВАННЯ (вибір дозволу, читання довідників) відкриття не
        // ламає: сервіс повертає попередження `planFailed` (і журналює їх), екземпляр лишається без рядків. Збій ЗАПИСУ
        // рядків з дозволу виходить назовні і відкочує транзакцію разом з екземплярами (аудит B17, тести
        // `PermitRuntimeRowsTests.FailurePaths`).
        Application.Permits.Bindings.PermitMaterialization? materialized = null;
        if (hasPermits)
        {
            materialized = await permits!.MaterializeAsync(documentId, periodKey, originals, ct).ConfigureAwait(false);
        }

        return (missing.Count, materialized);
    }

    /// <summary>Програш гонитви за <c>UQ_TableInstance</c> — штатний вихід, а не помилка.</summary>
    private sealed class InstancesCreatedConcurrently : Exception;

    /// <summary>
    /// Q-17: новий екземпляр таблиці «місяці в колонках» отримує дзеркала ЖИВИХ рядків якоря року (<c>RowKey</c>,
    /// <c>Ordinal</c>, <c>RowDefId</c>), яких ще немає серед щойно заведених Fixed-рядків. Лише за прапором
    /// <c>Collection:MonthColumnRouting</c>; вимкнено — жодного звернення до бази.
    /// </summary>
    /// <remarks>
    /// ⚠ Якір авторитетний за складом рядків. Якір сам (чи рік без екземпляра якоря) — нічого копіювати.
    /// Видалені рядки якоря не копіюються. Дубль ключа з Fixed-рядками пропускається (шаблонний рядок первинний).
    /// </remarks>
    private async Task MirrorAnchorRowsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyDictionary<int, long> created, DateTime utcNow, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true })
        {
            return;
        }

        var document = await monthRouter.GetDocumentAsync(documentId, ct).ConfigureAwait(false);
        if (document is null)
        {
            return;
        }

        var createdIds = created.Keys.ToList();
        // ✎ b14 P2 (B1): той самий предикат, що й маршрутизація комірок (MonthsInColumns АБО «екземпляр на період» річної
        // розкладки) — інакше лінивий екземпляр HSE401 за не-якірний місяць був би без рядків, тобто порожнім.
        // ⚠ Огляд L-7: дзеркала ЗБЕРІГАЮТЬСЯ (як Q-17 для MonthsInColumns): рядки екземпляра перегляду несуть RowVersion
        // і Id для PATCH (запис маршрутизується в якір за ключем рядка), без них правка з перегляду місяця неможлива.
        // Комірок у дзеркалах немає (власник — якір), тож rpt-в'юхи бачать їх як порожні рядки місяця — винятку для
        // в'юх v_HSE401 у цьому лейні немає (відкрите питання звіту).
        var sheetOf = (await db.TableDefs
                .AsNoTracking()
                .Where(t => createdIds.Contains(t.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(monthRouter.AppliesToTable)
            .ToDictionary(t => t.Id, t => t.SheetDefId);
        var monthTables = sheetOf.Keys.ToList();
        if (monthTables.Count == 0)
        {
            return;
        }

        var anchor = await monthRouter.AnchorOfAsync(document.ProjectId, periodKey.Year, ct).ConfigureAwait(false);
        if (anchor is not { } anchorKey || anchorKey == periodKey)
        {
            return;
        }

        // RS: дзеркала якоря — лише оригіналам (копії отримують тільки Fixed-рядки, див. CreateInstancesCoreAsync).
        var anchorInstances = await db.TableInstances
            .AsNoTracking()
            .OriginalOnly()
            .Where(t => t.PeriodKeyValue == anchorKey.Value && t.DocumentId == documentId && monthTables.Contains(t.TableDefId))
            .Select(t => new { t.Id, t.TableDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (anchorInstances.Count == 0)
        {
            return;
        }

        var anchorIds = anchorInstances.Select(i => i.Id).ToList();
        var anchorTableOf = anchorInstances.ToDictionary(i => i.Id, i => i.TableDefId);
        var anchorRows = await db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == anchorKey.Value && anchorIds.Contains(r.TableInstanceId) && !r.IsDeleted)
            .OrderBy(r => r.Ordinal)
            .ThenBy(r => r.Id)
            .Select(r => new { r.TableInstanceId, r.Id, r.RowKeyValue, r.Ordinal, r.RowDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Ключі, які вже заведено в щойно створених екземплярах (Fixed-рядки з шаблону).
        var taken = db.ChangeTracker.Entries<TableRow>()
            .Where(e => e.State == EntityState.Added)
            .Select(e => (e.Entity.TableInstanceId, e.Entity.RowKeyValue))
            .ToHashSet();

        var toAdd = anchorRows
            .Select(r => (Row: r, NewInstanceId: created[anchorTableOf[r.TableInstanceId]]))
            .Where(x => !taken.Contains((x.NewInstanceId, x.Row.RowKeyValue)))
            .ToList();
        if (toAdd.Count == 0)
        {
            return;
        }

        // R4: an approved month gets only the rows it was approved with. The locks of the sheets come first: during an approval
        // it is not known yet which rows it takes in.
        var sheets = toAdd.Select(x => sheetOf[anchorTableOf[x.Row.TableInstanceId]]).Distinct().Order().ToList();
        var states = await (structureGate ?? new SheetEditGate(db))
            .EnterSheetsAsync(documentId, [.. sheets.Select(s => new SheetPeriod(s, null, periodKey.Value))], ct)
            .ConfigureAwait(false);
        if (states.Contains(Domain.Enums.DocumentStatus.Approved))
        {
            var approvals = (await SheetMonthApprovals
                    .OfOriginalsAsync(db, documentId, sheets, [periodKey.Value], ct)
                    .ConfigureAwait(false))
                .ToDictionary(a => a.SheetDefId);
            toAdd.RemoveAll(x =>
            {
                var sheet = sheetOf[anchorTableOf[x.Row.TableInstanceId]];
                return approvals.TryGetValue(sheet, out var approval)
                       && LateRowRule.IsLate(approval, new RowOfYear(sheet, null, x.Row.Id, NoMirrors) { IsTemplateRow = x.Row.RowDefId is not null });
            });
            if (toAdd.Count == 0)
            {
                return;
            }
        }

        var firstRowId = await bulk.ReserveIdsAsync("doc.TableRowSeq", toAdd.Count, ct).ConfigureAwait(false);
        for (var i = 0; i < toAdd.Count; i++)
        {
            var (row, newInstanceId) = toAdd[i];
            db.TableRows.Add(new TableRow(
                periodKey, firstRowId + i, newInstanceId, RowKey.Create(row.RowKeyValue), row.Ordinal, utcNow, row.RowDefId));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The rows of the first month are read under a lock: a deletion that runs at the same time either ends before, or finds the row
    /// added here.
    /// </remarks>
    public async Task<int> AddMissingRowsOfYearAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? approvedRowMark, int userId, DateTime at, string? correlationId, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true }
            || await monthRouter.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false) is not { } document
            || await monthRouter.AnchorOfAsync(document.ProjectId, periodKey.Year, ct).ConfigureAwait(false) is not { } anchor
            || (anchor == periodKey && approvedRowMark is null))
        {
            return 0;
        }

        var tables = (await db.TableDefs.AsNoTracking().Where(t => t.SheetDefId == sheetDefId).ToListAsync(ct).ConfigureAwait(false))
            .Where(monthRouter.AppliesToTable)
            .Select(t => t.Id)
            .ToList();
        if (tables.Count == 0)
        {
            return 0;
        }

        var tableIds = System.Text.Json.JsonSerializer.Serialize(tables);
        var added = (await db.Database.SqlQuery<int>(anchor == periodKey
                ? LateRowsBack(documentId, tableIds, periodKey, approvedRowMark ?? long.MaxValue, userId, at, correlationId)
                : JournalOrder.Ordered(
                $"""
                SET NOCOUNT ON;
                DECLARE @period int = {periodKey.Value}, @first int = {anchor.Value}, @document bigint = {documentId}, @at datetime2(3) = {at};
                DECLARE @added TABLE (Id bigint NOT NULL PRIMARY KEY, TableInstanceId bigint NOT NULL, RowKey nvarchar(100) NOT NULL);

                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                OUTPUT inserted.Id, inserted.TableInstanceId, inserted.RowKey INTO @added (Id, TableInstanceId, RowKey)
                SELECT @period, NEXT VALUE FOR doc.TableRowSeq, mi.Id, y.RowKey, y.RowDefId, y.Ordinal, 0, 0, {at}
                FROM   OPENJSON({tableIds}) t
                JOIN   doc.TableInstance mi ON mi.PeriodKey = @period AND mi.DocumentId = @document
                                           AND mi.TableDefId = CAST(t.[value] AS int) AND mi.SheetCopyId IS NULL
                JOIN   doc.TableInstance fi ON fi.PeriodKey = @first AND fi.DocumentId = @document
                                           AND fi.TableDefId = mi.TableDefId AND fi.SheetCopyId IS NULL
                JOIN   doc.TableRow y WITH (UPDLOCK) ON y.PeriodKey = @first AND y.TableInstanceId = fi.Id AND y.IsDeleted = 0
                WHERE  NOT EXISTS (SELECT 1 FROM doc.TableRow m
                                   WHERE m.PeriodKey = @period AND m.TableInstanceId = mi.Id AND m.RowKey = y.RowKey);

                /*journal: enter*/
                INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                      Action, ChangedByUserId, Origin, CorrelationId)
                SELECT /*journal: moment*/, @document, @period, a.TableInstanceId, ti.TableDefId, a.Id, a.RowKey,
                       {(byte)RowChangeAction.Added}, {userId}, {CellChangeOrigins.UserEdit}, {correlationId}
                FROM   @added a
                JOIN   doc.TableInstance ti ON ti.PeriodKey = @period AND ti.Id = a.TableInstanceId;

                SELECT COUNT(*) AS Value FROM @added;
                """,
                "@at", "SELECT @document AS DocumentId, @period AS PeriodKey, @at AS ChangedAt WHERE EXISTS (SELECT 1 FROM @added)", "@document", "@period"))
            .ToListAsync(ct)
            .ConfigureAwait(false)).Single();
        if (added > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, [(periodKey.Value, documentId)]);
        }

        return added;
    }

    /// <summary>
    /// The first month held the late rows all the time and neither showed nor counted them (<see cref="LateRowRule"/>). From now on it does, and only the
    /// journal tells the approved months that read it.
    /// </summary>
    private static FormattableString LateRowsBack(
        long documentId, string tableIds, PeriodKey periodKey, long approvedRowMark, int userId, DateTime at, string? correlationId)
        => JournalOrder.Ordered(
            $"""
            SET NOCOUNT ON;
            DECLARE @period int = {periodKey.Value}, @document bigint = {documentId}, @at datetime2(3) = {at};
            DECLARE @added TABLE (Id bigint NOT NULL PRIMARY KEY, TableInstanceId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(100) NOT NULL);

            INSERT @added (Id, TableInstanceId, TableDefId, RowKey)
            SELECT r.Id, i.Id, i.TableDefId, r.RowKey
            FROM   OPENJSON({tableIds}) t
            JOIN   doc.TableInstance i ON i.PeriodKey = @period AND i.DocumentId = @document AND i.TableDefId = CAST(t.[value] AS int) AND i.SheetCopyId IS NULL
            JOIN   doc.TableRow r      ON r.PeriodKey = @period AND r.TableInstanceId = i.Id AND r.IsDeleted = 0 AND r.RowDefId IS NULL
                                      AND r.Id > {approvedRowMark};

            /*journal: enter*/
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                  Action, ChangedByUserId, Origin, CorrelationId)
            SELECT /*journal: moment*/, @document, @period, a.TableInstanceId, a.TableDefId, a.Id, a.RowKey,
                   {(byte)RowChangeAction.Added}, {userId}, {CellChangeOrigins.UserEdit}, {correlationId}
            FROM   @added a;

            SELECT COUNT(*) AS Value FROM @added;
            """,
            "@at", "SELECT @document AS DocumentId, @period AS PeriodKey, @at AS ChangedAt WHERE EXISTS (SELECT 1 FROM @added)", "@document", "@period");

    /// <inheritdoc />
    public async Task<IReadOnlySet<long>> GetLateRowIdsAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, LateRowsOf view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        return (await LateRowReader.OfInstancesAsync(db, monthRouter, tableInstanceIds, periodKey, view, ct).ConfigureAwait(false))
            .Select(r => r.RowId)
            .ToHashSet();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LateColumn>> GetLateColumnsAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, LateRowsOf view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        return LateColumnReader.OfInstancesAsync(db, tableInstanceIds, periodKey, view, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LateColumnOfMonth>> GetLateColumnsOfMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        return LateColumnReader.OfMonthsAsync(db, documentId, periodKeys, ct);
    }

    /// <summary>A month opened for the first time has no mirrors yet.</summary>
    private static readonly IReadOnlyDictionary<int, long> NoMirrors = new Dictionary<int, long>();

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>> MonthsApprovedBeforeNewRowsAsync(
        long documentId, int sheetDefId, IReadOnlyCollection<int> periods, CancellationToken ct)
    {
        // A new row takes the next id of the sequence the marks come from, so it is above every mark.
        var newRow = new RowOfYear(sheetDefId, null, long.MaxValue, NoMirrors);
        return (await SheetMonthApprovals.OfOriginalsAsync(db, documentId, [sheetDefId], periods, ct).ConfigureAwait(false))
            .Where(a => LateRowRule.IsLate(a, newRow))
            .Select(a => a.PeriodKey)
            .ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableInstanceRef>> GetTableInstancesOfTableInYearAsync(
        long documentId, int tableDefId, int year, CancellationToken ct)
    {
        var first = year * 100;

        // ⚠ Q-17: ключ періоду в діапазоні (рік*100, рік*100+12] — відсікає партиції інших років.
        var instances = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                where t.DocumentId == documentId
                      && t.TableDefId == tableDefId
                      && t.PeriodKeyValue > first
                      && t.PeriodKeyValue <= first + PeriodCalendar.MonthsInYear
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                orderby t.PeriodKeyValue
                select new
                {
                    t.Id, t.DocumentId, t.TableDefId,
                    // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
                    TemplateVersionId = d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, t.PeriodKeyValue)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, t.PeriodKeyValue),
                    t.PeriodKeyValue,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. instances.Select(i => new TableInstanceRef(i.Id, i.DocumentId, i.TableDefId, i.TemplateVersionId, i.PeriodKeyValue))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Швидкий вихід без запису: складу немає чого добирати (усі живі ключі якоря вже є в екземплярі). Запит —
    /// екземпляр якоря + ключі його живих рядків (seek у партиції якоря), без блокувань.
    /// </para>
    /// <para>
    /// ⚠ Не воскрешає: ключ, що в екземплярі вже є м'яко видалений, пропускається (<c>UQ_TableRow_Key</c> не знає
    /// <c>IsDeleted</c>). Закритий (<c>Closed</c>) і заархівований період не змінюються. Гонитва двох читачів
    /// програє на <c>UQ_TableRow_Key</c> — штатний вихід (переможець уже додав).
    /// </para>
    /// </remarks>
    public async Task<int> MirrorAnchorRowsIntoInstanceAsync(
        TableInstanceRef instance, PeriodKey anchor, IReadOnlyCollection<string> presentRowKeys, int sheetDefId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(presentRowKeys);

        if (monthRouter is not { Enabled: true } || anchor.Value == instance.PeriodKey)
        {
            return 0;
        }

        // RS: Q-17 для копій аркуша — коміт 5 (зараз лише оригінал).
        if (instance.SheetCopyId is not null)
        {
            return 0;
        }

        var anchorInstanceId = await db.TableInstances
            .AsNoTracking()
            .OriginalOnly()
            .Where(t => t.PeriodKeyValue == anchor.Value && t.DocumentId == instance.DocumentId && t.TableDefId == instance.TableDefId)
            .Select(t => (long?)t.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (anchorInstanceId is not { } anchorId)
        {
            return 0;
        }

        var present = new HashSet<string>(presentRowKeys, StringComparer.Ordinal);
        var anchorRows = await db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == anchor.Value && r.TableInstanceId == anchorId && !r.IsDeleted)
            .OrderBy(r => r.Ordinal)
            .ThenBy(r => r.Id)
            .Select(r => new { r.RowKeyValue, r.Ordinal, r.RowDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (anchorRows.TrueForAll(r => present.Contains(r.RowKeyValue)))
        {
            return 0;
        }

        // R4: an approved month lacks every row added after its approval, so without this each opening would take the locks below
        // for nothing. The answer that counts is the one under the lock.
        if ((await SheetMonthApprovals
                .OfOriginalsAsync(db, instance.DocumentId, [sheetDefId], [instance.PeriodKey], ct)
                .ConfigureAwait(false)).Count > 0)
        {
            return 0;
        }

        // Закритий період не змінюється; екземпляр має бути в гарячій схемі (не заархівований).
        var viewState = await (
                from period in db.Periods.AsNoTracking()
                where period.PeriodKeyValue == instance.PeriodKey
                join document in db.Documents.AsNoTracking() on period.ProjectId equals document.ProjectId
                where document.Id == instance.DocumentId
                select (Domain.Enums.PeriodState?)period.State)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var hot = await db.TableInstances.AsNoTracking()
            .AnyAsync(t => t.PeriodKeyValue == instance.PeriodKey && t.Id == instance.TableInstanceId, ct)
            .ConfigureAwait(false);
        if (!hot || viewState is null or Domain.Enums.PeriodState.Closed)
        {
            return 0;
        }

        var created = 0;
        try
        {
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async token =>
                {
                    created = 0;
                    var gate = structureGate ?? new SheetEditGate(db);
                    await gate
                        .EnterStructureAsync(instance.DocumentId, exclusive: false, token)
                        .ConfigureAwait(false);

                    // P2-2: склад рядків поданого/затвердженого аркуша не змінюється (як `CreateRowHandler`).
                    var sheetStatus = await gate
                        .EnterEditAsync(instance.DocumentId, sheetDefId, new PeriodKey(instance.PeriodKey), token)
                        .ConfigureAwait(false);
                    if (sheetStatus is Domain.Enums.DocumentStatus.Submitted or Domain.Enums.DocumentStatus.Approved)
                    {
                        return;
                    }

                    // Під замком перечитати ВСІ ключі екземпляра (разом з м'яко видаленими): переможець гонитви
                    // міг уже додати, а видалений ключ не воскрешається.
                    var takenRows = await db.TableRows
                        .AsNoTracking()
                        .Where(r => r.PeriodKeyValue == instance.PeriodKey && r.TableInstanceId == instance.TableInstanceId)
                        .Select(r => new { r.RowKeyValue, r.IsDeleted })
                        .ToListAsync(token)
                        .ConfigureAwait(false);
                    var taken = takenRows.Select(r => r.RowKeyValue).ToHashSet(StringComparer.Ordinal);
                    var liveTaken = takenRows.Where(r => !r.IsDeleted).Select(r => r.RowKeyValue).ToHashSet(StringComparer.Ordinal);

                    // ✎ perf-doc93 (огляд #1079): живі рядки якоря, яких викликач НЕ бачив, а їх уже додав паралельний запит, —
                    // теж «нові для викликача»: інакше той, хто програв гонку, збирав би зріз зі складу, прочитаного до копії.
                    created = anchorRows.Count(r => !present.Contains(r.RowKeyValue) && liveTaken.Contains(r.RowKeyValue));
                    var toAdd = anchorRows.Where(r => !taken.Contains(r.RowKeyValue)).ToList();
                    if (toAdd.Count == 0)
                    {
                        return;
                    }

                    var utcNow = clock.UtcNow;
                    var firstRowId = await bulk.ReserveIdsAsync("doc.TableRowSeq", toAdd.Count, token).ConfigureAwait(false);
                    for (var i = 0; i < toAdd.Count; i++)
                    {
                        db.TableRows.Add(new TableRow(
                            new PeriodKey(instance.PeriodKey), firstRowId + i, instance.TableInstanceId,
                            RowKey.Create(toAdd[i].RowKeyValue), toAdd[i].Ordinal, utcNow, toAdd[i].RowDefId));
                    }

                    await db.SaveChangesAsync(token).ConfigureAwait(false);
                    created += toAdd.Count;
                },
                ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "UQ_TableRow_Key"))
        {
            // Переможець гонитви додав те саме; наша транзакція відкочена. Для викликача склад змінився — рядки, яких він
            // не бачив, тепер є (✎ perf-doc93, огляд #1079): він має перечитати склад.
            foreach (var entry in db.ChangeTracker.Entries<TableRow>().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }

            return anchorRows.Count(r => !present.Contains(r.RowKeyValue));
        }

        return created;
    }

    /// <inheritdoc />
    public async Task<TableInstanceRef> EnsureTableInstanceAsync(
        long documentId, int tableDefId, PeriodKey periodKey, CancellationToken ct)
    {
        async Task<TableInstanceRef?> FindAsync(CancellationToken token)
            => (await GetTableInstancesOfTableInYearAsync(documentId, tableDefId, periodKey.Year, token).ConfigureAwait(false))
                .FirstOrDefault(r => r.PeriodKey == periodKey.Value);

        if (await FindAsync(ct).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        try
        {
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async token =>
                {
                    await (structureGate ?? new SheetEditGate(db))
                        .EnterStructureAsync(documentId, exclusive: false, token)
                        .ConfigureAwait(false);

                    // Під замком перечитати: переможець гонитви міг уже створити.
                    if (await FindAsync(token).ConfigureAwait(false) is not null)
                    {
                        return;
                    }

                    await CreateInstancesCoreAsync(documentId, periodKey, [new InstanceTarget(tableDefId, null)], token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch (InstancesCreatedConcurrently)
        {
            // Переможець створив; наша транзакція відкочена.
        }

        return await FindAsync(ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-DOC-0404",
                $"Екземпляра таблиці {tableDefId} за період {periodKey.Value} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.tableInstance",
                    ["tableInstanceId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SheetPeriod>> SheetsOfFirstOpeningAsync(
        long documentId, int tableDefId, PeriodKey periodKey, CancellationToken ct)
        => permits is null
            ? Task.FromResult<IReadOnlyList<SheetPeriod>>([])
            : permits.MonthsToEnterAsync(documentId, periodKey, [tableDefId], ct);

    /// <summary>
    /// Заводить рядки щойно створених екземплярів за описами
    /// <c>cfg.RowDef</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Фіксована таблиця не мала жодного рядка НІКОЛИ (директива №09 `W8`
    /// п.2, `S-13`). Екземпляр створювався, колонки приходили, а рядків не
    /// будував ніхто: `doc.TableRow` заповнював лише `CreateRowAsync` — шлях
    /// «оператор додав рядок», який для `RowMode = Fixed` заборонений за
    /// побудовою. Тобто в таблицю, склад рядків якої заданий шаблоном,
    /// неможливо було ввести перше число.
    ///
    /// ⚠ Разом зі створенням екземпляра і ТІЄЮ Ж транзакцією: екземпляр без
    /// своїх рядків — саме той стан, який щойно описано, і залишати його
    /// досяжним хоч на мить означало б лишити дефект живим на шляху збою.
    ///
    /// ⚠ Ідемпотентність тримає та сама умова, що й для екземплярів: рядки
    /// заводяться лише для тих, кого щойно створили. Повторний виклик
    /// створює нуль екземплярів і, отже, нуль рядків.
    /// </remarks>
    private async Task MaterializeFixedRowsAsync(
        IReadOnlyList<(int TableDefId, long InstanceId)> instances,
        PeriodKey periodKey,
        DateTime utcNow,
        CancellationToken ct)
    {
        // RS: одна таблиця може мати кілька нових екземплярів (оригінал і копії аркуша) — рядки кожному.
        var tableDefIds = instances.Select(i => i.TableDefId).Distinct().ToList();

        var rowDefs = await db.RowDefs
            .AsNoTracking()
            .Where(r => tableDefIds.Contains(r.TableDefId) && !r.IsDeleted)
            .OrderBy(r => r.TableDefId)
            .ThenBy(r => r.Ordinal)
            .Select(r => new { r.Id, r.TableDefId, r.RowKeyValue, r.Ordinal })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rowDefs.Count == 0)
        {
            // Динамічна таблиця описів рядків не має — і це не порожнеча, а
            // її природа: рядки в ній заводить оператор.
            return;
        }

        var rows = (
                from i in instances
                join def in rowDefs on i.TableDefId equals def.TableDefId
                select (i.InstanceId, def))
            .ToList();

        var firstRowId = await bulk
            .ReserveIdsAsync("doc.TableRowSeq", rows.Count, ct)
            .ConfigureAwait(false);

        for (var i = 0; i < rows.Count; i++)
        {
            var (instanceId, def) = rows[i];

            db.TableRows.Add(new TableRow(
                periodKey,
                firstRowId + i,
                instanceId,
                RowKey.Create(def.RowKeyValue),
                def.Ordinal,
                utcNow,
                def.Id));
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> GetOrphanedRowIdsAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
        => await OrphanedRowIdsQuery(db, documentId, periodKey)
            .OrderBy(id => id)
            .Take(MaxOrphanReport)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, int>> GetTableDefIdsOfRowsAsync(
        IReadOnlyCollection<long> rowIds, PeriodKey periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        if (rowIds.Count == 0)
        {
            return new Dictionary<long, int>();
        }

        var ids = rowIds.Distinct().ToList();

        // ⚠ `PeriodKey` літералом на ОБОХ партиціонованих таблицях — той самий
        // урок, що в `OrphanedRowIdsQuery` нижче.
        return await db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value && ids.Contains(r.Id))
            .Join(db.TableInstances.AsNoTracking().Where(t => t.PeriodKeyValue == periodKey.Value),
                  r => r.TableInstanceId, t => t.Id, (r, t) => new { r.Id, t.TableDefId })
            .ToDictionaryAsync(x => x.Id, x => x.TableDefId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Екземпляри таблиць документа в одному періоді.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <returns>Незавершений запит; проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⚠ <c>doc.TableInstance</c> партиціонована так само, як <c>doc.TableRow</c>
    /// (<c>07-partition-tables.sql:50</c>), і її кластерний ключ теж
    /// <c>(PeriodKey, Id)</c> — тобто «дешевий довідник» вона лише на вигляд.
    /// </remarks>
    public static IQueryable<TableInstance> TableInstancesQuery(
        EcrDbContext db, long documentId, PeriodKey periodKey)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.TableInstances
            .AsNoTracking()
            .Where(t => t.PeriodKeyValue == periodKey.Value && t.DocumentId == documentId);
    }

    /// <summary>
    /// Екземпляри таблиць за <c>Id</c>, коли період викликачеві НЕвідомий
    /// (<c>WR-05</c>/O3).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceIds">Ідентифікатори екземплярів.</param>
    /// <returns>Незавершений запит; з'єднання й проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⛔ Кластерний ключ <c>doc.TableInstance</c> — <c>(PeriodKey, Id)</c>, і
    /// всі її індекси вирівняні по <c>ps_ByPeriodKey</c>
    /// (<c>07-partition-tables.sql</c> падає з <c>THROW 50031</c> на
    /// невирівняному). Предикат лише за <c>Id</c> тому читає ВЕСЬ індекс у
    /// всіх партиціях: замір I2 — 1 984 логічних читання і ~135 мс ЦП на
    /// кожен <c>GET</c> зрізу (<c>docs/build/perf/I2-annual-recalc-2026-09-29.md</c>).
    ///
    /// <para>Період тут узяти нізвідки — саме цей запит його й визначає. Тому
    /// ключ партиції береться з множини ВСІХ періодів (<c>doc.Period</c> —
    /// десятки рядків): <c>PeriodKey IN (SELECT PeriodKey FROM doc.Period)</c>
    /// дає оптимізатору зовнішній цикл по періодах і рівність за обома
    /// стовпцями ключа, тобто по одному seek на партицію замість скану.
    /// Заміряно на <c>EcrPerfI2</c> (349 560 екземплярів, 24 партиції):
    /// 48 читань замість 1 984.</para>
    ///
    /// ⚠ Екземпляр, чийого періоду немає в <c>doc.Period</c>, цей запит НЕ
    /// знайде. Щоб результат лишився тим самим, що й до O3, викликачі ходять
    /// через <see cref="FindTableInstancesAsync{TResult}"/>, яка для таких
    /// (і для неіснуючих) <c>Id</c> повторює колишній пошук без ключа.
    /// </remarks>
    /// <param name="tables">Where the instances are read, with a hint of the caller; <c>null</c> - the table itself.</param>
    public static IQueryable<TableInstance> TableInstancesByIdQuery(
        EcrDbContext db, IReadOnlyCollection<long> tableInstanceIds, IQueryable<TableInstance>? tables = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        return (tables ?? db.TableInstances)
            .AsNoTracking()
            .Where(t => db.Periods.Select(p => p.PeriodKeyValue).Contains(t.PeriodKeyValue)
                        && tableInstanceIds.Contains(t.Id));
    }

    /// <summary>
    /// Екземпляри таблиць за <c>Id</c>, коли період викликачеві ВІДОМИЙ (O3b).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceIds">Ідентифікатори екземплярів.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <returns>Незавершений запит; з'єднання й проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⛔ Рівність за обома стовпцями кластерного ключа <c>(PeriodKey, Id)</c> —
    /// один seek в одній партиції. Замір на <c>EcrPerfI2</c> (зріз 2 088
    /// комірок): 2 читання <c>doc.TableInstance</c> замість 1 984, ЦП запиту
    /// 6 мс замість 101. Для пакета це ще й єдиний дешевий шлях:
    /// <see cref="TableInstancesByIdQuery"/> на 90 <c>Id</c> робить 24 × 90
    /// seek'ів (4 321 читання) — дорожче за скан, який він мав прибрати.
    /// </remarks>
    /// <param name="tables">Where the instances are read, with a hint of the caller; <c>null</c> - the table itself.</param>
    public static IQueryable<TableInstance> TableInstancesInPeriodQuery(
        EcrDbContext db, IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, IQueryable<TableInstance>? tables = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        return (tables ?? db.TableInstances)
            .AsNoTracking()
            .Where(t => t.PeriodKeyValue == periodKey.Value && tableInstanceIds.Contains(t.Id));
    }

    /// <summary>
    /// Екземпляри таблиць за <c>Id</c>: спершу з ключем партиції
    /// (<see cref="TableInstancesByIdQuery"/>), для незнайдених — колишнім
    /// пошуком без ключа.
    /// </summary>
    /// <typeparam name="TResult">Проєкція викликача.</typeparam>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceIds">Ідентифікатори; без повторів.</param>
    /// <param name="shape">З'єднання й проєкція поверх екземплярів.</param>
    /// <param name="idOf">Ідентифікатор екземпляра в проєкції.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Знайдені рядки — той самий набір, що й запит без ключа.</returns>
    /// <remarks>
    /// ⚠ Другий запит — не оптимізація, а гарантія еквівалентності: він
    /// виконується лише тоді, коли першого не вистачило (неіснуючий <c>Id</c>
    /// → 404, або період без рядка в <c>doc.Period</c>), і коштує рівно
    /// стільки, скільки весь пошук коштував до O3. На робочому шляху —
    /// жодного разу.
    /// </remarks>
    internal static async Task<List<TResult>> FindTableInstancesAsync<TResult>(
        EcrDbContext db,
        IReadOnlyCollection<long> tableInstanceIds,
        Func<IQueryable<TableInstance>, IQueryable<TResult>> shape,
        Func<TResult, long> idOf,
        CancellationToken ct)
    {
        var found = await shape(TableInstancesByIdQuery(db, tableInstanceIds))
            .ToListAsync(ct).ConfigureAwait(false);

        var seen = found.Select(idOf).ToHashSet();
        var missing = tableInstanceIds.Where(id => !seen.Contains(id)).ToList();
        if (missing.Count == 0)
        {
            return found;
        }

        found.AddRange(await shape(db.TableInstances.AsNoTracking().Where(t => missing.Contains(t.Id)))
            .ToListAsync(ct).ConfigureAwait(false));

        return found;
    }

    /// <summary>Осиротілі рядки документа в одному періоді.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <returns>Незавершений запит ідентифікаторів рядків.</returns>
    /// <remarks>
    /// ⛔ <c>PeriodKey</c> був лише на <c>doc.TableRow</c>; підзапит екземплярів
    /// ішов за самим <c>DocumentId</c> — тобто по всіх партиціях
    /// <c>doc.TableInstance</c>. Помітити це важче, ніж у сусідніх запитах:
    /// зовнішня частина предикат має, і на перший погляд запит «з періодом».
    /// Саме тому перевіряється ЗГЕНЕРОВАНИЙ SQL, де видно кожну з двох таблиць
    /// окремо, а не текст джерела, де достатньо одного збігу слова
    /// <c>PeriodKeyValue</c>, щоб сторож по тексту заспокоївся.
    /// </remarks>
    public static IQueryable<long> OrphanedRowIdsQuery(
        EcrDbContext db, long documentId, PeriodKey periodKey)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value && r.IsOrphaned && !r.IsDeleted)
            .Join(TableInstancesQuery(db, documentId, periodKey),
                  r => r.TableInstanceId, t => t.Id, (r, _) => r.Id);
    }

    /// <summary>
    /// Скільки осиротілих рядків показувати.
    /// </summary>
    /// <remarks>
    /// Подання блокує вже перший — решта потрібна лише щоб людина побачила
    /// масштаб. Повний перелік на зламаному реєстрі був би десятками тисяч
    /// рядків, які ніхто не читатиме.
    /// </remarks>
    private const int MaxOrphanReport = 200;
}
