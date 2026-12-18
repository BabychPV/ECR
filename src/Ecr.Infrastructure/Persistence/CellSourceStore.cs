// src/Ecr.Infrastructure/Persistence/CellSourceStore.cs
using System.Data;
using Ecr.Application.Integration.RawData;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ICellSourceStore"/> над <see cref="EcrDbContext"/> (<c>D-463</c>).</summary>
/// <remarks>
/// ⚠ Кожен запит — seek: мапінги за <c>IX_EntityFieldMap_TargetCell</c>, період за
/// <c>(ProjectId, PeriodKeyValue)</c>, події за <c>IX_CollectionCoverage_PeriodEvents</c> (обидва індекси —
/// міграція <c>D463RawDataReadIndexes</c>). Комірковий вхід відкривають усі користувачі документів, тож
/// скан журналу покриття (мільйони інтервалів за рік) на кожне відкриття інспектора неприпустимий.
/// </remarks>
public sealed class CellSourceStore(EcrDbContext db, Ecr.Application.Ports.IUnitCatalog units) : ICellSourceStore
{
    /// <summary>Події журналу покриття сутності за період, новіші першими.</summary>
    /// <remarks>⚠ <c>PeriodKey IS NOT NULL</c> — дослівно фільтр <c>IX_CollectionCoverage_PeriodEvents</c>: з параметром
    /// оптимізатор сам не виводить його з <c>PeriodKey = @period</c> для фільтрованого індексу.</remarks>
    public const string PeriodEventsSql = """
        SELECT TOP (@take) c.Id, c.[Status], c.Details, c.CoveredFrom
        FROM itg.CollectionCoverage AS c
        WHERE c.SourceEntityId = @entity AND c.PeriodKey = @period
          AND c.[Status] IS NOT NULL AND c.PeriodKey IS NOT NULL
        ORDER BY c.Id DESC;
        """;

    /// <summary>Останній запис журналу змін комірки в екземплярах таблиці документа за названі періоди.</summary>
    /// <remarks>
    /// ⚠ Seek-и: <c>UQ_TableInstance (PeriodKey, DocumentId, TableDefId)</c>, рядок за
    /// <c>(PeriodKey, TableInstanceId, RowKey)</c>, журнал за <c>IX_CellChange_Cell (DocumentId, TableRowId,
    /// ColumnDefId, ChangedAt DESC)</c>. Періодів — один або два (Q-17: фізична адреса — у періоді-власнику).
    /// </remarks>
    public const string LastWriteSql = """
        SELECT TOP (1) c.Origin, c.NewValue, c.ChangedAt
        FROM doc.TableInstance AS i
        JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = @rowKey
        CROSS APPLY (SELECT TOP (1) cc.Origin, cc.NewValue, cc.ChangedAt, cc.Id
                     FROM aud.CellChange AS cc
                     WHERE cc.DocumentId = @document AND cc.TableRowId = r.Id AND cc.ColumnDefId = @column
                     ORDER BY cc.ChangedAt DESC, cc.Id DESC) AS c
        WHERE i.DocumentId = @document AND i.TableDefId = @table AND i.PeriodKey IN (@period, @owner)
          AND ((@copy IS NULL AND i.SheetCopyId IS NULL) OR i.SheetCopyId = @copy)
        ORDER BY c.ChangedAt DESC, c.Id DESC;
        """;

    /// <summary>
    /// B49 (борг V-4): <see cref="LastWriteSql"/> по всіх Id родоводу колонки (<c>@columns</c> — JSON-масив,
    /// <see cref="ColumnPathMapper.LineageAsync"/>): після переносу версії журнал до переносу лежить на Id старої версії.
    /// </summary>
    /// <remarks>Решта — дослівно <see cref="LastWriteSql"/>; засічка <c>IX_CellChange_Cell</c> на кожен Id родоводу.</remarks>
    public const string LastWriteLineageSql = """
        SELECT TOP (1) c.Origin, c.NewValue, c.ChangedAt
        FROM doc.TableInstance AS i
        JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = @rowKey
        CROSS APPLY (SELECT TOP (1) cc.Origin, cc.NewValue, cc.ChangedAt, cc.Id
                     FROM aud.CellChange AS cc
                     WHERE cc.DocumentId = @document AND cc.TableRowId = r.Id
                       AND cc.ColumnDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@columns) AS j)
                     ORDER BY cc.ChangedAt DESC, cc.Id DESC) AS c
        WHERE i.DocumentId = @document AND i.TableDefId = @table AND i.PeriodKey IN (@period, @owner)
          AND ((@copy IS NULL AND i.SheetCopyId IS NULL) OR i.SheetCopyId = @copy)
        ORDER BY c.ChangedAt DESC, c.Id DESC;
        """;

    /// <inheritdoc />
    public async Task<CellFold> FoldAsync(CellSourceMap map, RawSeriesKey window, int maxPoints, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(window);

        if (map.Kind is not { } kind)
        {
            return new CellFold(CellFoldState.NoAggregation, null, null);
        }

        var range = new Domain.Entities.Documents.Period.UtcRange(window.FromUtc, window.ToUtc);
        var needsTime = Jobs.CollectedFold.IsTimeFold(kind);

        // ⛔ Стеля в пам'яті — `maxPoints` (+1 — ознака «довше»): понад неї числа НЕ показуємо, бо часткова сума —
        // хибне число, а не «приблизне» (той самий принцип, що в стелі матеріалізації, D16-03).
        var inside = await Jobs.CollectedFold
            .LoadInsideAsync(db, map.SourceEntityId, map.SourcePath, range, needsTime, maxPoints + 1, ct)
            .ConfigureAwait(false);
        if (inside.Count > maxPoints)
        {
            return new CellFold(CellFoldState.TooManyPoints, null, null);
        }

        var bounds = needsTime
            ? await Jobs.CollectedFold.LoadBoundsAsync(db, map.SourceEntityId, map.SourcePath, range, ct).ConfigureAwait(false)
            : default;

        Ecr.Application.Ports.UnitCatalogSnapshot? catalog = null;
        if ((needsTime && Jobs.CollectedFold.HasForeignEdge(bounds, map.SourceUnitId))
            || Jobs.CollectedFold.NeedsCatalog(kind, map.SourceUnitId, map.TargetUnitId))
        {
            catalog = await units.GetAsync(ct).ConfigureAwait(false);
        }

        // ✎ Аудит 31.10 (G4): «очищено» — лише коли точки вікна справді видаляли (те саме правило, що в матеріалізації).
        var removed = inside.Count == 0
            && await Jobs.CollectedFold.RemovedInWindowAsync(db, map.SourceEntityId, map.SourcePath, range, ct).ConfigureAwait(false);

        var outcome = Jobs.CollectedFold.FoldMap(kind, map.IsStep, map.SourceUnitId, inside, bounds, range, catalog, removed);
        switch (outcome.Kind)
        {
            case Jobs.FoldOutcomeKind.MixedUnits:
                return new CellFold(CellFoldState.MixedUnits, null, null);
            case Jobs.FoldOutcomeKind.Clear:
                return new CellFold(CellFoldState.Cleared, null, null);
        }

        if (outcome.Folded is not { } folded)
        {
            return new CellFold(CellFoldState.NoData, null, null);
        }

        var (storable, failure) = Jobs.CollectedFold.ToStorable(kind, folded, map.SourceUnitId, map.TargetUnitId, catalog);
        return failure is null
            ? new CellFold(CellFoldState.Value, storable, outcome.PercentGood)
            : new CellFold(CellFoldState.UnitFailure, null, outcome.PercentGood);
    }

    /// <inheritdoc />
    public async Task<CellLastWrite?> LastWriteAsync(
        long documentId, int tableDefId, string rowKey, int columnDefId, IReadOnlyList<int> periodKeys, CancellationToken ct,
        long? sheetCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        // B49: родовід колонки — та сама логіка, що в History інспектора (V-4). Інших версій немає — запит як доти.
        var lineage = (await new ColumnPathMapper(db).LineageAsync([columnDefId], documentId, ct).ConfigureAwait(false))
            .GetValueOrDefault(columnDefId) ?? [columnDefId];

        await using var command = await CommandAsync(lineage.Count > 1 ? LastWriteLineageSql : LastWriteSql, ct).ConfigureAwait(false);
        command.Parameters.Add("@document", SqlDbType.BigInt).Value = documentId;
        command.Parameters.Add("@table", SqlDbType.Int).Value = tableDefId;
        command.Parameters.Add("@rowKey", SqlDbType.NVarChar, 100).Value = rowKey;
        if (lineage.Count > 1)
        {
            command.Parameters.Add("@columns", SqlDbType.NVarChar, -1).Value =
                "[" + string.Join(",", lineage.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]";
        }
        else
        {
            command.Parameters.Add("@column", SqlDbType.Int).Value = columnDefId;
        }

        command.Parameters.Add("@period", SqlDbType.Int).Value = periodKeys[0];
        command.Parameters.Add("@owner", SqlDbType.Int).Value = periodKeys[^1];
        command.Parameters.Add("@copy", SqlDbType.BigInt).Value = (object?)sheetCopyId ?? DBNull.Value;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new CellLastWrite(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc))
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellSourceMap>> MapsAsync(
        int columnDefId, string rowKey, int max, CancellationToken ct)
    {
        var rows = await (
                from m in db.EntityFieldMaps.AsNoTracking()
                where m.TargetColumnDefId == columnDefId && m.TargetRowKey == rowKey
                join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
                join su in db.Units.AsNoTracking() on m.SourceUnitId equals (int?)su.Id into sourceUnits
                from su in sourceUnits.DefaultIfEmpty()
                join tu in db.Units.AsNoTracking() on m.TargetUnitId equals (int?)tu.Id into targetUnits
                from tu in targetUnits.DefaultIfEmpty()
                orderby m.Id
                select new
                {
                    m.Id,
                    m.SourceEntityId,
                    e.Code,
                    e.DisplayName,
                    m.SourceField,
                    m.TransformCode,
                    SourceUnit = su == null ? null : su.Code,
                    TargetUnit = tu == null ? null : tu.Code,
                    m.IsActive,
                    m.IsStep,
                    m.SourceUnitId,
                    m.TargetUnitId,
                })
            .Take(max)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ConvertAll(r => new CellSourceMap(
            r.Id, r.SourceEntityId, r.Code, r.DisplayName, r.SourceField,
            RawDataReader.Aggregation(r.TransformCode), r.SourceUnit, r.TargetUnit, r.IsActive,
            Enum.TryParse<Ecr.Domain.Entities.External.AggregationKind>(r.TransformCode, out var kind) ? kind : null,
            r.IsStep, r.SourceUnitId, r.TargetUnitId));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ ОДИН запит (<c>D-603</c>, вимога продуктивності): прив'язка — seek за фільтрованим унікальним індексом
    /// (колонка, рядок) серед активних; мапінг-якір і одиниці — за PK; значення PI — за PK
    /// <c>(TableInstanceId, PeriodKey, BindingId)</c>; рядок — <c>(PeriodKey, TableInstanceId, RowKey)</c>; значення
    /// комірки й позначка — за PK <c>(PeriodKey, TableRowId, ColumnDefId)</c>. Без прив'язки — порожній результат.
    /// </remarks>
    public async Task<CellBindingState?> BindingAsync(
        long tableInstanceId, int periodKey, int tableDefId, int columnDefId, string rowKey, CancellationToken ct)
    {
        var row = await (
                from b in db.CellSourceBindings.AsNoTracking()
                where b.IsActive && b.ColumnDefId == columnDefId && b.RowKey == rowKey && b.TableDefId == tableDefId
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
                join su in db.Units.AsNoTracking() on m.SourceUnitId equals (int?)su.Id into sourceUnits
                from su in sourceUnits.DefaultIfEmpty()
                join tu in db.Units.AsNoTracking() on m.TargetUnitId equals (int?)tu.Id into targetUnits
                from tu in targetUnits.DefaultIfEmpty()
                from v in db.CellSourceValues.AsNoTracking()
                    .Where(v => v.TableInstanceId == tableInstanceId && v.PeriodKey == periodKey && v.BindingId == b.Id)
                    .DefaultIfEmpty()
                from r in db.TableRows.AsNoTracking()
                    .Where(r => r.PeriodKeyValue == periodKey && r.TableInstanceId == tableInstanceId && r.RowKeyValue == rowKey)
                    .DefaultIfEmpty()
                from c in db.CellValues.AsNoTracking()
                    .Where(c => r != null && c.PeriodKeyValue == periodKey && c.TableRowId == r.Id && c.ColumnDefId == columnDefId)
                    .DefaultIfEmpty()
                from o in db.CellFormulaOverrides.AsNoTracking()
                    .Where(o => r != null && o.PeriodKeyValue == periodKey && o.TableRowId == r.Id && o.ColumnDefId == columnDefId
                                && o.SourceKind == Domain.Entities.Documents.CellOverrideSourceKind.Pi)
                    .DefaultIfEmpty()
                from u in db.Users.AsNoTracking().Where(u => o != null && u.Id == o.SetByUserId).DefaultIfEmpty()
                orderby b.Id
                select new
                {
                    b.Id,
                    b.Aggregation,
                    b.IsStep,
                    b.WindowKind,
                    b.StartMonthOffset,
                    b.StartDay,
                    b.StartHour,
                    b.EndMonthOffset,
                    b.EndDay,
                    b.EndHour,
                    b.AllowManualOverride,
                    MapId = m.Id,
                    m.SourceEntityId,
                    e.Code,
                    e.DisplayName,
                    m.SourceField,
                    SourceUnit = su == null ? null : su.Code,
                    TargetUnit = tu == null ? null : tu.Code,
                    MapIsActive = m.IsActive,
                    m.SourceUnitId,
                    m.TargetUnitId,
                    HasValue = v != null,
                    PiValue = v == null ? null : v.Value,
                    PiPercentGood = v == null ? null : v.PercentGood,
                    PiPointCount = v == null ? (int?)null : v.PointCount,
                    PiWindowStart = v == null ? (DateTime?)null : v.WindowStartUtc,
                    PiWindowEnd = v == null ? (DateTime?)null : v.WindowEndUtc,
                    PiFoldedAt = v == null ? (DateTime?)null : v.FoldedAt,
                    CellValue = c == null || c.IsEmpty ? null : c.ValueNumeric,
                    HasOverride = o != null,
                    OverrideReason = o == null ? null : o.Reason,
                    OverrideBy = u == null ? null : u.DisplayName,
                    OverrideAt = o == null ? (DateTime?)null : o.SetAt,
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        var map = new CellSourceMap(
            row.MapId, row.SourceEntityId, row.Code, row.DisplayName, row.SourceField,
            row.Aggregation.ToString(), row.SourceUnit, row.TargetUnit, row.MapIsActive,
            row.Aggregation, row.IsStep, row.SourceUnitId, row.TargetUnitId);

        var value = row.HasValue
            ? new CellSourceValueState(
                row.PiValue, row.PiPercentGood, row.PiPointCount ?? 0,
                Utc(row.PiWindowStart!.Value), Utc(row.PiWindowEnd!.Value), Utc(row.PiFoldedAt!.Value))
            : null;

        var manual = row.HasOverride
            ? new CellPiOverrideView(row.CellValue, row.OverrideReason!, row.OverrideBy, Utc(row.OverrideAt!.Value))
            : null;

        return new CellBindingState(
            row.Id, row.Aggregation, row.IsStep, row.WindowKind,
            row.StartMonthOffset, row.StartDay, row.StartHour, row.EndMonthOffset, row.EndDay, row.EndHour,
            row.AllowManualOverride, map, value, row.CellValue, manual);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <inheritdoc />
    public async Task<CellPeriodWindow?> PeriodAsync(long documentId, int periodKey, CancellationToken ct)
        => await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Periods.AsNoTracking() on d.ProjectId equals p.ProjectId
                where p.PeriodKeyValue == periodKey
                join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
                select new CellPeriodWindow(p.PeriodStart, p.PeriodEnd, project.TimeZoneId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellSourceEvent>> PeriodEventsAsync(
        int sourceEntityId, int periodKey, int take, CancellationToken ct)
    {
        await using var command = await CommandAsync(PeriodEventsSql, ct).ConfigureAwait(false);
        command.Parameters.Add("@take", SqlDbType.Int).Value = take;
        command.Parameters.Add("@entity", SqlDbType.Int).Value = sourceEntityId;
        command.Parameters.Add("@period", SqlDbType.Int).Value = periodKey;

        var result = new List<CellSourceEvent>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new CellSourceEvent(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
        }

        return result;
    }

    private async Task<SqlCommand> CommandAsync(string sql, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = RawDataReader.CommandTimeoutSeconds;
        if (db.Database.CurrentTransaction?.GetDbTransaction() is SqlTransaction transaction)
        {
            command.Transaction = transaction;
        }

        return command;
    }
}
