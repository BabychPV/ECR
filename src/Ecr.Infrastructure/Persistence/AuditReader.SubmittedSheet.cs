// src/Ecr.Infrastructure/Persistence/AuditReader.SubmittedSheet.cs
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>What changed in a sheet since it was submitted (<see cref="ISubmittedSheetChangeStore"/>).</summary>
/// <remarks>
/// The window starts at the submission, so only the partitions and the part of <c>IX_CellChange_DocPeriodChanged</c> after it are
/// read. The archive isn't asked: it holds months of changes older than any sheet that still waits for a decision.
/// </remarks>
public sealed partial class AuditReader : ISubmittedSheetChangeStore
{
    /// <summary>A row of the sheet (or of its copy) that is still there: the cells of a removed row go with the row.</summary>
    private const string RowIsThere = """
        EXISTS (SELECT 1 FROM doc.TableRow AS lr
                  JOIN doc.TableInstance AS li ON li.PeriodKey = lr.PeriodKey AND li.Id = lr.TableInstanceId
                 WHERE lr.PeriodKey = aud.CellChange.PeriodKey AND lr.Id = aud.CellChange.TableRowId AND lr.IsDeleted = 0
                   AND (li.SheetCopyId = @copy OR (li.SheetCopyId IS NULL AND @copy IS NULL)))
        """;

    /// <summary>Calculation errors are not numbers of the sheet.</summary>
    private const string ValuesOnly = "Origin NOT IN (N'CalcError', N'CalcErrorResolved')";

    /// <summary>The recalculation of the submission itself is part of what was submitted, not a change after it.</summary>
    private const string NotTheSubmissionItself =
        "(CorrelationId IS NULL OR CorrelationId <> N'" + CellChangeOrigins.SubmitRecalculationCorrelation + "')";

    /// <summary>
    /// Rows of the sheet added or removed since the submission: was the row there before the first record, is it there after the
    /// last one. One that came and went in between, or was removed and restored, is neither.
    /// </summary>
    private const string RowsSource = """
        SELECT w.*, CAST(CASE WHEN w.Action = 2 THEN 1 ELSE 0 END AS bit) AS Removed
          FROM (SELECT c.Id, c.ChangedAt, c.PeriodKey, c.RowKey, c.Action, c.ChangedByUserId, c.Origin, c.TableDefId,
                       c.TableInstanceId, c.TableRowId,
                       FIRST_VALUE(c.Action) OVER (PARTITION BY c.TableRowId ORDER BY c.ChangedAt, c.Id ROWS UNBOUNDED PRECEDING) AS FirstAction,
                       ROW_NUMBER() OVER (PARTITION BY c.TableRowId ORDER BY c.ChangedAt DESC, c.Id DESC) AS Latest
                  FROM aud.RowChange AS c
                 WHERE c.ChangedAt > @since AND c.DocumentId = @documentId AND c.PeriodKey = @periodKey
                   AND c.TableDefId IN (SELECT CAST([value] AS int) FROM OPENJSON(@tables))
                   AND EXISTS (SELECT 1 FROM doc.TableInstance AS i
                                WHERE i.PeriodKey = c.PeriodKey AND i.Id = c.TableInstanceId
                                  AND (i.SheetCopyId = @copy OR (i.SheetCopyId IS NULL AND @copy IS NULL)))) AS w
         WHERE w.Latest = 1
           AND ((w.Action = 2 AND w.FirstAction = 2) OR (w.Action <> 2 AND w.FirstAction <> 2))
        """;

    /// <inheritdoc />
    public async Task<SubmittedSheetTotals> CountAsync(SubmittedSheetScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var where = CellsWhere(scope, command);
        AddRowParameters(scope, command);

        // One pass over the changes of the sheet: the records of all, the net difference per cell of the rows that are there.
        command.CommandText = WithVisiblePrelude(where, $"""
            SELECT (SELECT COUNT(*) FROM ({NetCells(where + "\n AND " + RowIsThere)}) AS n) AS Cells,
                   (SELECT COUNT(*) FROM ({RowsSource}) AS r WHERE r.Removed = 0) AS Added,
                   (SELECT COUNT(*) FROM ({RowsSource}) AS r WHERE r.Removed = 1) AS Removed,
                   (SELECT COUNT_BIG(*) FROM aud.CellChange WHERE {where})
                   + (SELECT COUNT_BIG(*) FROM aud.RowChange AS a
                       WHERE a.ChangedAt > @since AND a.DocumentId = @documentId AND a.PeriodKey = @periodKey
                         AND a.TableDefId IN (SELECT CAST([value] AS int) FROM OPENJSON(@tables))) AS Records;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new SubmittedSheetTotals(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellChangeView>> ReadCellsAsync(
        SubmittedSheetScope scope, int take, (DateTime At, long Id)? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var where = CellsWhere(scope, command);
        command.Parameters.AddWithValue("@take", take);
        var position = string.Empty;
        if (after is { } a)
        {
            position = "\n WHERE (n.ChangedAt < @afterAt OR (n.ChangedAt = @afterAt AND n.Id < @afterId))";
            AddMoment(command, "@afterAt", a.At);
            command.Parameters.Add("@afterId", SqlDbType.BigInt).Value = a.Id;
        }

        command.CommandText = WithVisiblePrelude(where, PageWithNames(
            $"SELECT TOP (@take) n.* FROM ({NetCells(where + "\n AND " + RowIsThere)}) AS n{position}\n ORDER BY n.ChangedAt DESC, n.Id DESC",
            fromArchive: "CAST(0 AS bit)",
            outerOrder: "a.ChangedAt DESC, a.Id DESC"));
        return [.. (await ReadCellRowsAsync(command, ct).ConfigureAwait(false)).Select(r => r.View)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubmittedSheetRow>> ReadRowsAsync(
        SubmittedSheetScope scope, int take, (bool Removed, long Id)? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.TableDefIds.Count == 0)
        {
            return [];
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        AddRowParameters(scope, command);
        command.Parameters.AddWithValue("@take", take);
        command.Parameters.Add("@columns", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(scope.ColumnDefIds);
        var position = string.Empty;
        if (after is { } a)
        {
            position = " WHERE (s.Removed < @afterRemoved OR (s.Removed = @afterRemoved AND s.Id < @afterId))";
            command.Parameters.Add("@afterRemoved", SqlDbType.Bit).Value = a.Removed;
            command.Parameters.Add("@afterId", SqlDbType.BigInt).Value = a.Id;
        }

        // The removal itself journals only the row; the values are the last ones of its cells in the journal of changes
        // (IX_CellChange_Cell: document, row, column, time).
        command.CommandText = $"""
            SELECT r.Id, r.ChangedAt, r.PeriodKey, r.RowKey, r.Action, r.ChangedByUserId, u.DisplayName, r.Origin,
                   td.Code, td.NameL10n, r.TableInstanceId, v.[Values]
              FROM (SELECT TOP (@take) s.* FROM ({RowsSource}) AS s{position} ORDER BY s.Removed DESC, s.Id DESC) AS r
              LEFT JOIN sec.[User] AS u ON u.Id = r.ChangedByUserId
              LEFT JOIN cfg.TableDef AS td ON td.Id = r.TableDefId
             OUTER APPLY (SELECT (SELECT cd.Code AS c, JSON_QUERY(cd.HeaderL10n) AS h, l.NewValue AS v
                                    FROM (SELECT c.ColumnDefId, c.NewValue,
                                                 ROW_NUMBER() OVER (PARTITION BY c.ColumnDefId ORDER BY c.ChangedAt DESC, c.Id DESC) AS rn
                                            FROM aud.CellChange AS c
                                           WHERE c.DocumentId = @documentId AND c.TableRowId = r.TableRowId AND c.ChangedAt <= r.ChangedAt
                                             AND c.ColumnDefId IN (SELECT CAST([value] AS int) FROM OPENJSON(@columns))
                                             AND c.{ValuesOnly}) AS l
                                    JOIN cfg.ColumnDef AS cd ON cd.Id = l.ColumnDefId
                                   WHERE l.rn = 1 AND l.NewValue > N''
                                   ORDER BY cd.Ordinal, cd.Id
                                     FOR JSON PATH) AS [Values]
                           WHERE r.Removed = 1) AS v
             ORDER BY r.Removed DESC, r.Id DESC;
            """;

        var rows = new List<SubmittedSheetRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new SubmittedSheetRow(
                new RowChangeView(
                    reader.GetInt64(0),
                    DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                    reader.GetInt32(2),
                    reader.GetString(3),
                    (RowChangeAction)reader.GetByte(4),
                    reader.GetInt32(5),
                    StringOrNull(reader, 6),
                    reader.GetString(7),
                    StringOrNull(reader, 8),
                    LocalizedOrNull(reader, 9),
                    reader.GetInt64(10)),
                ValuesOf(StringOrNull(reader, 11))));
        }

        return rows;
    }

    private static List<RemovedRowValue> ValuesOf(string? json)
    {
        if (json is null)
        {
            return [];
        }

        using var parsed = JsonDocument.Parse(json);
        return [.. parsed.RootElement.EnumerateArray().Select(v => new RemovedRowValue(
            v.TryGetProperty("c", out var code) ? code.GetString() : null,
            v.TryGetProperty("h", out var header)
                ? new Ecr.Domain.ValueObjects.LocalizedText(
                    header.Deserialize<Dictionary<string, string>>() ?? [])
                : null,
            v.GetProperty("v").GetString()!))];
    }

    /// <summary>One entry per cell: the value it had when the sheet was submitted against the present one.</summary>
    private static string NetCells(string where)
        => $"""
            SELECT {CellChangeColumns.Replace("OldValue", "FirstOld AS OldValue", StringComparison.Ordinal)}
              FROM (SELECT {CellChangeColumns},
                           FIRST_VALUE(OldValue) OVER (PARTITION BY PeriodKey, TableRowId, ColumnDefId
                                                       ORDER BY ChangedAt, Id ROWS UNBOUNDED PRECEDING) AS FirstOld,
                           ROW_NUMBER() OVER (PARTITION BY PeriodKey, TableRowId, ColumnDefId ORDER BY ChangedAt DESC, Id DESC) AS Latest
                      FROM aud.CellChange
                     WHERE {where}) AS w
             WHERE w.Latest = 1 AND ISNULL(w.FirstOld, N'') <> ISNULL(w.NewValue, N'')
            """;

    private static string CellsWhere(SubmittedSheetScope scope, SqlCommand command)
    {
        var filter = new CellChangeFilter(
            scope.SubmittedAt, scope.SubmittedAt.AddYears(100), VisibleColumnIds: scope.ColumnDefIds, PeriodKey: scope.PeriodKey,
            OwnerPeriodColumns: scope.SharedColumns);
        var where = new StringBuilder(BuildCellChangeWhere(filter, command, after: null).ToString());
        AddScope(scope, command);
        where.Append("\n AND DocumentId = @documentId AND ChangedAt > @since AND ").Append(ValuesOnly)
            .Append("\n AND ").Append(NotTheSubmissionItself);
        return where.ToString();
    }

    private static void AddScope(SubmittedSheetScope scope, SqlCommand command)
    {
        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = scope.DocumentId;
        AddMoment(command, "@since", scope.SubmittedAt);
        command.Parameters.Add("@copy", SqlDbType.BigInt).Value = (object?)scope.SheetCopyId ?? DBNull.Value;
    }

    private static void AddRowParameters(SubmittedSheetScope scope, SqlCommand command)
    {
        if (!command.Parameters.Contains("@periodKey"))
        {
            command.Parameters.Add("@periodKey", SqlDbType.Int).Value = scope.PeriodKey;
        }

        command.Parameters.Add("@tables", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(scope.TableDefIds);
    }

    /// <summary>The width of <c>ChangedAt</c>: another one would stop the partitions from being cut off.</summary>
    private static void AddMoment(SqlCommand command, string name, DateTime value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
