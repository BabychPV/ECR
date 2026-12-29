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

    /// <summary>
    /// Rows of the document that belong to another month (<see cref="SubmittedSheetScope.OtherMonths"/>), found once: at most the rows of a few
    /// tables of the template, whatever has changed. Without such tables the commands stay as they are.
    /// </summary>
    private const string OtherMonthsPrelude = """
        DECLARE @other TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, PRIMARY KEY (PeriodKey, TableRowId));
        INSERT INTO @other (PeriodKey, TableRowId)
        SELECT DISTINCT r.PeriodKey, r.Id
          FROM (SELECT DISTINCT t, k FROM OPENJSON(@otherMonths) WITH (t int, k nvarchar(100))) AS o
          JOIN doc.TableInstance AS i ON i.DocumentId = @documentId AND i.TableDefId = o.t AND i.SheetCopyId IS NULL
                                     AND i.PeriodKey IN (SELECT PeriodKey FROM @scope)
          JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = o.k;

        """;

    /// <summary>The condition that leaves those rows out.</summary>
    /// <param name="scope">What is read.</param>
    /// <param name="row">Alias that knows the row.</param>
    /// <param name="month">Alias that knows the month; <c>null</c> — the same one.</param>
    private static string NotOfAnotherMonth(SubmittedSheetScope scope, string row, string? month = null) => scope.OtherMonths is { Count: > 0 }
        ? $" AND NOT EXISTS (SELECT 1 FROM @other AS om WHERE om.PeriodKey = {month ?? row}.PeriodKey AND om.TableRowId = {row}.TableRowId)"
        : string.Empty;

    private static string Prelude(SubmittedSheetScope scope)
        => scope.OtherMonths is { Count: > 0 } ? ScopePrelude + OtherMonthsPrelude : ScopePrelude;

    /// <summary>A record that counts: of this sheet, of a value, after the submission.</summary>
    private static string OfTheSheet(string c) => $"""
        {c}.DocumentId = @documentId AND {c}.ChangedAt > @since
               AND {c}.Origin NOT IN (N'CalcError', N'CalcErrorResolved')
               AND ({c}.CorrelationId IS NULL OR {c}.CorrelationId <> N'{CellChangeOrigins.SubmitRecalculationCorrelation}')
        """;

    /// <summary>
    /// The records (<c>i</c>) in the months and columns of <c>@scope</c>, found in two indexes: one knows the month and the origin, the
    /// other one the column, and both the moment and the number of the record. A change of another sheet or document costs no record of the
    /// journal: with one index alone every change of the document in the month was looked up only to be left out.
    /// </summary>
    /// <param name="position">From which record on, for <c>i</c>; the moment of it (<c>@afterAt</c>) bounds the other index too. Empty — from the newest.</param>
    private static string RecordsOfTheColumns(string position) => $"""
        (SELECT DISTINCT PeriodKey FROM @scope) AS m
                 INNER LOOP JOIN aud.CellChange AS i WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                    ON i.DocumentId = @documentId AND i.PeriodKey = m.PeriodKey AND i.ChangedAt > @since
                       AND i.Origin NOT IN (N'CalcError', N'CalcErrorResolved'){position}
                 INNER HASH JOIN aud.CellChange AS k WITH (FORCESEEK (IX_CellChange_Cell (DocumentId)))
                    ON k.DocumentId = @documentId AND k.ChangedAt > @since AND k.ChangedAt = i.ChangedAt AND k.Id = i.Id{(position.Length == 0 ? string.Empty : " AND k.ChangedAt <= @afterAt")}
                 INNER HASH JOIN @scope AS s ON s.PeriodKey = i.PeriodKey AND s.ColumnDefId = k.ColumnDefId
        """;

    /// <summary>
    /// The newest records of the sheet (<c>@window</c> of them, from the cursor on), one per cell, against the submitted value: the
    /// old one of the first record of the cell. When the window holds everything since the submission, that record is in it and
    /// nothing else is read; otherwise one seek per cell and month (<c>IX_CellChange_Cell</c>), so the records and seeks of a
    /// page don't grow with the changes; the entries read in the two indexes do, with those of the document in these months. The seek looks only for records OLDER than those of the window: a cell without one costs the index
    /// alone, no record of the journal. ⚠ The cells are taken from the newest on, and the seeks stop as soon as <c>@resolve</c>
    /// cells that differ are found: nested loops over the key of <c>@cell</c>, without a spool or a sort between them; cells that
    /// came back don't count, so a page isn't short because of them. The hints are measured: without <c>FORCESEEK</c> the optimizer
    /// asked for the first record of EVERY change of the month, and without the inner <c>TOP</c>, which fixes the order before the records are
    /// looked up, it looked up all of the sheet and sorted, and without <c>FORCE ORDER</c> it asked for every table of the month. Which records are of the sheet is known before that
    /// (<see cref="RecordsOfTheColumns"/>).
    /// </summary>
    private static string NetCells(string position, string newerThanTheWindow, string ofThisMonth) => $"""
        DECLARE @w TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, PeriodKey int NOT NULL, TableRowId bigint NOT NULL,
                          ColumnDefId int NOT NULL, OldValue nvarchar(max) NULL, NewValue nvarchar(max) NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @w (Id, ChangedAt, PeriodKey, TableRowId, ColumnDefId, OldValue, NewValue)
        SELECT TOP (@window) c.Id, c.ChangedAt, c.PeriodKey, c.TableRowId, c.ColumnDefId, c.OldValue, c.NewValue
          FROM (SELECT TOP (9223372036854775807) i.ChangedAt, i.Id
                  FROM {RecordsOfTheColumns(position)}
                 ORDER BY i.ChangedAt DESC, i.Id DESC) AS i
         INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt, Id))) ON c.ChangedAt = i.ChangedAt AND c.Id = i.Id
         WHERE {OfTheSheet("c")}
         ORDER BY i.ChangedAt DESC, i.Id DESC
        OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);
        SET @read = @@ROWCOUNT;
        SELECT TOP (1) @endAt = ChangedAt, @endId = Id FROM @w ORDER BY ChangedAt, Id;

        -- Rows are fewer than cells: whether a row is still there is asked once per row.
        DECLARE @rows TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, PRIMARY KEY (PeriodKey, TableRowId));
        INSERT INTO @rows (PeriodKey, TableRowId)
        SELECT w.PeriodKey, w.TableRowId
          FROM (SELECT DISTINCT PeriodKey, TableRowId FROM @w) AS w
          JOIN doc.TableRow AS lr ON lr.PeriodKey = w.PeriodKey AND lr.Id = w.TableRowId AND lr.IsDeleted = 0
          JOIN doc.TableInstance AS li ON li.PeriodKey = lr.PeriodKey AND li.Id = lr.TableInstanceId
         WHERE (li.SheetCopyId = @copy OR (li.SheetCopyId IS NULL AND @copy IS NULL)){ofThisMonth}
        OPTION (LOOP JOIN, FORCE ORDER);

        -- One line per cell: its newest record, and what the oldest one of the window had replaced.
        DECLARE @cell TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, PeriodKey int NOT NULL, TableRowId bigint NOT NULL,
                             ColumnDefId int NOT NULL, NewValue nvarchar(max) NULL, FirstAt datetime2(3) NOT NULL, FirstId bigint NOT NULL,
                             FirstOld nvarchar(max) NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @cell (Id, ChangedAt, PeriodKey, TableRowId, ColumnDefId, NewValue, FirstAt, FirstId, FirstOld)
        SELECT MAX(CASE WHEN w.Latest = 1 THEN w.Id END), MAX(w.ChangedAt), w.PeriodKey, w.TableRowId, w.ColumnDefId,
               MAX(CASE WHEN w.Latest = 1 THEN w.NewValue END), MIN(w.ChangedAt), MAX(CASE WHEN w.Earliest = 1 THEN w.Id END),
               MAX(CASE WHEN w.Earliest = 1 THEN w.OldValue END)
          FROM (SELECT v.*, ROW_NUMBER() OVER (PARTITION BY v.PeriodKey, v.TableRowId, v.ColumnDefId ORDER BY v.ChangedAt DESC, v.Id DESC) AS Latest,
                       ROW_NUMBER() OVER (PARTITION BY v.PeriodKey, v.TableRowId, v.ColumnDefId ORDER BY v.ChangedAt, v.Id) AS Earliest
                  FROM @w AS v
                  JOIN @rows AS r ON r.PeriodKey = v.PeriodKey AND r.TableRowId = v.TableRowId) AS w
         WHERE w.Latest = 1 OR w.Earliest = 1
         GROUP BY w.PeriodKey, w.TableRowId, w.ColumnDefId;

        -- The first record may be older than the window. The index is in the order of the moments only within a month, so one seek
        -- into each month since the submission. A window that holds everything needs none.
        DECLARE @parts TABLE (P int NOT NULL PRIMARY KEY);
        IF @read = @window
        BEGIN
            DECLARE @lastPart int = (SELECT $PARTITION.pf_AuditByMonth(MAX(ChangedAt)) FROM @w);
            WITH parts AS (
                SELECT $PARTITION.pf_AuditByMonth(@since) AS P
                UNION ALL
                SELECT P + 1 FROM parts WHERE P < @lastPart)
            INSERT INTO @parts (P) SELECT P FROM parts OPTION (MAXRECURSION 0);
        END;

        -- Records of one moment are told apart by the number.
        DECLARE @changed TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, FirstOld nvarchar(max) NULL, PRIMARY KEY (ChangedAt, Id));
        IF @read = @window
        BEGIN
            {Changed(OlderThanTheWindow, "CASE WHEN f.Id IS NULL THEN w.FirstOld ELSE f.OldValue END", newerThanTheWindow)}
            SET @cells = @@ROWCOUNT;
        END
        ELSE
        BEGIN
            -- A statement of its own: with the empty list of months some servers still opened a seek for every batch of cells.
            {Changed(string.Empty, "w.FirstOld", newerThanTheWindow)}
            SET @cells = @@ROWCOUNT;
        END;

        """;

    /// <summary>The first record of cell <c>w</c> before the window: one seek into each month since the submission.</summary>
    private static readonly string OlderThanTheWindow = $"""

             OUTER APPLY (SELECT TOP (1) b.Id, b.OldValue
                            FROM @parts AS p
                           CROSS APPLY (SELECT TOP (1) WITH TIES o.ChangedAt, o.Id, o.OldValue
                                          FROM aud.CellChange AS o
                                               WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                         WHERE {OfTheSheet("o")} AND $PARTITION.pf_AuditByMonth(o.ChangedAt) = p.P
                                           AND o.ChangedAt <= w.FirstAt AND (o.ChangedAt < w.FirstAt OR o.Id < w.FirstId)
                                           AND o.PeriodKey = w.PeriodKey AND o.TableRowId = w.TableRowId AND o.ColumnDefId = w.ColumnDefId
                                         ORDER BY o.ChangedAt) AS b
                           ORDER BY b.ChangedAt, b.Id) AS f
        """;

    /// <summary>The newest <c>@resolve</c> cells whose submitted value differs from the present one.</summary>
    private static string Changed(string older, string submitted, string newerThanTheWindow) => $"""
        INSERT INTO @changed (Id, ChangedAt, FirstOld)
            SELECT TOP (@resolve) w.Id, w.ChangedAt, v.Submitted
              FROM @cell AS w{older}
             CROSS APPLY (SELECT {submitted} AS Submitted) AS v
             WHERE ISNULL(v.Submitted, N'') <> ISNULL(w.NewValue, N''){newerThanTheWindow}
             ORDER BY w.ChangedAt DESC, w.Id DESC
            OPTION (LOOP JOIN, MAXDOP 1, NO_PERFORMANCE_SPOOL);
        """;

    /// <summary>
    /// The tables of the sheet that have a record of a row since the submission, by the month their rows are kept in, with the number of the
    /// records: from the records of the document to their tables, and from those to the columns of the sheet. A sheet without such records asks
    /// for no table; asked by its columns, one with thousands of them cost a look-up for each. The hints keep this order: the plan is kept, and
    /// the one made for a sheet without records looked for the tables again for every record.
    /// </summary>
    private const string TablesOfTheSheet = """
        DECLARE @touched TABLE (PeriodKey int NOT NULL, TableDefId int NOT NULL, N bigint NOT NULL, PRIMARY KEY (PeriodKey, TableDefId));
        DECLARE @tables TABLE (PeriodKey int NOT NULL, TableDefId int NOT NULL, N bigint NOT NULL, PRIMARY KEY (PeriodKey, TableDefId));
        INSERT INTO @touched (PeriodKey, TableDefId, N)
        SELECT e.PeriodKey, e.TableDefId, COUNT_BIG(*)
          FROM (SELECT DISTINCT CAST([value] AS int) AS PeriodKey FROM OPENJSON(@periods)) AS m
         INNER LOOP JOIN aud.RowChange AS e WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
            ON e.DocumentId = @documentId AND e.PeriodKey = m.PeriodKey AND e.ChangedAt > @since
         GROUP BY e.PeriodKey, e.TableDefId
        OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);
        IF @@ROWCOUNT > 0
            INSERT INTO @tables (PeriodKey, TableDefId, N)
            SELECT DISTINCT t.PeriodKey, t.TableDefId, t.N
              FROM @touched AS t
             INNER LOOP JOIN cfg.ColumnDef AS d WITH (FORCESEEK (UQ_ColumnDef_ForFk (TableDefId))) ON d.TableDefId = t.TableDefId
             INNER HASH JOIN OPENJSON(@columns) WITH (p int, c int) AS o ON o.p = t.PeriodKey AND o.c = d.Id
            OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);

        """;

    /// <summary>
    /// The records of rows (<c>e</c>) of those tables since the submission: the index alone, in a fixed order of the joins. The hints also
    /// fix the order of whatever the statement joins after them.
    /// </summary>
    private const string RowRecordsOfTheTables = """
        @tables AS t
                 INNER HASH JOIN ((SELECT DISTINCT PeriodKey FROM @tables) AS m
                                  INNER LOOP JOIN aud.RowChange AS e WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                                     ON e.DocumentId = @documentId AND e.PeriodKey = m.PeriodKey AND e.ChangedAt > @since)
                    ON t.PeriodKey = e.PeriodKey AND t.TableDefId = e.TableDefId
        """;

    /// <summary>The mark. The rows first: a record written in between makes the mark older than the sheet, never newer.</summary>
    internal const string SubmittedMarkSql = TablesOfTheSheet + $"""
        -- By itself and with the index named: the price must not hang on what the server expects of the journal of the others.
        DECLARE @records bigint = (
            SELECT COUNT_BIG(*)
              FROM (SELECT DISTINCT CAST([value] AS int) AS PeriodKey FROM OPENJSON(@periods)) AS m
             INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                ON c.DocumentId = @documentId AND c.PeriodKey = m.PeriodKey AND c.ChangedAt > @since);
        SELECT @records,
               ISNULL(MAX(CASE WHEN w.Word = N'{SourceRefreshWords.Results}' THEN w.Id END), 0),
               ISNULL(SUM(CASE WHEN w.Word = N'{SourceRefreshWords.Results}' AND w.Id > @known THEN w.N END), 0),
               ISNULL(MAX(CASE WHEN w.Word = N'{SourceRefreshWords.RowsWaitToAdd}' THEN w.N END), 0),
               ISNULL(MAX(CASE WHEN w.Word = N'{SourceRefreshWords.RowsWaitToRemove}' THEN w.N END), 0),
               (SELECT ISNULL(SUM(t.N), 0) FROM @tables AS t)
          FROM (SELECT e.Id, LEFT(e.Reason, CHARINDEX(N'=', e.Reason + N'=') - 1) AS Word,
                       TRY_CAST(SUBSTRING(e.Reason, CHARINDEX(N'=', e.Reason + N'=') + 1, 20) AS int) AS N
                  FROM wf.ApprovalEvent AS e
                 WHERE e.DocumentId = @documentId AND e.PeriodKey = @period AND e.[At] >= @since AND e.SheetDefId = @sheet
                   AND e.Action = @action AND (e.SheetCopyId = @copy OR (e.SheetCopyId IS NULL AND @copy IS NULL))) AS w;
        """;

    /// <inheritdoc />
    public async Task<SubmittedSheetMark> ReadMarkAsync(SubmittedSheetScope scope, long knownResultNote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        AddColumns(scope, command);
        command.Parameters.Add("@sheet", SqlDbType.Int).Value = scope.SheetDefId;
        command.Parameters.Add("@period", SqlDbType.Int).Value = scope.PeriodKey;
        command.Parameters.Add("@known", SqlDbType.BigInt).Value = knownResultNote;
        command.Parameters.Add("@action", SqlDbType.TinyInt).Value = (byte)ApprovalAction.SourceRefreshed;
        AddPeriods(scope, command);

        command.CommandText = SubmittedMarkSql;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new SubmittedSheetMark(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5));
    }

    /// <inheritdoc />
    /// <remarks>One look-up per record, for its instance: the index doesn't have it.</remarks>
    public Task<long> CountRowRecordsAsync(SubmittedSheetScope scope, CancellationToken ct)
        => ScalarAsync(
            scope,
            $"""
            SELECT ISNULL(SUM(g.N), 0)
              FROM (SELECT r.PeriodKey, r.TableInstanceId, COUNT_BIG(*) AS N
                      FROM {RowRecordsOfTheTables}
                     INNER LOOP JOIN aud.RowChange AS r WITH (FORCESEEK (PK_RowChange (ChangedAt, Id))) ON r.ChangedAt = e.ChangedAt AND r.Id = e.Id
                     GROUP BY r.PeriodKey, r.TableInstanceId) AS g
             INNER LOOP JOIN doc.TableInstance AS i ON i.PeriodKey = g.PeriodKey AND i.Id = g.TableInstanceId
             WHERE i.SheetCopyId = @copy OR (i.SheetCopyId IS NULL AND @copy IS NULL)
            OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);
            """,
            ct,
            TablesOfTheSheet);

    /// <inheritdoc />
    /// <remarks>
    /// The two indexes know everything the count needs, so no record of the journal is looked up, however many there are. Only the mark of a
    /// submission's own recalculation (<c>CorrelationId</c>) is not in them: such records count here, though the list leaves them out. The number
    /// is only compared with itself, so one that was there already changes nothing, and one that comes later makes the approval ask to look again.
    /// </remarks>
    public Task<long> CountRecordsAsync(SubmittedSheetScope scope, CancellationToken ct)
        => ScalarAsync(
            scope,
            $"""
            SELECT COUNT_BIG(*)
              FROM {RecordsOfTheColumns(string.Empty)}
             WHERE i.DocumentId = @documentId{NotOfAnotherMonth(scope, row: "k", month: "i")}
            OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);
            """,
            ct);

    /// <inheritdoc />
    public async Task<SubmittedSheetCells> ReadCellsAsync(
        SubmittedSheetScope scope, int take, int window, JournalPosition? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        AddColumns(scope, command);
        command.Parameters.Add("@take", SqlDbType.Int).Value = take;
        command.Parameters.Add("@window", SqlDbType.Int).Value = window;

        // The first page says how many cells of the window differ, so all of them are compared; a later one only fills itself.
        command.Parameters.Add("@resolve", SqlDbType.Int).Value = after is null ? window : take;
        var read = Output("@read", SqlDbType.Int);
        var cells = Output("@cells", SqlDbType.Int);
        var endAt = Output("@endAt", SqlDbType.DateTime2);
        endAt.Scale = 3;
        var endId = Output("@endId", SqlDbType.BigInt);
        var (position, newer) = (string.Empty, string.Empty);
        if (after is { } a)
        {
            position = "\n                                 AND i.ChangedAt <= @afterAt AND (i.ChangedAt < @afterAt OR i.Id < @afterId)";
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

        command.CommandText = Prelude(scope) + NetCells(position, newer, NotOfAnotherMonth(scope, "w")) + PageWithNames(
            $"""
            SELECT {string.Join(", ", CellChangeColumns.Split(',', StringSplitOptions.TrimEntries).Select(c => c == "OldValue" ? "t.FirstOld AS OldValue" : "c." + c))}
              FROM (SELECT TOP (@take) * FROM @changed ORDER BY ChangedAt DESC, Id DESC) AS t
             INNER LOOP JOIN aud.CellChange AS c ON c.ChangedAt = t.ChangedAt AND c.Id = t.Id
            """,
            fromArchive: "CAST(0 AS bit)",
            outerOrder: "a.ChangedAt DESC, a.Id DESC");
        var page = (await ReadCellRowsAsync(command, ct).ConfigureAwait(false)).Select(r => r.View).ToList();
        return new SubmittedSheetCells(
            page, (int)cells.Value,
            (int)read.Value < window ? null : new JournalPosition(DateTime.SpecifyKind((DateTime)endAt.Value, DateTimeKind.Utc), (long)endId.Value));

        SqlParameter Output(string name, SqlDbType type)
        {
            var parameter = command.Parameters.Add(name, type);
            parameter.Direction = ParameterDirection.Output;
            return parameter;
        }
    }

    private async Task<long> ScalarAsync(SubmittedSheetScope scope, string text, CancellationToken ct, string? prelude = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        AddScope(scope, command);
        AddColumns(scope, command);
        AddPeriods(scope, command);
        command.CommandText = (prelude ?? Prelude(scope)) + text;
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static IEnumerable<int> PeriodsOf(SubmittedSheetScope scope)
        => (scope.SharedColumns ?? []).Select(o => o.PeriodKey).Prepend(scope.PeriodKey).Distinct();

    private static void AddPeriods(SubmittedSheetScope scope, SqlCommand command)
        => command.Parameters.Add("@periods", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(PeriodsOf(scope));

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
        if (scope.OtherMonths is { Count: > 0 } others)
        {
            command.Parameters.Add("@otherMonths", SqlDbType.NVarChar, -1).Value =
                JsonSerializer.Serialize(others.Select(o => new { t = o.TableDefId, k = o.RowKey }));
        }
    }

    /// <summary>The width of <c>ChangedAt</c>: another one would stop the partitions from being cut off.</summary>
    private static void AddMoment(SqlCommand command, string name, DateTime value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
