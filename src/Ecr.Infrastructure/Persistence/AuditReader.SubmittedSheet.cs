// src/Ecr.Infrastructure/Persistence/AuditReader.SubmittedSheet.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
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
    /// <summary>Columns of the sheet by the month their values are kept in; parsed once per command.</summary>
    private const string ScopePrelude = """
        DECLARE @scope TABLE (PeriodKey int NOT NULL, ColumnDefId int NOT NULL, PRIMARY KEY (PeriodKey, ColumnDefId));
        INSERT INTO @scope (PeriodKey, ColumnDefId)
        SELECT DISTINCT p, c FROM OPENJSON(@columns) WITH (p int, c int);

        """;

    /// <summary>A record that counts: of this sheet, of a value, after the submission.</summary>
    private static string OfTheSheet(string c) => $"""
        {c}.DocumentId = @documentId AND {c}.ChangedAt > @since
               AND {c}.Origin NOT IN (N'CalcError', N'CalcErrorResolved')
               AND ({c}.CorrelationId IS NULL OR {c}.CorrelationId <> N'{CellChangeOrigins.SubmitRecalculationCorrelation}')
        """;

    /// <summary>
    /// The newest records of the sheet (<c>@window</c> of them, from the cursor on), one per cell, against the submitted value: the
    /// old one of the first record of the cell. The seeks go only to the records of the window (<c>IX_CellChange_Cell</c>), so a
    /// page has the same price whatever has changed since the submission. ⚠ The hints are measured: without them the optimizer asked
    /// for the newer record and the first one of EVERY change of the month before it took the page.
    /// </summary>
    private static string NetCells(string position, string newerThanTheWindow) => $"""
        DECLARE @w TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, PeriodKey int NOT NULL, TableRowId bigint NOT NULL,
                          ColumnDefId int NOT NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @w (Id, ChangedAt, PeriodKey, TableRowId, ColumnDefId)
        SELECT TOP (@window) c.Id, c.ChangedAt, c.PeriodKey, c.TableRowId, c.ColumnDefId
          FROM aud.CellChange AS c
         WHERE {OfTheSheet("c")}
           AND c.PeriodKey IN (SELECT PeriodKey FROM @scope){position}
           AND EXISTS (SELECT 1 FROM @scope AS s WHERE s.PeriodKey = c.PeriodKey AND s.ColumnDefId = c.ColumnDefId)
         ORDER BY c.ChangedAt DESC, c.Id DESC;
        SET @read = @@ROWCOUNT;
        SELECT TOP (1) @endAt = ChangedAt, @endId = Id FROM @w ORDER BY ChangedAt, Id;

        DECLARE @parts TABLE (P int NOT NULL PRIMARY KEY);
        DECLARE @lastPart int = (SELECT $PARTITION.pf_AuditByMonth(MAX(ChangedAt)) FROM @w);
        WITH parts AS (
            SELECT $PARTITION.pf_AuditByMonth(@since) AS P
            UNION ALL
            SELECT P + 1 FROM parts WHERE P < @lastPart)
        INSERT INTO @parts (P) SELECT P FROM parts OPTION (MAXRECURSION 0);

        DECLARE @net TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, FirstOld nvarchar(max) NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @net (Id, ChangedAt, FirstOld)
        SELECT c.Id, c.ChangedAt, f.OldValue
          FROM (SELECT w.*, ROW_NUMBER() OVER (PARTITION BY PeriodKey, TableRowId, ColumnDefId ORDER BY ChangedAt DESC, Id DESC) AS Latest
                  FROM @w AS w) AS w
         INNER LOOP JOIN aud.CellChange AS c ON c.ChangedAt = w.ChangedAt AND c.Id = w.Id
         -- The moment first, by one seek into each month since the submission, then the first record of that moment: the index is
         -- in the order of the moments only within a month, and otherwise all the records of the cell would be read.
         CROSS APPLY (SELECT TOP (1) b.ChangedAt
                        FROM @parts AS p
                       CROSS APPLY (SELECT TOP (1) o.ChangedAt
                                      FROM aud.CellChange AS o WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                     WHERE {OfTheSheet("o")} AND $PARTITION.pf_AuditByMonth(o.ChangedAt) = p.P
                                       AND o.ChangedAt <= w.ChangedAt AND o.PeriodKey = w.PeriodKey AND o.TableRowId = w.TableRowId AND o.ColumnDefId = w.ColumnDefId
                                     ORDER BY o.ChangedAt) AS b
                       ORDER BY b.ChangedAt) AS m
         CROSS APPLY (SELECT TOP (1) o.OldValue
                        FROM aud.CellChange AS o WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                       WHERE {OfTheSheet("o")}
                         AND o.ChangedAt = m.ChangedAt AND o.PeriodKey = w.PeriodKey AND o.TableRowId = w.TableRowId AND o.ColumnDefId = w.ColumnDefId
                       ORDER BY o.Id) AS f
         WHERE w.Latest = 1 AND ISNULL(f.OldValue, N'') <> ISNULL(c.NewValue, N''){newerThanTheWindow}
           AND EXISTS (SELECT 1 FROM doc.TableRow AS lr
                         JOIN doc.TableInstance AS li ON li.PeriodKey = lr.PeriodKey AND li.Id = lr.TableInstanceId
                        WHERE lr.PeriodKey = w.PeriodKey AND lr.Id = w.TableRowId AND lr.IsDeleted = 0
                          AND (li.SheetCopyId = @copy OR (li.SheetCopyId IS NULL AND @copy IS NULL)))
        OPTION (LOOP JOIN, MAXDOP 1);
        SET @cells = @@ROWCOUNT;

        """;

    /// <inheritdoc />
    public async Task<SubmittedSheetMark> ReadMarkAsync(SubmittedSheetScope scope, long knownResultNote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        command.Parameters.Add("@sheet", SqlDbType.Int).Value = scope.SheetDefId;
        command.Parameters.Add("@period", SqlDbType.Int).Value = scope.PeriodKey;
        command.Parameters.Add("@known", SqlDbType.BigInt).Value = knownResultNote;
        command.Parameters.Add("@action", SqlDbType.TinyInt).Value = (byte)ApprovalAction.SourceRefreshed;
        command.Parameters.Add("@periods", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(PeriodsOf(scope));
        command.CommandText = $"""
            SELECT (SELECT COUNT_BIG(*) FROM aud.CellChange AS c
                     WHERE c.DocumentId = @documentId AND c.ChangedAt > @since
                       AND c.PeriodKey IN (SELECT CAST([value] AS int) FROM OPENJSON(@periods))),
                   ISNULL(MAX(CASE WHEN w.Word = N'{SourceRefreshWords.Results}' THEN w.Id END), 0),
                   ISNULL(SUM(CASE WHEN w.Word = N'{SourceRefreshWords.Results}' AND w.Id > @known THEN w.N END), 0),
                   ISNULL(MAX(CASE WHEN w.Word = N'{SourceRefreshWords.RowsWaitToAdd}' THEN w.N END), 0),
                   ISNULL(MAX(CASE WHEN w.Word = N'{SourceRefreshWords.RowsWaitToRemove}' THEN w.N END), 0)
              FROM (SELECT e.Id, LEFT(e.Reason, CHARINDEX(N'=', e.Reason + N'=') - 1) AS Word,
                           TRY_CAST(SUBSTRING(e.Reason, CHARINDEX(N'=', e.Reason + N'=') + 1, 20) AS int) AS N
                      FROM wf.ApprovalEvent AS e
                     WHERE e.DocumentId = @documentId AND e.PeriodKey = @period AND e.[At] >= @since AND e.SheetDefId = @sheet
                       AND e.Action = @action AND (e.SheetCopyId = @copy OR (e.SheetCopyId IS NULL AND @copy IS NULL))) AS w;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new SubmittedSheetMark(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
    }

    /// <inheritdoc />
    public Task<long> CountRecordsAsync(SubmittedSheetScope scope, CancellationToken ct)
        => ScalarAsync(
            scope,
            $"""
            SELECT COUNT_BIG(*)
              FROM aud.CellChange AS c
             WHERE {OfTheSheet("c")}
               AND c.PeriodKey IN (SELECT PeriodKey FROM @scope)
               AND EXISTS (SELECT 1 FROM @scope AS s WHERE s.PeriodKey = c.PeriodKey AND s.ColumnDefId = c.ColumnDefId);
            """,
            ct);

    /// <inheritdoc />
    public async Task<SubmittedSheetCells> ReadCellsAsync(
        SubmittedSheetScope scope, int take, int window, (DateTime At, long Id)? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        AddColumns(scope, command);
        command.Parameters.Add("@take", SqlDbType.Int).Value = take;
        command.Parameters.Add("@window", SqlDbType.Int).Value = window;
        var read = Output("@read", SqlDbType.Int);
        var cells = Output("@cells", SqlDbType.Int);
        var endAt = Output("@endAt", SqlDbType.DateTime2);
        endAt.Scale = 3;
        var endId = Output("@endId", SqlDbType.BigInt);
        var (position, newer) = (string.Empty, string.Empty);
        if (after is { } a)
        {
            position = "\n           AND c.ChangedAt <= @afterAt AND (c.ChangedAt < @afterAt OR c.Id < @afterId)";
            newer = $"""

                   AND NOT EXISTS (SELECT 1
                                     FROM aud.CellChange AS n WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                    WHERE {OfTheSheet("n")}
                                      AND n.PeriodKey = w.PeriodKey AND n.TableRowId = w.TableRowId AND n.ColumnDefId = w.ColumnDefId
                                      AND n.ChangedAt >= w.ChangedAt AND (n.ChangedAt > w.ChangedAt OR n.Id > w.Id))
                """;
            AddMoment(command, "@afterAt", a.At);
            command.Parameters.Add("@afterId", SqlDbType.BigInt).Value = a.Id;
        }

        command.CommandText = ScopePrelude + NetCells(position, newer) + PageWithNames(
            $"""
            SELECT {string.Join(", ", CellChangeColumns.Split(',', StringSplitOptions.TrimEntries).Select(c => c == "OldValue" ? "t.FirstOld AS OldValue" : "c." + c))}
              FROM (SELECT TOP (@take) * FROM @net ORDER BY ChangedAt DESC, Id DESC) AS t
             INNER LOOP JOIN aud.CellChange AS c ON c.ChangedAt = t.ChangedAt AND c.Id = t.Id
            """,
            fromArchive: "CAST(0 AS bit)",
            outerOrder: "a.ChangedAt DESC, a.Id DESC");
        var page = (await ReadCellRowsAsync(command, ct).ConfigureAwait(false)).Select(r => r.View).ToList();
        return new SubmittedSheetCells(
            page, (int)cells.Value,
            (int)read.Value < window ? null : (DateTime.SpecifyKind((DateTime)endAt.Value, DateTimeKind.Utc), (long)endId.Value));

        SqlParameter Output(string name, SqlDbType type)
        {
            var parameter = command.Parameters.Add(name, type);
            parameter.Direction = ParameterDirection.Output;
            return parameter;
        }
    }

    private async Task<long> ScalarAsync(SubmittedSheetScope scope, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        AddColumns(scope, command);
        command.CommandText = ScopePrelude + text;
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static IEnumerable<int> PeriodsOf(SubmittedSheetScope scope)
        => (scope.SharedColumns ?? []).Select(o => o.PeriodKey).Prepend(scope.PeriodKey).Distinct();

    private static void AddScope(SubmittedSheetScope scope, SqlCommand command)
    {
        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = scope.DocumentId;
        AddMoment(command, "@since", scope.SubmittedAt);
        command.Parameters.Add("@copy", SqlDbType.BigInt).Value = (object?)scope.SheetCopyId ?? DBNull.Value;
    }

    private static void AddColumns(SubmittedSheetScope scope, SqlCommand command)
    {
        var visible = scope.ColumnDefIds.ToHashSet();
        command.Parameters.Add("@columns", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(
            visible.Select(c => new { p = scope.PeriodKey, c })
                .Concat((scope.SharedColumns ?? [])
                    .SelectMany(o => o.ColumnDefIds.Where(visible.Contains).Select(c => new { p = o.PeriodKey, c }))));
    }

    /// <summary>The width of <c>ChangedAt</c>: another one would stop the partitions from being cut off.</summary>
    private static void AddMoment(SqlCommand command, string name, DateTime value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
