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

/// <summary>Реалізація <see cref="ICollectionStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// Джерело істини щодо того, за які інтервали дані вже є, — це
/// <c>itg.CollectionCoverage</c>, а не <c>Watermark</c> у розкладі:
/// watermark — оптимізація, а не стан, і його втрата не має коштувати даних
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
    /// ⛔ <c>WHERE NOT EXISTS</c> + унікальний <c>UQ_SourceElementKey</c>: наявна адреса не перезаписується, повтор і
    /// паралельний прогін нічого не дублюють (порушення унікальності від гонки — 2601/2627 — ковтається: адресу вже видано).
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
                // Паралельний прогін видав адресу першим — вона вже має власника.
            }
        }
    }

    /// <inheritdoc />
    public Task<SourceEntity?> FindSourceEntityAsync(int sourceEntityId, CancellationToken ct)
        => db.SourceEntities.FirstOrDefaultAsync(e => e.Id == sourceEntityId && e.IsActive && e.DeletedAt == null, ct); // ✎ #1300: кошик — не ціль

    /// <inheritdoc />
    public Task<SourceEntity?> FindSourceEntityAnyStateAsync(int sourceEntityId, CancellationToken ct)
        => db.SourceEntities.FirstOrDefaultAsync(e => e.Id == sourceEntityId && e.DeletedAt == null, ct); // ✎ #1300: з кошика — лише «Відновити»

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

        // ⚠ Відмова джерела — теж ЗАВЕРШЕННЯ, зі статусом і кодом. Прогін, що
        // лишився «Running» назавжди, виглядає як довгий: його чекають замість
        // того, щоб подивитися на джерело.
        run.Complete(status, pointsRetrieved, clock.UtcNow, errorMessage);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Upsert за ПРИРОДНИМ ключем, а не вставка. Повторний запуск того
    /// самого діапазону не має дублювати точок (ФВ-11.3) — саме це робить
    /// наздоганяння безпечним: інакше кожне відновлення після простою
    /// подвоювало б суму за період.
    /// <para>
    /// ⛔ Одним set-based <c>MERGE</c> на батч, без change tracker і без
    /// читання наявних точок у пам'ять (аудит B4/P6). Попередня форма —
    /// «прочитати наявні <c>Take(100 000)</c> → <c>Add</c> решту →
    /// <c>SaveChanges</c>» — мала три шляхи до <c>UQ_RawDataPoint</c>, і
    /// кожен відкидав ВЕСЬ батч:
    /// (а) мітка з точністю <c>DateTime</c> (100 нс) не знаходила збереженої
    /// <c>datetime2(3)</c>; (б) дві точки з однаковою міткою в одному батчі
    /// (PI це допускає) — друга не бачила першої; (в) понад стелю наявних
    /// точок решту не читали і вставляли вдруге. Тепер ключ порівнює сама
    /// база, мітка нормалізується до мілісекунд ДО порівняння, дублікат
    /// батча згортається (виграє ОСТАННЯ точка — як і раніше, коли пізніший
    /// <c>SetValue</c> перезаписував ранішній), а стелі читання немає зовсім.
    /// </para>
    /// <para>
    /// ⚠ Паралельний збір (ручний «зібрати зараз» поруч із плановим, або Hours і Fuel
    /// одного документа) серіалізується <c>sp_getapplock</c> на таблицю (<see cref="RawPointLockResource"/>) у
    /// транзакції БАТЧА, а не прогону: лок живе мілісекунди, два прогони
    /// чергуються батчами і не чекають один одного годинами, а check-then-insert
    /// всередині <c>MERGE</c> більше не має вікна для гонки. Лок у задачі
    /// (<c>CollectionJob</c>) обрано НЕ було: він тримав би з'єднання весь
    /// прогін (до 15 хв) і не захищав би інших викликачів сховища.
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

        // Так само одним запитом на батч, не по точці: у батчі — тисячі
        // точок, але зазвичай лічені одиниці джерела (усі точки одного
        // джерела зазвичай в одній одиниці) — без цього кожна точка тягла б
        // окремий SELECT до uom.Unit (N+1).
        var unitIds = await ResolveUnitsAsync(points, ct).ConfigureAwait(false);

        // ⛔ Значення лягає В ОДИНИЦІ ДЖЕРЕЛА (ФВ-16.10, D-79). Конвертувати
        // тут означало б, що повторний перерахунок з архіву дасть інший
        // результат, якщо мапінг одиниць за цей час змінили — і ніхто не
        // зможе сказати, яке число правильне.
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

    /// <summary>Точність <c>ext.RawDataPoint.Timestamp</c> — <c>datetime2(3)</c>, тобто мілісекунди.</summary>
    /// <remarks>
    /// ⚠ ВІДКИДАННЯ, а не округлення: саме так <c>SqlClient</c> пише
    /// <c>DateTime</c> у параметр <c>datetime2(3)</c> (ділить тіки націло), і
    /// так лягли всі точки, записані до цієї зміни через EF. Округлення дало б
    /// для <c>…:00.1236</c> ключ <c>.124</c> там, де в базі вже лежить
    /// <c>.123</c>, — і та сама точка з'явилася б удруге на мілісекунду пізніше.
    /// </remarks>
    /// <param name="timestamp">Мітка часу від джерела.</param>
    /// <returns>Мітка, обрізана до мілісекунд; <see cref="DateTime.Kind"/> зберігається.</returns>
    public static DateTime ToStoredPrecision(DateTime timestamp)
        => new(timestamp.Ticks - (timestamp.Ticks % TimeSpan.TicksPerMillisecond), timestamp.Kind);

    /// <summary>Формат мітки в JSON-параметрі: ISO без зони, рівно три знаки дробу.</summary>
    /// <remarks>⚠ Без <c>Z</c>: <c>datetime2</c> в <c>OPENJSON … WITH</c> суфікс зони не приймає (див. <c>MaterializationTargets</c>).</remarks>
    private const string StoredTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fff";

    /// <summary>
    /// Ресурс <c>sp_getapplock</c>, що серіалізує ЗАПИС сирих точок усіх сутностей (одна таблиця — один лок).
    /// </summary>
    /// <remarks>
    /// ⛔ Було: лок на СУТНІСТЬ (<c>Ecr.RawDataPoint:{id}</c>). Він ділив лише два збори тієї самої сутності, а
    /// збори РІЗНИХ сутностей (Hours і Fuel одного документа) йшли паралельно в той самий унікальний індекс
    /// <c>UQ_RawDataPoint (SourceEntityId, SourcePath, Timestamp)</c>: ключі різних сутностей лежать поруч в одному
    /// індексі, і діапазонні замки MERGE сусідніх сутностей перетинаються на межах діапазонів — 1205 у ~80 подіях на
    /// 20 перших зборів (RC19 P3-1), по три повтори EF не завжди вистачало. Один лок на таблицю прибирає саме
    /// паралельний запис у неї; батч — мілісекунди, тож черга коротка.
    /// </remarks>
    public const string RawPointLockResource = "Ecr.RawDataPoint";

    /// <summary>Скільки чекати лок запису сирих точок, мс; менше за <c>CommandTimeout</c> (60 с).</summary>
    private const int RawPointLockTimeoutMs = 30_000;

    /// <summary>Set-based upsert батча сирих точок.</summary>
    /// <remarks>
    /// ⚠ Типи в <c>OPENJSON … WITH</c> навмисно ШИРШІ за колонки
    /// (<c>nvarchar(4000)</c> проти <c>nvarchar(400)</c>): вужчий тип мовчки
    /// обрізав би шлях чи текст, і точка лягла б під чужим ключем. Із широким
    /// задовгий рядок падає на вставці так само голосно, як падав через EF.
    /// Число — рядком і <c>CAST</c>: JSON-число могло б пройти через
    /// <c>float</c> (D-30).
    /// <para>
    /// ⚠ <c>SET XACT_ABORT ON</c>: будь-яка помилка відкочує транзакцію
    /// батча цілком і звільняє лок; <c>EnableRetryOnFailure</c> повторює
    /// весь пакет — він ідемпотентний.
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

    /// <summary>Рядок JSON-параметра upsert'а; імена властивостей — шляхи в <c>OPENJSON … WITH</c>.</summary>
    /// <param name="Ordinal">Позиція в батчі: за однакового ключа виграє пізніша.</param>
    /// <param name="SourcePath">Шлях атрибута.</param>
    /// <param name="Timestamp">Мітка, уже обрізана до мілісекунд, рядком ISO.</param>
    /// <param name="ValueNumeric">Число рядком (інваріантна культура).</param>
    /// <param name="ValueString">Текст.</param>
    /// <param name="UnitId">Одиниця джерела.</param>
    /// <param name="Quality">Якість від джерела.</param>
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
    /// ⚠ Під тим самим локом таблиці, що й upsert (<see cref="RawPointLockResource"/>), і одним пакетом: мітки —
    /// у табличну змінну з ключем (а не <c>OPENJSON</c> у кожному <c>NOT EXISTS</c>), діапазон — пошуком по
    /// <c>UQ_RawDataPoint</c> (сутність, шлях, мітка).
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

        // ⚠ Порожній перелік — «джерело за інтервал не має жодної точки»: видаляється все (D-462). Повноту
        // відповіді гарантує викликач — сховище не знає, чи читання було успішним.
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

    /// <summary>Видалення сирих точок атрибута, яких джерело за інтервал не віддало (D-462).</summary>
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
    /// ⚠ Рядок події — нульової довжини в момент запису (<c>CoveredFrom =
    /// CoveredTo</c> = годинник сховища), без прогону й періоду, як і решта
    /// подій журналу (<see cref="CollectionCoverage.Skipped"/>, Q-186):
    /// «коли» у стрічці подій означає момент відмови, а сам непрочитаний
    /// інтервал їде параметрами конверта. Острови покриття його не бачать
    /// двічі: за статусом (<c>Status IS NULL</c>) і за нульовою довжиною.
    /// <para>
    /// ⚠ Дедуп — ключ <c>key</c> параметром ЗОВНІШНЬОГО рівня конверта
    /// (<see cref="DedupKeyParam"/>): суфікс «; key=…», як у
    /// <c>RegistrySyncJob</c>, зламав би JSON, і шухляда показала б сирий
    /// рядок. Перевірка й вставка — одним пакетом під <c>UPDLOCK, HOLDLOCK</c>:
    /// два прогони тієї самої сутності не запишуть ту саму подію двічі.
    /// </para>
    /// <para>
    /// ⚠ Конверт, що не влазить у <c>nvarchar(1000)</c>, пишеться без
    /// вкладеної причини (лишаються атрибут, інтервал і ключ): причину з кодом
    /// усе одно несе <c>ErrorMessage</c> прогону.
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

        // ⚠ Шаблон LIKE — рівно та форма, якою кодувальник пише параметр:
        // ключ — шістнадцятковий, тож символів-шаблонів LIKE у ньому немає.
        var pattern = string.Concat("%\"", DedupKeyParam, "\":\"", key, "\"%");

        // ⛔ Y2-01: предикат дослівно = фільтр IX_CollectionCoverage_RegistryEvents
        // (Status IS NOT NULL AND PeriodKey IS NULL) плюс явна підказка індексу. Без них план —
        // скан кластерного PK під HOLDLOCK: діапазон до +∞ і стоп УСІХ вставок покриття (острови,
        // матеріалізація, синк) на весь час скану журналу. З ними діапазон — лише на ключах
        // (SourceEntityId, Id) однієї сутності, а острови (Status IS NULL) в індекс не потрапляють.
        // Подія тут завжди з PeriodKey NULL (див. INSERT). Розійдеться фільтр індексу із запитом —
        // SQL Server відмовить помилкою 8622, а не просканує мовчки (той самий прийом, що в черзі).
        // Мітка-коментар — щоб план знайшов CollectionCoverageDedupPlanTests.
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

    /// <summary>Ім'я параметра конверта події, що несе ключ дедуплікації.</summary>
    public const string DedupKeyParam = "key";

    /// <summary>Мітка запиту дедупу подій покриття — ДОСЛІВНО коментар у тексті SQL (план шукає <c>CollectionCoverageDedupPlanTests</c>).</summary>
    internal const string CoverageEventDedupTag = "ecr:coverage-event-dedup";

    /// <summary>
    /// Ключ дедуплікації події: відбиток (сутність, атрибут, інтервал, статус, код).
    /// </summary>
    /// <remarks>
    /// ⚠ Мітки — з точністю <c>datetime2(3)</c> (<see cref="ToStoredPrecision"/>): той
    /// самий інтервал, прочитаний удруге з іншими тіками, мусить дати той самий ключ.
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
    /// ⚠ Повертає вже ЗЛИТІ інтервали (острови), а не сирі рядки журналу —
    /// див. <see cref="ReadCoverageIslandsAsync"/>. Для <c>GapFinder</c> це те
    /// саме: він сам зливає суміжні й перекриті інтервали, тож прогалини
    /// однакові, а рядків — одиниці замість сотень тисяч.
    /// </remarks>
    public async Task<IReadOnlyList<TimeInterval>> GetCoverageAsync(
        int sourceEntityId, DateTime notBefore, CancellationToken ct)
        => (await ReadCoverageIslandsAsync([sourceEntityId], notBefore, ct).ConfigureAwait(false))
            .ConvertAll(i => new TimeInterval(i.FromUtc, i.ToUtc));

    /// <summary>
    /// Покриття сутностей від <paramref name="notBefore"/>, злите в острови
    /// самою базою (аудит P5).
    /// </summary>
    /// <remarks>
    /// ⛔ Попередня форма — «усі рядки покриття, <c>OrderBy(CoveredFrom)</c>,
    /// <c>Take(100 000)</c>» — з ростом журналу відрізала САМЕ СВІЖІ інтервали:
    /// <c>WriteCoverageAsync</c> дописує рядок кожним прогоном і ніколи їх не
    /// зливає, тож за кілька місяців стеля наставала, і екран джерел
    /// (а з ним <c>SourcesHealthCheck</c> і наздоганяння) бачив «прогалину»
    /// там, де дані є. Тепер стелі немає: у пам'ять їде лише результат
    /// злиття, а його розмір обмежений вікном, а не історією.
    /// <para>
    /// ⛔ Лише інтервали ПРОГОНІВ (<c>Status IS NULL</c>). Рядки подій журналу
    /// (<see cref="CollectionCoverage.Skipped"/>, <c>SkippedRegistry</c>) — у
    /// тій самій таблиці, нульової довжини і про покриття нічого не кажуть.
    /// </para>
    /// <para>
    /// Злиття — те саме правило, що в <c>GapFinder</c>: новий острів
    /// починається, лише коли <c>CoveredFrom</c> СТРОГО пізніше за найпізніший
    /// <c>CoveredTo</c> попередніх рядків; суміжні інтервали зливаються.
    /// </para>
    /// </remarks>
    private async Task<List<CoverageIsland>> ReadCoverageIslandsAsync(
        IReadOnlyCollection<int> sourceEntityIds, DateTime notBefore, CancellationToken ct)
    {
        var ids = JsonSerializer.Serialize(sourceEntityIds);

        // ⛔ `SqlQuery` у ad-hoc тип оминає конвертер `UtcDateTimeColumns`, тож
        // межі приходять із `Kind = Unspecified`. Без явного `Utc` PI Web API
        // трактував їх як місцевий час сервера і читав зі зсувом на пояс
        // (аудит 2026-10-03, L3-01; регресія V-13).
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

    /// <summary>Острів покриття: злиті суміжні й перекриті інтервали однієї сутності.</summary>
    /// <param name="SourceEntityId">Сутність джерела.</param>
    /// <param name="FromUtc">Початок острова.</param>
    /// <param name="ToUtc">Кінець острова.</param>
    private sealed record CoverageIsland(int SourceEntityId, DateTime FromUtc, DateTime ToUtc);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Стелі вибірки тут немає навмисно — вона вже є в самому запиті:
    /// мапінгів на одну сутність джерела одиниці, і <c>Take</c> міг би тихо
    /// відрізати саме той, чия одиниця змінилася.
    /// <para>
    /// ⛔ Лише мапінги на КОЛОНКУ (<see cref="FieldTargetKind.Column"/>).
    /// Атрибут, змаплений на поле довідника, — не часовий ряд: його поточне
    /// значення читає <c>RegistrySyncJob</c> (<c>ФВ-8.11</c>, S5). Без звуження
    /// збирач тягнув би історію атрибута довідника в <c>ext.RawDataPoint</c>,
    /// де її не читає ніхто, а зміна його одиниці ставила б на паузу мапінг,
    /// якого збір не стосується.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<EntityFieldMap>> GetFieldMapsAsync(
        int sourceEntityId, CancellationToken ct)
        => await db.EntityFieldMaps
            .AsNoTracking()
            .Where(m => m.SourceEntityId == sourceEntityId && m.IsActive && m.TargetKind == FieldTargetKind.Column)
            .OrderBy(m => m.SourceField)
            .Take(MaxFieldMaps)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Стеля вибірки мапінгів; тисяча полів на одну сутність — вже аварія.</summary>
    private const int MaxFieldMaps = 1_000;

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
            // ⛔ D-3: перевірка обробника (FieldMapExistsAsync) програла гонці з паралельним
            // заведенням тієї самої пари - індекс закрив її. Та сама відмова, що й у перевірки, а не 500.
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
        // Мапінги збору читаються без відстеження, тож пауза — окремим
        // відстежуваним читанням і власним збереженням.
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

    /// <inheritdoc />
    public async Task RemoveFieldMapAsync(EntityFieldMap map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);

        // ⛔ D-603: мапінг — «якір збору» прив'язок комірок до PI (`ext.CellSourceBinding`, FK Restrict). Без цієї
        // перевірки видалення падало б порушенням FK (500); відмова — та сама 409 стану мапінгу, з числом прив'язок.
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
        // ⚠ Один запит на три числа, а не три запити. Лічильник тут — це
        // подробиця відмови, і платити за неї трьома походами в таблицю, у
        // якій мільйони рядків, не варто.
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
    public async Task<IReadOnlyList<int>> FindProjectIdsUsingColumnAsync(int columnDefId, CancellationToken ct)
    {
        // ⚠ Той самий шлях «колонка → таблиця → екземпляр → документ», що в
        // `MaterializationTargets`: саме ним мапінг і пише.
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

        // ✎ B74 P3 (D-576): і проєкти, куди шаблон колонки ПРИЄДНАНО (doc.ProjectTemplate), а не лише основний.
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
        // ⚠ Три запити на весь перелік, а не три на кожну сутність: джерел
        // десятки, і N+1 тут перетворив би екран конфігуратора на сотні
        // звернень до бази.
        var entities = await db.SourceEntities
            .AsNoTracking()
            .Where(e => e.DeletedAt == null) // ✎ integ-source-delete-cascade: видалені — у кошику
            .OrderBy(e => e.Code)
            .Take(MaxSourceEntities)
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
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (entities.Count == 0)
        {
            return [];
        }

        var ids = entities.ConvertAll(e => e.Id);

        // ⚠ Лише з'єднання цих сутностей: зовнішній ключ гарантує, що кожне
        // знайдеться, тож код з'єднання ніколи не підміняється заглушкою.
        var dataSourceIds = entities.Select(e => e.DataSourceId).Distinct().ToList();

        var transports = await db.DataSources
            .AsNoTracking()
            .Where(s => dataSourceIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Transport, s.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ AN-56: останній прогін КОЖНОЇ сутності одним запитом — OUTER APPLY (TOP 1 за Id спадно) = seek у
        // `IX_CollectionRun_SourceEntityId_Id` на сутність. Колишня форма «20 000 найсвіжіших прогонів усіх сутностей,
        // згорнути в пам'яті» читала ВСІ прогони цих сутностей (сортування за StartedAt поза індексом; на Land - роки
        // прогонів кожні 15 хв) на кожен перелік і кожну пробу /health/ready, і втрачала останній прогін сутності, чиї
        // прогони старші за 20 000 чужих (екран показував «не збиралось»). Id - identity, вставляється в момент
        // старту прогону, тож порядок за Id = порядок за StartedAt; так само читає `RawDataReader.LastCollectionAsync`.
        var lastRun = (await db.SourceEntities
                .AsNoTracking()
                .Where(e => ids.Contains(e.Id))
                .Select(e => new
                {
                    e.Id,
                    Run = db.CollectionRuns
                        .Where(r => r.SourceEntityId == e.Id)
                        .OrderByDescending(r => r.Id)
                        .Select(r => new { r.FinishedAt, r.Status, r.PointsRetrieved })
                        .FirstOrDefault(),
                })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(x => x.Run is not null)
            .ToDictionary(x => x.Id, x => x.Run!);

        var now = clock.UtcNow;
        var gapWindowFrom = now.AddDays(-GapLookbackDays);

        // ⛔ Лише вікно, в якому екран шукає прогалину, і вже злите базою
        // (аудит P5): уся історія зі стелею «найстаріше першим» відрізала
        // свіже й малювала прогалину там, де дані є.
        var coverage = (await ReadCoverageIslandsAsync(ids, gapWindowFrom, ct).ConfigureAwait(false))
            .ToLookup(c => c.SourceEntityId, c => new TimeInterval(c.FromUtc, c.ToUtc));

        // ⛔ Б3 рев'ю «Аудита»: масове видалення подій заблоковано лімітом — це відмова джерела, яку не можна лишати
        // «зеленою». Подія покриття — нульової довжини, тож прогалиною через острови вона не стає; сигнал — свіжа
        // (за останню добу) подія `SourceDataRefused` з ключем `eventRemovalLimit`: блок повторюється кожним
        // прогоном, поки людина не підтвердить видалення чи джерело не повернеться в норму.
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

        var transportById = transports.ToDictionary(s => s.Id, s => s.Transport.ToString());
        var codeById = transports.ToDictionary(s => s.Id, s => s.Code);

        return entities.ConvertAll(entity =>
        {
            var run = lastRun.GetValueOrDefault(entity.Id);

            // ⚠ Прогалина шукається ТИМ САМИМ кодом, що й наздоганяння:
            // друга реалізація «що таке дірка» показувала б на екрані одне,
            // а збирала б інше. Злиття в SQL прогалин не змінює — GapFinder
            // зливає так само.
            var gaps = Ecr.Application.Integration.GapFinder.Find([.. coverage[entity.Id]], gapWindowFrom, now);

            return new SourceEntityStatus(
                entity.Id,
                entity.Code,
                entity.DisplayName,
                entity.EntityPath,
                transportById.GetValueOrDefault(entity.DataSourceId, "—"),
                entity.IsActive,
                run is null ? null : new CollectionRunStatus(run.FinishedAt, run.Status, run.PointsRetrieved),
                gaps.Count > 0 ? gaps[0].From : removalBlocked.TryGetValue(entity.Id, out var blockedAt) ? blockedAt : null,
                entity.DataSourceId,
                codeById[entity.DataSourceId],
                entity.OnMissingInSource,
                entity.ValidFromAttribute,
                entity.ValidToAttribute,
                entity.ValidToInclusive,
                entity.RegistryDefId,
                entity.Kind,
                entity.OwnerEntityId,
                entity.KeyAttribute);
        });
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
            // ⛔ B158 c4. Перевірка обробника (`SourceEntityCodeExistsAsync`) читає без блокування: два одночасні
            // `POST /sources` проходять її обидва, і другого відбиває `UQ_SourceEntity` — повз одиницю роботи, тож без
            // цієї гілки голий 500. Та сама відмова, що й у перевірки. Ім'я індексу — в лапках: інакше збігся б і
            // `UQ_SourceEntity_Registry` (його відмова — у `SaveSourceEntityAsync`).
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
            // ⛔ AN-34 L4-01: перевірка обробника (RegistryBoundByOtherEntityAsync) програла гонці з
            // паралельною прив'язкою - індекс закрив її. Та сама відмова, що й у перевірки, а не 500.
            throw BindSourceEntityRegistryHandler.AlreadyBound(entity.DataSourceId, registryDefId);
        }
    }

    /// <inheritdoc />
    public Task<bool> RegistryDefExistsAsync(int registryDefId, CancellationToken ct)
        => db.RegistryDefs.AsNoTracking().AnyAsync(r => r.Id == registryDefId, ct);

    /// <inheritdoc />
    /// <remarks>Усі рядки, не лише активні: індекс <c>UQ_SourceEntity_Registry</c> на <c>IsActive</c> не дивиться.</remarks>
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

    /// <summary>Стеля переліку сутностей збору.</summary>
    private const int MaxSourceEntities = 5_000;

    /// <summary>Наскільки глибоко екран шукає прогалини.</summary>
    /// <remarks>
    /// Сорок п'ять діб — звітний місяць плюс пільговий строк, той самий обрій,
    /// що й у наздоганянні (<c>CollectionRunner.CatchUpLookback</c>). Різні
    /// обрії давали б екран, який показує «все добре», поки збирач наздоганяє.
    /// </remarks>
    private const int GapLookbackDays = 45;

    /// <summary>Скільки годин блок масового видалення подій вважається чинним для здоров'я джерел.</summary>
    private const int RemovalBlockHealthHours = 24;

    /// <summary>Одиниці джерела за їхніми символами — один знімок довідника на весь батч.</summary>
    /// <remarks>
    /// ⚠ Нерозпізнаний символ не потрапляє у словник, і виклик через
    /// <c>TryGetValue</c> дає <c>null</c>, а не здогадку. Одиниця, взята
    /// навмання, — це число, помножене невідомо на що; порожня одиниця
    /// принаймні видима у звіті про збір (ФВ-16.12). Один знімок довідника
    /// (<see cref="UnitCatalog"/>, одним запитом), а не по запиту на точку: у
    /// типовому батчі — лічені РІЗНІ символи одиниць, тож запит на кожну точку
    /// окремо був би N+1 без жодної причини.
    ///
    /// ⛔ Z2-02: символ розпізнається тим самим правилом, що й перевірка
    /// одиниці збору (<see cref="BoundaryUnitConversion.ResolveSourceSymbol"/>):
    /// PI дає <c>Sm3/h</c>, а не код <c>Sm3_per_h</c>. Доти точка з такою
    /// одиницею лягала без одиниці, і змішаний ряд (<c>Sm3/h</c> і <c>Sm3/d</c>)
    /// матеріалізація не бачила (X3-02).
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
