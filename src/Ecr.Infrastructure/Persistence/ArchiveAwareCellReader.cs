using System.Data;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Reads cells from the hot schema or from the archive — **transparently for the caller**.
/// </summary>
/// <remarks>
/// ⚠ The caller does not know where the data lies, and must not: the question "is
/// this year archived" has nothing to do with the question "what number is in
/// the cell". Shifting the choice onto the caller would mean that every read site
/// sooner or later forgets about the archive — and shows an empty report instead of
/// last year's.
/// <para>
/// ⛔ The choice is made **by project state**, not by date. "A year older than
/// two" is a guess: a project may be closed and not archived, or
/// archived early. The <c>doc.Project.Status</c> state and the runs of
/// <c>itg.ArchiveRun</c> tell this for certain.
/// </para>
/// </remarks>
public sealed class ArchiveAwareCellReader(EcrDbContext db)
{
    /// <summary>Whether the period has already been moved to the archive.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> IsArchivedAsync(int projectId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⚠ The last COMPLETED run that covered this period. A failed
        // run is not counted: it may have stopped at a previous partition, and
        // this period's data is still in the hot schema.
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

        // The direction of the LAST run decides: a year could be archived, then
        // restored for recalculation, then archived again.
        return archived == Domain.Entities.Integration.ArchiveRun.ToArchive;
    }

    /// <summary>
    /// Which of the instances found in the HOT schema currently lie in the archive according to the run log
    /// (the last completed run of their project and period — <c>ToArchive</c>).
    /// </summary>
    /// <param name="tableInstanceIds">Instances from the hot selection.</param>
    /// <param name="periodKeys">Periods of these instances (for partition elimination).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ V8-02 (Z6-01). A hot row does not prove that the year has already been restored: STEP 1 of
    /// <c>arc.usp_RestoreYear</c> commits batches separately (instances, rows, then cells), and a failure
    /// in the middle leaves part of the year in <c>doc.*</c>, the log — <c>Failed</c>, and <c>arc.*</c> — intact.
    /// Until then readers switched to the archive only on an empty hot selection and showed this part as
    /// complete data. The same criterion as <see cref="IsArchivedAsync"/> — in ONE query for the whole batch
    /// (the number of round trips does not grow with the number of tables).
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

    /// <summary>Reads the period's cells from where they currently lie.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<CellRecord>> ReadAsync(
        int projectId, long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        if (!await IsArchivedAsync(projectId, periodKey, ct).ConfigureAwait(false))
        {
            return await HotAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        }

        return await ArchivedAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
    }

    /// <summary>Cells from the hot schema.</summary>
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

        var cells = new List<CellRecord>();
        await foreach (var cell in query.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
        {
            cells.Add(Map(cell));
        }

        return cells;
    }

    /// <summary>
    /// Cells from the archive, all of them.
    /// </summary>
    /// <remarks>
    /// Read with raw SQL: <c>arc.*</c> is deliberately not in the EF model (the difference
    /// is physical — columnstore and a separate filegroup), and creating mirror
    /// entities would mean having two descriptions of one structure that would diverge.
    /// <para>
    /// ⛔ No row limit: a year table with months in columns has more than 200,000 cells, and a limit here lost the rest
    /// without a word. One statement, not pages: a year restored between two pages would leave a part of the table.
    /// The rows go from the reader straight into the result (<see cref="NormalizedCellStore.ReadSliceCommandAsync"/>),
    /// so the table is held once; it is also the mapping of the hot slice (<c>ArchivedRegistryValueReadTests</c>).
    /// </para>
    /// <para>
    /// ⛔ The joins are named, here and in <see cref="ReadArchivedSlicesAsync"/>: the rows first, then one scan of the month in the compressed
    /// table (<c>INDEX(1)</c>). Left to the server, it expected one cell, looked every cell of the month up one by one and scanned
    /// <c>arc.TableRow</c> for each: minutes for 200,000 cells.
    /// </para>
    /// </remarks>
    private async Task<List<CellRecord>> ArchivedAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var read = await NormalizedCellStore.ReadSliceCommandAsync(
                db,
                """
                SELECT r.TableInstanceId, c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId,
                       c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                       c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
                FROM arc.TableRow r
                INNER HASH JOIN arc.CellValue c WITH (INDEX(1))
                  ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.PeriodKey = @period
                WHERE r.TableInstanceId = @instance
                  AND r.PeriodKey = @period
                  AND r.IsDeleted = 0
                ORDER BY c.TableRowId, c.ColumnDefId
                """,
                [new SqlParameter("@instance", tableInstanceId), new SqlParameter("@period", periodKey.Value)],
                CommandSource.FromSqlQuery,
                byInstance: false,
                ct)
            .ConfigureAwait(false);

        return read.Cells;
    }

    /// <summary>The same for some rows: the rows first, then a seek per row, so a page does not cost as much as the table.</summary>
    private async Task<List<CellRecord>> ArchivedRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
        => (await NormalizedCellStore.ReadSliceCommandAsync(
                db,
                """
                SELECT r.TableInstanceId, c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId,
                       c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                       c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
                FROM (SELECT t.PeriodKey, t.Id, t.TableInstanceId
                      FROM arc.TableRow t
                      WHERE t.TableInstanceId = @instance AND t.PeriodKey = @period AND t.IsDeleted = 0
                        AND t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON(@rows) AS j)) r
                INNER LOOP JOIN arc.CellValue c WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId)))
                  ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                ORDER BY c.TableRowId, c.ColumnDefId
                """,
                [
                    new SqlParameter("@instance", tableInstanceId), new SqlParameter("@period", periodKey.Value),
                    new SqlParameter("@rows", SqlDbType.NVarChar, -1) { Value = System.Text.Json.JsonSerializer.Serialize(rowIds) },
                ],
                CommandSource.FromSqlQuery,
                byInstance: false,
                ct)
            .ConfigureAwait(false)).Cells;

    /// <summary>
    /// Slice cells from the archive by the instance identifier alone — without a
    /// period known in advance.
    /// </summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="rowIds">Only these rows (a page); <c>null</c> — every row.</param>
    /// <remarks>
    /// ⚠ Unlike <see cref="ReadAsync"/>, the caller here (F-13,
    /// <c>NormalizedCellStore.ReadSliceAsync</c>) does NOT know the <c>PeriodKey</c>:
    /// the hot path takes it from <c>doc.TableInstance</c> via a join, and that
    /// row is truncated together with the partition by the same
    /// <c>arc.usp_ArchiveYear</c> as <c>doc.CellValue</c>. So the period
    /// is read by a separate cheap query to <c>arc.TableInstance</c> before
    /// going into <c>arc.CellValue</c> — and the cell query itself ALREADY exists
    /// (<see cref="ArchivedAsync"/>), and there is no need to duplicate it here.
    /// </remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadArchivedSliceAsync(
        long tableInstanceId, CancellationToken ct, IReadOnlyCollection<long>? rowIds = null)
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

        var period = new PeriodKey(periodKeys[0]);
        return rowIds is null
            ? await ArchivedAsync(tableInstanceId, period, ct).ConfigureAwait(false)
            : await ArchivedRowsAsync(tableInstanceId, period, rowIds, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The same for several instances; an instance without a single row in the archive does not get into
    /// the result — the same contract as in
    /// <c>NormalizedCellStore.ReadSlicesAsync</c>.
    /// </summary>
    /// <remarks>
    /// ✎ P3: ONE query for the whole batch. Until then — <see cref="ReadArchivedSliceAsync"/>
    /// in a loop: <c>SELECT TOP 1 PeriodKey FROM arc.TableInstance</c> and a separate
    /// cell query for EACH instance, i.e. 2N round trips
    /// (<c>ArchivedSlicesQueryCountTests</c>: 6 for 3 and 24 for 12 instances).
    /// <para>
    /// ⚠ The result is the same as one-at-a-time: the instance's period — from
    /// <c>arc.TableInstance</c> (<c>MIN</c> — a deterministic choice where
    /// one-at-a-time <c>TOP (1)</c> without an order took any; <c>Id</c> comes from a
    /// sequence, so there is one row per instance); the same fields and the cell
    /// order; no row limit, as in one-at-a-time.
    /// </para>
    /// <para>
    /// ⚠ The list of identifiers — as one JSON parameter (<c>OPENJSON</c>), as in
    /// <c>MethodologyStore.GetCalculationFreshnessAsync</c>: there is no 2100
    /// parameter limit, nothing to portion.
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

        var read = await NormalizedCellStore.ReadSliceCommandAsync(
                db,
                """
                -- The months as values: with them the scans can leave the other months of the compressed tables out.
                DECLARE @from int, @to int;
                SELECT @from = MIN(t.PeriodKey), @to = MAX(t.PeriodKey)
                FROM arc.TableInstance t
                WHERE t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON(@ids) AS j);

                WITH ti AS (
                    SELECT t.Id, MIN(t.PeriodKey) AS PeriodKey
                    FROM arc.TableInstance t
                    WHERE t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON(@ids) AS j)
                    GROUP BY t.Id
                )
                SELECT ti.Id AS TableInstanceId, c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId,
                       c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                       c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
                FROM ti
                INNER HASH JOIN arc.TableRow r
                  ON r.TableInstanceId = ti.Id AND r.PeriodKey = ti.PeriodKey AND r.IsDeleted = 0 AND r.PeriodKey BETWEEN @from AND @to
                INNER HASH JOIN arc.CellValue c WITH (INDEX(1))
                  ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.PeriodKey BETWEEN @from AND @to
                ORDER BY ti.Id, c.TableRowId, c.ColumnDefId
                """,
                [new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = idsJson }],
                CommandSource.FromSqlQuery,
                byInstance: true,
                ct)
            .ConfigureAwait(false);
        var byInstance = read.ByInstance!;

        // The key order is the request order, as in the one-at-a-time loop.
        foreach (var tableInstanceId in tableInstanceIds)
        {
            if (byInstance.TryGetValue(tableInstanceId, out var cells) && cells.Count > 0)
            {
                result[tableInstanceId] = cells;
            }
        }

        return result;
    }

    /// <summary>The code of the table and the key of archived rows, by their ids; an id the archive does not hold is left out.</summary>
    /// <param name="documentId">Document of the rows: they are found through its tables, no index of the archive starts with the row id.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="rowIds">Rows.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<IReadOnlyList<LabelRow>> DescribeArchivedRowsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
        => await db.Database
            .SqlQuery<LabelRow>($"""
                SELECT r.Id AS RowId, td.Code AS TableCode, r.RowKey
                FROM arc.TableInstance t
                JOIN arc.TableRow r ON r.PeriodKey = {periodKey.Value} AND r.TableInstanceId = t.Id
                JOIN cfg.TableDef td ON td.Id = t.TableDefId
                WHERE t.PeriodKey = {periodKey.Value} AND t.DocumentId = {documentId}
                  AND r.Id IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON({System.Text.Json.JsonSerializer.Serialize(rowIds)}) j)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Document table instances from the archive for a period.</summary>
    /// <remarks>
    /// ⚠ Raw SQL, not LINQ: <c>arc.*</c> is deliberately not in the EF model (the same
    /// comment as on <see cref="ArchivedAsync"/>). A join to
    /// <c>doc.Document</c>/<c>doc.Project</c>, not to <c>arc.*</c> mirrors
    /// of these tables — they do not exist: the document and project are not archived, only
    /// table data (<c>12-archive-tables.sql</c>).
    /// </remarks>
    public Task<IReadOnlyList<TableInstanceRef>> ReadArchivedTableInstancesAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
        => ReadArchivedTableInstancesOfPeriodsAsync(documentId, [periodKey.Value], ct);

    /// <summary>The same for several months in one read, in the order: month, original before the copies, id.</summary>
    /// <remarks>
    /// The command takes the months as a range, and those between that are not asked for are left out here: joined to a list, the archive
    /// could be read again for each month of it (F100). The asked months are those of one year.
    /// </remarks>
    internal async Task<IReadOnlyList<TableInstanceRef>> ReadArchivedTableInstancesOfPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        if (periodKeys.Count == 0)
        {
            return [];
        }

        var (from, to) = (periodKeys.Min(), periodKeys.Max());
        var found = await db.Database
            .SqlQuery<TableInstanceRef>($"""
                SELECT t.Id AS TableInstanceId, t.DocumentId, t.TableDefId,
                       -- ✎ B74 P2: версія шкали ШАБЛОНУ документа напряму; NULL TemplateId — основний шаблон (як досі).
                       CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, t.PeriodKey)
                            ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, t.PeriodKey) END AS TemplateVersionId,
                       t.PeriodKey, t.SheetCopyId,
                       -- ✎ C-1: архівний період стану помилок формул не має (затверджений аркуш помилок не тримає).
                       CAST(0 AS bit) AS HasFormulaErrors,
                       d.ProjectId, d.CreatedByUserId AS DocumentOwnerUserId, CAST(NULL AS bit) AS HasLateColumns,
                       CAST(NULL AS bit) AS HasApprovedSheet
                FROM arc.TableInstance t
                JOIN doc.Document d ON d.Id = t.DocumentId
                WHERE t.DocumentId = {documentId} AND t.PeriodKey BETWEEN {from} AND {to}
                ORDER BY t.PeriodKey, t.SheetCopyId, t.Id
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. found.Where(t => periodKeys.Contains(t.PeriodKey))];
    }

    /// <summary>
    /// ✎ P6b (project-window §7a #5): table instances from the archive by identifiers — for
    /// <c>RowStore.ResolveTableInstancesAsync</c>, when the hot schema does not have the instance (the year was moved).
    /// </summary>
    /// <remarks>
    /// The same <see cref="TableInstanceRef"/> shape as <see cref="ReadArchivedTableInstancesAsync"/>; an identifier
    /// found in several archive periods — the smallest period (as in <see cref="ReadArchivedSlicesAsync"/>).
    /// Read-only <c>arc.TableInstance</c>.
    /// ⚠ F100: the joins are fixed. The archive has no index by number and the server expects one row of the list, so it read the whole
    /// archive again for each table that lies in it: 0.9 s of CPU for 83 numbers, now 4 ms.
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
                SELECT t.Id AS TableInstanceId, t.DocumentId, t.TableDefId,
                       CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, t.PeriodKey)
                            ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, t.PeriodKey) END AS TemplateVersionId,
                       t.PeriodKey, t.SheetCopyId,
                       CAST(0 AS bit) AS HasFormulaErrors,
                       d.ProjectId, d.CreatedByUserId AS DocumentOwnerUserId, CAST(NULL AS bit) AS HasLateColumns,
                       CAST(NULL AS bit) AS HasApprovedSheet
                FROM (SELECT a.Id, a.DocumentId, a.TableDefId, a.PeriodKey, a.SheetCopyId,
                             RANK() OVER (PARTITION BY a.Id ORDER BY a.PeriodKey) AS Nth
                        FROM (SELECT DISTINCT CAST(j.value AS bigint) AS Id FROM OPENJSON({idsJson}) AS j) AS asked
                       INNER HASH JOIN arc.TableInstance AS a ON a.Id = asked.Id) AS t
                INNER LOOP JOIN doc.Document AS d ON d.Id = t.DocumentId
                -- межа вибірки — перелік ідентифікаторів (`where` малими: так його бачить сторож правила 6)
                where t.Nth = 1
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Whether the document has at least one archived table instance in this period.</summary>
    /// <remarks>
    /// ⚠ A cheap <c>EXISTS</c> (<c>TOP (1)</c>), not the full
    /// <see cref="ReadArchivedTableInstancesAsync"/>: the caller
    /// (<c>RowStore.EnsureTableInstancesAsync</c>) wants only "archived or
    /// not", not the rows themselves.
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
    /// ✎ CALC-ENGINE-PERF 18.12 (step 6): whether the archive can hold anything for this period. In a recalculation job
    /// (<see cref="Application.Ports.CalculationJobCache.Current"/>) — ONE <c>EXISTS</c> over <c>arc.TableRow</c> per period per
    /// job, not an archive probe for every empty table instance; outside a job — <c>true</c> without a query (as it was: each
    /// probe asks the archive itself).
    /// </summary>
    /// <remarks>
    /// ⚠ A closed year is archived as a whole (F-13), and the recalculation of an archived period does not run concurrently with archiving, so the answer
    /// within one job is stable.
    /// </remarks>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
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

    /// <summary>Keys and ids of the live rows of archived tables, each table with its month, in the order of the ids.</summary>
    /// <param name="tables">Tables and their months; one the archive does not hold has no rows in the answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// One command, however many tables and months (F116): a year of a document was read in 996 of them. The list is one parameter, so it
    /// has no limit to be cut at.
    /// <para>
    /// ⛔ The join and the index are named: a seek for each asked table, in an index that holds all that is read here. The price follows the asked tables,
    /// some four pages each, not the archive. Left to the server, it expects a few rows and reads the archive again for each table. One pass over the
    /// compressed columns costs the same for two tables as for a year: beside 4 M rows 209 pages for a month where two tables take 16, and for the
    /// 996 tables of a year four times the CPU of the seeks. A column that the index does not hold must not be added: it is looked up in the compressed
    /// columns, row by row.
    /// </para>
    /// </remarks>
    internal async Task<ILookup<(int PeriodKey, long TableInstanceId), ArchivedRowKey>> ReadArchivedRowKeysAsync(
        IEnumerable<(int PeriodKey, long TableInstanceId)> tables, CancellationToken ct)
    {
        var asked = tables.Distinct().ToList();
        List<ArchivedRowKey> rows = [];
        if (asked.Count > 0)
        {
            var json = AskedTables(asked);
            rows = await db.Database
                .SqlQuery<ArchivedRowKey>($"""
                    SELECT r.PeriodKey, r.TableInstanceId, r.Id, r.RowKey
                    FROM OPENJSON({json}) WITH (p int '$.p', i bigint '$.i') AS asked
                    INNER LOOP JOIN arc.TableRow AS r WITH (FORCESEEK (IX_arc_TableRow_Instance (PeriodKey, TableInstanceId)))
                      ON r.PeriodKey = asked.p AND r.TableInstanceId = asked.i
                    WHERE r.IsDeleted = 0
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        return rows.OrderBy(r => r.Id).ToLookup(r => (r.PeriodKey, r.TableInstanceId));
    }

    /// <summary>The live rows of archived tables of one month with their mark of an orphan, in the order of their ids.</summary>
    /// <param name="tableInstanceIds">Tables; one the archive does not hold has no rows in the answer.</param>
    /// <param name="periodKey">The month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The mark is in no index, so several tables are one pass over the compressed columns of the month, with the join and the way in named; the parts
    /// with other months are left out. A single table has a command of its own, with the way in left to the server.
    /// </remarks>
    internal async Task<ILookup<long, ArchivedRow>> ReadArchivedRowsAsync(
        IEnumerable<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        var asked = tableInstanceIds.Distinct().ToList();
        List<ArchivedRow> rows;
        switch (asked.Count)
        {
            case 0:
                rows = [];
                break;
            case 1:
                rows = await RowsOfTableAsync(asked[0], periodKey.Value, ct).ConfigureAwait(false);
                break;
            default:
                var json = AskedTables(asked.Select(id => (periodKey.Value, id)));
                rows = await db.Database
                    .SqlQuery<ArchivedRow>($"""
                        SELECT r.TableInstanceId, r.Id, r.RowKey, r.IsOrphaned
                        FROM OPENJSON({json}) WITH (i bigint '$.i') AS asked
                        INNER HASH JOIN arc.TableRow AS r WITH (INDEX(1))
                          ON r.TableInstanceId = asked.i
                        WHERE r.PeriodKey = {periodKey.Value} AND r.IsDeleted = 0
                        """)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                break;
        }

        return rows.OrderBy(r => r.Id).ToLookup(r => r.TableInstanceId);
    }

    private static string AskedTables(IEnumerable<(int PeriodKey, long TableInstanceId)> tables)
        => System.Text.Json.JsonSerializer.Serialize(tables.Select(t => new { p = t.PeriodKey, i = t.TableInstanceId }));

    private Task<List<ArchivedRow>> RowsOfTableAsync(long tableInstanceId, int periodKey, CancellationToken ct)
        => db.Database
            .SqlQuery<ArchivedRow>($"""
                SELECT r.TableInstanceId, r.Id, r.RowKey, r.IsOrphaned
                FROM arc.TableRow r
                WHERE r.TableInstanceId = {tableInstanceId} AND r.PeriodKey = {periodKey}
                  AND r.IsDeleted = 0
                ORDER BY r.Id
                """)
            .ToListAsync(ct);

    /// <summary>Keys and row identifiers from the archive for one table instance.</summary>
    public async Task<IReadOnlyList<(string RowKey, long Id)>> ReadArchivedRowIdsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => [.. (await ReadArchivedRowKeysAsync([(periodKey.Value, tableInstanceId)], ct).ConfigureAwait(false))
            [(periodKey.Value, tableInstanceId)].Select(r => (r.RowKey, r.Id))];

    /// <summary>Row versions from the archive — always an empty string.</summary>
    /// <remarks>
    /// ⚠ <c>arc.TableRow</c> HAS NO <c>RowVersion</c> column
    /// (<c>12-archive-tables.sql</c>): the archive copies only the fields needed for
    /// reading data, not for optimistic write locking. Archived
    /// projects are not edited (<c>EditRules.cs</c>,
    /// <c>EditDenyReason.ProjectArchived</c>), so there is nobody to check the row version.
    /// An empty string is a deliberate default, not a forgotten column: it
    /// is NOT a valid Base64 <c>rowversion</c> (which is always 8 bytes and
    /// non-empty), so a <c>baseVersion</c> check on an archived row
    /// will fail explicitly rather than match by accident.
    /// </remarks>
    public async Task<IReadOnlyList<(string RowKey, string RowVersion)>> ReadArchivedRowVersionsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await ReadArchivedRowIdsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        return [.. rows.Select(r => (r.RowKey, string.Empty))];
    }

    /// <summary>The "orphaned" flags of archive rows — those that were there at archiving time.</summary>
    /// <remarks>
    /// Audit D4: <c>arc.TableRow.IsOrphaned</c> is a copy of <c>doc.TableRow.IsOrphaned</c>
    /// (<c>usp_ArchiveYear</c>), and unarchiving returns it back. Previously the column
    /// did not exist and a hard-coded <c>false</c> stood here — the archive view hid the mark
    /// that the hot one would show. The nightly <c>OrphanScanJob</c> does not touch the archive,
    /// so the value is "frozen" at archiving time.
    /// </remarks>
    public async Task<IReadOnlyList<(long Id, bool IsOrphaned)>> ReadArchivedOrphanFlagsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => [.. (await RowsOfTableAsync(tableInstanceId, periodKey.Value, ct).ConfigureAwait(false)).Select(r => (r.Id, r.IsOrphaned))];

    /// <summary>Brings a cell of the hot schema (<see cref="HotAsync"/>) to the contract shape.</summary>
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

    /// <summary>A cell in the shape in which it lies in the schema.</summary>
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
}

/// <summary>The key and the id of a row of an archived table. It has no version: the archive does not keep one, and nobody edits there.</summary>
internal sealed record ArchivedRowKey(int PeriodKey, long TableInstanceId, long Id, string RowKey);

/// <summary>A row of an archived table with its mark of an orphan.</summary>
internal sealed record ArchivedRow(long TableInstanceId, long Id, string RowKey, bool IsOrphaned);

/// <summary>A row as a person knows it: the code of its table and its key.</summary>
internal sealed record LabelRow(long RowId, string TableCode, string RowKey);
