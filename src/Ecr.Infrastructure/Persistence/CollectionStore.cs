using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICollectionStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// The source of truth for which intervals already have data is
/// <c>itg.CollectionCoverage</c>, not the <c>Watermark</c> in the schedule:
/// the watermark is an optimization, not state, and losing it must not cost data
/// (ER-I-03).
/// </remarks>
public sealed class CollectionStore(EcrDbContext db, IClock clock) : ICollectionStore, ISourceElementKeyStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> GetElementKeysAsync(int sourceEntityId, CancellationToken ct)
    {
        var rows = await db.SourceElementKeys.AsNoTracking()
            .Where(k => k.SourceEntityId == sourceEntityId)
            .Select(k => new { k.SourcePath, k.ElementId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            keys.TryAdd(row.SourcePath, row.ElementId);
        }

        return keys;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ <c>WHERE NOT EXISTS</c> + the unique <c>UQ_SourceElementKey</c>: an existing address is not overwritten, a repeat and a
    /// parallel run duplicate nothing (a uniqueness violation from a race, 2601/2627, is swallowed: the address has already been issued).
    /// </remarks>
    public async Task AddElementKeysAsync(int sourceEntityId, IReadOnlyCollection<SourceElementAddress> keys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var fresh = keys
            .Where(k => k.ElementId is not null && k.Path.Length <= SourceElementKey.MaxSourcePathLength)
            .DistinctBy(k => k.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var key in fresh)
        {
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                         INSERT INTO ext.SourceElementKey (SourceEntityId, SourcePath, ElementId)
                         SELECT {sourceEntityId}, {key.Path}, {key.ElementId}
                          WHERE NOT EXISTS (SELECT 1 FROM ext.SourceElementKey WITH (UPDLOCK, HOLDLOCK)
                                             WHERE SourceEntityId = {sourceEntityId} AND SourcePath = {key.Path});
                         """,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                // A parallel run issued the address first, so it already has an owner.
            }
        }
    }

    /// <inheritdoc />
    public Task<SourceEntity?> FindSourceEntityAsync(int sourceEntityId, CancellationToken ct)
        => db.SourceEntities.FirstOrDefaultAsync(e => e.Id == sourceEntityId && e.IsActive && e.DeletedAt == null, ct); // ✎ #1300: the recycle bin is not a target

    /// <inheritdoc />
    public Task<SourceEntity?> FindSourceEntityAnyStateAsync(int sourceEntityId, CancellationToken ct)
        => db.SourceEntities.FirstOrDefaultAsync(e => e.Id == sourceEntityId && e.DeletedAt == null, ct); // ✎ #1300: from the recycle bin only "Restore"

    /// <inheritdoc />
    public async Task<bool> CollectsNothingAsync(SourceEntity entity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return !IsReadAsPoints(entity.Kind, null)
               && entity.RegistryDefId is null
               && !await db.SourceEntities
                   .AnyAsync(e => e.Id == entity.Id
                                  && (db.EntityFieldMaps.Any(m => m.SourceEntityId == e.Id)
                                      || db.SourceEventMaps.Any(m => m.SourceEntityId == e.Id && m.IsActive)), ct)
                   .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> HasSyncedKeysAsync(int sourceEntityId, CancellationToken ct)
    {
        var entity = await db.SourceEntities.AsNoTracking()
            .Where(e => e.Id == sourceEntityId)
            .Select(e => new { e.DataSourceId, e.RegistryDefId })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return false;
        }

        if (entity.RegistryDefId is { } registryDefId
            && await (
                    from key in db.RegistryExternalKeys.AsNoTracking()
                    join entry in db.RegistryEntries.AsNoTracking() on key.RegistryEntryId equals entry.Id
                    where key.DataSourceId == entity.DataSourceId && entry.RegistryDefId == registryDefId
                    select key.Id)
                .AnyAsync(ct)
                .ConfigureAwait(false))
        {
            return true;
        }

        return await (
                from link in db.SourceEventLinks.AsNoTracking()
                join map in db.SourceEventMaps.AsNoTracking() on link.SourceEventMapId equals map.Id
                where map.SourceEntityId == sourceEntityId
                select link.Id)
            .AnyAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<DataSource?> FindDataSourceAsync(int dataSourceId, CancellationToken ct)
        => db.DataSources.FirstOrDefaultAsync(s => s.Id == dataSourceId && s.IsActive, ct);

    /// <inheritdoc />
    public async Task<long> StartRunAsync(
        int sourceEntityId,
        DateTime fromUtc,
        DateTime toUtc,
        bool isCatchUp,
        int? triggeredByUserId,
        CancellationToken ct)
    {
        var run = new CollectionRun(
            sourceEntityId, fromUtc, toUtc, isCatchUp, triggeredByUserId, clock.UtcNow);

        db.CollectionRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return run.Id;
    }

    /// <inheritdoc />
    public async Task FinishRunAsync(
        long collectionRunId,
        string status,
        int pointsRetrieved,
        string? errorMessage,
        CancellationToken ct)
    {
        var run = await db.CollectionRuns
            .FirstOrDefaultAsync(r => r.Id == collectionRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Collection run {collectionRunId} does not exist.");

        // ⚠ A source failure is also a COMPLETION, with a status and a code. A run that
        // stays "Running" forever looks like a long one: people wait for it instead of
        // looking at the source.
        run.Complete(status, pointsRetrieved, clock.UtcNow, errorMessage);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ An upsert by the NATURAL key, not an insert. Re-running the same
    /// range must not duplicate points (FR-11.3); this is what makes
    /// catch-up safe: otherwise every recovery after downtime
    /// would double the sum for the period.
    /// <para>
    /// ⛔ One set-based <c>MERGE</c> per batch, without the change tracker and without
    /// reading the existing points into memory (audit B4/P6). The previous form,
    /// "read the existing <c>Take(100 000)</c> → <c>Add</c> the rest →
    /// <c>SaveChanges</c>", had three paths to <c>UQ_RawDataPoint</c>, and
    /// each rejected the WHOLE batch:
    /// (a) a timestamp with <c>DateTime</c> precision (100 ns) did not find the stored
    /// <c>datetime2(3)</c>; (b) two points with the same timestamp in one batch
    /// (PI allows this): the second did not see the first; (c) above the ceiling of existing
    /// points the rest were not read and were inserted a second time. Now the database
    /// compares the key itself, the timestamp is normalized to milliseconds BEFORE the comparison, a batch duplicate
    /// is collapsed (the LAST point wins, as before, when a later
    /// <c>SetValue</c> overwrote an earlier one), and there is no read ceiling at all.
    /// </para>
    /// <para>
    /// ⚠ Parallel collection (a manual "collect now" next to a scheduled one, or Hours and Fuel
    /// of the same document) is serialized by <c>sp_getapplock</c> on the table (<see cref="RawPointLockResource"/>) in
    /// the BATCH transaction, not the run: the lock lives for milliseconds, two runs
    /// alternate by batches and do not wait for each other for hours, and the check-then-insert
    /// inside <c>MERGE</c> no longer has a race window. A lock in the job
    /// (<c>CollectionJob</c>) was NOT chosen: it would hold the connection for the whole
    /// run (up to 15 min) and would not protect other callers of the store.
    /// </para>
    /// </remarks>
    public async Task<int> UpsertRawPointsAsync(
        long collectionRunId,
        int sourceEntityId,
        IReadOnlyList<SourceDataPoint> points,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count == 0)
        {
            return 0;
        }

        // Likewise one query per batch, not per point: a batch has thousands of
        // points, but usually only a handful of source units (all points of one
        // source are usually in one unit); without this every point would pull
        // a separate SELECT to uom.Unit (N+1).
        var unitIds = await ResolveUnitsAsync(points, ct).ConfigureAwait(false);

        // ⛔ The value is stored IN THE SOURCE UNIT (FR-16.10, D-79). Converting
        // here would mean that a repeated recalculation from the archive gives a different
        // result if the unit mapping changed in the meantime, and no one
        // could say which number is correct.
        var rows = points.Select((point, ordinal) => new RawPointRow(
                ordinal,
                point.SourcePath,
                ToStoredPrecision(point.Timestamp).ToString(StoredTimestampFormat, CultureInfo.InvariantCulture),
                point.ValueNumeric?.ToString(CultureInfo.InvariantCulture),
                point.ValueString,
                point.SourceUnitSymbol is not null && unitIds.TryGetValue(point.SourceUnitSymbol, out var unitId)
                    ? unitId
                    : null,
                point.Quality))
            .ToList();

        var written = new SqlParameter("@written", SqlDbType.Int) { Direction = ParameterDirection.Output };

        await db.Database
            .ExecuteSqlRawAsync(
                UpsertRawPointsSql,
                [
                    new SqlParameter("@points", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(rows) },
                    new SqlParameter("@entity", SqlDbType.Int) { Value = sourceEntityId },
                    new SqlParameter("@run", SqlDbType.BigInt) { Value = collectionRunId },
                    new SqlParameter("@retrievedAt", SqlDbType.DateTime2) { Scale = 3, Value = clock.UtcNow },
                    new SqlParameter("@resource", SqlDbType.NVarChar, 255)
                    {
                        Value = RawPointLockResource,
                    },
                    written,
                ],
                ct)
            .ConfigureAwait(false);

        return written.Value is int count ? count : 0;
    }

    /// <summary>Precision of <c>ext.RawDataPoint.Timestamp</c> is <c>datetime2(3)</c>, i.e. milliseconds.</summary>
    /// <remarks>
    /// ⚠ TRUNCATION, not rounding: this is how <c>SqlClient</c> writes a
    /// <c>DateTime</c> into a <c>datetime2(3)</c> parameter (it divides the ticks with integer division), and
    /// this is how all points written before this change through EF were stored. Rounding would give
    /// the key <c>.124</c> for <c>…:00.1236</c> where the database already holds
    /// <c>.123</c>, and the same point would appear a second time a millisecond later.
    /// </remarks>
    /// <param name="timestamp">The timestamp from the source.</param>
    /// <returns>The timestamp truncated to milliseconds; <see cref="DateTime.Kind"/> is preserved.</returns>
    public static DateTime ToStoredPrecision(DateTime timestamp)
        => new(timestamp.Ticks - (timestamp.Ticks % TimeSpan.TicksPerMillisecond), timestamp.Kind);

    /// <summary>The timestamp format in the JSON parameter: ISO without a zone, exactly three fractional digits.</summary>
    /// <remarks>⚠ Without <c>Z</c>: <c>datetime2</c> in <c>OPENJSON … WITH</c> does not accept a zone suffix (see <c>MaterializationTargets</c>).</remarks>
    private const string StoredTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fff";

    /// <summary>
    /// The <c>sp_getapplock</c> resource that serializes raw point WRITES of all entities (one table, one lock).
    /// </summary>
    /// <remarks>
    /// ⛔ It used to be: a lock per ENTITY (<c>Ecr.RawDataPoint:{id}</c>). It shared only two collections of the same entity, while
    /// collections of DIFFERENT entities (Hours and Fuel of one document) ran in parallel into the same unique index
    /// <c>UQ_RawDataPoint (SourceEntityId, SourcePath, Timestamp)</c>: keys of different entities sit next to each other in one
    /// index, and the MERGE range locks of neighbouring entities overlap at range boundaries: 1205 in ~80 events over
    /// the first 20 collections (RC19 P3-1), and three EF retries were not always enough. One lock per table removes exactly the
    /// parallel write into it; a batch takes milliseconds, so the queue is short.
    /// </remarks>
    public const string RawPointLockResource = "Ecr.RawDataPoint";

    /// <summary>How long to wait for the raw point write lock, in ms; less than <c>CommandTimeout</c> (60 s).</summary>
    private const int RawPointLockTimeoutMs = 30_000;

    /// <summary>A set-based upsert of a batch of raw points.</summary>
    /// <remarks>
    /// ⚠ The types in <c>OPENJSON … WITH</c> are deliberately WIDER than the columns
    /// (<c>nvarchar(4000)</c> versus <c>nvarchar(400)</c>): a narrower type would silently
    /// truncate a path or text, and the point would land under someone else's key. With a wide one
    /// an overlong string fails on insert as loudly as it did through EF.
    /// The number is a string plus <c>CAST</c>: a JSON number could pass through
    /// <c>float</c> (D-30).
    /// <para>
    /// ⚠ <c>SET XACT_ABORT ON</c>: any error rolls back the whole batch
    /// transaction and releases the lock; <c>EnableRetryOnFailure</c> repeats
    /// the whole script, which is idempotent.
    /// </para>
    /// </remarks>
    private static readonly string UpsertRawPointsSql = $"""
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;

        DECLARE @lock int;
        EXEC @lock = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                                   @LockOwner = 'Transaction', @LockTimeout = {RawPointLockTimeoutMs};
        IF @lock < 0
            THROW 50001, N'ext.RawDataPoint: не вдалося взяти лок таблиці для запису точок (sp_getapplock < 0).', 1;

        -- ⛔ D-462: батч спершу згортається в табличну змінну (дубль ключа — виграє ОСТАННЯ точка): її розмір і є
        -- «скільки точок прийнято», а MERGE далі переписує лише ті наявні точки, чиє значення, одиниця чи якість
        -- справді змінилися. Повторне читання незмінного діапазону більше не переписує рядків.
        DECLARE @batch TABLE (
            SourcePath nvarchar(4000) NOT NULL,
            Ts datetime2(3) NOT NULL,
            ValueNumeric decimal(34,16) NULL,
            ValueString nvarchar(max) NULL,
            UnitId int NULL,
            Quality nvarchar(4000) NULL);

        INSERT @batch (SourcePath, Ts, ValueNumeric, ValueString, UnitId, Quality)
        SELECT b.SourcePath, b.Ts, b.ValueNumeric, b.ValueString, b.UnitId, b.Quality
        FROM (
            SELECT j.SourcePath,
                   j.Ts,
                   CAST(j.Num AS decimal(34,16)) AS ValueNumeric,
                   j.Str AS ValueString,
                   j.UnitId,
                   j.Quality,
                   ROW_NUMBER() OVER (PARTITION BY j.SourcePath, j.Ts ORDER BY j.Ord DESC) AS rn
            FROM OPENJSON(@points)
                 WITH (Ord int '$.Ordinal',
                       SourcePath nvarchar(4000) '$.SourcePath',
                       Ts datetime2(3) '$.Timestamp',
                       Num nvarchar(64) '$.ValueNumeric',
                       Str nvarchar(max) '$.ValueString',
                       UnitId int '$.UnitId',
                       Quality nvarchar(4000) '$.Quality') AS j
        ) AS b
        WHERE b.rn = 1;

        SET @written = @@ROWCOUNT;

        MERGE ext.RawDataPoint AS t
        USING @batch AS s
           ON t.SourceEntityId = @entity AND t.SourcePath = s.SourcePath AND t.[Timestamp] = s.Ts
        WHEN MATCHED AND EXISTS (SELECT t.ValueNumeric, t.ValueString, t.UnitId, t.Quality
                                 EXCEPT
                                 SELECT s.ValueNumeric, s.ValueString, s.UnitId, s.Quality) THEN
            UPDATE SET ValueNumeric = s.ValueNumeric, ValueString = s.ValueString,
                       UnitId = s.UnitId, Quality = s.Quality,
                       RetrievedAt = @retrievedAt, CollectionRunId = @run
        WHEN NOT MATCHED BY TARGET THEN
            INSERT (SourceEntityId, SourcePath, [Timestamp], ValueNumeric, ValueString, UnitId, Quality,
                    RetrievedAt, CollectionRunId)
            VALUES (@entity, s.SourcePath, s.Ts, s.ValueNumeric, s.ValueString, s.UnitId, s.Quality,
                    @retrievedAt, @run);

        COMMIT TRANSACTION;
        """;

    /// <summary>A row of the upsert JSON parameter; the property names are the paths in <c>OPENJSON … WITH</c>.</summary>
    /// <param name="Ordinal">Position in the batch: with an equal key the later one wins.</param>
    /// <param name="SourcePath">The attribute path.</param>
    /// <param name="Timestamp">The timestamp, already truncated to milliseconds, as an ISO string.</param>
    /// <param name="ValueNumeric">The number as a string (invariant culture).</param>
    /// <param name="ValueString">Text.</param>
    /// <param name="UnitId">The source unit.</param>
    /// <param name="Quality">Quality from the source.</param>
    private sealed record RawPointRow(
        int Ordinal,
        string SourcePath,
        string Timestamp,
        string? ValueNumeric,
        string? ValueString,
        int? UnitId,
        string? Quality);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Under the same table lock as the upsert (<see cref="RawPointLockResource"/>), and in one script: the timestamps go
    /// into a keyed table variable (not <c>OPENJSON</c> in every <c>NOT EXISTS</c>), the range is a lookup by
    /// <c>UQ_RawDataPoint</c> (entity, path, timestamp).
    /// </remarks>
    public async Task<int> DeleteMissingRawPointsAsync(
        int sourceEntityId,
        string sourcePath,
        DateTime fromUtc,
        DateTime toUtc,
        IReadOnlyCollection<DateTime> present,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(present);

        // ⚠ An empty list means "the source has no points at all for the interval": everything is deleted (D-462). The completeness
        // of the response is guaranteed by the caller; the store does not know whether the read succeeded.
        if (toUtc <= fromUtc)
        {
            return 0;
        }

        var stamps = present
            .Select(t => ToStoredPrecision(t).ToString(StoredTimestampFormat, CultureInfo.InvariantCulture))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var deleted = new SqlParameter("@deleted", SqlDbType.Int) { Direction = ParameterDirection.Output };

        await db.Database
            .ExecuteSqlRawAsync(
                DeleteMissingRawPointsSql,
                [
                    new SqlParameter("@present", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(stamps) },
                    new SqlParameter("@entity", SqlDbType.Int) { Value = sourceEntityId },
                    new SqlParameter("@path", SqlDbType.NVarChar, 400) { Value = sourcePath },
                    new SqlParameter("@from", SqlDbType.DateTime2) { Scale = 3, Value = ToStoredPrecision(fromUtc) },
                    new SqlParameter("@to", SqlDbType.DateTime2) { Scale = 3, Value = ToStoredPrecision(toUtc) },
                    new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = RawPointLockResource },
                    deleted,
                ],
                ct)
            .ConfigureAwait(false);

        return deleted.Value is int count ? count : 0;
    }

    /// <summary>Deletion of the attribute's raw points that the source did not return for the interval (D-462).</summary>
    private static readonly string DeleteMissingRawPointsSql = $"""
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;

        DECLARE @lock int;
        EXEC @lock = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                                   @LockOwner = 'Transaction', @LockTimeout = {RawPointLockTimeoutMs};
        IF @lock < 0
            THROW 50001, N'ext.RawDataPoint: не вдалося взяти лок таблиці для видалення точок (sp_getapplock < 0).', 1;

        DECLARE @seen TABLE (Ts datetime2(3) NOT NULL PRIMARY KEY);

        INSERT @seen (Ts)
        SELECT DISTINCT j.Ts
        FROM OPENJSON(@present) WITH (Ts datetime2(3) '$') AS j
        WHERE j.Ts IS NOT NULL;

        DELETE t
        FROM ext.RawDataPoint AS t
        WHERE t.SourceEntityId = @entity
          AND t.SourcePath = @path
          AND t.[Timestamp] >= @from
          AND t.[Timestamp] < @to
          AND NOT EXISTS (SELECT 1 FROM @seen AS s WHERE s.Ts = t.[Timestamp]);

        SET @deleted = @@ROWCOUNT;

        -- ✎ Аудит 31.10 (G4): позначка «точки цього інтервалу видалено» — тією самою транзакцією; лише вона дозволяє
        -- матеріалізації очистити комірку, у вікні якої не лишилося точок (`CollectionCoverage.PointsRemoved`).
        IF @deleted > 0
            INSERT itg.CollectionCoverage (SourceEntityId, CoveredFrom, CoveredTo, CollectionRunId, PeriodKey, [Status], Details)
            VALUES (@entity, @from, @to, NULL, NULL, N'{CollectionCoverage.PointsRemoved}', @path);

        COMMIT TRANSACTION;
        """;

    /// <inheritdoc />
    public async Task WriteCoverageAsync(
        long collectionRunId,
        int sourceEntityId,
        IReadOnlyList<TimeInterval> covered,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(covered);

        if (covered.Count == 0)
        {
            return;
        }

        foreach (var interval in covered)
        {
            db.CollectionCoverages.Add(
                new CollectionCoverage(sourceEntityId, interval.FromUtc, interval.ToUtc, collectionRunId));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ The event row has zero length at the moment of writing (<c>CoveredFrom =
    /// CoveredTo</c> = the store clock), without a run and a period, like the rest of the
    /// log events (<see cref="CollectionCoverage.Skipped"/>, Q-186):
    /// "when" in the event feed means the moment of the failure, while the unread
    /// interval travels in the envelope parameters. Coverage islands do not see it
    /// twice: by status (<c>Status IS NULL</c>) and by zero length.
    /// <para>
    /// ⚠ Dedup uses the <c>key</c> as a parameter of the OUTER level of the envelope
    /// (<see cref="DedupKeyParam"/>): a "; key=…" suffix, as in
    /// <c>RegistrySyncJob</c>, would break the JSON, and the drawer would show the raw
    /// string. The check and the insert are one script under <c>UPDLOCK, HOLDLOCK</c>:
    /// two runs of the same entity will not write the same event twice.
    /// </para>
    /// <para>
    /// ⚠ An envelope that does not fit into <c>nvarchar(1000)</c> is written without the
    /// nested cause (the attribute, interval and key remain): the cause with the code
    /// is carried by the run's <c>ErrorMessage</c> anyway.
    /// </para>
    /// </remarks>
    public async Task<bool> RecordCoverageEventAsync(
        int sourceEntityId,
        string? sourcePath,
        DateTime fromUtc,
        DateTime toUtc,
        string status,
        string errorCode,
        JobProgressMessageEnvelope reason,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentNullException.ThrowIfNull(reason);

        if (!CollectionCoverage.KnownStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Status '{status}' is not from CollectionCoverage.KnownStatuses.", nameof(status));
        }

        var key = CoverageEventKey(sourceEntityId, sourcePath, fromUtc, toUtc, status, errorCode);
        var keyed = new Dictionary<string, string>(reason.Params ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [DedupKeyParam] = key,
        };

        var details = JobProgressMessageCodec.Encode(reason with { Params = keyed });

        if (details.Length > CollectionCoverage.MaxDetailsLength)
        {
            details = JobProgressMessageCodec.Encode(reason with { Params = keyed, Inner = null });
        }

        var now = clock.UtcNow;

        // ⚠ The LIKE pattern is exactly the form in which the encoder writes the parameter:
        // the key is hexadecimal, so it contains no LIKE wildcard characters.
        var pattern = string.Concat("%\"", DedupKeyParam, "\":\"", key, "\"%");

        // ⛔ Y2-01: the predicate is verbatim the filter of IX_CollectionCoverage_RegistryEvents
        // (Status IS NOT NULL AND PeriodKey IS NULL) plus an explicit index hint. Without them the plan is
        // a clustered PK scan under HOLDLOCK: a range up to +∞ and a stop of ALL coverage inserts (islands,
        // materialization, sync) for the whole duration of the log scan. With them the range is only on the keys
        // (SourceEntityId, Id) of one entity, and islands (Status IS NULL) do not get into the index.
        // The event here always has PeriodKey NULL (see INSERT). If the index filter diverges from the query,
        // SQL Server will refuse with error 8622 rather than scan silently (the same technique as in the queue).
        // The comment mark is there so that the plan finds CollectionCoverageDedupPlanTests.
        var written = await db.Database
            .ExecuteSqlInterpolatedAsync(
                $"""
                -- ecr:coverage-event-dedup
                INSERT INTO itg.CollectionCoverage (SourceEntityId, CoveredFrom, CoveredTo, CollectionRunId, PeriodKey, Status, Details)
                SELECT {sourceEntityId}, {now}, {now}, NULL, NULL, {status}, {details}
                WHERE NOT EXISTS (
                    SELECT 1 FROM itg.CollectionCoverage cc
                         WITH (UPDLOCK, HOLDLOCK, INDEX(IX_CollectionCoverage_RegistryEvents))
                    WHERE cc.SourceEntityId = {sourceEntityId}
                      AND cc.Status IS NOT NULL AND cc.PeriodKey IS NULL
                      AND cc.Status = {status}
                      AND cc.Details LIKE {pattern});
                """,
                ct)
            .ConfigureAwait(false);

        return written > 0;
    }

    /// <summary>The name of the event envelope parameter that carries the deduplication key.</summary>
    public const string DedupKeyParam = "key";

    /// <summary>The mark of the coverage event dedup query: VERBATIM a comment in the SQL text (the plan looks for <c>CollectionCoverageDedupPlanTests</c>).</summary>
    internal const string CoverageEventDedupTag = "ecr:coverage-event-dedup";

    /// <summary>
    /// The event deduplication key: a fingerprint (entity, attribute, interval, status, code).
    /// </summary>
    /// <remarks>
    /// ⚠ The timestamps have <c>datetime2(3)</c> precision (<see cref="ToStoredPrecision"/>): the
    /// same interval read a second time with different ticks must give the same key.
    /// </remarks>
    internal static string CoverageEventKey(
        int sourceEntityId, string? sourcePath, DateTime fromUtc, DateTime toUtc, string status, string errorCode)
    {
        var subject = string.Join(
            '\u001f',
            sourceEntityId.ToString(CultureInfo.InvariantCulture),
            sourcePath ?? string.Empty,
            ToStoredPrecision(fromUtc).ToString(StoredTimestampFormat, CultureInfo.InvariantCulture),
            ToStoredPrecision(toUtc).ToString(StoredTimestampFormat, CultureInfo.InvariantCulture),
            status,
            errorCode);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject)))[..16];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Returns already MERGED intervals (islands), not raw log rows,
    /// see <see cref="ReadCoverageIslandsAsync"/>. For <c>GapFinder</c> this is the
    /// same: it merges adjacent and overlapping intervals itself, so the gaps are
    /// identical, while the rows are a handful instead of hundreds of thousands.
    /// </remarks>
    public async Task<IReadOnlyList<TimeInterval>> GetCoverageAsync(
        int sourceEntityId, DateTime notBefore, CancellationToken ct)
        => (await ReadCoverageIslandsAsync([sourceEntityId], notBefore, ct).ConfigureAwait(false))
            .ConvertAll(i => new TimeInterval(i.FromUtc, i.ToUtc));

    /// <summary>
    /// Coverage of entities from <paramref name="notBefore"/>, merged into islands
    /// by the database itself (audit P5).
    /// </summary>
    /// <remarks>
    /// ⛔ The previous form, "all coverage rows, <c>OrderBy(CoveredFrom)</c>,
    /// <c>Take(100 000)</c>", cut off exactly the NEWEST intervals as the log grew:
    /// <c>WriteCoverageAsync</c> appends a row with every run and never
    /// merges them, so after a few months the ceiling was hit, and the sources screen
    /// (and with it <c>SourcesHealthCheck</c> and catch-up) saw a "gap"
    /// where the data exists. Now there is no ceiling: only the merge result goes to memory,
    /// and its size is bounded by the window, not by the history.
    /// <para>
    /// ⛔ Only the intervals of RUNS (<c>Status IS NULL</c>). The log event rows
    /// (<see cref="CollectionCoverage.Skipped"/>, <c>SkippedRegistry</c>) are in
    /// the same table, have zero length and say nothing about coverage.
    /// </para>
    /// <para>
    /// The merge is the same rule as in <c>GapFinder</c>: a new island
    /// starts only when <c>CoveredFrom</c> is STRICTLY later than the latest
    /// <c>CoveredTo</c> of the previous rows; adjacent intervals are merged.
    /// </para>
    /// </remarks>
    private async Task<List<CoverageIsland>> ReadCoverageIslandsAsync(
        IReadOnlyCollection<int> sourceEntityIds, DateTime notBefore, CancellationToken ct)
    {
        var ids = JsonSerializer.Serialize(sourceEntityIds);

        // ⛔ `SqlQuery` into an ad-hoc type bypasses the `UtcDateTimeColumns` converter, so
        // the bounds arrive with `Kind = Unspecified`. Without an explicit `Utc` PI Web API
        // treated them as the server's local time and read with an offset equal to the time zone
        // (audit 2026-10-03, L3-01; regression V-13).
        var islands = await db.Database
            .SqlQuery<CoverageIsland>($"""
                WITH c AS (
                    SELECT cc.SourceEntityId, cc.CoveredFrom, cc.CoveredTo
                    FROM itg.CollectionCoverage cc
                    WHERE cc.SourceEntityId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({ids}) j)
                      AND cc.Status IS NULL
                      AND cc.CoveredTo >= {notBefore}
                ),
                m AS (
                    SELECT c.SourceEntityId, c.CoveredFrom, c.CoveredTo,
                           MAX(c.CoveredTo) OVER (PARTITION BY c.SourceEntityId ORDER BY c.CoveredFrom, c.CoveredTo
                                                  ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS PrevTo
                    FROM c
                ),
                s AS (
                    SELECT m.SourceEntityId, m.CoveredFrom, m.CoveredTo,
                           SUM(CASE WHEN m.PrevTo IS NULL OR m.CoveredFrom > m.PrevTo THEN 1 ELSE 0 END)
                               OVER (PARTITION BY m.SourceEntityId ORDER BY m.CoveredFrom, m.CoveredTo
                                     ROWS UNBOUNDED PRECEDING) AS Island
                    FROM m
                )
                SELECT s.SourceEntityId, MIN(s.CoveredFrom) AS FromUtc, MAX(s.CoveredTo) AS ToUtc
                FROM s
                GROUP BY s.SourceEntityId, s.Island
                ORDER BY s.SourceEntityId, FromUtc
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return islands.ConvertAll(i => i with
        {
            FromUtc = DateTime.SpecifyKind(i.FromUtc, DateTimeKind.Utc),
            ToUtc = DateTime.SpecifyKind(i.ToUtc, DateTimeKind.Utc),
        });
    }

    /// <summary>A coverage island: merged adjacent and overlapping intervals of one entity.</summary>
    /// <param name="SourceEntityId">The source entity.</param>
    /// <param name="FromUtc">The start of the island.</param>
    /// <param name="ToUtc">The end of the island.</param>
    private sealed record CoverageIsland(int SourceEntityId, DateTime FromUtc, DateTime ToUtc);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ There is deliberately no selection ceiling here: it is already in the query itself:
    /// mappings per source entity are a handful of units, and <c>Take</c> could silently
    /// cut off exactly the one whose unit changed.
    /// <para>
    /// ⛔ Only mappings to a COLUMN (<see cref="FieldTargetKind.Column"/>).
    /// An attribute mapped to a registry field is not a time series: its current
    /// value is read by <c>RegistrySyncJob</c> (<c>FR-8.11</c>, S5). Without this narrowing
    /// the collector would pull the history of a registry attribute into <c>ext.RawDataPoint</c>,
    /// where nobody reads it, and a change of its unit would pause a mapping
    /// that collection has nothing to do with.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<EntityFieldMap>> GetFieldMapsAsync(
        int sourceEntityId, CancellationToken ct)
        => await db.EntityFieldMaps
            .AsNoTracking()
            .Where(m => m.SourceEntityId == sourceEntityId && m.IsActive && m.TargetKind == FieldTargetKind.Column)
            .OrderBy(m => m.SourceField)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<EntityFieldMap> AddFieldMapAsync(EntityFieldMap map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);

        db.EntityFieldMaps.Add(map);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "UQ_EntityFieldMap"))
        {
            // ⛔ D-3: the handler check (FieldMapExistsAsync) lost a race with a parallel
            // creation of the same pair; the index closed it. The same refusal as the check, not a 500.
            throw CreateEntityFieldMapHandler.Duplicate(map.SourceEntityId, map.SourceField);
        }

        return map;
    }

    /// <inheritdoc />
    public Task<bool> FieldMapExistsAsync(int sourceEntityId, string sourceField, CancellationToken ct)
        => db.EntityFieldMaps.AsNoTracking()
            .AnyAsync(m => m.SourceEntityId == sourceEntityId && m.SourceField == sourceField, ct);

    /// <inheritdoc />
    public Task<EntityFieldMap?> FindFieldMapAsync(int fieldMapId, CancellationToken ct)
        => db.EntityFieldMaps.FirstOrDefaultAsync(m => m.Id == fieldMapId, ct);

    /// <inheritdoc />
    public async Task PauseForSourceUnitChangeAsync(
        int fieldMapId, string actualUnitCode, int? actualUnitId, CancellationToken ct)
    {
        // Collection mappings are read without tracking, so the pause is a separate
        // tracked read with its own save.
        var map = await db.EntityFieldMaps
            .FirstOrDefaultAsync(m => m.Id == fieldMapId, ct)
            .ConfigureAwait(false);

        if (map is null)
        {
            return;
        }

        map.PauseForSourceUnitChange(actualUnitCode, actualUnitId, clock.UtcNow);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the numbers from PI of the switched-off bindings of one mapping whose table is neither in <c>doc</c> nor in <c>arc</c>. A fold writes for
    /// a whole project without a lock of each document, so a number written while its document is being deleted stays: nothing shows it, but it would
    /// count as history of the binding for ever.
    /// </summary>
    /// <remarks>
    /// ⛔ Only under the lock that archiving, the return of a year and the removal of archived results hold from start to end. Archiving empties
    /// <c>doc</c> by TRUNCATE, which keeps no row versions, so a query that runs beside it can find a table in neither place, and a real number would go.
    /// Without the lock nothing is removed: the mapping is refused as before. The lock is asked for only when there is something to remove, because
    /// a transfer that finds it taken does not wait; for the same reason it is given back right after the deletion, and more than 2,000 numbers are
    /// left alone. The list is one statement that starts after the lock: it sees a number together with its table.
    /// </remarks>
    private const string RemoveNumbersWithoutTableSql = $"""
        SET NOCOUNT ON;
        DECLARE @gone TABLE (TableInstanceId bigint NOT NULL, PeriodKey int NOT NULL, BindingId int NOT NULL, PRIMARY KEY (TableInstanceId, PeriodKey, BindingId));
        DECLARE @lock int = -1;
        IF @@TRANCOUNT > 0 AND EXISTS (SELECT 1 {NumbersWithoutTable})
            EXEC @lock = sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 0;
        IF @lock >= 0
        BEGIN
            INSERT @gone (TableInstanceId, PeriodKey, BindingId)
            SELECT TOP (2001) v.TableInstanceId, v.PeriodKey, v.BindingId {NumbersWithoutTable};
            IF @@ROWCOUNT <= 2000
            DELETE v
              FROM @gone AS g
              JOIN ext.CellSourceValue AS v WITH (ROWLOCK)
                ON v.TableInstanceId = g.TableInstanceId AND v.PeriodKey = g.PeriodKey AND v.BindingId = g.BindingId;
            EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Transaction';
        END;
        """;

    private const string NumbersWithoutTable = """
        FROM ext.CellSourceBinding AS b
        JOIN ext.CellSourceValue AS v ON v.BindingId = b.Id
        WHERE b.EntityFieldMapId = @map AND b.IsActive = 0
          AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS i WHERE i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId)
          AND NOT EXISTS (SELECT 1 FROM arc.TableInstance AS a WHERE a.PeriodKey = v.PeriodKey AND a.Id = v.TableInstanceId)
        """;

    /// <inheritdoc />
    public async Task RemoveFieldMapAsync(EntityFieldMap map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);

        // ⛔ D-603: a mapping is the "collection anchor" of cell bindings to PI (`ext.CellSourceBinding`, FK Restrict). Without this
        // check the deletion would fail with an FK violation (500); the refusal is the same 409 of the mapping state, with the number of bindings.
        // ✎ integ-pi-binding-next AC-1: only ACTIVE bindings hold the mapping. Removed ones (IsActive = 0) without document data
        // are a configuration trace (it is in the structure change log) and are deleted with the mapping; removed ones that carry
        // PI values or manual-value marks are document history: the mapping stays (refusal; the way out is pause).
        // ⛔ Race with CreateCellBindings taking the same mapping: under RCSI "count, then delete" did not see an uncommitted
        // binding, and the mapping delete failed on FK_CSB_Map (500). Hence: the mapping row is XLOCKed until commit (a new binding
        // waits on the FK check and after commit gets 404 fieldMap, not 500), and the count uses UPDLOCK, HOLDLOCK (reads the
        // latest committed state and waits for another transaction's uncommitted binding instead of skipping it via a snapshot).
        await db.Database
            .ExecuteSqlInterpolatedAsync($"SELECT 1 FROM ext.EntityFieldMap WITH (XLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {map.Id};", ct)
            .ConfigureAwait(false);
        var bindings = await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM ext.CellSourceBinding WITH (UPDLOCK, HOLDLOCK) WHERE EntityFieldMapId = {map.Id} AND IsActive = 1")
            .SingleAsync(ct).ConfigureAwait(false);
        if (bindings == 0)
        {
            _ = await db.Database
                .ExecuteSqlRawAsync(RemoveNumbersWithoutTableSql, [new SqlParameter("@map", map.Id)], ct)
                .ConfigureAwait(false);
        }

        var history = bindings > 0 ? 0 : await db.CellSourceBindings.AsNoTracking()
            .CountAsync(
                b => b.EntityFieldMapId == map.Id
                     && (db.CellSourceValues.Any(v => v.BindingId == b.Id) || db.CellFormulaOverrides.Any(o => o.BindingId == b.Id)),
                ct)
            .ConfigureAwait(false);
        if (history > 0)
        {
            throw new Ecr.Application.Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.EntityFieldMapStateConflict,
                $"Mapping of field '{map.SourceField}' explains values of {history} removed bindings in documents: pause it.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.mappingHasBindingHistory",
                    ["sourceField"] = map.SourceField,
                    ["bindings"] = history,
                });
        }

        if (bindings > 0)
        {
            throw new Ecr.Application.Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.EntityFieldMapStateConflict,
                $"Мапінг поля «{map.SourceField}» живить {bindings} прив'язок комірок до PI: спершу зніміть їх.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.mappingHasCellBindings",
                    ["sourceField"] = map.SourceField,
                    ["bindings"] = bindings,
                });
        }

        // Removed bindings without data (checked above) are FK Restrict, so they go first; same handler transaction.
        await db.CellSourceBindings
            .Where(b => b.EntityFieldMapId == map.Id && !b.IsActive)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        db.EntityFieldMaps.Remove(map);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 547 })
        {
            // Last line of defence (the locks above should not allow it): a new binding got in first — the same 409.
            db.Entry(map).State = EntityState.Detached;
            throw new Ecr.Application.Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.EntityFieldMapStateConflict,
                $"Mapping of field '{map.SourceField}' has just received a cell binding to PI: remove it first.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.mappingHasCellBindings",
                    ["sourceField"] = map.SourceField,
                    ["bindings"] = 1,
                });
        }
    }

    /// <inheritdoc />
    public async Task<CollectedFieldStats> CountCollectedAsync(
        int sourceEntityId, string sourceField, CancellationToken ct)
    {
        // ⚠ One query for three numbers, not three queries. The counter here is
        // a detail of the refusal, and paying for it with three trips to a table
        // with millions of rows is not worth it.
        var stats = await db.RawDataPoints
            .AsNoTracking()
            .Where(p => p.SourceEntityId == sourceEntityId && p.SourcePath == sourceField)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Points = g.Count(),
                FirstAt = (DateTime?)g.Min(p => p.Timestamp),
                LastAt = (DateTime?)g.Max(p => p.Timestamp),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return stats is null
            ? new CollectedFieldStats(0, null, null)
            : new CollectedFieldStats(stats.Points, stats.FirstAt, stats.LastAt);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> MapsWithCollectedDataAsync(IReadOnlyCollection<int> fieldMapIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fieldMapIds);
        if (fieldMapIds.Count == 0)
        {
            return [];
        }

        // The same predicate as CountCollectedAsync (SourceEntityId + SourcePath = the mapping's field). ⚡ Plan checked
        // (SHOWPLAN): per Id a Clustered Index Seek on PK_EntityFieldMap → TOP (1) Index Seek on UQ_RawDataPoint; without hints
        // the optimizer chose an Index Scan of the whole UQ_RawDataPoint on small statistics (Stream Aggregate per tag).
        var ids = JsonSerializer.Serialize(fieldMapIds.Distinct().ToArray());
        // SqlQueryRaw with {0} is a parameter, not concatenation (ids are ints from the serializer); no EF composition (OPTION
        // is not allowed in a subquery). The id list itself bounds the result.
        return await db.Database
            .SqlQueryRaw<int>(
                """
                SELECT i.Id AS [Value]
                FROM OPENJSON({0}) WITH (Id int '$') AS i
                CROSS APPLY (SELECT TOP (1) 1 AS Hit
                             FROM ext.EntityFieldMap AS m
                             JOIN ext.RawDataPoint AS r ON r.SourceEntityId = m.SourceEntityId AND r.SourcePath = m.SourceField
                             WHERE m.Id = i.Id) AS p
                OPTION (LOOP JOIN, FORCE ORDER)
                """,
                ids)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string?> FindUnitCodeAsync(int unitId, CancellationToken ct)
        => db.Units
            .AsNoTracking()
            .Where(u => u.Id == unitId)
            .Select(u => (string?)u.Code)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public Task<bool> ColumnDefExistsAsync(int columnDefId, CancellationToken ct)
        => db.ColumnDefs.AsNoTracking().AnyAsync(c => c.Id == columnDefId && !c.IsDeleted, ct);

    /// <inheritdoc />
    public Task<int?> FindColumnUnitIdAsync(int columnDefId, CancellationToken ct)
        => db.ColumnDefs
            .AsNoTracking()
            .Where(c => c.Id == columnDefId)
            .Select(c => c.UnitId)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public Task<int?> FindRowUnitIdAsync(int columnDefId, string rowKey, CancellationToken ct)
        => (from c in db.ColumnDefs.AsNoTracking()
            where c.Id == columnDefId && (c.DataType == CellDataType.Decimal || c.DataType == CellDataType.Int)
            join r in db.RowDefs.AsNoTracking() on c.TableDefId equals r.TableDefId
            where r.RowKeyValue == rowKey && !r.IsDeleted
            select r.UnitId)
           .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> FindProjectIdsUsingColumnAsync(int columnDefId, CancellationToken ct)
    {
        // ⚠ The same path "column → table → instance → document" as in
        // `MaterializationTargets`: it is the one the mapping writes to.
        var byInstances =
            from c in db.ColumnDefs.AsNoTracking()
            where c.Id == columnDefId
            join t in db.TableInstances.AsNoTracking() on c.TableDefId equals t.TableDefId
            join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
            select d.ProjectId;

        var byTemplate =
            from c in db.ColumnDefs.AsNoTracking()
            where c.Id == columnDefId
            join td in db.TableDefs.AsNoTracking() on c.TableDefId equals td.Id
            join s in db.SheetDefs.AsNoTracking() on td.SheetDefId equals s.Id
            join p in db.Projects.AsNoTracking() on s.TemplateVersionId equals p.TemplateVersionId
            select p.Id;

        // ✎ B74 P3 (D-576): and the projects the column template is ATTACHED to (doc.ProjectTemplate), not only the primary one.
        var byAttachedTemplate =
            from c in db.ColumnDefs.AsNoTracking()
            where c.Id == columnDefId
            join td in db.TableDefs.AsNoTracking() on c.TableDefId equals td.Id
            join s in db.SheetDefs.AsNoTracking() on td.SheetDefId equals s.Id
            join pt in db.ProjectTemplates.AsNoTracking() on s.TemplateVersionId equals pt.CurrentTemplateVersionId
            select pt.ProjectId;

        return await byInstances.Union(byTemplate).Union(byAttachedTemplate).OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> UnitExistsAsync(int unitId, CancellationToken ct)
        => db.Units.AsNoTracking().AnyAsync(u => u.Id == unitId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityStatus>> ListSourceEntitiesAsync(CancellationToken ct)
    {
        // ⚠ Three queries for the whole list, not three per entity: there are
        // dozens of sources, and N+1 here would turn the configurator screen into hundreds
        // of database calls.
        var entities = await db.SourceEntities
            .AsNoTracking()
            .Where(e => e.DeletedAt == null) // ✎ integ-source-delete-cascade: deleted ones are in the recycle bin
            .OrderBy(e => e.Code)
            .Select(e => new
            {
                e.Id,
                e.Code,
                e.DisplayName,
                e.EntityPath,
                e.IsActive,
                e.DataSourceId,
                e.RegistryDefId,
                e.OnMissingInSource,
                e.ValidFromAttribute,
                e.ValidToAttribute,
                e.ValidToInclusive,
                e.Kind,
                e.OwnerEntityId,
                e.KeyAttribute,
                HasMaps = db.EntityFieldMaps.Any(m => m.SourceEntityId == e.Id)
                          || db.SourceEventMaps.Any(m => m.SourceEntityId == e.Id && m.IsActive),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (entities.Count == 0)
        {
            return [];
        }

        var ids = entities.ConvertAll(e => e.Id);

        // ⚠ Only the joins of these entities: the foreign key guarantees that each one
        // is found, so the join code is never replaced by a stub.
        var dataSourceIds = entities.Select(e => e.DataSourceId).Distinct().ToList();

        var transports = await db.DataSources
            .AsNoTracking()
            .Where(s => dataSourceIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Transport, s.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ AN-56: the last run of EACH entity in one query: OUTER APPLY (TOP 1 by Id descending) = a seek into
        // `IX_CollectionRun_SourceEntityId_Id` per entity. The former form, "the 20 000 latest runs of all entities,
        // fold in memory", read ALL runs of these entities (sorting by StartedAt outside the index; on Land, years
        // of runs every 15 min) for every list and every /health/ready probe, and lost the last run of an entity whose
        // runs are older than 20 000 foreign ones (the screen showed "not collected"). Id is an identity, inserted at the moment
        // the run starts, so Id order = StartedAt order; `RawDataReader.LastCollectionAsync` reads the same way.
        var lastRun = (await db.SourceEntities
                .AsNoTracking()
                .Where(e => ids.Contains(e.Id))
                .Select(e => new
                {
                    e.Id,
                    Run = db.CollectionRuns
                        .Where(r => r.SourceEntityId == e.Id)
                        .OrderByDescending(r => r.Id)
                        .Select(r => new { r.FinishedAt, r.Status, r.PointsRetrieved, r.ErrorMessage })
                        .FirstOrDefault(),
                })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(x => x.Run is not null)
            .ToDictionary(x => x.Id, x => x.Run!);

        var readElsewhere = await ReadElsewhereAsync(ids.FindAll(id => !lastRun.ContainsKey(id)), ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        var gapWindowFrom = now.AddDays(-GapLookbackDays);

        // ⛔ Only the window in which the screen looks for a gap, and already merged by the database
        // (audit P5): the whole history with an "oldest first" ceiling cut off
        // the fresh part and drew a gap where the data exists.
        var coverage = (await ReadCoverageIslandsAsync(ids, gapWindowFrom, ct).ConfigureAwait(false))
            .ToLookup(c => c.SourceEntityId, c => new TimeInterval(c.FromUtc, c.ToUtc));

        // ⛔ B3 of the "Audit" review: a mass deletion of events is blocked by the limit; this is a source refusal that must not be left
        // "green". A coverage event has zero length, so it does not become a gap through islands; the signal is a fresh
        // (within the last day) `SourceDataRefused` event with the `eventRemovalLimit` key: the block repeats with every
        // run until a person confirms the deletion or the source returns to normal.
        var removalBlockFrom = now.AddHours(-RemovalBlockHealthHours);
        var removalBlocked = (await db.CollectionCoverages
                .AsNoTracking()
                .Where(c => ids.Contains(c.SourceEntityId)
                            && c.Status == CollectionCoverage.SourceDataRefused
                            && c.CoveredFrom >= removalBlockFrom
                            && c.Details != null
                            && c.Details.Contains("coverageEvents.eventRemovalLimit"))
                .GroupBy(c => c.SourceEntityId)
                .Select(g => new { Id = g.Key, At = g.Min(c => c.CoveredFrom) })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(x => x.Id, x => x.At);

        // F294: a schedule that is switched off or refused by the scheduler has no expression here: its reads are promised and never come.
        var scheduled = await db.CollectionSchedules
            .AsNoTracking()
            .Where(s => ids.Contains(s.SourceEntityId))
            .Select(s => new { s.SourceEntityId, s.IsEnabled, Cron = s.IsEnabled && s.LastError == null ? s.CronExpression : null })
            .ToDictionaryAsync(s => s.SourceEntityId, s => (s.IsEnabled, s.Cron), ct)
            .ConfigureAwait(false);

        var transportById = transports.ToDictionary(s => s.Id, s => s.Transport.ToString());
        var codeById = transports.ToDictionary(s => s.Id, s => s.Code);

        return entities.ConvertAll(entity =>
        {
            var run = lastRun.GetValueOrDefault(entity.Id);

            // ⚠ The gap is searched by THE SAME code as catch-up:
            // a second implementation of "what a hole is" would show one thing on the screen
            // and collect another. Merging in SQL does not change the gaps; GapFinder
            // merges the same way.
            var covered = coverage[entity.Id].ToList();
            // Never read is a state of its own: it has no moment the reading stopped at.
            var gaps = run is null || (covered.Count == 0 && !IsReadAsPoints(entity.Kind, entity.RegistryDefId))
                ? []
                : Ecr.Application.Integration.GapFinder.Find(covered, gapWindowFrom, now);

            // ⛔ F294: from the last read to this moment there is always something not read, so every entity had a "gap" and the list
            // could not show which one needs a person. While the next read of the schedule is not due, that time is no gap; of an entity
            // that never had a schedule nobody promised a read, so it is a gap only when the last read did not succeed. A schedule somebody
            // switched off is a gap: otherwise Health says that everything is collected while nothing is read any more.
            var sinceLastRead = gaps.Count > 0 && gaps[0].To == now;
            var expected = scheduled.TryGetValue(entity.Id, out var schedule)
                ? !(sinceLastRead && IsWaitingForSchedule(gaps[0], schedule.Cron, now))
                : run?.Status is "Failed" or "Degraded";
            var first = gaps.Count == 0 || (sinceLastRead && !expected) ? (DateTime?)null : gaps[0].From;
            DateTime? blockedAt = removalBlocked.TryGetValue(entity.Id, out var at) ? at : null;
            // What is not read as points writes no coverage: with its schedule off the reading stopped at the last read. A deletion on hold
            // is the nearer thing to do and is named first.
            var off = run is not null && scheduled.ContainsKey(entity.Id) && !schedule.IsEnabled;
            first ??= off && blockedAt is null ? run?.FinishedAt : null;

            return new SourceEntityStatus(
                entity.Id,
                entity.Code,
                entity.DisplayName,
                entity.EntityPath,
                transportById.GetValueOrDefault(entity.DataSourceId, "—"),
                entity.IsActive,
                run is null ? null : new CollectionRunStatus(
                    run.FinishedAt, run.Status, run.PointsRetrieved, run.Status == "Succeeded" ? null : run.ErrorMessage),
                first ?? blockedAt,
                entity.DataSourceId,
                codeById[entity.DataSourceId],
                entity.OnMissingInSource,
                entity.ValidFromAttribute,
                entity.ValidToAttribute,
                entity.ValidToInclusive,
                entity.RegistryDefId,
                entity.Kind,
                entity.OwnerEntityId,
                entity.KeyAttribute,
                first == gapWindowFrom ? GapLookbackDays : null,
                RemovalBlocked: first is null && blockedAt is not null,
                ScheduleOff: off && (first ?? blockedAt) is not null,
                ReadElsewhereAt: readElsewhere.TryGetValue(entity.Id, out var read) ? read.At : null,
                ReadElsewhereFailed: read.Failed,
                CollectsNothing: !entity.HasMaps && entity.RegistryDefId is null && !IsReadAsPoints(entity.Kind, null));
        });
    }

    /// <summary>
    /// F359: when entities without a collection run were read by a synchronisation that writes none; one query for the whole list. Of the
    /// events of a mapping the newest one answers (a seek per mapping, not the maximum over years of events), and beside it the mark the
    /// event synchronisation puts on the schedule after a successful read: a delta does not touch events that did not change. A stream keeps the
    /// time of its last try only, also of a failed one, so the answer says which it was (F369).
    /// </summary>
    private async Task<Dictionary<int, (DateTime At, bool Failed)>> ReadElsewhereAsync(List<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var reads = await db.SourceEntities
            .AsNoTracking()
            .Where(e => ids.Contains(e.Id))
            .Select(e => new
            {
                e.Id,
                Events = db.SourceEventMaps
                    .Where(m => m.SourceEntityId == e.Id)
                    .SelectMany(m => db.SourceEventLinks
                        .Where(l => l.SourceEventMapId == m.Id)
                        .OrderByDescending(l => l.StartUtc)
                        .ThenByDescending(l => l.Id)
                        .Take(1))
                    .Max(l => (DateTime?)l.LastSyncAt),
                Mark = db.CollectionSchedules.Where(s => s.SourceEntityId == e.Id).Max(s => s.Watermark),

                // The keys belong to the connection and the registry, as in HasSyncedKeysAsync.
                Registry = db.RegistryExternalKeys
                    .Where(k => k.DataSourceId == e.DataSourceId
                                && db.RegistryEntries.Any(r => r.Id == k.RegistryEntryId && r.RegistryDefId == e.RegistryDefId))
                    .Max(k => k.LastSyncedAt),

                Stream = db.CalcSubjectSyncStates
                    .Where(s => s.LastStatus != "Failed" && db.CalcSubjects.Any(c => c.Id == s.CalcSubjectId && c.SourceEntityId == e.Id))
                    .Max(s => s.LastSyncAt),
                FailedStream = db.CalcSubjectSyncStates
                    .Where(s => s.LastStatus == "Failed" && db.CalcSubjects.Any(c => c.Id == s.CalcSubjectId && c.SourceEntityId == e.Id))
                    .Max(s => s.LastSyncAt),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return reads
            .Select(read => (read.Id, Good: new[] { read.Events, read.Mark, read.Registry, read.Stream }.Max(), read.FailedStream))
            .Where(read => read.Good is not null || read.FailedStream is not null)
            .ToDictionary(
                read => read.Id,
                read => read.FailedStream is { } failed && (read.Good is null || failed > read.Good) ? (failed, true) : (read.Good!.Value, false));
    }

    /// <summary>
    /// F294: a registry entity is read by the registry synchronisation, a view and an event template by the calculation or the event
    /// synchronisation: none of them writes coverage, so its absence says nothing about them.
    /// </summary>
    private static bool IsReadAsPoints(SourceEntityKind kind, int? registryDefId)
        => registryDefId is null
           && kind is not (SourceEntityKind.TemplateView or SourceEntityKind.ElementTemplate
               or SourceEntityKind.EventTemplate or SourceEntityKind.EventTemplateAttribute);

    /// <summary>
    /// F294: the next read of the schedule after the start of this gap is not due yet (with <see cref="ScheduledReadGrace"/> for the read
    /// itself).
    /// </summary>
    private static bool IsWaitingForSchedule((DateTime From, DateTime To) gap, string? cron, DateTime now)
    {
        if (cron is null || !Jobs.QuartzJobScheduler.IsValidCron(cron, out _))
        {
            return false;
        }

        // The end of a read is the moment it started, a little after or before the second of the schedule.
        var next = new Quartz.CronExpression(cron) { TimeZone = TimeZoneInfo.Local }
            .GetTimeAfter(new DateTimeOffset(DateTime.SpecifyKind(gap.From, DateTimeKind.Utc)).AddMinutes(1));

        return next is { } due && due.UtcDateTime + ScheduledReadGrace > now;
    }

    /// <summary>How long a read may take before it counts as late: twice the limit of one run (15 min).</summary>
    private static readonly TimeSpan ScheduledReadGrace = TimeSpan.FromMinutes(30);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, SourceEntityTarget>> ListSourceEntityTargetsAsync(CancellationToken ct)
    {
        var targets = (await db.SourceEntities
                .AsNoTracking()
                .Where(e => e.DeletedAt == null && e.RegistryDefId != null)
                .Join(db.RegistryDefs, e => e.RegistryDefId, r => (int?)r.Id, (e, r) => new { e.Id, RegistryId = r.Id, r.Code, r.NameL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(
                x => x.Id,
                x => new SourceEntityTarget(SourceEntityTargetKind.Registry, x.RegistryId, x.Code, x.NameL10n));

        var calculations = await (
                from s in db.CalcSubjects.AsNoTracking()
                where s.SourceEntityId != null && s.DeletedAt == null
                join m in db.Methodologies.AsNoTracking() on s.MethodologyId equals (int?)m.Id into found
                from m in found.DefaultIfEmpty()

                // A shadow only repeats the numbers of another calculation, an inactive one takes nothing: they are named last.
                orderby s.IsActive, s.ShadowOfId == null, s.Id descending
                select new { SourceEntityId = s.SourceEntityId!.Value, s.Id, s.Code, s.MethodologyId, MethodologyCode = m == null ? null : m.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The calculation goes first, as on the page of the entity; of several the last assignment is the one in use.
        foreach (var x in calculations)
        {
            targets[x.SourceEntityId] = new SourceEntityTarget(
                SourceEntityTargetKind.Calculation, x.Id, x.Code, null, x.MethodologyId, x.MethodologyCode);
        }

        return targets;
    }

    /// <inheritdoc />
    public Task<int?> FindSourceEntityIdAsync(int dataSourceId, SourceEntityKind kind, string code, CancellationToken ct)
        => db.SourceEntities.AsNoTracking()
            .Where(e => e.DataSourceId == dataSourceId && e.Kind == kind && e.Code == code)
            .Select(e => (int?)e.Id)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<SourceEntity> AddSourceEntityAsync(SourceEntity entity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entity);

        db.SourceEntities.Add(entity);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "'UQ_SourceEntity'"))
        {
            // ⛔ B158 c4. The handler check (`SourceEntityCodeExistsAsync`) reads without locking: two simultaneous
            // `POST /sources` both pass it, and the second is rejected by `UQ_SourceEntity`, bypassing the unit of work, so without
            // this branch a bare 500. The same refusal as the check. The index name is in quotes, otherwise
            // `UQ_SourceEntity_Registry` would match too (its refusal is in `SaveSourceEntityAsync`).
            var dataSourceCode = await db.DataSources.AsNoTracking()
                .Where(s => s.Id == entity.DataSourceId)
                .Select(s => s.Code)
                .FirstAsync(ct)
                .ConfigureAwait(false);

            throw CreateSourceEntityHandler.CodeTaken(dataSourceCode, entity.Code);
        }

        return entity;
    }

    /// <inheritdoc />
    public async Task SaveSourceEntityAsync(SourceEntity entity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entity);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (entity.RegistryDefId is { } registryDefId
                                           && SqlConflict.ViolatesIndex(ex, "UQ_SourceEntity_Registry"))
        {
            // ⛔ AN-34 L4-01: the handler check (RegistryBoundByOtherEntityAsync) lost a race with
            // a parallel binding; the index closed it. The same refusal as the check, not a 500.
            throw BindSourceEntityRegistryHandler.AlreadyBound(entity.DataSourceId, registryDefId);
        }
    }

    /// <inheritdoc />
    public Task<bool> RegistryDefExistsAsync(int registryDefId, CancellationToken ct)
        => db.RegistryDefs.AsNoTracking().AnyAsync(r => r.Id == registryDefId, ct);

    /// <inheritdoc />
    /// <remarks>All rows, not only active ones: the <c>UQ_SourceEntity_Registry</c> index does not look at <c>IsActive</c>.</remarks>
    public Task<bool> RegistryBoundByOtherEntityAsync(
        int dataSourceId, int registryDefId, int exceptSourceEntityId, CancellationToken ct)
        => db.SourceEntities.AsNoTracking().AnyAsync(
            e => e.DataSourceId == dataSourceId && e.RegistryDefId == registryDefId && e.Id != exceptSourceEntityId, ct);

    /// <inheritdoc />
    public Task<int?> FindRegistryFieldOwnerAsync(int registryFieldDefId, CancellationToken ct)
        => db.RegistryFieldDefs
            .AsNoTracking()
            .Where(f => f.Id == registryFieldDefId)
            .Select(f => (int?)f.RegistryDefId)
            .FirstOrDefaultAsync(ct);


    /// <inheritdoc />
    public async Task<bool> LockRegistryFieldIsRetiredAsync(int registryFieldDefId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The registry row lock is taken only inside a transaction.");
        }

        _ = await db.Database
            .SqlQuery<int>(
                $"""
                 SELECT d.Id AS Value FROM cfg.RegistryDef AS d WITH (UPDLOCK, HOLDLOCK)
                  WHERE d.Id IN (SELECT f.RegistryDefId FROM cfg.RegistryFieldDef AS f WHERE f.Id = {registryFieldDefId})
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // A second command: the field is read after the lock, not as it was when the first one started.
        return await db.RegistryFieldDefs.AsNoTracking()
            .AnyAsync(f => f.Id == registryFieldDefId && f.RetiredAt != null, ct)
            .ConfigureAwait(false);
    }

    /// <summary>How deep the screen looks for gaps.</summary>
    /// <remarks>
    /// Forty-five days: the reporting month plus the grace period, the same horizon
    /// as in catch-up (<c>CollectionRunner.CatchUpLookback</c>). Different
    /// horizons would give a screen that shows "all good" while the collector is catching up.
    /// </remarks>
    private const int GapLookbackDays = 45;

    /// <summary>For how many hours the mass event deletion block is considered valid for source health.</summary>
    private const int RemovalBlockHealthHours = 24;

    /// <summary>The source units by their symbols: one snapshot of the catalog for the whole batch.</summary>
    /// <remarks>
    /// ⚠ An unrecognized symbol does not get into the dictionary, and a call via
    /// <c>TryGetValue</c> gives <c>null</c>, not a guess. A unit taken
    /// at random is a number multiplied by an unknown factor; an empty unit
    /// is at least visible in the collection report (FR-16.12). One catalog snapshot
    /// (<see cref="UnitCatalog"/>, one query), not a query per point: a
    /// typical batch has a handful of DIFFERENT unit symbols, so a query for each point
    /// separately would be N+1 for no reason.
    ///
    /// ⛔ Z2-02: the symbol is recognized by the same rule as the collection
    /// unit check (<see cref="BoundaryUnitConversion.ResolveSourceSymbol"/>):
    /// PI gives <c>Sm3/h</c>, not the code <c>Sm3_per_h</c>. Until then a point with such a
    /// unit was stored without a unit, and a mixed series (<c>Sm3/h</c> and <c>Sm3/d</c>)
    /// was not seen by materialization (X3-02).
    /// </remarks>
    private async Task<Dictionary<string, int?>> ResolveUnitsAsync(
        IReadOnlyList<SourceDataPoint> points, CancellationToken ct)
    {
        var symbols = points
            .Where(p => !string.IsNullOrWhiteSpace(p.SourceUnitSymbol))
            .Select(p => p.SourceUnitSymbol!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (symbols.Count == 0)
        {
            return [];
        }

        var units = await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false);

        return symbols
            .Select(symbol => (Symbol: symbol, Unit: BoundaryUnitConversion.ResolveSourceSymbol(symbol, units)))
            .Where(x => x.Unit is not null)
            .ToDictionary(x => x.Symbol, x => (int?)x.Unit!.Id, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntity>> ListSourceEntitiesForReclassifyAsync(int dataSourceId, CancellationToken ct)
        => await db.SourceEntities
            .Where(e => e.DataSourceId == dataSourceId)
            .OrderBy(e => e.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListEventMappedSourceEntityIdsAsync(int dataSourceId, CancellationToken ct)
        => await db.SourceEventMaps.AsNoTracking()
            .Where(m => db.SourceEntities.Any(e => e.Id == m.SourceEntityId && e.DataSourceId == dataSourceId))
            .Select(m => m.SourceEntityId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListEntityIdsLastChangedByOperationAsync(int dataSourceId, string operation, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT last.EntityId AS Value
                  FROM (SELECT s.EntityId, s.Operation,
                               ROW_NUMBER() OVER (PARTITION BY s.EntityId ORDER BY s.Id DESC) AS Rn
                          FROM aud.StructureChange AS s
                         WHERE s.EntityType = N'ext.SourceEntity'
                           AND s.EntityId IN (SELECT e.Id FROM ext.SourceEntity AS e WHERE e.DataSourceId = {dataSourceId})) AS last
                 WHERE last.Rn = 1 AND last.Operation = {operation}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
