// src/Ecr.Infrastructure/Persistence/WaitingValueStore.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IWaitingValueStore"/> over <c>ext.WaitingCellValue</c>.</summary>
/// <remarks>Nothing is tracked: the jobs that write source values keep changes of their own in the same context.</remarks>
public sealed class WaitingValueStore(EcrDbContext db) : IWaitingValueStore
{
    /// <summary>Cells as JSON: <c>k</c> period, <c>i</c> instance, <c>r</c> row, <c>c</c> column, <c>o</c> origin.</summary>
    private const string CellsFromJson = """
        OPENJSON(@cells) WITH (PeriodKey int '$.k', TableInstanceId bigint '$.i', RowKey nvarchar(100) '$.r',
                               ColumnDefId int '$.c', Origin tinyint '$.o')
        """;

    /// <summary>The waiting values of the asked cells, each by its key.</summary>
    public const string ReadSql = $"""
        SELECT w.PeriodKey, w.TableInstanceId, w.RowKey, w.ColumnDefId, w.Origin, w.DocumentId, w.TableDefId, w.Value, w.Reason,
               w.BlockersJson, w.SourceEntityId, w.MapId, w.Since, w.LastSeenAt, w.LeftAt, w.LeftByUserId, w.LeftApproved, w.RowVersion,
               w.BlockersHash
          FROM (SELECT DISTINCT PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin FROM {CellsFromJson}) AS c
          JOIN ext.WaitingCellValue AS w
            ON w.PeriodKey = c.PeriodKey AND w.TableInstanceId = c.TableInstanceId AND w.RowKey = c.RowKey
           AND w.ColumnDefId = c.ColumnDefId AND w.Origin = c.Origin
        """;

    /// <summary>The value of the line and that of the source are the same, letter by letter, two empty ones included.</summary>
    private const string SameValue = "EXISTS (SELECT t.Value COLLATE Latin1_General_BIN2 INTERSECT SELECT s.Value COLLATE Latin1_General_BIN2)";

    /// <summary>
    /// Records the months of the sets of blockers in <c>@sets</c> (<c>h</c> hash, <c>json</c> text, <c>kept</c> 0) that are not recorded yet, in the
    /// transaction that writes the values with these sets. A set found here stays locked against <see cref="ForgetSetsSql"/> until the end of
    /// it; runs that name the same set do not wait for each other, two that record a new one do.
    /// </summary>
    public const string RecordSetsSql = """
        UPDATE s
           SET kept = 1
          FROM @sets AS s
         WHERE EXISTS (SELECT 1 FROM ext.WaitingBlockerMonth AS k WITH (REPEATABLEREAD) WHERE k.BlockersHash = s.h);
        IF EXISTS (SELECT 1 FROM @sets WHERE kept = 0)
            INSERT INTO ext.WaitingBlockerMonth (BlockersHash, SheetDefId, CopyKey, PeriodKey)
            SELECT DISTINCT s.h, b.sheetDefId, ISNULL(b.copyId, 0), CAST(q.value AS int)
              FROM @sets AS s
             CROSS APPLY OPENJSON(s.json) WITH (sheetDefId int, copyId bigint, periods nvarchar(max) AS JSON) AS b
             CROSS APPLY OPENJSON(b.periods) AS q
             WHERE s.kept = 0
               AND NOT EXISTS (SELECT 1 FROM ext.WaitingBlockerMonth AS k WITH (UPDLOCK, HOLDLOCK) WHERE k.BlockersHash = s.h);
        """;

    /// <summary>
    /// Removes the sets no value names. The lock of the table comes first: it waits for the transactions that have found or recorded a set, so
    /// the statement after it sees their values.
    /// </summary>
    public const string ForgetSetsSql = """
        SET XACT_ABORT, NOCOUNT ON;
        BEGIN TRANSACTION;
        DECLARE @n int;
        SELECT @n = COUNT(*) FROM ext.WaitingBlockerMonth WITH (TABLOCKX, HOLDLOCK);
        DELETE k
          FROM ext.WaitingBlockerMonth AS k
         WHERE NOT EXISTS (SELECT 1 FROM ext.WaitingCellValue AS w WHERE w.BlockersHash = k.BlockersHash);
        COMMIT;
        """;

    /// <summary>
    /// Saves the values and the months of their blockers, in one transaction also where the caller has none. The decision of a person to leave the approved value stays only with the value it was about.
    /// <c>HOLDLOCK</c>: two runs may find the same new cell at once. An instance that is gone or belongs to another table by now takes
    /// nothing.
    /// </summary>
    public const string SaveSql = $"""
        SET XACT_ABORT, NOCOUNT ON;
        BEGIN TRANSACTION;
        DECLARE @sets TABLE (h binary(32) NOT NULL PRIMARY KEY, json nvarchar(max) NOT NULL, kept bit NOT NULL);
        INSERT INTO @sets (h, json, kept)
        SELECT CAST(HASHBYTES('SHA2_256', v.b) AS binary(32)), v.b, 0
          FROM (SELECT DISTINCT b FROM OPENJSON(@values) WITH (b nvarchar(max) '$.b')) AS v;
        {RecordSetsSql}
        MERGE ext.WaitingCellValue WITH (HOLDLOCK) AS t
        USING (SELECT v.PeriodKey, v.TableInstanceId, v.RowKey, v.ColumnDefId, v.Origin, v.DocumentId, v.TableDefId, v.Value, v.Reason,
                      v.BlockersJson, CAST(HASHBYTES('SHA2_256', v.BlockersJson) AS binary(32)) AS BlockersHash,
                      v.SourceEntityId, v.MapId, v.Since, v.LastSeenAt
                 FROM OPENJSON(@values)
                      WITH (PeriodKey int '$.k', TableInstanceId bigint '$.i', RowKey nvarchar(100) '$.r', ColumnDefId int '$.c',
                            Origin tinyint '$.o', DocumentId bigint '$.d', TableDefId int '$.t', Value nvarchar(max) '$.v',
                            Reason tinyint '$.w', BlockersJson nvarchar(max) '$.b', SourceEntityId int '$.s', MapId int '$.m',
                            Since datetime2(3) '$.f', LastSeenAt datetime2(3) '$.l') AS v
                 JOIN doc.TableInstance AS i
                   ON i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId AND i.TableDefId = v.TableDefId) AS s
           ON t.PeriodKey = s.PeriodKey AND t.TableInstanceId = s.TableInstanceId AND t.RowKey = s.RowKey
          AND t.ColumnDefId = s.ColumnDefId AND t.Origin = s.Origin
        WHEN MATCHED THEN UPDATE SET
             LeftAt = CASE WHEN {SameValue} THEN t.LeftAt END, LeftByUserId = CASE WHEN {SameValue} THEN t.LeftByUserId END,
             LeftApproved = CASE WHEN {SameValue} THEN t.LeftApproved END,
             Value = s.Value, Reason = s.Reason, BlockersJson = s.BlockersJson, BlockersHash = s.BlockersHash,
             SourceEntityId = s.SourceEntityId, MapId = s.MapId, Since = s.Since, LastSeenAt = s.LastSeenAt
        WHEN NOT MATCHED BY TARGET THEN
             INSERT (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason, BlockersJson,
                     BlockersHash, SourceEntityId, MapId, Since, LastSeenAt)
             VALUES (s.PeriodKey, s.TableInstanceId, s.RowKey, s.ColumnDefId, s.Origin, s.DocumentId, s.TableDefId, s.Value, s.Reason,
                     s.BlockersJson, s.BlockersHash, s.SourceEntityId, s.MapId, s.Since, s.LastSeenAt);
        COMMIT;
        """;

    /// <summary>Notes that values still wait; a narrow update that raises <c>RowVersion</c>.</summary>
    public const string TouchSql = $"""
        UPDATE w
           SET LastSeenAt = @now
          FROM (SELECT DISTINCT PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin FROM {CellsFromJson}) AS c
          JOIN ext.WaitingCellValue AS w
            ON w.PeriodKey = c.PeriodKey AND w.TableInstanceId = c.TableInstanceId AND w.RowKey = c.RowKey
           AND w.ColumnDefId = c.ColumnDefId AND w.Origin = c.Origin;
        """;

    /// <summary>
    /// Lines written from now on have a higher row version, those of transactions still open included
    /// (<c>MIN_ACTIVE_ROWVERSION</c>, not <c>@@DBTS</c>).
    /// </summary>
    private const string MarkSql = "SELECT CAST(MIN_ACTIVE_ROWVERSION() AS bigint) AS Value";

    /// <summary>Removes settled values, except those a later run has found waiting.</summary>
    public const string ReleaseSql = $"""
        DELETE w
          FROM (SELECT DISTINCT PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin FROM {CellsFromJson}) AS c
          JOIN ext.WaitingCellValue AS w
            ON w.PeriodKey = c.PeriodKey AND w.TableInstanceId = c.TableInstanceId AND w.RowKey = c.RowKey
           AND w.ColumnDefId = c.ColumnDefId AND w.Origin = c.Origin
         WHERE CAST(w.RowVersion AS bigint) < @mark;
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<WaitingCellValue>> ReadAsync(IReadOnlyCollection<WaitingValueWrite> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);
        return await db.WaitingCellValues
            .FromSqlRaw(ReadSql, Json("@cells", Cells(writes, _ => true)))
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovedBlockerMonth>> ApprovedAsync(
        IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> sheetDefIds, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db, await db.NoneVersionIdsAsync(ct).ConfigureAwait(false))
            .Where(a => documentIds.Contains(a.DocumentId) && sheetDefIds.Contains(a.SheetDefId) && periodKeys.Contains(a.PeriodKey)
                        && a.Status == DocumentStatus.Approved)
            .Select(a => new ApprovedBlockerMonth(a.DocumentId, a.SheetDefId, a.SheetCopyId, a.PeriodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task SaveAsync(WaitingValuePlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // A removed value is replaced by an added one with the same key (another mapping brings it now), so the MERGE covers it.
        var values = plan.Added.Concat(plan.Changed)
            .Select(v => new
            {
                k = v.PeriodKey,
                i = v.TableInstanceId,
                r = v.RowKey,
                c = v.ColumnDefId,
                o = (byte)v.Origin,
                d = v.DocumentId,
                t = v.TableDefId,
                v = v.Value,
                w = (byte)v.Reason,
                b = v.BlockersJson,
                s = v.SourceEntityId,
                m = v.MapId,
                f = Iso(v.Since),
                l = Iso(v.LastSeenAt),
            })
            .ToList();
        if (values.Count > 0)
        {
            _ = await db.Database
                .ExecuteSqlRawAsync(SaveSql, [Json("@values", JsonSerializer.Serialize(values))], ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<int> TouchAsync(IReadOnlyCollection<WaitingValueWrite> writes, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);
        return await db.Database
            .ExecuteSqlRawAsync(
                TouchSql,
                [
                    Json("@cells", Cells(writes, o => o.Ending != WaitingCellResult.Settled)),
                    new SqlParameter("@now", SqlDbType.DateTime2) { Scale = 3, Value = utcNow },
                ],
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> MarkAsync(CancellationToken ct)
        => (await db.Database.SqlQueryRaw<long>(MarkSql).ToListAsync(ct).ConfigureAwait(false))[0];

    /// <inheritdoc />
    public async Task<long?> MarkIfWaitingAsync(int sourceEntityId, CancellationToken ct)
    {
        var mark = await db.Database
            .SqlQuery<long>($"""
                SELECT CAST(MIN_ACTIVE_ROWVERSION() AS bigint) AS Value
                 WHERE EXISTS (SELECT 1 FROM ext.WaitingCellValue AS w WHERE w.SourceEntityId = {sourceEntityId})
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return mark.Count == 0 ? null : mark[0];
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(IReadOnlyCollection<WaitingValueWrite> writes, long mark, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);
        _ = await db.Database
            .ExecuteSqlRawAsync(
                ReleaseSql,
                [
                    Json("@cells", Cells(writes, o => o.Ending == WaitingCellResult.Settled)),
                    new SqlParameter("@mark", SqlDbType.BigInt) { Value = mark },
                ],
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> LeaveAsync(IReadOnlyCollection<WaitingDecidedCell> cells, int userId, DateTime? leftAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var json = JsonSerializer.Serialize(cells.Select(c => new
        {
            k = c.Value.PeriodKey,
            i = c.Value.TableInstanceId,
            r = c.Value.RowKey,
            c = c.Value.ColumnDefId,
            o = (byte)c.Value.Origin,
            v = c.Value.Value,
            a = leftAt is null ? null : c.Approved,
        }));
        return await db.Database
            .ExecuteSqlRawAsync(
                LeaveSql,
                [
                    Json("@cells", json),
                    new SqlParameter("@at", SqlDbType.DateTime2) { Scale = 3, Value = (object?)leftAt ?? DBNull.Value },
                    new SqlParameter("@user", SqlDbType.Int) { Value = leftAt is null ? DBNull.Value : userId },
                ],
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The approved value a person has left (<c>w.LeftApproved</c>) still stands in the cell, by the rules of <c>WaitingValueText</c>.
    /// </summary>
    internal const string StillLeft = """
        EXISTS (
            SELECT 1
            FROM (SELECT 1 AS one) o
            LEFT JOIN (doc.TableRow lr
                       JOIN doc.CellValue lv ON lv.PeriodKey = lr.PeriodKey AND lv.TableRowId = lr.Id AND lv.IsEmpty = 0)
                   ON lr.PeriodKey = w.PeriodKey AND lr.TableInstanceId = w.TableInstanceId AND lr.RowKey = w.RowKey AND lr.IsDeleted = 0
                      AND lv.ColumnDefId = w.ColumnDefId
            WHERE (lv.TableRowId IS NULL AND w.LeftApproved IS NULL)
               OR lv.ValueRegistryEntryId = TRY_CAST(w.LeftApproved AS bigint)
               OR (lv.ValueRegistryEntryId IS NULL
                   AND (lv.ValueNumeric = TRY_CAST(w.LeftApproved AS decimal(34, 16))
                        OR lv.ValueDate = TRY_CONVERT(datetime2(3), w.LeftApproved, 126)
                        OR lv.ValueBool = CASE w.LeftApproved WHEN N'True' THEN 1 WHEN N'False' THEN 0 END
                        OR lv.ValueString = w.LeftApproved COLLATE Latin1_General_BIN2)))
        """;

    /// <summary>Ends the decisions of a document whose approved value is another now.</summary>
    public const string EndDecisionsSql = $"""
        UPDATE w
           SET LeftAt = NULL, LeftByUserId = NULL, LeftApproved = NULL
          FROM ext.WaitingCellValue AS w
         WHERE w.DocumentId = @document AND w.LeftAt IS NOT NULL AND NOT {StillLeft};
        """;

    /// <inheritdoc />
    public async Task EndDecisionsAsync(long documentId, CancellationToken ct)
        => _ = await db.Database
            .ExecuteSqlRawAsync(EndDecisionsSql, [new SqlParameter("@document", SqlDbType.BigInt) { Value = documentId }], ct)
            .ConfigureAwait(false);

    /// <summary>The decision of a person about the values he saw; a line whose value is another by now is not touched.</summary>
    public const string LeaveSql = $"""
        UPDATE t
           SET LeftAt = @at, LeftByUserId = @user, LeftApproved = s.Approved
          FROM OPENJSON(@cells) WITH (PeriodKey int '$.k', TableInstanceId bigint '$.i', RowKey nvarchar(100) '$.r', ColumnDefId int '$.c',
                                      Origin tinyint '$.o', Value nvarchar(max) '$.v', Approved nvarchar(max) '$.a') AS s
          JOIN ext.WaitingCellValue AS t
            ON t.PeriodKey = s.PeriodKey AND t.TableInstanceId = s.TableInstanceId AND t.RowKey = s.RowKey
           AND t.ColumnDefId = s.ColumnDefId AND t.Origin = s.Origin
         WHERE {SameValue};
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<WaitingCellValue>> ListAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => await db.WaitingCellValues
            .AsNoTracking()
            .Where(w => w.DocumentId == documentId && periodKeys.Contains(w.PeriodKey)
                        && db.TableInstances.Any(i => i.Id == w.TableInstanceId && i.PeriodKeyValue == w.PeriodKey))
            .OrderBy(w => w.PeriodKey).ThenBy(w => w.TableDefId).ThenBy(w => w.TableInstanceId).ThenBy(w => w.RowKey).ThenBy(w => w.ColumnDefId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    private static string Cells(IReadOnlyCollection<WaitingValueWrite> writes, Func<WaitingCellOutcome, bool> which)
        => JsonSerializer.Serialize(writes.SelectMany(w => w.Outcomes.Where(which).Select(o => new
        {
            k = w.PeriodKey,
            i = w.TableInstanceId,
            r = o.Cell.RowKey,
            c = o.Cell.ColumnDefId,
            o = (byte)w.Origin,
        })));

    private static SqlParameter Json(string name, string json) => new(name, SqlDbType.NVarChar, -1) { Value = json };

    private static string Iso(DateTime utc)
        => utc.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
}
