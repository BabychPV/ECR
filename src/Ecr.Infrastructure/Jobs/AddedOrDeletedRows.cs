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
    /// Moments with no more entries between them are read together, however far apart. A read of its own costs about three pages, some 200 entries: more
    /// entries of other documents than that are never read to save one.
    /// </summary>
    private const int GapEntries = 200;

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
    /// document has today, for a version that renamed it. The newest and the oldest entry of a table are looked at, for the table of an entry may be gone with
    /// a removed copy of the sheet; if it is gone for both, nobody knows what the table is called today, and its rows count for every table that is asked for.
    /// The months of a year may stand on different versions: where a month has left the table the journal names, its own newest and oldest entry are looked at.
    /// </para>
    /// <para>
    /// Price: one approved month keeps the moment old, so the rows of an import are asked for at every edit. The index of the journal tells table and moment,
    /// but not the row. So the moments of the tables that are asked for are first taken from the index alone, those close together (<see cref="GapEntries"/>)
    /// become one range, and each range is read from the journal once: there the entries lie in the order of time. Rows of an import have one moment, rows that
    /// a client adds one after another have many. If the rows are not known, the newest range comes first and the first entry is enough.
    /// </para>
    /// <para>
    /// A range holds the entries of all documents. The number of an entry counts them all, so its distance to the next one tells how many lie between
    /// (<see cref="GapEntries"/>): the import of another document in the middle ends the range. A limit of its length would not: the next range would begin
    /// where this one ended, and the import would lie in one of them.
    /// </para>
    /// <para>
    /// The journal has a part for each month it was written in. The months of the year are sought in each part together, not one by one: twelve times the
    /// parts is more than all else for a few new rows. Parts before the moment are left out, so of older entries only those of one part are passed.
    /// </para>
    /// <para>
    /// The server sets up each table variable anew for each command, some 170 pages of its own catalog, 270 with a key. So there are four, and only the
    /// ranges, which are sought and read in order, have a key.
    /// </para>
    /// <para>
    /// The entries are joined to the tables by a hash that is named, for the server knows little of a document just imported: it expected 50 entries where there
    /// were 10,000, and SQL Server 2019 read the list of tables anew for each of them, three pages a time - 30,000 with every edit after an import. The codes
    /// of today are joined so too: looked up anew for each table they would cost the square of the number of tables.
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

                -- A millisecond earlier, for the journal keeps milliseconds: rounding loses nothing, and the result compares exactly.
                DECLARE @from datetime2(3) = (
                    SELECT DATEADD(millisecond, -1, MIN(m.AsOf))
                      FROM (SELECT MAX(COALESCE(r.InputsAsOfUtc, r.StartedAt)) AS AsOf
                              FROM doc.Document AS d
                              JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                                ON r.ProjectId = d.ProjectId AND r.PeriodKey BETWEEN @year + 1 AND @year + 12 AND r.Status = N'Current'
                               AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
                             WHERE d.Id = @document
                             GROUP BY r.PeriodKey) AS m);

                DECLARE @written TABLE (RowKey nvarchar(100) NULL);
                INSERT @written (RowKey)
                SELECT DISTINCT w.RowKey
                  FROM OPENJSON({written}) WITH (P int, R bigint) AS a
                  LEFT JOIN doc.TableRow AS w ON w.PeriodKey = a.P AND w.Id = a.R;
                IF EXISTS (SELECT 1 FROM @written WHERE RowKey IS NULL)
                    SET @known = 0;

                -- A few entries of each table first, by themselves: the code its table has today is looked up for these, not for every entry.
                DECLARE @seen TABLE (TableDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL);
                INSERT @seen (TableDefId, ChangedAt, Id)
                SELECT f.TableDefId, f.ChangedAt, f.Id
                  FROM (SELECT m.TableDefId, m.PeriodKey, m.ChangedAt, m.Id,
                               ROW_NUMBER() OVER (PARTITION BY m.TableDefId ORDER BY m.ChangedAt DESC, m.Id DESC) AS Newest,
                               ROW_NUMBER() OVER (PARTITION BY m.TableDefId ORDER BY m.ChangedAt, m.Id) AS Oldest
                          FROM (SELECT rc.TableDefId, rc.PeriodKey, rc.ChangedAt, rc.Id,
                                       ROW_NUMBER() OVER (PARTITION BY rc.TableDefId, rc.PeriodKey ORDER BY rc.ChangedAt DESC, rc.Id DESC) AS Newest,
                                       ROW_NUMBER() OVER (PARTITION BY rc.TableDefId, rc.PeriodKey ORDER BY rc.ChangedAt, rc.Id) AS Oldest
                                  FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey)))
                                 WHERE rc.DocumentId = @document AND rc.PeriodKey BETWEEN @year + 1 AND @year + 12 AND rc.ChangedAt > @from
                                   AND rc.Origin <> {CellChangeOrigins.ReadByOtherMonth}) AS m
                         WHERE m.Newest = 1 OR m.Oldest = 1) AS f
                  LEFT HASH JOIN (SELECT i.PeriodKey, i.TableDefId
                                    FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS n(MonthNumber)
                                   INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                      ON i.PeriodKey = @year + n.MonthNumber AND i.DocumentId = @document
                                   WHERE i.SheetCopyId IS NULL) AS today
                    ON today.PeriodKey = f.PeriodKey AND today.TableDefId = f.TableDefId
                 WHERE f.Newest = 1 OR f.Oldest = 1 OR today.TableDefId IS NULL;

                -- A mark names no row (TableRowId = 0); an entry with one says that it was added, deleted or restored. The newest of those is NewestAt.
                DECLARE @tables TABLE (TableDefId int NOT NULL, Code nvarchar(128) NOT NULL, NewestAt datetime2(3) NULL);
                INSERT @tables (TableDefId, Code)
                SELECT DISTINCT f.TableDefId, a.Code
                  FROM (SELECT DISTINCT TableDefId FROM @seen) AS f
                  JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
                  LEFT HASH JOIN (SELECT s.TableDefId, UPPER(o.Code) AS Code
                               FROM @seen AS s
                              INNER LOOP JOIN aud.RowChange AS rc WITH (FORCESEEK (PK_RowChange (ChangedAt, Id))) ON rc.ChangedAt = s.ChangedAt AND rc.Id = s.Id
                              INNER LOOP JOIN doc.TableInstance AS i ON i.PeriodKey = rc.PeriodKey AND i.Id = rc.TableInstanceId
                              INNER LOOP JOIN cfg.TableDef AS o ON o.Id = i.TableDefId) AS n ON n.TableDefId = f.TableDefId
                  JOIN OPENJSON({JsonSerializer.Serialize(tables)}) WITH (Code nvarchar(128) '$') AS a
                    ON UPPER(t.Code) = a.Code OR n.Code = a.Code OR n.Code IS NULL;

                DECLARE @ranges TABLE (
                    TableDefId int NOT NULL, LastAt datetime2(3) NOT NULL, FirstAt datetime2(3) NOT NULL, PRIMARY KEY (TableDefId, LastAt DESC));
                INSERT @ranges (TableDefId, LastAt, FirstAt)
                SELECT m.TableDefId, MAX(m.ChangedAt), MIN(m.ChangedAt)
                  FROM (SELECT g.TableDefId, g.ChangedAt,
                               SUM(IIF(ABS(g.FirstId - g.IdBefore) <= {GapEntries}, 0, 1))
                                   OVER (PARTITION BY g.TableDefId ORDER BY g.ChangedAt ROWS UNBOUNDED PRECEDING) AS RangeNo
                          FROM (SELECT e.TableDefId, e.ChangedAt, e.FirstId,
                                       LAG(e.LastId) OVER (PARTITION BY e.TableDefId ORDER BY e.ChangedAt) AS IdBefore
                                  FROM (SELECT rc.TableDefId, rc.ChangedAt, MIN(rc.Id) AS FirstId, MAX(rc.Id) AS LastId
                                          FROM (SELECT DISTINCT TableDefId FROM @tables) AS t
                                         INNER HASH JOIN aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey)))
                                            ON rc.TableDefId = t.TableDefId
                                         WHERE rc.DocumentId = @document AND rc.PeriodKey BETWEEN @year + 1 AND @year + 12 AND rc.ChangedAt > @from
                                           AND rc.Origin <> {CellChangeOrigins.ReadByOtherMonth}
                                         GROUP BY rc.TableDefId, rc.ChangedAt) AS e
                               ) AS g) AS m
                 GROUP BY m.TableDefId, m.RangeNo;

                IF @known = 1
                    UPDATE t
                       SET NewestAt = hit.ChangedAt
                      FROM (SELECT rc.TableDefId, MAX(rc.ChangedAt) AS ChangedAt
                              FROM @ranges AS m
                             INNER LOOP JOIN aud.RowChange AS rc WITH (FORCESEEK (PK_RowChange (ChangedAt)))
                                ON rc.ChangedAt BETWEEN m.FirstAt AND m.LastAt
                               AND rc.DocumentId = @document AND rc.PeriodKey BETWEEN @year + 1 AND @year + 12 AND rc.TableDefId = m.TableDefId AND rc.TableRowId <> 0
                             INNER HASH JOIN @written AS w ON w.RowKey = rc.RowKey
                             GROUP BY rc.TableDefId) AS hit
                      JOIN @tables AS t ON t.TableDefId = hit.TableDefId;
                ELSE
                    UPDATE t
                       SET NewestAt = hit.ChangedAt
                      FROM @tables AS t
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

                SELECT r.PeriodKey % 100 AS MonthNumber, t.Code AS TableCode
                  FROM (SELECT r.PeriodKey, MAX(COALESCE(r.InputsAsOfUtc, r.StartedAt)) AS AsOf
                          FROM doc.Document AS d
                          JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                            ON r.ProjectId = d.ProjectId AND r.PeriodKey BETWEEN @year + 1 AND @year + 12 AND r.Status = N'Current'
                           AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
                         WHERE d.Id = @document
                         GROUP BY r.PeriodKey) AS r
                  LEFT JOIN @tables AS t ON t.NewestAt > r.AsOf
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var calculated = found.Select(f => f.MonthNumber).ToHashSet();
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
    /// <param name="TableCode">A table that got or lost a row after that; <c>null</c> - none did.</param>
    private sealed record ChangedIn(int MonthNumber, string? TableCode);
}
