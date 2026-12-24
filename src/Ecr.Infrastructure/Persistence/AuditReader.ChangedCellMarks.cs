// src/Ecr.Infrastructure/Persistence/AuditReader.ChangedCellMarks.cs
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The cells of a submitted sheet that aren't the submitted ones any more (<see cref="IChangedCellMarkStore"/>).</summary>
/// <remarks>
/// The list the person who approves reads (<c>AuditReader.SubmittedSheet.cs</c>) takes one month and a page with names; the marks
/// take addresses only, of every submitted month of a year sheet at once, each against its own submission.
/// </remarks>
public sealed partial class AuditReader : IChangedCellMarkStore
{
    /// <summary>
    /// Stored cells. The window is the newest records of all the months; when it holds everything, nothing else of the journal is
    /// read; otherwise one seek per cell and month for the submitted value, as in the list of the approval.
    /// </summary>
    private static readonly string ChangedStoredSql = $"""
        SET NOCOUNT ON;
        DECLARE @scope TABLE (PeriodKey int NOT NULL, ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL, PRIMARY KEY (PeriodKey, ColumnDefId));
        INSERT INTO @scope (PeriodKey, ColumnDefId, Since)
        SELECT m.p, CAST(c.[value] AS int), m.s
          FROM OPENJSON(@months) WITH (p int, s datetime2(3), c nvarchar(max) AS JSON) AS m
         CROSS APPLY OPENJSON(m.c) AS c;

        DECLARE @w TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, PeriodKey int NOT NULL, TableRowId bigint NOT NULL,
                          ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL, OldValue nvarchar(max) NULL, NewValue nvarchar(max) NULL,
                          Source nvarchar(1000) NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @w (Id, ChangedAt, PeriodKey, TableRowId, ColumnDefId, Since, OldValue, NewValue, Source)
        SELECT TOP (@window) c.Id, c.ChangedAt, c.PeriodKey, c.TableRowId, c.ColumnDefId, s.Since, c.OldValue, c.NewValue,
               CASE WHEN c.Origin = N'{CellChangeOrigins.Integration}' THEN c.Reason END
          FROM aud.CellChange AS c
          JOIN @scope AS s ON s.PeriodKey = c.PeriodKey AND s.ColumnDefId = c.ColumnDefId
         WHERE {OfTheSheet("c")}
           AND c.PeriodKey IN (SELECT PeriodKey FROM @scope) AND c.ChangedAt > s.Since
         ORDER BY c.ChangedAt DESC, c.Id DESC;
        DECLARE @full bit = CASE WHEN @@ROWCOUNT = @window THEN 1 ELSE 0 END;

        DECLARE @cell TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL,
                             ChangedAt datetime2(3) NOT NULL, NewValue nvarchar(max) NULL, Source nvarchar(1000) NULL,
                             FirstAt datetime2(3) NOT NULL, FirstId bigint NOT NULL, FirstOld nvarchar(max) NULL,
                             PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT INTO @cell (PeriodKey, TableRowId, ColumnDefId, Since, ChangedAt, NewValue, Source, FirstAt, FirstId, FirstOld)
        SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, MAX(w.Since), MAX(w.ChangedAt), MAX(CASE WHEN w.Latest = 1 THEN w.NewValue END),
               MAX(CASE WHEN w.Latest = 1 THEN w.Source END), MIN(w.ChangedAt), MAX(CASE WHEN w.Earliest = 1 THEN w.Id END),
               MAX(CASE WHEN w.Earliest = 1 THEN w.OldValue END)
          FROM (SELECT v.*, ROW_NUMBER() OVER (PARTITION BY v.PeriodKey, v.TableRowId, v.ColumnDefId ORDER BY v.ChangedAt DESC, v.Id DESC) AS Latest,
                       ROW_NUMBER() OVER (PARTITION BY v.PeriodKey, v.TableRowId, v.ColumnDefId ORDER BY v.ChangedAt, v.Id) AS Earliest
                  FROM @w AS v) AS w
         WHERE w.Latest = 1 OR w.Earliest = 1
         GROUP BY w.PeriodKey, w.TableRowId, w.ColumnDefId;

        IF @full = 1
        BEGIN
            -- The first record may be older than the window; the index is in the order of the moments only within a month.
            DECLARE @parts TABLE (P int NOT NULL PRIMARY KEY);
            DECLARE @lastPart int = (SELECT $PARTITION.pf_AuditByMonth(MAX(FirstAt)) FROM @cell);
            WITH parts AS (
                SELECT $PARTITION.pf_AuditByMonth(@since) AS P
                UNION ALL
                SELECT P + 1 FROM parts WHERE P < @lastPart)
            INSERT INTO @parts (P) SELECT P FROM parts OPTION (MAXRECURSION 0);

            UPDATE w SET FirstOld = f.OldValue
              FROM @cell AS w
             CROSS APPLY (SELECT TOP (1) b.OldValue
                            FROM @parts AS p
                           CROSS APPLY (SELECT TOP (1) WITH TIES o.ChangedAt, o.Id, o.OldValue
                                          FROM aud.CellChange AS o
                                               WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                         WHERE {OfTheSheet("o")} AND $PARTITION.pf_AuditByMonth(o.ChangedAt) = p.P AND o.ChangedAt > w.Since
                                           AND o.ChangedAt <= w.FirstAt AND (o.ChangedAt < w.FirstAt OR o.Id < w.FirstId)
                                           AND o.PeriodKey = w.PeriodKey AND o.TableRowId = w.TableRowId AND o.ColumnDefId = w.ColumnDefId
                                         ORDER BY o.ChangedAt) AS b
                           ORDER BY b.ChangedAt, b.Id) AS f
            OPTION (LOOP JOIN, MAXDOP 1);
        END;

        -- Rows and columns are fewer than cells: each is looked up once.
        DECLARE @row TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, RowKey nvarchar(400) NOT NULL, Ordinal int NOT NULL,
                            PRIMARY KEY (PeriodKey, TableRowId));
        INSERT INTO @row (PeriodKey, TableRowId, RowKey, Ordinal)
        SELECT tr.PeriodKey, tr.Id, tr.RowKey, tr.Ordinal
          FROM (SELECT DISTINCT PeriodKey, TableRowId FROM @cell) AS c
          JOIN doc.TableRow AS tr ON tr.PeriodKey = c.PeriodKey AND tr.Id = c.TableRowId AND tr.IsDeleted = 0
          JOIN doc.TableInstance AS ti ON ti.PeriodKey = tr.PeriodKey AND ti.Id = tr.TableInstanceId
         WHERE ti.SheetCopyId = @copy OR (ti.SheetCopyId IS NULL AND @copy IS NULL)
        OPTION (LOOP JOIN, FORCE ORDER);
        DECLARE @column TABLE (ColumnDefId int NOT NULL PRIMARY KEY, Code nvarchar(400) NOT NULL, Ordinal int NOT NULL,
                               TableCode nvarchar(400) NOT NULL, TableOrdinal int NOT NULL);
        INSERT INTO @column (ColumnDefId, Code, Ordinal, TableCode, TableOrdinal)
        SELECT cd.Id, cd.Code, cd.Ordinal, td.Code, td.Ordinal
          FROM (SELECT DISTINCT ColumnDefId FROM @cell) AS c
          JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
          JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId
        OPTION (LOOP JOIN, FORCE ORDER);

        SELECT c.PeriodKey, k.TableCode, r.RowKey, k.Code, c.FirstOld, c.ChangedAt, c.Source, k.TableOrdinal, r.Ordinal, k.Ordinal
          FROM @cell AS c
          JOIN @row AS r ON r.PeriodKey = c.PeriodKey AND r.TableRowId = c.TableRowId
          JOIN @column AS k ON k.ColumnDefId = c.ColumnDefId
         WHERE ISNULL(c.FirstOld, N'') <> ISNULL(c.NewValue, N'')
        OPTION (HASH JOIN);

        """;

    /// <summary>
    /// Results of methodologies. They aren't in the journal: the number of the submission is the one of the run that was current
    /// then; the purge keeps it until the decision (<c>SupersededResultsPurger.OfSubmissionSql</c>, the same choice).
    /// A month whose present run is older than its submission costs one seek. A cell belongs to a column by a binding, or, in a table
    /// with months in columns, by the code of the month column, as in the overlays of the grid.
    /// </summary>
    private static readonly string ChangedResultsOfSheetSql = $"""
        DECLARE @runs TABLE (PeriodKey int NOT NULL PRIMARY KEY, CurrentId bigint NOT NULL, FinishedAt datetime2(3) NOT NULL, SubmittedId bigint NULL);
        INSERT INTO @runs (PeriodKey, CurrentId, FinishedAt, SubmittedId)
        SELECT m.PeriodKey, cu.Id, cu.FinishedAt, su.Id
          FROM (SELECT DISTINCT PeriodKey, Since FROM @scope) AS m
          JOIN doc.Document AS d ON d.Id = @documentId
         CROSS APPLY (SELECT TOP (1) r.Id, r.FinishedAt
                        FROM calc.CalculationRun AS r
                       WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = m.PeriodKey AND r.Status = N'{CalculationRun.CurrentStatus}'
                         AND (r.DocumentId = @documentId OR r.DocumentId IS NULL)
                       ORDER BY r.DocumentId DESC) AS cu
         OUTER APPLY (SELECT TOP (1) r.Id
                        FROM calc.CalculationRun AS r
                       WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = m.PeriodKey AND r.FinishedAt <= m.Since
                         AND r.Status IN (N'{CalculationRun.CurrentStatus}', N'{CalculationRun.SupersededStatus}')
                         AND r.DocumentId = @documentId
                       ORDER BY r.Id DESC) AS su
         WHERE cu.FinishedAt > m.Since;

        DECLARE @instance TABLE (Id bigint NOT NULL PRIMARY KEY, TableDefId int NOT NULL);
        INSERT INTO @instance (Id, TableDefId)
        SELECT ti.Id, ti.TableDefId
          FROM @runs AS r
          JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.DocumentId = @documentId
         WHERE ti.SheetCopyId = @copy OR (ti.SheetCopyId IS NULL AND @copy IS NULL)
        OPTION (LOOP JOIN, FORCE ORDER);

        -- Two seeks per month, into a covering index.
        DECLARE @number TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(400) NOT NULL,
                               MethodologyId int NOT NULL, OutputCode nvarchar(400) NOT NULL, Submitted decimal(34,16) NULL, Present decimal(34,16) NULL);
        INSERT INTO @number (PeriodKey, TableInstanceId, TableDefId, RowKey, MethodologyId, OutputCode, Submitted, Present)
        SELECT n.PeriodKey, i.Id, i.TableDefId, n.SourceRowKey, n.MethodologyId, n.OutputCode,
               -- Numbers of one substance that disagree aren't shown in the grid either.
               CASE WHEN MAX(CASE WHEN n.OfSubmission = 1 AND n.Lo <> n.Hi THEN 1 ELSE 0 END) = 0 THEN SUM(CASE WHEN n.OfSubmission = 1 THEN n.Lo END) END,
               CASE WHEN MAX(CASE WHEN n.OfSubmission = 0 AND n.Lo <> n.Hi THEN 1 ELSE 0 END) = 0 THEN SUM(CASE WHEN n.OfSubmission = 0 THEN n.Lo END) END
          FROM (SELECT x.PeriodKey, x.OfSubmission, r.TableInstanceId, r.SourceRowKey, mv.MethodologyId, r.OutputCode, r.SubstanceEntryId,
                       MIN(r.[Value]) AS Lo, MAX(r.[Value]) AS Hi
                  FROM (SELECT PeriodKey, CurrentId AS RunId, 0 AS OfSubmission FROM @runs
                        UNION ALL
                        SELECT PeriodKey, SubmittedId, 1 FROM @runs WHERE SubmittedId IS NOT NULL) AS x
                 INNER LOOP JOIN calc.CalculationResult AS r
                    ON r.PeriodKey = x.PeriodKey AND r.DocumentId = @documentId AND r.CalculationRunId = x.RunId
                       AND r.Kind = {(int)Domain.Enums.CalculationResultKind.Output}
                 INNER JOIN calc.MethodologyVersion AS mv ON mv.Id = r.MethodologyVersionId
                 WHERE r.SourceRowKey IS NOT NULL
                 GROUP BY x.PeriodKey, x.OfSubmission, r.TableInstanceId, r.SourceRowKey, mv.MethodologyId, r.OutputCode, r.SubstanceEntryId) AS n
          JOIN @instance AS i ON i.Id = n.TableInstanceId
         GROUP BY n.PeriodKey, i.Id, i.TableDefId, n.SourceRowKey, n.MethodologyId, n.OutputCode;

        DECLARE @bound TABLE (PeriodKey int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, BindingId int NOT NULL,
                              MethodologyId int NOT NULL, OutputCode nvarchar(400) NOT NULL, MatchJson nvarchar(max) NOT NULL);
        INSERT INTO @bound (PeriodKey, TableDefId, ColumnDefId, BindingId, MethodologyId, OutputCode, MatchJson)
        SELECT s.PeriodKey, b.TableDefId, b.ColumnDefId, b.Id, b.MethodologyId, b.OutputCode, b.MatchJson
          FROM @runs AS r
          JOIN @scope AS s ON s.PeriodKey = r.PeriodKey
          JOIN cfg.CalculationBinding AS b ON b.ColumnDefId = s.ColumnDefId AND b.IsActive = 1
          JOIN cfg.ColumnDef AS cd ON cd.Id = b.ColumnDefId AND cd.DataType = {(int)Domain.Enums.CellDataType.Calculated}
        OPTION (LOOP JOIN, FORCE ORDER);
        -- Months in columns: the code of the month column is the output. Such rows are for reading only, so no entered value stands there.
        DECLARE @monthColumn TABLE (TableDefId int NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(400) NOT NULL);
        INSERT INTO @monthColumn (TableDefId, ColumnDefId, Code)
        SELECT cd.TableDefId, cd.Id, cd.Code
          FROM (SELECT DISTINCT TableDefId, OutputCode FROM @number) AS n
          JOIN cfg.TableDef AS td ON td.Id = n.TableDefId AND td.LayoutKind = {(int)Domain.Enums.TableLayoutKind.MonthsInColumns}
          JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))
            ON cd.TableDefId = td.Id AND cd.Code = n.OutputCode AND cd.IsMonthColumn = 1
               AND cd.DataType <> {(int)Domain.Enums.CellDataType.Calculated}
        OPTION (LOOP JOIN, FORCE ORDER);
        INSERT INTO @bound (PeriodKey, TableDefId, ColumnDefId, BindingId, MethodologyId, OutputCode, MatchJson)
        SELECT n.PeriodKey, n.TableDefId, c.ColumnDefId, 0, n.MethodologyId, n.OutputCode, N'{"{}"}'
          FROM (SELECT DISTINCT PeriodKey, TableDefId, MethodologyId, OutputCode FROM @number) AS n
          JOIN @monthColumn AS c ON c.TableDefId = n.TableDefId AND c.Code = n.OutputCode
          JOIN @scope AS s ON s.PeriodKey = n.PeriodKey AND s.ColumnDefId = c.ColumnDefId;

        DECLARE @candidate TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, RowKey nvarchar(400) NOT NULL, ColumnDefId int NOT NULL,
                                  BindingId int NOT NULL, MatchJson nvarchar(max) NOT NULL, Submitted decimal(34,16) NULL, Present decimal(34,16) NULL);
        INSERT INTO @candidate (PeriodKey, TableInstanceId, RowKey, ColumnDefId, BindingId, MatchJson, Submitted, Present)
        SELECT n.PeriodKey, n.TableInstanceId, n.RowKey, b.ColumnDefId, b.BindingId, b.MatchJson, n.Submitted, n.Present
          FROM @number AS n
          JOIN @bound AS b ON b.PeriodKey = n.PeriodKey AND b.TableDefId = n.TableDefId AND b.MethodologyId = n.MethodologyId
                          AND b.OutputCode = n.OutputCode
        OPTION (HASH JOIN);

        -- Every candidate of a cell that may differ: which of them the grid shows is decided by the same rule as there.
        DECLARE @differs TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, RowKey nvarchar(400) NOT NULL, RowOrdinal int NOT NULL,
                                ColumnDefId int NOT NULL, BindingId int NOT NULL, MatchJson nvarchar(max) NOT NULL,
                                Submitted decimal(34,16) NULL, Present decimal(34,16) NULL, FinishedAt datetime2(3) NOT NULL);
        INSERT INTO @differs (PeriodKey, TableRowId, RowKey, RowOrdinal, ColumnDefId, BindingId, MatchJson, Submitted, Present, FinishedAt)
        SELECT c.PeriodKey, tr.Id, tr.RowKey, tr.Ordinal, c.ColumnDefId, c.BindingId, c.MatchJson, c.Submitted, c.Present, c.FinishedAt
          FROM (SELECT v.*, r.FinishedAt,
                       MAX(CASE WHEN v.Submitted = v.Present THEN 0 ELSE 1 END) OVER (PARTITION BY v.TableInstanceId, v.RowKey, v.ColumnDefId) AS Differs
                  FROM @candidate AS v
                  JOIN @runs AS r ON r.PeriodKey = v.PeriodKey AND r.SubmittedId IS NOT NULL) AS c
         INNER LOOP JOIN doc.TableRow AS tr
            ON tr.PeriodKey = c.PeriodKey AND tr.TableInstanceId = c.TableInstanceId AND tr.RowKey = c.RowKey AND tr.IsDeleted = 0
         WHERE c.Differs = 1;

        SELECT c.PeriodKey, td.Code, c.TableRowId, c.RowKey, cd.Code, c.BindingId, c.MatchJson, c.Submitted, c.Present, c.FinishedAt,
               td.Ordinal, c.RowOrdinal, cd.Ordinal
          FROM @differs AS c
          JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
          JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId;

        SELECT v.TableRowId, v.ColumnDefId, v.ValueString, v.ValueNumeric, CAST(v.ValueRegistryEntryId AS bigint), v.ValueBool
          FROM (SELECT DISTINCT PeriodKey, TableRowId FROM @differs WHERE REPLACE(MatchJson, N' ', N'') <> N'{"{}"}') AS n
          JOIN doc.CellValue AS v ON v.PeriodKey = n.PeriodKey AND v.TableRowId = n.TableRowId;

        SELECT @full, COUNT(*)
          FROM (SELECT DISTINCT c.TableInstanceId, c.RowKey, c.ColumnDefId
                  FROM @candidate AS c
                  JOIN @runs AS r ON r.PeriodKey = c.PeriodKey AND r.SubmittedId IS NULL
                 INNER LOOP JOIN doc.TableRow AS tr
                    ON tr.PeriodKey = c.PeriodKey AND tr.TableInstanceId = c.TableInstanceId AND tr.RowKey = c.RowKey AND tr.IsDeleted = 0) AS x;
        """;

    /// <summary>
    /// Whether anything can have changed: records of the journal and the present run, per month. Both only grow, so the same numbers mean
    /// the same answer. An index is read, no record.
    /// </summary>
    private const string ChangedMarkSql = """
        SELECT m.p,
               (SELECT COUNT_BIG(*) FROM aud.CellChange AS c
                 WHERE c.DocumentId = @documentId AND c.PeriodKey = m.p AND c.ChangedAt > @since AND c.ChangedAt > m.s),
               (SELECT MAX(r.Id) FROM calc.CalculationRun AS r
                 WHERE r.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @documentId)
                   AND r.PeriodKey = m.p AND r.Status = N'Current' AND (r.DocumentId = @documentId OR r.DocumentId IS NULL))
          FROM OPENJSON(@months) WITH (p int, s datetime2(3)) AS m
         ORDER BY m.p;
        """;

    /// <inheritdoc />
    async Task<ChangedCells> IChangedCellMarkStore.ReadAsync(
        long documentId, long? sheetCopyId, IReadOnlyList<SubmittedMonthColumns> months, int window, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);
        if (months.Count == 0)
        {
            return new ChangedCells([], false, [], new Dictionary<long, IReadOnlyDictionary<string, string?>>(), 0);
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;
        command.Parameters.Add("@copy", SqlDbType.BigInt).Value = (object?)sheetCopyId ?? DBNull.Value;
        command.Parameters.Add("@window", SqlDbType.Int).Value = window;
        AddMoment(command, "@since", months.Min(m => m.SubmittedAt));
        var scope = JsonSerializer.Serialize(months.Select(m => new
        {
            p = m.PeriodKey,
            s = m.SubmittedAt.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
            c = m.ColumnDefIds.Distinct().Order(),
        }));
        command.Parameters.Add("@months", SqlDbType.NVarChar, -1).Value = scope;

        // The mark first: what is written between the two reads makes the kept answer newer than its key, never older.
        var key = await MarkAsync(command, $"{documentId}:{sheetCopyId}:{window}:{scope}", ct).ConfigureAwait(false);
        if (changedCells?.Get(key) is { } known)
        {
            return known;
        }

        command.CommandText = ChangedStoredSql + ChangedResultsOfSheetSql;
        var read = await ReadChangedAsync(command, ct).ConfigureAwait(false);
        changedCells?.Set(key, read);
        return read;
    }

    /// <summary>The key of the answer: a digest, the list of the columns is long.</summary>
    private static async Task<string> MarkAsync(SqlCommand command, string scope, CancellationToken ct)
    {
        command.CommandText = ChangedMarkSql;
        var mark = new StringBuilder(scope);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            mark.Append(CultureInfo.InvariantCulture, $"|{reader.GetInt32(0)}:{reader.GetInt64(1)}:{(reader.IsDBNull(2) ? 0L : reader.GetInt64(2))}");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mark.ToString())));
    }

    private static async Task<ChangedCells> ReadChangedAsync(SqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var stored = new List<ChangedStoredCell>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            stored.Add(new ChangedStoredCell(
                reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), TextOrNull(4), Utc(5), TextOrNull(6),
                (reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9))));
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var results = new List<ResultCandidate>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new ResultCandidate(
                reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
                reader.GetString(6), NumberOrNull(7), NumberOrNull(8), Utc(9),
                (reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12))));
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var texts = new Dictionary<long, IReadOnlyDictionary<string, string?>>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = reader.GetInt64(0);
            if (!texts.TryGetValue(row, out var cells))
            {
                texts[row] = cells = new Dictionary<string, string?>(StringComparer.Ordinal);
            }

            ((Dictionary<string, string?>)cells)[reader.GetInt32(1).ToString(CultureInfo.InvariantCulture)] = MethodologyRuleMatcher.Text(
                new CellValueData
                {
                    ValueString = TextOrNull(2),
                    ValueNumeric = NumberOrNull(3),
                    ValueRegistryEntryId = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                    ValueBool = reader.IsDBNull(5) ? null : reader.GetBoolean(5),
                });
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new ChangedCells(stored, reader.GetBoolean(0), results, texts, reader.GetInt32(1));

        string? TextOrNull(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        decimal? NumberOrNull(int i) => reader.IsDBNull(i) ? null : reader.GetDecimal(i);
        DateTime Utc(int i) => DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc);
    }
}
