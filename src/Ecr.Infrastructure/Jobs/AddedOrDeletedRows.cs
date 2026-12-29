// src/Ecr.Infrastructure/Jobs/AddedOrDeletedRows.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Whether a table of a document got or lost a row after a month was calculated. A script that counts the rows of a table takes every column of such a row,
/// but of a row it had, and still has, only those it names (<see cref="MethodologyReaders.OfTablesIn"/>).
/// </summary>
internal sealed class AddedOrDeletedRows
{
    /// <summary>The rows are those the months were calculated with.</summary>
    public static AddedOrDeletedRows None { get; } = new((_, _) => false);

    private static readonly AddedOrDeletedRows Any = new((_, _) => true);

    /// <summary>
    /// Moments no further apart are read together. A read of its own costs about three pages, some 200 entries: more than all documents write in that time.
    /// </summary>
    private const int GapMilliseconds = 10_000;

    private readonly Func<string, int, bool> _in;

    private AddedOrDeletedRows(Func<string, int, bool> isIn) => _in = isIn;

    /// <param name="tableCode">Code of the table.</param>
    /// <param name="month">Number of the month of the calculation. A month never calculated has read no row yet.</param>
    public bool In(string tableCode, int month) => _in(tableCode, month);

    /// <summary>The rows added or deleted since each month of the year was calculated.</summary>
    /// <param name="db">Context.</param>
    /// <param name="readers">What the methodologies of the document read.</param>
    /// <param name="changed">Changed columns.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="rows">The rows the change was written in; <c>null</c> - not known, so any added or deleted row counts.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <para>
    /// One command, and only if such a row would change the answer for one of the changes: most scripts name all they take. Rows are compared by their key: a
    /// row has another id in each month. One that is not in the table any more (the events of a source are deleted for good) has no key to compare: then
    /// the rows are not known.
    /// </para>
    /// <para>
    /// Tables are compared by their code, a month may stand on another version of the template: by the one the journal names, and by the one its table of the
    /// document has today, for a version that renamed it.
    /// </para>
    /// <para>
    /// Price: one approved month keeps the moment old, so the rows of an import are asked for at every edit. The index of the journal tells table and moment,
    /// but not the row. So the moments of the tables that are asked for are first taken from the index alone, those close together (<see cref="GapMilliseconds"/>)
    /// become one range, and each range is read from the journal once: there the entries lie in the order of time. Rows of an import have one moment, rows that
    /// a client adds one after another have many. If the rows are not known, the newest range comes first and the first entry is enough.
    /// </para>
    /// </remarks>
    public static async Task<AddedOrDeletedRows> ReadAsync(
        EcrDbContext db, MethodologyReaders readers, IReadOnlyCollection<ChangedNames> changed, long documentId, int year,
        IReadOnlyCollection<(int PeriodKey, long RowId)>? rows, CancellationToken ct)
    {
        var tables = TablesThatCount(readers, changed);
        if (tables.Count == 0)
        {
            return None;
        }

        var written = JsonSerializer.Serialize((rows ?? []).Distinct().Select(r => new { P = r.PeriodKey, R = r.RowId }));
        var found = await db.Database
            .SqlQuery<ChangedIn>(
                $"""
                SET NOCOUNT ON;
                DECLARE @document bigint = {documentId}, @year int = {year * 100}, @known bit = {rows is not null};
                DECLARE @runs TABLE (PeriodKey int NOT NULL PRIMARY KEY, AsOf datetime2(7) NOT NULL);
                INSERT @runs (PeriodKey, AsOf)
                SELECT r.PeriodKey, MAX(COALESCE(r.InputsAsOfUtc, r.StartedAt))
                  FROM doc.Document AS d
                  JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                    ON r.ProjectId = d.ProjectId AND r.PeriodKey BETWEEN @year + 1 AND @year + 12 AND r.Status = N'Current'
                   AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
                 WHERE d.Id = @document
                 GROUP BY r.PeriodKey;
                DECLARE @from datetime2(7) = (SELECT MIN(AsOf) FROM @runs);

                DECLARE @written TABLE (P int NOT NULL, R bigint NOT NULL, RowKey nvarchar(100) NULL, PRIMARY KEY (P, R));
                INSERT @written (P, R, RowKey)
                SELECT a.P, a.R, w.RowKey
                  FROM OPENJSON({written}) WITH (P int, R bigint) AS a
                  LEFT JOIN doc.TableRow AS w ON w.PeriodKey = a.P AND w.Id = a.R;
                IF EXISTS (SELECT 1 FROM @written WHERE RowKey IS NULL)
                    SET @known = 0;

                -- One entry of each table first, by itself: the code its table has today is looked up for these few, not for every entry.
                DECLARE @seen TABLE (TableDefId int NOT NULL PRIMARY KEY, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL);
                INSERT @seen (TableDefId, ChangedAt, Id)
                SELECT f.TableDefId, f.ChangedAt, f.Id
                  FROM (SELECT rc.TableDefId, rc.ChangedAt, rc.Id, ROW_NUMBER() OVER (PARTITION BY rc.TableDefId ORDER BY (SELECT NULL)) AS n
                          FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS k(m)
                          JOIN aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                            ON rc.DocumentId = @document AND rc.PeriodKey = @year + k.m AND rc.ChangedAt > @from
                         WHERE rc.Origin <> {CellChangeOrigins.ReadByOtherMonth}) AS f
                 WHERE f.n = 1;

                DECLARE @tables TABLE (TableDefId int NOT NULL, Code nvarchar(128) NOT NULL, PRIMARY KEY (TableDefId, Code));
                INSERT @tables (TableDefId, Code)
                SELECT DISTINCT f.TableDefId, a.Code
                  FROM @seen AS f
                  JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
                 OUTER APPLY (SELECT TOP (1) o.Code
                                FROM aud.RowChange AS rc
                                JOIN doc.TableInstance AS i ON i.PeriodKey = rc.PeriodKey AND i.Id = rc.TableInstanceId
                                JOIN cfg.TableDef AS o ON o.Id = i.TableDefId
                               WHERE rc.ChangedAt = f.ChangedAt AND rc.Id = f.Id) AS today
                  JOIN OPENJSON({JsonSerializer.Serialize(tables)}) WITH (Code nvarchar(128) '$') AS a ON UPPER(t.Code) = a.Code OR UPPER(today.Code) = a.Code;

                DECLARE @ranges TABLE (
                    TableDefId int NOT NULL, LastAt datetime2(3) NOT NULL, FirstAt datetime2(3) NOT NULL, PRIMARY KEY (TableDefId, LastAt DESC));
                INSERT @ranges (TableDefId, LastAt, FirstAt)
                SELECT m.TableDefId, MAX(m.ChangedAt), MIN(m.ChangedAt)
                  FROM (SELECT g.TableDefId, g.ChangedAt,
                               SUM(IIF(DATEDIFF_BIG(millisecond, g.Before, g.ChangedAt) <= {GapMilliseconds}, 0, 1))
                                   OVER (PARTITION BY g.TableDefId ORDER BY g.ChangedAt ROWS UNBOUNDED PRECEDING) AS RangeNo
                          FROM (SELECT e.TableDefId, e.ChangedAt, LAG(e.ChangedAt) OVER (PARTITION BY e.TableDefId ORDER BY e.ChangedAt) AS Before
                                  FROM (SELECT DISTINCT rc.TableDefId, rc.ChangedAt
                                          FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS k(m)
                                          JOIN aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                                            ON rc.DocumentId = @document AND rc.PeriodKey = @year + k.m AND rc.ChangedAt > @from
                                         WHERE rc.TableDefId IN (SELECT TableDefId FROM @tables) AND rc.Origin <> {CellChangeOrigins.ReadByOtherMonth}) AS e
                               ) AS g) AS m
                 GROUP BY m.TableDefId, m.RangeNo;

                -- A mark names no row (TableRowId = 0); an entry with one says that it was added, deleted or restored.
                DECLARE @newest TABLE (TableDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL);
                IF @known = 1
                    INSERT @newest (TableDefId, ChangedAt)
                    SELECT rc.TableDefId, MAX(rc.ChangedAt)
                      FROM @ranges AS m
                     INNER LOOP JOIN aud.RowChange AS rc WITH (FORCESEEK (PK_RowChange (ChangedAt)))
                        ON rc.ChangedAt BETWEEN m.FirstAt AND m.LastAt
                       AND rc.DocumentId = @document AND rc.PeriodKey BETWEEN @year + 1 AND @year + 12 AND rc.TableDefId = m.TableDefId AND rc.TableRowId <> 0
                     INNER HASH JOIN (SELECT DISTINCT RowKey FROM @written) AS w ON w.RowKey = rc.RowKey
                     GROUP BY rc.TableDefId;
                ELSE
                    INSERT @newest (TableDefId, ChangedAt)
                    SELECT t.TableDefId, hit.ChangedAt
                      FROM (SELECT DISTINCT TableDefId FROM @tables) AS t
                     CROSS APPLY (SELECT TOP (1) entry.ChangedAt
                                    FROM @ranges AS m
                                   CROSS APPLY (SELECT TOP (1) rc.ChangedAt
                                                  FROM aud.RowChange AS rc WITH (FORCESEEK (PK_RowChange (ChangedAt)))
                                                 WHERE rc.ChangedAt BETWEEN m.FirstAt AND m.LastAt
                                                   AND rc.DocumentId = @document AND rc.PeriodKey BETWEEN @year + 1 AND @year + 12
                                                   AND rc.TableDefId = m.TableDefId AND rc.TableRowId <> 0
                                                 ORDER BY rc.ChangedAt DESC) AS entry
                                   WHERE m.TableDefId = t.TableDefId
                                   ORDER BY m.LastAt DESC) AS hit;

                SELECT r.PeriodKey % 100 AS MonthNumber, CAST(NULL AS nvarchar(128)) AS TableCode
                  FROM @runs AS r
                UNION ALL
                SELECT r.PeriodKey % 100, t.Code
                  FROM @runs AS r
                  JOIN @newest AS n ON n.ChangedAt > r.AsOf
                  JOIN @tables AS t ON t.TableDefId = n.TableDefId
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var calculated = found.Where(f => f.TableCode is null).Select(f => f.MonthNumber).ToHashSet();
        var since = found.Where(f => f.TableCode is not null).Select(f => (f.TableCode!, f.MonthNumber)).ToHashSet();
        return new AddedOrDeletedRows((table, month) => !calculated.Contains(month) || since.Contains((table.ToUpperInvariant(), month)));
    }

    /// <summary>The tables, in upper case, of which an added or deleted row changes what a script takes of one of the changes.</summary>
    private static List<string> TablesThatCount(MethodologyReaders readers, IReadOnlyCollection<ChangedNames> changed)
    {
        var tables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var one in changed.Where(c => c.HasMonthsOfTables))
        {
            foreach (var month in Enumerable.Range(1, 12))
            {
                if (readers.OfTablesIn(one, month, None).SetEquals(readers.OfTablesIn(one, month, Any)))
                {
                    continue;
                }

                // Every table the scripts read is asked for here; one without a changed column has no say.
                readers.OfTablesIn(one, month, new AddedOrDeletedRows((table, _) =>
                {
                    if (one.HasMonthsOf(table))
                    {
                        tables.Add(table.ToUpperInvariant());
                    }

                    return false;
                }));
            }
        }

        return [.. tables];
    }

    /// <param name="MonthNumber">A calculated month.</param>
    /// <param name="TableCode">A table that got or lost a row after that; <c>null</c> - only says that the month is calculated.</param>
    private sealed record ChangedIn(int MonthNumber, string? TableCode);
}
