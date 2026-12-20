using System.Data;
using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// B49 (debt V-4): reading the log of cells that follow a column through a project move between template versions. A move
/// relocates a cell to the target version's <c>ColumnDefId</c>, while <c>aud.CellChange</c> stays on the old Id — the column
/// lineage is given by <see cref="ColumnPathMapper.LineageAsync"/> (the same logic as the inspector's History, no new one).
/// </summary>
public sealed partial class AuditReader
{
    /// <summary>The maximum number of addresses in one <see cref="LastChangesSql"/> query: two parameters per address, the SQL Server ceiling is 2100.</summary>
    internal const int MaxLastChangeCellsPerQuery = 1000;

    /// <inheritdoc />
    /// <remarks>
    /// The ordinary case (no column has other versions) — lineage in one query, then the same query as before.
    /// Otherwise each address expands into (row, column Id in each version), and from what was found for the requested address
    /// the latest change remains; the response key is the requested (current) address.
    /// </remarks>
    public async Task<IReadOnlyDictionary<(long TableRowId, int ColumnDefId), LastCellChange>> ReadLastChangesAsync(
        long documentId,
        IReadOnlyCollection<(long TableRowId, int ColumnDefId)> cells,
        DateTime since,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);

        var distinct = cells.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return new Dictionary<(long TableRowId, int ColumnDefId), LastCellChange>();
        }

        var lineage = await new ColumnPathMapper(db)
            .LineageAsync([.. distinct.Select(c => c.ColumnDefId).Distinct()], documentId, ct)
            .ConfigureAwait(false);
        if (lineage.Values.All(ids => ids.Count <= 1))
        {
            return await ReadLastChangesExactAsync(documentId, distinct, since, ct).ConfigureAwait(false);
        }

        // A log address → the requested addresses whose lineages it belongs to.
        var owners = new Dictionary<(long TableRowId, int ColumnDefId), List<(long TableRowId, int ColumnDefId)>>();
        foreach (var cell in distinct)
        {
            foreach (var column in lineage.GetValueOrDefault(cell.ColumnDefId) ?? [cell.ColumnDefId])
            {
                var address = (cell.TableRowId, column);
                if (!owners.TryGetValue(address, out var list))
                {
                    owners[address] = list = [];
                }

                list.Add(cell);
            }
        }

        var result = new Dictionary<(long TableRowId, int ColumnDefId), LastCellChange>();
        foreach (var chunk in owners.Keys.Chunk(MaxLastChangeCellsPerQuery))
        {
            var found = await ReadLastChangesExactAsync(documentId, chunk, since, ct).ConfigureAwait(false);
            foreach (var (address, change) in found)
            {
                foreach (var requested in owners[address])
                {
                    if (!result.TryGetValue(requested, out var seen) || change.ChangedAt > seen.ChangedAt)
                    {
                        result[requested] = change;
                    }
                }
            }
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// First the same query as before (<see cref="OutOfWindowCellsSql"/>). Empty — the most frequent case — and
    /// no lineage is needed: lineage only narrows the "last change" and translates the Id, and gives no new candidates.
    /// </para>
    /// <para>
    /// Otherwise: the columns of the current tables of the candidate rows (the same instance as the slice), and if any of the candidates
    /// lies on a column of another version — the lineage of the current columns (<see cref="ColumnPathMapper.LineageAsync"/>, from the
    /// CURRENT side, so rename chains also lead to the current column) and the query
    /// <see cref="OutOfWindowCellsLineageSql"/>: the "last change" — across all lineage Ids, in the response — the current Id.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyCollection<(long TableRowId, int ColumnDefId)>> ReadOutOfWindowCellsAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        var exact = await ReadOutOfWindowCellsExactAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (exact.Count == 0)
        {
            return exact;
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var current = new HashSet<int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = CurrentColumnsOfRowsSql;
            command.Parameters.Add("@periodKey", SqlDbType.Int).Value = periodKey;
            command.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = JsonIds(exact.Select(c => c.TableRowId).Distinct());
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                current.Add(reader.GetInt32(0));
            }
        }

        if (exact.All(c => current.Contains(c.ColumnDefId)))
        {
            return exact;
        }

        // Log Id → current column. The current column is itself (first), then the members of its lineage.
        var lineage = await new ColumnPathMapper(db).LineageAsync(current, documentId, ct).ConfigureAwait(false);
        var map = current.Order().ToDictionary(id => id, id => id);
        foreach (var (column, ids) in lineage.OrderBy(p => p.Key))
        {
            foreach (var id in ids)
            {
                map.TryAdd(id, column);
            }
        }

        if (exact.All(c => !map.TryGetValue(c.ColumnDefId, out var to) || to == c.ColumnDefId))
        {
            return exact;
        }

        await using var lineageCommand = connection.CreateCommand();
        lineageCommand.CommandText = OutOfWindowCellsLineageSql;
        lineageCommand.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;
        lineageCommand.Parameters.Add("@periodKey", SqlDbType.Int).Value = periodKey;
        lineageCommand.Parameters.Add("@lineage", SqlDbType.NVarChar, -1).Value =
            "[" + string.Join(
                ",",
                map.Select(p => "{\"a\":" + p.Key.ToString(CultureInfo.InvariantCulture)
                                + ",\"k\":" + p.Value.ToString(CultureInfo.InvariantCulture) + "}")) + "]";

        var result = new List<(long TableRowId, int ColumnDefId)>();
        await using var rows = await lineageCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await rows.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add((rows.GetInt64(0), rows.GetInt32(1)));
        }

        return result;
    }

    /// <summary>Columns of the current tables of the named period rows (a row instance carries the current <c>TableDefId</c>).</summary>
    /// <remarks>Lookups by keys: row — <c>(PeriodKey, Id)</c>, instance — <c>(PeriodKey, Id)</c>, columns — by <c>TableDefId</c>.</remarks>
    internal const string CurrentColumnsOfRowsSql = """
        SELECT DISTINCT c.Id
          FROM OPENJSON(@rows) AS j
          JOIN doc.TableRow AS r ON r.PeriodKey = @periodKey AND r.Id = CAST(j.[value] AS bigint)
          JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
          JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId;
        """;

    /// <summary>
    /// <see cref="OutOfWindowCellsSql"/> with lineage: <c>@lineage</c> — pairs "log Id <c>a</c> → current column
    /// <c>k</c>". A candidate is translated to <c>k</c>; "no later change" — across all Ids of the same <c>k</c>, so
    /// an out-of-window edit before the move, overridden by an ordinary edit after it, gives no badge.
    /// </summary>
    /// <remarks>
    /// The <c>@since</c> bound, the filtered index <c>IX_CellChange_OutOfWindow</c> and the separation of identical <c>ChangedAt</c> by
    /// <c>Id</c> — verbatim as in <see cref="OutOfWindowCellsSql"/>. Ids outside the map remain themselves.
    /// </remarks>
    internal const string OutOfWindowCellsLineageSql = """
        DECLARE @open datetime2(3) =
            (SELECT CASE WHEN p.ComputedOpenAt < CAST(p.PeriodStart AS datetime2(3))
                         THEN p.ComputedOpenAt ELSE CAST(p.PeriodStart AS datetime2(3)) END
               FROM doc.Period AS p
               JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
              WHERE d.Id = @documentId AND p.PeriodKey = @periodKey);
        DECLARE @since datetime2(3) =
            CASE WHEN @open > '2000-01-01' THEN DATEADD(DAY, -1, @open) ELSE '0001-01-01' END;

        DECLARE @lin TABLE (a int PRIMARY KEY, k int NOT NULL);
        INSERT @lin (a, k) SELECT a, k FROM OPENJSON(@lineage) WITH (a int, k int);

        SELECT o.TableRowId, COALESCE(lo.k, o.ColumnDefId) AS ColumnDefId
          FROM aud.CellChange AS o
          LEFT JOIN @lin AS lo ON lo.a = o.ColumnDefId
         WHERE o.DocumentId = @documentId
           AND o.PeriodKey = @periodKey
           AND o.IsOutOfWindow = 1
           AND o.ChangedAt >= @since
           AND NOT EXISTS (
                 SELECT 1
                   FROM aud.CellChange AS later
                  WHERE later.DocumentId = o.DocumentId
                    AND later.TableRowId = o.TableRowId
                    AND (later.ColumnDefId = o.ColumnDefId
                         OR later.ColumnDefId IN (SELECT l2.a FROM @lin AS l2 WHERE l2.k = lo.k))
                    AND later.ChangedAt >= o.ChangedAt
                    AND (later.ChangedAt > o.ChangedAt
                         OR (later.ChangedAt = o.ChangedAt AND later.Id > o.Id)));
        """;

    private static string JsonIds<T>(IEnumerable<T> ids)
        where T : IFormattable
        => "[" + string.Join(",", ids.Select(id => id.ToString(null, CultureInfo.InvariantCulture))) + "]";
}
