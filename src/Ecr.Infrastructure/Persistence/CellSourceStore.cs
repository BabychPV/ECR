// src/Ecr.Infrastructure/Persistence/CellSourceStore.cs
using System.Data;
using Ecr.Application.Documents;
using Ecr.Application.Integration.RawData;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICellSourceStore"/> over <see cref="EcrDbContext"/> (<c>D-463</c>).</summary>
/// <remarks>
/// ⚠ Every query is a seek: mappings by <c>IX_EntityFieldMap_TargetCell</c>, the period by
/// <c>(ProjectId, PeriodKeyValue)</c>, events by <c>IX_CollectionCoverage_PeriodEvents</c> (both indexes - the
/// migration <c>D463RawDataReadIndexes</c>). The cell entry is opened by all document users, so
/// a scan of the coverage journal (millions of intervals per year) on every inspector open is unacceptable.
/// </remarks>
public sealed class CellSourceStore(
    EcrDbContext db, Ecr.Application.Ports.IUnitCatalog units, Caching.MonthMoveMemory? moves = null) : ICellSourceStore
{
    /// <summary>Coverage journal events about the data of one tag for the period, newest first (<see cref="CellSourceHandler.Concerns"/>).</summary>
    /// <remarks>The index holds everything the conditions read: the events of the source in one month are looked through in it until enough of
    /// them are of this tag. ⚠ <c>PeriodKey IS NOT NULL</c> is verbatim the filter of <c>IX_CollectionCoverage_PeriodEvents</c>: with a parameter
    /// the optimizer does not infer it from <c>PeriodKey = @period</c> for a filtered index.
    /// <para>
    /// F54: JSON is read only where the text holds the number of the mapping or the tag as the codec writes them (<see cref="WrittenAs"/>). A source
    /// with tens of thousands of events of other tags cost a second of the processor for one opened cell. The text only narrows: what counts is
    /// still said by the two conditions over the JSON. The search is binary, over capital letters: by the rules of a language it costs more than
    /// the JSON does.
    /// </para>
    /// </remarks>
    public const string PeriodEventsSql = $"""
        SELECT TOP (@take) c.Id, c.[Status], c.Details, c.CoveredFrom
        FROM itg.CollectionCoverage AS c
        CROSS APPLY (SELECT CASE WHEN (CHARINDEX(@mapText COLLATE Latin1_General_100_BIN2, c.Details COLLATE Latin1_General_100_BIN2) > 0
                                       OR CHARINDEX(UPPER(@pathText COLLATE Latin1_General_100_CI_AS) COLLATE Latin1_General_100_BIN2,
                                                    UPPER(c.Details COLLATE Latin1_General_100_CI_AS) COLLATE Latin1_General_100_BIN2) > 0)
                                      AND ISJSON(c.Details) = 1 THEN c.Details END AS Envelope) AS d
        WHERE c.SourceEntityId = @entity AND c.PeriodKey = @period
          AND c.[Status] IS NOT NULL AND c.PeriodKey IS NOT NULL
          AND c.[Status] IN ('{CollectionCoverage.PartialCoverage}', '{CollectionCoverage.SkippedNoData}', '{CollectionCoverage.SkippedPointCeiling}')
          AND (JSON_VALUE(d.Envelope, '$.p.mapId') = CONVERT(nvarchar(20), @map)
               OR JSON_VALUE(d.Envelope, '$.p.field') COLLATE Latin1_General_100_CI_AS = @path)
        ORDER BY c.Id DESC;
        """;

    /// <summary>The entry of the change log that wrote what the cell holds, of all the months its number may have come from.</summary>
    /// <remarks>
    /// <para>
    /// F232: the rule of the load (<c>IntegrationCellPatcher</c>) and of the mark (<see cref="FieldMapConversionStore"/>). The last entry of the month that
    /// keeps the number (<c>@owner</c>), when it is a number; otherwise that of the latest month whose last entry is one. A cell that holds nothing now
    /// has no number from another month: only its own month counts, so the one who emptied it is still found.
    /// </para>
    /// <para>
    /// ⚠ Seeks, for each of the at most twelve months: <c>UQ_TableInstance (PeriodKey, DocumentId, TableDefId)</c>, the row by
    /// <c>(PeriodKey, TableInstanceId, RowKey)</c>, the cell by its key, the log by <c>IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)</c>.
    /// The last entry is the one with the highest Id, as for the load and the mark: the clocks of two servers may differ. The index holds the Id, so the entries
    /// of the one cell are looked through in it, and only the last one is read from the log.
    /// </para>
    /// </remarks>
    public const string LastWriteSql = $"""
        {MonthsHead}
        OUTER APPLY (SELECT e.Origin, e.NewValue, e.ChangedAt, e.Id
                     FROM (SELECT TOP (1) n.ChangedAt, n.Id
                           FROM aud.CellChange AS n
                           WHERE n.DocumentId = @document AND n.TableRowId = r.Id AND n.ColumnDefId = @column
                           ORDER BY n.Id DESC) AS t
                     JOIN aud.CellChange AS e ON e.ChangedAt = t.ChangedAt AND e.Id = t.Id) AS c
        {MonthsTail}
        """;

    private const string MonthsHead = """
        SELECT TOP (1) k.Origin, k.NewValue, k.ChangedAt
        FROM (SELECT c.Origin, c.NewValue, c.ChangedAt, c.Id, i.PeriodKey,
                     CASE WHEN i.PeriodKey = @owner THEN 1 ELSE 0 END AS IsOwner,
                     CASE WHEN DATALENGTH(c.NewValue) > 0 THEN 1 ELSE 0 END AS HasNumber,
                     MAX(CASE WHEN i.PeriodKey = @owner AND v.TableRowId IS NOT NULL THEN 1 ELSE 0 END) OVER () AS Holds
        FROM (SELECT DISTINCT a.PeriodKey FROM OPENJSON(@months) WITH (PeriodKey int '$') AS a) AS m
        INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                ON i.PeriodKey = m.PeriodKey AND i.DocumentId = @document AND i.TableDefId = @table
               AND ((@copy IS NULL AND i.SheetCopyId IS NULL) OR i.SheetCopyId = @copy)
        JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = @rowKey
        LEFT JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = @column AND v.IsEmpty = 0
        """;

    private const string MonthsTail = """
        ) AS k
        WHERE k.Id IS NOT NULL AND (k.IsOwner = 1 OR (k.HasNumber = 1 AND k.Holds = 1))
        ORDER BY CASE WHEN k.Holds = 1 THEN k.HasNumber ELSE 0 END DESC, k.IsOwner DESC, k.PeriodKey DESC;
        """;

    /// <summary>
    /// B49 (debt V-4): <see cref="LastWriteSql"/> over all Ids of the column lineage (<c>@columns</c> is a JSON array,
    /// <see cref="ColumnPathMapper.LineageAsync"/>): after a version transfer, the log before the transfer sits on the Id of the old version.
    /// </summary>
    /// <remarks>
    /// The rest is as in <see cref="LastWriteSql"/>; a <c>IX_CellChange_Cell</c> seek for each lineage Id. ⛔ F183: an Id that is not certain (<c>d</c>) speaks
    /// only when its last entry is a number a person typed - as the load decides whether it may write (<c>IntegrationCellPatcher</c>). So a cell held
    /// for that reason says that it was typed. F188: an Id with a month (<c>m</c>) counts in that month only. F187: with a time (<c>f</c>, <c>t</c>) and months
    /// (<c>k</c>, <c>l</c>) only the entries of that stay of the project on the version.
    /// </remarks>
    public const string LastWriteLineageSql = $"""
        {MonthsHead}
        OUTER APPLY (SELECT TOP (1) cc.Origin, cc.NewValue, cc.ChangedAt, cc.Id
                     FROM OPENJSON(@columns) WITH (ColumnDefId int '$.c', Doubt bit '$.d', [Month] int '$.m', {EntriesUnderCodesOfToday.StayColumnsSql}) AS j
                     CROSS APPLY (SELECT e.Origin, e.NewValue, e.ChangedAt, e.Id
                                  FROM (SELECT TOP (1) n.ChangedAt, n.Id
                                        FROM aud.CellChange AS n
                                        WHERE n.DocumentId = @document AND n.TableRowId = r.Id AND n.ColumnDefId = j.ColumnDefId
                                          AND n.ChangedAt >= ISNULL(j.FromTime, '0001-01-01') AND n.ChangedAt < ISNULL(j.ToTime, '9999-12-31T23:59:59.999')
                                        ORDER BY n.Id DESC) AS t
                                  JOIN aud.CellChange AS e ON e.ChangedAt = t.ChangedAt AND e.Id = t.Id) AS cc
                     WHERE (j.[Month] IS NULL OR j.[Month] = r.PeriodKey % 100) AND r.PeriodKey BETWEEN ISNULL(j.FirstKey, 0) AND ISNULL(j.LastKey, 2147483647)
                       AND (j.Doubt = 0 OR (cc.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND DATALENGTH(cc.NewValue) > 0))
                     ORDER BY cc.Id DESC) AS c
        {MonthsTail}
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

        // ⛔ The in-memory ceiling is `maxPoints` (+1 is the "longer" flag): above it we do NOT show numbers, because a partial sum is
        // a wrong number, not an "approximate" one (the same principle as the materialization ceiling, D16-03).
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

        // ✎ Audit 31.10 (G4): "cleared" only when window points were actually deleted (the same rule as in materialization).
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

        // B49: the column lineage is the same logic as in the inspector History (V-4). There are no other versions, so the query is as before.
        var known = (await new ColumnPathMapper(db).LineageInDoubtAsync([columnDefId], documentId, ct).ConfigureAwait(false)).ByColumn[columnDefId];
        List<EntriesUnderCodesOfToday.EntryLine> lineage =
            [.. known.Linked.Union(known.Doubtful).Select(id => new EntriesUnderCodesOfToday.EntryLine(id, null, known.Doubtful.Contains(id), null))];
        if (lineage.Count > 1)
        {
            // F187: with the moves of the project kept, by them - as the load of the source decides.
            var projectId = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => (int?)d.ProjectId).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            var byPath = projectId is { } project
                ? await new EntriesUnderCodesOfToday(db, moves)
                    .OfColumnAsync(project, tableDefId, columnDefId, known, () => EntriesOfMonthAsync(documentId, tableDefId, columnDefId, ct),
                        () => OldestEntryAsync(documentId, tableDefId, rowKey, ct), ct).ConfigureAwait(false)
                : null;
            if (byPath is not null)
            {
                return await LastWriteAsync(documentId, tableDefId, rowKey, columnDefId, [.. byPath], periodKeys, sheetCopyId, ct).ConfigureAwait(false);
            }
        }

        var last = await LastWriteAsync(documentId, tableDefId, rowKey, columnDefId, lineage, periodKeys, sheetCopyId, ct).ConfigureAwait(false);
        if (last is not null)
        {
            return last;
        }

        // F188: nothing was written since the months have columns of their own; before, the entry stood under the column of all months.
        var before = await EntriesOfMonthAsync(documentId, tableDefId, columnDefId, ct).ConfigureAwait(false);
        return before.Count == 0
            ? null
            : await LastWriteAsync(
                documentId, tableDefId, rowKey, columnDefId, [.. before.Select(e => new EntriesUnderCodesOfToday.EntryLine(e.Id, null, e.Doubt, e.Month))], periodKeys, sheetCopyId, ct).ConfigureAwait(false);
    }

    /// <summary>The time of the oldest entry of a row, in every month and copy; <c>null</c> - nobody has written there.</summary>
    /// <remarks>Seeks only: the instances of the table in the document, the row in each, and its entries (<c>IX_CellChange_Cell</c>).</remarks>
    private async Task<DateTime?> OldestEntryAsync(long documentId, int tableDefId, string rowKey, CancellationToken ct)
    {
        var oldest = await db.Database
            .SqlQuery<DateTime?>($"""
                SELECT MIN(c.ChangedAt) AS [Value]
                  FROM doc.TableInstance AS i
                  JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = {rowKey}
                  JOIN aud.CellChange AS c ON c.DocumentId = {documentId} AND c.TableRowId = r.Id
                 WHERE i.DocumentId = {documentId} AND i.TableDefId = {tableDefId}
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false);
        return oldest is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;
    }

    private async Task<IReadOnlyList<EntriesUnderCodesOfToday.EntryOfMonth>> EntriesOfMonthAsync(
        long documentId, int tableDefId, int columnDefId, CancellationToken ct)
    {
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == tableDefId && !c.IsDeleted)
            .Select(c => new { c.Id, c.Code, c.IsMonthColumn, c.MonthNumber }).ToListAsync(ct).ConfigureAwait(false);
        if (columns.Find(c => c.Id == columnDefId) is not { IsMonthColumn: true })
        {
            return [];
        }

        var projectId = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId).SingleAsync(ct).ConfigureAwait(false);
        var today = columns.ToDictionary(c => c.Id, c => new ColumnOfToday(c.Code, c.IsMonthColumn ? c.MonthNumber : null));
        var lineage = await new ColumnPathMapper(db).LineageInDoubtAsync(today.Keys.ToList(), documentId, ct).ConfigureAwait(false);
        return
        [
            .. (await new EntriesUnderCodesOfToday(db, moves).OfMonthsAsync(projectId, documentId, [tableDefId], today, lineage.ByColumn, ct).ConfigureAwait(false))
                .Where(e => e.Column == columnDefId),
        ];
    }

    private async Task<CellLastWrite?> LastWriteAsync(
        long documentId, int tableDefId, string rowKey, int columnDefId, List<EntriesUnderCodesOfToday.EntryLine> lineage, IReadOnlyList<int> periodKeys,
        long? sheetCopyId, CancellationToken ct)
    {
        var plain = lineage is [{ D: false, M: null, F: null } only] && only.C == columnDefId;
        await using var command = await CommandAsync(plain ? LastWriteSql : LastWriteLineageSql, ct).ConfigureAwait(false);
        command.Parameters.Add("@document", SqlDbType.BigInt).Value = documentId;
        command.Parameters.Add("@table", SqlDbType.Int).Value = tableDefId;
        command.Parameters.Add("@rowKey", SqlDbType.NVarChar, 100).Value = rowKey;
        if (!plain)
        {
            command.Parameters.Add("@columns", SqlDbType.NVarChar, -1).Value = EntriesUnderCodesOfToday.Text(lineage);
        }

        command.Parameters.Add("@column", SqlDbType.Int).Value = columnDefId;
        command.Parameters.Add("@months", SqlDbType.NVarChar, -1).Value = System.Text.Json.JsonSerializer.Serialize(periodKeys);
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
                join ds in db.DataSources.AsNoTracking() on e.DataSourceId equals ds.Id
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
                    SourceIsActive = e.IsActive && ds.IsActive,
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
            r.IsStep, r.SourceUnitId, r.TargetUnitId)
        {
            SourceIsActive = r.SourceIsActive,
        });
    }

    /// <inheritdoc />
    /// <remarks>
    /// One seek on UX_RowWindowValue_Current. The codes of a failure are those of <c>EmptiedWindowCells</c>. In a month that a move has left on the former
    /// version the record names the column of the new one (F342): only then what that column is here is looked up, as the load itself does it.
    /// </remarks>
    public async Task<CellWindowRead?> WindowReadAsync(
        long tableInstanceId, int periodKey, int columnDefId, string rowKey, CancellationToken ct)
    {
        var reads = await (
                from v in db.RowWindowValues.AsNoTracking()
                where v.IsCurrent && v.PeriodKey == periodKey && v.TableInstanceId == tableInstanceId && v.RowKey == rowKey
                      && v.Status != RowWindowValueStatus.InvalidWindow && v.Status != RowWindowValueStatus.NotApplicable
                join c in db.ColumnDefs.AsNoTracking() on v.ColumnDefId equals c.Id
                join i in db.TableInstances.AsNoTracking()
                    on new { v.PeriodKey, Id = v.TableInstanceId } equals new { PeriodKey = i.PeriodKeyValue, i.Id }
                where v.ColumnDefId == columnDefId || c.TableDefId != i.TableDefId
                join m in db.RowWindowMaps.AsNoTracking() on v.RowWindowMapId equals m.Id
                join e in db.SourceEntities.AsNoTracking() on v.SourceEntityId equals e.Id
                where m.IsActive && e.IsActive
                select new
                {
                    v.ColumnDefId,
                    i.TableDefId,
                    i.DocumentId,
                    v.RetrievedAt,
                    Failed = v.Status == RowWindowValueStatus.SourceError && EF.Functions.Like(v.ErrorCode!, "ECR-INT-%"),
                    NoData = v.Status == RowWindowValueStatus.NoData,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var read = reads.Find(r => r.ColumnDefId == columnDefId);
        if (read is null && reads.Count > 0)
        {
            var here = await new Jobs.MappingTargetResolver(db)
                .MapColumnsAsync([.. reads.Select(r => r.ColumnDefId)], reads[0].TableDefId, reads[0].DocumentId, ct)
                .ConfigureAwait(false);
            read = reads.Where(r => here.TryGetValue(r.ColumnDefId, out var column) && column.ColumnDefId == columnDefId)
                .MaxBy(r => r.RetrievedAt);
        }

        return read is null ? null : new CellWindowRead(read.RetrievedAt, read.Failed, read.NoData);
    }

    /// <inheritdoc />
    /// <remarks>One seek on UQ_TableInstance; asked only for a cell of another month.</remarks>
    public Task<long?> OwnerInstanceAsync(long documentId, int tableDefId, int periodKey, CancellationToken ct)
        => db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == periodKey && i.DocumentId == documentId && i.TableDefId == tableDefId && i.SheetCopyId == null)
            .Select(i => (long?)i.Id)
            .SingleOrDefaultAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ ONE query (<c>D-603</c>, a performance requirement): the binding is a seek over the filtered unique index
    /// (column, row) among active ones; the anchor mapping and units by PK; the PI value by PK
    /// <c>(TableInstanceId, PeriodKey, BindingId)</c>; the row by <c>(PeriodKey, TableInstanceId, RowKey)</c>; the cell
    /// value and the mark by PK <c>(PeriodKey, TableRowId, ColumnDefId)</c>. Without a binding the result is empty.
    /// </remarks>
    public async Task<CellBindingState?> BindingAsync(
        long tableInstanceId, int periodKey, int tableDefId, int columnDefId, string rowKey, CancellationToken ct)
    {
        var row = await (
                from b in db.CellSourceBindings.AsNoTracking()
                where b.IsActive && b.ColumnDefId == columnDefId && b.RowKey == rowKey && b.TableDefId == tableDefId
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
                join ds in db.DataSources.AsNoTracking() on e.DataSourceId equals ds.Id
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
                    SourceIsActive = e.IsActive && ds.IsActive,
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
            row.Aggregation, row.IsStep, row.SourceUnitId, row.TargetUnitId)
        {
            SourceIsActive = row.SourceIsActive,
        };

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
        CellSourceMap map, int periodKey, int take, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);

        await using var command = await CommandAsync(PeriodEventsSql, ct).ConfigureAwait(false);
        command.Parameters.Add("@take", SqlDbType.Int).Value = take;
        command.Parameters.Add("@entity", SqlDbType.Int).Value = map.SourceEntityId;
        command.Parameters.Add("@period", SqlDbType.Int).Value = periodKey;
        command.Parameters.Add("@map", SqlDbType.Int).Value = map.MapId;
        command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = map.SourcePath;
        command.Parameters.Add("@mapText", SqlDbType.NVarChar, 60).Value =
            WrittenAs("mapId", map.MapId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.Add("@pathText", SqlDbType.NVarChar, 4000).Value = WrittenAs("field", map.SourcePath);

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

    /// <summary>A parameter of an event as the text of its envelope holds it, <c>"name":"value"</c>: written by the codec, so its signs are escaped alike.</summary>
    private static string WrittenAs(string name, string value)
    {
        var text = Ecr.Application.Ports.JobProgressMessageCodec.Encode(
            new Ecr.Application.Ports.JobProgressMessageEnvelope("-", new Dictionary<string, string>(StringComparer.Ordinal) { [name] = value }));

        // {"k":"-","p":{"name":"value"}}
        return text[text.IndexOf($"\"{name}\"", StringComparison.Ordinal)..^2];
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
