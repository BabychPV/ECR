// src/Ecr.Infrastructure/Persistence/TableFillStore.cs

using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Заповненість таблиць документа — двома згрупованими запитами (<c>BE-10</c>); при Q-17 з увімкненим прапором — ще
/// одним (комірки колонок чужих власників).
/// </summary>
/// <remarks>
/// ⛔ <b>Set-based, не по таблиці.</b> Документ має ~91 таблицю; запит на
/// кожну — це 91 похід у базу там, де бюджет усієї відповіді 150 мс. Той
/// самий урок уже записаний над <c>ICellStore.ReadSlicesAsync</c> (<c>Q-165</c>)
/// і <c>IRowStore.GetRowIdsBatchAsync</c> (<c>Q-168</c>).
///
/// ⛔ <b><c>PeriodKey</c> літералом у предикаті КОЖНОЇ з трьох таблиць</b>, а
/// не лише через кореляцію join'а (урок <c>WR-05</c>). <c>doc.CellValue</c> і
/// <c>doc.TableRow</c> лежать на <c>ps_ByPeriodKey</c>, їхні кластерні ключі
/// починаються з <c>PeriodKey</c>, і жодного індексу з іншим стовпцем попереду
/// немає (<c>07-partition-tables.sql</c> падає <c>THROW 50031</c>, якщо такий
/// з'явиться). Запит без цього предиката іде по всіх партиціях.
///
/// ⚠ Запитів саме ДВА, і другий не зайвий. Один іде по
/// <c>doc.CellValue</c> — це і є «один set-based запит» вимоги. Другий іде
/// по <c>doc.TableRow</c> і потрібен тому, що <b>порожній рядок не має
/// жодної комірки</b> (<c>ФВ-3.8</c>): таблиця, у яку ще нічого не ввели,
/// у перший запит не потрапляє взагалі, і знаменник «скільки має заповнити
/// людина» з нього не дістати. Злити їх у <c>LEFT JOIN</c> можна, але тоді
/// обидва агрегати рахуються над декартовим добутком рядків і комірок, і
/// <c>COUNT(DISTINCT)</c> коштує дорожче за другий похід.
/// </remarks>
public sealed partial class TableFillStore(
    EcrDbContext db,
    IMonthColumnRouter? router = null,
    IMetadataCache? metadata = null) : ITableFillStore
{
    // ⚠ Q-17: `router`/`metadata` необов'язкові з тієї ж причини, що й `archive` у NormalizedCellStore — тести
    // будують `new TableFillStore(db)`. `null` або вимкнений прапор = рахунок як до Q-17 (жодного додаткового запиту).
    /// <inheritdoc />
    public async Task<IReadOnlyList<TableFillCounts>> GetFillCountsAsync(
        long documentId,
        PeriodKey periodKey,
        IReadOnlyCollection<int> computedColumnDefIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(computedColumnDefIds);

        var key = periodKey.Value;

        // ── 1. Рядки: знаменник ──────────────────────────────────────────
        // Рахуються ВСІ нерозмічені видаленими рядки екземпляра, навіть
        // повністю порожні: саме вони і є те, що людина має заповнити.
        // RS: заповненість — оригінали (копії не мають TableDefId-ключа): `SheetCopyId IS NULL`.
        //
        // ✎ perf-live-doc96: обидва агрегати — сирим SQL з OPTION (RECOMPILE). Розмір документа-періоду різниться на три
        // порядки (тестовий документ — 8 комірок, HSE401 — 150 тис. за місяць), а кешований план брав з'єднання за ПЕРШИМ
        // документом: на копії live той самий запит ішов 1,2–5 с у застосунку проти 0,1–0,4 с із планом під свій документ.
        // Компіляція — ~20 мс; запит один на відкриття статусу.
        //
        // All three statements of this class start from the tables of the document and name their indexes, so that the server can't
        // start from the rows of a month, which belong to all documents.
        //
        // A month of the archive is counted there, also when a part of it is live already: the same statement asks whose the month is.
        var rowCounts = await db.Database
            .SqlQueryRaw<TableRowCountRow>(
                "IF EXISTS (" + ArchivedDocumentMonth.Question + ")\n" + ArchivedRowCounts + """

                ELSE
                SELECT t.TableDefId, COUNT(*) AS [RowCount], MAX(t.Id) AS TableInstanceId, CAST(0 AS bit) AS IsArchived,
                       CAST(CASE WHEN EXISTS (SELECT 1 FROM wf.ApprovalState AS a JOIN wf.ApprovedLateColumn AS m ON m.ApprovalStateId = a.Id
                                               WHERE a.DocumentId = {0} AND a.PeriodKey >= {1} / 100 * 100 AND a.PeriodKey < {1} / 100 * 100 + 100)
                                 THEN 1 ELSE 0 END AS bit) AS HasLateColumns
                FROM [doc].[TableInstance] t WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                JOIN [doc].[TableRow] r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                  ON r.PeriodKey = {1} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
                WHERE t.SheetCopyId IS NULL AND t.DocumentId = {0} AND t.PeriodKey = {1}
                GROUP BY t.TableDefId
                OPTION (RECOMPILE, FORCE ORDER, LOOP JOIN);
                """,
                documentId,
                key)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rowCounts.Count == 0)
        {
            return [];
        }

        var archived = rowCounts[0].IsArchived;

        // R4: the counters are those of the page: an approved month counts the rows it was approved with.
        var late = await LateRowReader
            .OfInstancesAsync(
                db, router, [.. rowCounts.Select(r => r.TableInstanceId)], periodKey, Application.Security.LateRowsOf.Page, ct)
            .ConfigureAwait(false);
        var lateIds = late.Select(r => r.RowId).ToList();
        var lateOf = late.GroupBy(r => r.TableInstanceId).ToDictionary(g => g.Key, g => g.Count());
        var lateJson = System.Text.Json.JsonSerializer.Serialize(lateIds);

        // Nor does it count the columns the template got after the approval; the page of a year keeps them while a month is open. The first
        // statement said whether an approval of the year has any at all: almost no document has, and those send no command for them.
        IReadOnlyList<Application.Security.LateColumn> marked = rowCounts[0].HasLateColumns
            ? await LateColumnReader
                .OfInstancesAsync(db, [.. rowCounts.Select(r => r.TableInstanceId)], periodKey, Application.Security.LateRowsOf.Page, ct)
                .ConfigureAwait(false)
            : [];
        var lateColumns = marked
            .Where(c => c.IsLeftOut)
            .ToLookup(c => c.TableDefId, c => c.ColumnDefId);

        // ── 2. Комірки: чисельник ────────────────────────────────────────
        // ⚠ `IsEmpty` НЕ фільтрується: явна порожнеча (`R-B4`) — це
        // відповідь людини, а не її відсутність. `IsCalculated` фільтрується
        // — це відповідь перерахунку.
        //
        // ⛔ Обчислювані колонки відсікаються ТУТ, у пам'яті, а не в SQL.
        // `NOT IN (@p1…@pN)` перевіряється на КОЖНІЙ із ~170 тис. комірок
        // документа-періоду: на стенді 2 млн рядків це 340–470 мс CPU проти
        // 190–250 мс із групуванням за колонкою (ключовий стовпець, сотні
        // груп) — і ще окремий план на кожну довжину списку.
        //
        // ⛔ PeriodKey — у предикаті КОЖНОЇ з трьох таблиць (WR-05).
        var filledByColumn = await (archived ? ArchivedFillAsync(documentId, key, lateJson, ct) : db.Database
            .SqlQuery<ColumnFillRow>($"""
                SELECT t.TableDefId, c.ColumnDefId, COUNT(*) AS FilledCells
                FROM [doc].[TableInstance] t WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                INNER LOOP JOIN [doc].[TableRow] r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                  ON r.PeriodKey = {key} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
                LEFT HASH JOIN (SELECT CAST(x.[value] AS bigint) AS Id FROM OPENJSON({lateJson}) x) late ON late.Id = r.Id
                INNER LOOP JOIN [doc].[CellValue] c WITH (FORCESEEK (IX_CellValue_Fill (PeriodKey, TableRowId)))
                  ON c.PeriodKey = {key} AND c.TableRowId = r.Id AND c.IsCalculated = 0
                WHERE t.SheetCopyId IS NULL AND t.DocumentId = {documentId} AND t.PeriodKey = {key} AND late.Id IS NULL
                GROUP BY t.TableDefId, c.ColumnDefId
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct))
            .ConfigureAwait(false);

        HashSet<int> excluded = [.. computedColumnDefIds, .. lateColumns.SelectMany(t => t)];

        // ── 2a. Q-17: комірки колонок чужих власників ─────────────────────
        // Введені значення місячного стовпця m / не-місячного стовпця живуть в екземплярі власника, а не перегляду.
        // Фізичні (застарілі) копії таких колонок у перегляді НЕ рахуються — замість них рахуються непорожні комірки
        // власників, приєднані до живих рядків перегляду за RowKey, інакше відсоток заповнення падав би.
        var foreignFilled = await ForeignFilledAsync(
                documentId, periodKey, excluded, [.. rowCounts.Select(r => r.TableDefId)], lateIds, archived, ct)
            .ConfigureAwait(false);

        var filledByTable = filledByColumn
            .Where(x => !excluded.Contains(x.ColumnDefId)
                        && !foreignFilled.ForeignColumns.Contains((x.TableDefId, x.ColumnDefId)))
            .GroupBy(x => x.TableDefId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.FilledCells));

        foreach (var (tableDefId, cells) in foreignFilled.FilledByTable)
        {
            filledByTable[tableDefId] = filledByTable.GetValueOrDefault(tableDefId) + cells;
        }

        return
        [
            .. rowCounts.Select(r => new TableFillCounts(
                r.TableDefId,
                r.RowCount - lateOf.GetValueOrDefault(r.TableInstanceId),
                filledByTable.GetValueOrDefault(r.TableDefId))
            {
                LeftOutColumns = [.. lateColumns[r.TableDefId]],
            }),
        ];
    }

    /// <summary>
    /// Q-17: entered cells in the months that own a column, of the rows that are alive in the viewed month (joined by row key),
    /// counted by table, column and owner period.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Viewed period.</param>
    /// <param name="owners">Tables with the periods that own columns of theirs. Another column of such a period is counted too: the caller picks.</param>
    /// <param name="lateRowIds">R4: rows of the viewed month that are not counted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The order of the joins is the order of the text and every index is named. With a free choice the server read the rows of all
    /// documents of the year even in its good plan, and once 92,177 pages instead of about 2,400 (batch 16, 24.12). The cost here is
    /// that of the document alone: its rows in the viewed month, its rows in the owner months, and one range of
    /// IX_CellValue_Fill for each of those. No list of columns in the statement: it made one seek per row and column (P1-1).
    /// </remarks>
    internal static async Task<List<ForeignFillRow>> ForeignFillAsync(
        EcrDbContext db,
        long documentId,
        PeriodKey periodKey,
        IReadOnlyCollection<(int TableDefId, int PeriodKey)> owners,
        IReadOnlyCollection<long> lateRowIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(owners);
        ArgumentNullException.ThrowIfNull(lateRowIds);

        var key = periodKey.Value;
        var tablesJson = System.Text.Json.JsonSerializer.Serialize(owners.Select(o => o.TableDefId).Distinct());
        var ownersJson = System.Text.Json.JsonSerializer.Serialize(
            owners.Distinct().Select(o => new { t = o.TableDefId, p = o.PeriodKey }));
        var lateJson = System.Text.Json.JsonSerializer.Serialize(lateRowIds);

        return await db.Database
            .SqlQuery<ForeignFillRow>($"""
                SELECT i.TableDefId, c.ColumnDefId, c.PeriodKey AS OwnerPeriodKey, COUNT(*) AS FilledCells
                FROM (SELECT CAST(x.[value] AS int) AS TableDefId FROM OPENJSON({tablesJson}) x) t
                INNER LOOP JOIN [doc].[TableInstance] i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                  ON i.PeriodKey = {key} AND i.DocumentId = {documentId} AND i.TableDefId = t.TableDefId AND i.SheetCopyId IS NULL
                INNER LOOP JOIN [doc].[TableRow] v WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                  ON v.PeriodKey = {key} AND v.TableInstanceId = i.Id AND v.IsDeleted = 0
                LEFT HASH JOIN (SELECT CAST(x.[value] AS bigint) AS Id FROM OPENJSON({lateJson}) x) late ON late.Id = v.Id
                INNER HASH JOIN (
                    OPENJSON({ownersJson}) WITH (TableDefId int '$.t', PeriodKey int '$.p') m
                    INNER LOOP JOIN [doc].[TableInstance] o WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                      ON o.PeriodKey = m.PeriodKey AND o.DocumentId = {documentId} AND o.TableDefId = m.TableDefId AND o.SheetCopyId IS NULL
                    INNER LOOP JOIN [doc].[TableRow] r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                      ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id AND r.IsDeleted = 0
                ) ON o.TableDefId = i.TableDefId AND r.RowKey = v.RowKey
                INNER LOOP JOIN [doc].[CellValue] c WITH (FORCESEEK (IX_CellValue_Fill (PeriodKey, TableRowId)))
                  ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsCalculated = 0
                WHERE late.Id IS NULL
                GROUP BY i.TableDefId, c.ColumnDefId, c.PeriodKey
                OPTION (MAXDOP 1)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Q-17: чисельник по колонках із чужими власниками; без прапора/метаданих — порожньо БЕЗ звернень до бази.</summary>
    private async Task<ForeignFill> ForeignFilledAsync(
        long documentId,
        PeriodKey periodKey,
        HashSet<int> excluded,
        IReadOnlyCollection<int> liveTableDefIds,
        IReadOnlyCollection<long> lateRowIds,
        bool archived,
        CancellationToken ct)
    {
        if (router is not { Enabled: true } || metadata is null || liveTableDefIds.Count == 0)
        {
            return ForeignFill.None;
        }

        // ✎ B2 (A-2): знімок — версії ПЕРІОДУ: після переносу «з місяця X» екземпляри періоду < X лежать на таблицях старої
        // версії (інші Id), і знімок чинної версії їх не знаходив — колонки з чужим власником не рахувались.
        var document = await router.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (document is null)
        {
            return ForeignFill.None;
        }

        var snapshot = await metadata.GetAsync(document.TemplateVersionId, ct).ConfigureAwait(false);
        var live = liveTableDefIds.ToHashSet();

        // (таблиця, колонка) → період власника — лише введені колонки (обчислювані/readonly вже в `excluded`).
        var owners = new Dictionary<(int TableDefId, int ColumnDefId), int>();
        foreach (var sheet in snapshot.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => live.Contains(t.Id) && router.AppliesToTable(t)))
            {
                var foreign = await router.ForeignColumnsAsync(document, table, periodKey, ct).ConfigureAwait(false);
                foreach (var column in foreign.Where(f => !excluded.Contains(f.Column.Id)))
                {
                    owners[(table.Id, column.Column.Id)] = column.OwnerPeriod.Value;
                }
            }
        }

        if (owners.Count == 0)
        {
            return ForeignFill.None;
        }

        // One statement for all owner periods. Which column belongs to which period is decided here, in memory.
        List<(int TableDefId, int PeriodKey)> ownerMonths =
            [.. owners.Where(o => o.Value != periodKey.Value).Select(o => (o.Key.TableDefId, o.Value)).Distinct()];
        var rows = await (archived
                ? ArchivedForeignFillAsync(documentId, periodKey.Value, ownerMonths, lateRowIds, ct)
                : ForeignFillAsync(db, documentId, periodKey, ownerMonths, lateRowIds, ct))
            .ConfigureAwait(false);

        var filled = rows
            .Where(r => owners.TryGetValue((r.TableDefId, r.ColumnDefId), out var owner) && owner == r.OwnerPeriodKey)
            .GroupBy(r => r.TableDefId)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.FilledCells));

        return new ForeignFill([.. owners.Keys], filled);
    }

    private sealed record ForeignFill(
        HashSet<(int TableDefId, int ColumnDefId)> ForeignColumns, Dictionary<int, int> FilledByTable)
    {
        public static ForeignFill None { get; } = new([], []);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PeriodAccessRuleDef>> GetPeriodAccessRulesAsync(
        int templateVersionId, CancellationToken ct)
        => await db.PeriodAccessRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
}

/// <summary>✎ perf-live-doc96: рядок знаменника заповненості (живі рядки таблиці).</summary>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="RowCount">Скільки живих рядків.</param>
/// <param name="TableInstanceId">Table instance; an original has one per month.</param>
/// <param name="IsArchived">The month is the archive's and its rows were counted there; the same for every table of a month.</param>
/// <param name="HasLateColumns">An approval of the document in the year has late columns, or (archive) it was not asked; the same for every table.</param>
public sealed record TableRowCountRow(int TableDefId, int RowCount, long TableInstanceId, bool IsArchived, bool HasLateColumns);

/// <summary>✎ perf-live-doc96: рядок чисельника заповненості (введені комірки колонки).</summary>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="FilledCells">Скільки введених комірок.</param>
public sealed record ColumnFillRow(int TableDefId, int ColumnDefId, int FilledCells);

/// <summary>Група результату <see cref="TableFillStore.ForeignFillAsync"/>: заповнені комірки колонки власника.</summary>
public sealed class ForeignFillRow
{
    /// <summary>Таблиця.</summary>
    public int TableDefId { get; init; }

    /// <summary>Колонка.</summary>
    public int ColumnDefId { get; init; }

    /// <summary>Період екземпляра-власника.</summary>
    public int OwnerPeriodKey { get; init; }

    /// <summary>Скільки непорожніх введених комірок.</summary>
    public int FilledCells { get; init; }
}