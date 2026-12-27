// src/Ecr.Infrastructure/Persistence/MonthNumbers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-approved-month-later-input: the calculated numbers of a month that other months read, before and after a run that changed them, one record of
/// <c>aud.StructureChange</c> per column. The journal of cells has no numbers of methodologies and an old run is deleted, so nothing else can tell
/// an approved month that a number it was calculated from is another one now.
/// </summary>
/// <remarks>
/// A fingerprint and not the numbers: it is only compared, the first one after the approval with the last one (<see cref="ApprovedReadsMark"/>), so
/// numbers that came back leave no mark. Written only for a column that is read elsewhere, in a year with an approved sheet or one that waits for its
/// approval, which may come before this is committed, and then always, whatever marks the reading months have: an older mark goes with their next run,
/// and nothing else would tell of this change.
/// Where the document has copies of a sheet, each has a record of its own, for a copy is approved on its own. A record that names no copy, one of before or
/// of a result without a table, is about all of them.
/// </remarks>
internal static class MonthNumbers
{
    /// <summary><c>aud.StructureChange.Operation</c>; the entity type is <see cref="RecalculationSkips.AuditEntityType"/>.</summary>
    public const string Operation = "NumbersChanged";

    /// <summary>A column that shows results of a methodology.</summary>
    /// <param name="TableDefId">Table.</param>
    /// <param name="ColumnDefId">Column.</param>
    /// <param name="MethodologyId">Methodology.</param>
    /// <param name="OutputCode">Its output.</param>
    /// <param name="Shown">
    /// The binding was switched: <c>true</c> - the column shows the result from now on, <c>false</c> - only until now; <c>null</c> - it was not.
    /// </param>
    /// <param name="Condition">The condition of the binding: only the rows that meet it show the result; <c>null</c> - not known, all rows.</param>
    /// <param name="ConditionBefore">The condition at the present run, if it was another one.</param>
    internal readonly record struct ResultColumn(
        int TableDefId, int ColumnDefId, int MethodologyId, string? OutputCode, bool? Shown = null, string? Condition = null,
        string? ConditionBefore = null);

    /// <summary>
    /// A record: the numbers of a column in a month became other ones. <paramref name="StartedAt"/>: start of the run that changed them; an older
    /// record does not say it. <paramref name="SheetCopyId"/>: the copy of the sheet, 0 - the original; <c>null</c> - all of them.
    /// </summary>
    internal sealed record Change(
        int PeriodKey, int ColumnDefId, DateTime At, long Id, string? Was, string? IsNow, DateTime? StartedAt, long? SheetCopyId = null);

    /// <summary><c>ChangeReason</c>; the start of the run follows it.</summary>
    private const string Reason = "recalc-numbers-read-by-other-month;";

    /// <summary>
    /// The results of both runs are read once into a table of lines, then glued per column with FOR XML PATH: the oldest server is 2016 (D-101).
    /// Without TYPE, so that a character XML doesn't allow is written as its code and doesn't stop the run: the text is only hashed.
    /// Only the results of the table of the column: a methodology may fill another sheet too. What the run takes over from the present one is left
    /// out on both sides: at this moment the new run doesn't have it yet, and it doesn't change.
    /// Only the rows that show the result: B is the condition of the binding at the present run, P the one of now (numbers in <c>@conditions</c>), both by
    /// the values of today. If a cell of the condition was changed since the present run, today's values don't say which rows showed the old numbers: then
    /// all of them count, and where the condition is the same one, all new numbers too, or every row that doesn't meet it would look like a change.
    /// The braces of the JSON are NCHAR(123) and NCHAR(125): EF reads a brace in a raw statement as a place for a parameter.
    /// </summary>
    private static readonly string WriteSql = $"""
        {ApprovalOrder.Enter("SELECT @document AS DocumentId")}
        IF NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                        WHERE a.DocumentId = @document AND a.Status IN (@approved, @submitted)
                          AND a.PeriodKey BETWEEN @year * 100 + 1 AND @year * 100 + 99)
            RETURN;
        DECLARE @written datetime2(3) = {ApprovalOrder.Moment("@now", "@document")};

        DECLARE @cols TABLE (C int NOT NULL, T int NOT NULL, M int NOT NULL, O nvarchar(200) NULL, S bit NULL, B int NULL, P int NULL);
        INSERT INTO @cols (C, T, M, O, S, B, P)
        SELECT DISTINCT C, T, M, O, S, B, P
          FROM OPENJSON(@columns) WITH (C int, T int, M int, O nvarchar(200), S bit, B int, P int);

        {BindingCondition.PlacesSql}

        {BindingCondition.NamesSql}

        DECLARE @since datetime2(3) = (SELECT DATEADD(millisecond, -1, MIN({FullCalculation.SinceOrAssumed("r")}))
                                         FROM calc.CalculationRun AS r
                                        WHERE r.Id <> @run AND r.Id IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@runs) AS j));
        DECLARE @moved TABLE (N int NOT NULL PRIMARY KEY);
        INSERT INTO @moved (N) SELECT DISTINCT a.N FROM @at AS a WHERE {BindingCondition.ChangedSince} OPTION (RECOMPILE, LOOP JOIN);
        UPDATE c
           SET B = NULL, P = CASE WHEN c.S IS NULL AND c.P = c.B THEN NULL ELSE c.P END
          FROM @cols AS c
         WHERE c.B IN (SELECT m.N FROM @moved AS m);

        DECLARE @copies bit = CASE WHEN {ApprovedReadsMark.HasCopiesSql} THEN 1 ELSE 0 END;
        -- Y: the copy of the sheet, 0 - the original, -1 - the document has no copies or the result names no table.
        DECLARE @lines TABLE (C int NOT NULL, Y bigint NOT NULL, IsNew bit NOT NULL, Line nvarchar(max) COLLATE Latin1_General_BIN2 NOT NULL);
        INSERT INTO @lines (C, Y, IsNew, Line)
        SELECT c.C, CASE WHEN @copies = 1 AND r.TableInstanceId IS NOT NULL THEN ISNULL(i.SheetCopyId, 0) ELSE -1 END, CASE WHEN r.CalculationRunId = @run THEN 1 ELSE 0 END,
               CONCAT(r.TableInstanceId, N'|', r.SourceRowKey, N'|', r.OutputCode, N'|', r.Kind, N'|', r.SubstanceEntryId, N'|', r.UnitId, N'|',
                      r.Value, N';')
          FROM calc.CalculationResult AS r
          JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
          JOIN @cols AS c ON c.M = v.MethodologyId AND (c.O IS NULL OR c.O = r.OutputCode COLLATE DATABASE_DEFAULT)
                            AND (c.S IS NULL OR c.S = CASE WHEN r.CalculationRunId = @run THEN 1 ELSE 0 END)
          LEFT JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
         WHERE r.PeriodKey = @periodKey AND r.DocumentId = @document
           AND r.CalculationRunId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@runs) AS j)
           AND (r.TableInstanceId IS NULL OR i.TableDefId = c.T)
           AND NOT EXISTS (SELECT 1 FROM OPENJSON(@takenOver) WITH (I bigint, M int) AS x WHERE x.I = r.TableInstanceId AND x.M = c.M)
           AND {BindingCondition.Meets("CASE WHEN r.CalculationRunId = @run THEN c.P ELSE c.B END", "ISNULL(i.SheetCopyId, 0)", "r.SourceRowKey")}
        OPTION (RECOMPILE);

        INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, OldJson, NewJson, ChangeReason,
                                    ChangedByUserId, CorrelationId)
        SELECT @written, @version, @entityType, k.C, @safe, @operation,
               NCHAR(123) + N'"numbers":"' + CONVERT(nvarchar(64), f.Was, 2) + N'"' + NCHAR(125),
               NCHAR(123) + N'"numbers":"' + CONVERT(nvarchar(64), f.IsNow, 2) + N'"' + NCHAR(125),
               CONCAT(N'{Reason}', (SELECT CONVERT(nvarchar(23), r.StartedAt, 126) FROM calc.CalculationRun AS r WHERE r.Id = @run)),
               @user, CONCAT(@head, @periodKey, N':', k.C, CASE WHEN k.Y >= 0 THEN CONCAT(N':', k.Y) END)
          FROM (SELECT DISTINCT C, Y FROM @lines) AS k
         CROSS APPLY (
               SELECT HASHBYTES('SHA2_256', (SELECT l.Line AS [text()] FROM @lines AS l WHERE l.C = k.C AND l.Y = k.Y AND l.IsNew = 0
                                              ORDER BY l.Line FOR XML PATH(N''))) AS Was,
                      HASHBYTES('SHA2_256', (SELECT l.Line AS [text()] FROM @lines AS l WHERE l.C = k.C AND l.Y = k.Y AND l.IsNew = 1
                                              ORDER BY l.Line FOR XML PATH(N''))) AS IsNow) AS f
         WHERE ISNULL(f.Was, 0x) <> ISNULL(f.IsNow, 0x);
        """;

    /// <summary>The beginning of <c>CorrelationId</c> of the records of a document.</summary>
    /// <param name="documentId">Document.</param>
    public static string Head(long documentId)
        => string.Create(CultureInfo.InvariantCulture, $"{RecalculationSkips.AuditCorrelationPrefix}{documentId}:numbers:");

    /// <summary>Records what a run changed; call it in the transaction that makes the run current, before it does.</summary>
    /// <param name="db">Context.</param>
    /// <param name="now">Moment of the record.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="templateVersionId">Template version of the document.</param>
    /// <param name="periodKey">Month of the run.</param>
    /// <param name="runId">The run.</param>
    /// <param name="userId">Who started it; <c>null</c> - nobody.</param>
    /// <param name="columns">Columns that show changed results and are read elsewhere.</param>
    /// <param name="takenOver">The results that the run takes over from the present one: table instance of an approved sheet and methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task WriteAsync(
        EcrDbContext db, DateTime now, long documentId, int templateVersionId, int periodKey, long runId, int? userId,
        IReadOnlyCollection<ResultColumn> columns, IReadOnlyCollection<(long Instance, int MethodologyId)> takenOver, CancellationToken ct)
    {
        if (columns.Count == 0)
        {
            return;
        }

        var current = CurrentRunSelection
            .Effective(await CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct).ConfigureAwait(false), documentId, periodKey)
            .Select(r => r.Id)
            .Where(id => id != runId);

        // Each condition once, with a number: its places are looked for once and not for every result.
        var conditions = new List<(int TableDefId, string Pairs)>();
        var places = new List<object>();
        int? NumberOf(ResultColumn column, string? condition)
        {
            if (BindingCondition.PairsOf(condition) is not { } pairs)
            {
                return null;
            }

            var key = (column.TableDefId, JsonSerializer.Serialize(pairs));
            var number = conditions.IndexOf(key);
            if (number < 0)
            {
                number = conditions.Count;
                conditions.Add(key);
                places.AddRange(pairs.Select(p => new { N = number, T = column.TableDefId, p.K, p.V }));
            }

            return number;
        }

        var asked = JsonSerializer.Serialize(columns.Select(c => new
        {
            C = c.ColumnDefId, T = c.TableDefId, M = c.MethodologyId, O = c.OutputCode, S = c.Shown,
            B = NumberOf(c, c.ConditionBefore ?? c.Condition), P = NumberOf(c, c.Condition),
        }));
        object[] parameters =
        [
            new SqlParameter("@columns", asked),
            new SqlParameter("@conditions", JsonSerializer.Serialize(places)),
            new SqlParameter("@takenOver", JsonSerializer.Serialize(takenOver.Select(t => new { I = t.Instance, M = t.MethodologyId }))),
            new SqlParameter("@now", System.Data.SqlDbType.DateTime2) { Value = now },
            new SqlParameter("@version", templateVersionId),
            new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
            new SqlParameter("@safe", (byte)ChangeClass.Safe),
            new SqlParameter("@operation", Operation),
            new SqlParameter("@user", userId ?? 0),
            new SqlParameter("@head", Head(documentId)),
            new SqlParameter("@periodKey", periodKey),
            new SqlParameter("@year", periodKey / 100),
            new SqlParameter("@document", documentId),
            new SqlParameter("@run", runId),
            new SqlParameter("@runs", JsonSerializer.Serialize(current.Append(runId))),
            new SqlParameter("@approved", (byte)DocumentStatus.Approved),
            new SqlParameter("@submitted", (byte)DocumentStatus.Submitted),
        ];
        await db.Database.ExecuteSqlRawAsync(WriteSql, parameters, ct).ConfigureAwait(false);
    }

    /// <summary>A row of the journal.</summary>
    internal sealed record Row(string CorrelationId, DateTime At, long Id, string? Was, string? IsNow, DateTime? StartedAt);

    /// <summary>
    /// Of every month, column and copy the first record after each moment, and the last one. All records are read, but from the index only; the numbers are
    /// looked up for the chosen ones.
    /// </summary>
    /// <remarks>⛔ No limit: a record that is cut off is a mark that is lost.</remarks>
    private const string ReadSql = $"""
        DECLARE @from TABLE (At datetime2(7) NOT NULL PRIMARY KEY);
        INSERT INTO @from (At) SELECT DISTINCT CAST(j.[value] AS datetime2(7)) FROM OPENJSON(@moments) AS j;

        DECLARE @k TABLE (ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @k (ChangedAt, Id)
        SELECT c.ChangedAt, c.Id
          FROM (SELECT x.ChangedAt, x.Id,
                       LAG(x.ChangedAt) OVER (PARTITION BY x.CorrelationId ORDER BY x.ChangedAt, x.Id) AS PreviousAt,
                       LEAD(x.Id) OVER (PARTITION BY x.CorrelationId ORDER BY x.ChangedAt, x.Id) AS NextId
                  FROM aud.StructureChange AS x
                 WHERE x.EntityType = @entityType AND x.Operation = @operation AND x.CorrelationId LIKE @head + N'%' AND x.ChangedAt > @since) AS c
         WHERE c.NextId IS NULL
            OR (SELECT TOP (1) f.At FROM @from AS f WHERE f.At >= ISNULL(c.PreviousAt, CAST('0001-01-01' AS datetime2(3))) ORDER BY f.At) < c.ChangedAt
        OPTION (RECOMPILE);

        SELECT c.CorrelationId, c.ChangedAt AS At, c.Id, c.OldJson AS Was, c.NewJson AS IsNow,
               CASE WHEN c.ChangeReason LIKE N'{Reason}%'
                    THEN TRY_CONVERT(datetime2(3), SUBSTRING(c.ChangeReason, LEN(N'{Reason}') + 1, 23), 126) END AS StartedAt
          FROM @k AS k
          JOIN aud.StructureChange AS c ON c.ChangedAt = k.ChangedAt AND c.Id = k.Id
        OPTION (RECOMPILE, LOOP JOIN);
        """;

    /// <summary>The records that a comparison with these moments needs, in the order they were written.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="moments">The moments; at least one.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<Change>> ReadAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<DateTime> moments, CancellationToken ct)
    {
        var records = await db.Database
            .SqlQueryRaw<Row>(
                ReadSql,
                new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
                new SqlParameter("@operation", Operation),
                new SqlParameter("@head", Head(documentId)),
                new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = moments.Min() },
                new SqlParameter("@moments", JsonSerializer.Serialize(moments)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var head = Head(documentId).Length;
        return
        [
            .. records
                .Select(r => (Record: r, Key: r.CorrelationId[head..].Split(':')))
                .Select(r => new Change(
                    int.Parse(r.Key[0], CultureInfo.InvariantCulture), int.Parse(r.Key[1], CultureInfo.InvariantCulture),
                    r.Record.At, r.Record.Id, r.Record.Was, r.Record.IsNow, r.Record.StartedAt,
                    r.Key.Length > 2 ? long.Parse(r.Key[2], CultureInfo.InvariantCulture) : null))
                .OrderBy(c => c.At)
                .ThenBy(c => c.Id),
        ];
    }

    /// <summary>The columns whose numbers are not the ones a sheet of a month was calculated with, each with a change since; a column of each copy for itself.</summary>
    /// <param name="changes">Records in the order they were written.</param>
    /// <param name="since">Since when the numbers of the sheet hold what they read.</param>
    /// <param name="periodKey">The month of the sheet.</param>
    /// <remarks>
    /// If the moment is the start of a run, the first record since may be of that run itself: the sheet was calculated with the number the run wrote,
    /// not with the one before it. Not so for a later month of a year calculated in one go: that came after the sheet. The runs of a document
    /// follow each other, so no record of another one stands before it.
    /// </remarks>
    public static List<Change> Differ(List<Change> changes, DateTime since, int periodKey)
        =>
        [
            .. changes
                .Where(c => c.At > since)
                .GroupBy(c => (c.PeriodKey, c.ColumnDefId, c.SheetCopyId))
                .Select(g => (First: g.First(), Last: g.Last()))
                .Select(g => (g.First, g.Last, Own: g.First.PeriodKey <= periodKey && ApprovedNumbersMoment.IsStart(since, g.First.StartedAt)))
                .Where(g => !string.Equals(g.Own ? g.First.IsNow : g.First.Was, g.Last.IsNow, StringComparison.Ordinal))
                .Select(g => g.Own ? g.Last : g.First),
        ];
}
