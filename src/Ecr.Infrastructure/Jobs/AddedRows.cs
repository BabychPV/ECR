// src/Ecr.Infrastructure/Jobs/AddedRows.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Whether a table of a document got a row after a month was calculated. A script that counts the rows of a table takes every column of a new one, but of a
/// row it had only those it names (<see cref="MethodologyReaders.OfTablesIn"/>).
/// </summary>
internal sealed class AddedRows
{
    /// <summary>No row is new.</summary>
    public static AddedRows None { get; } = new((_, _) => false);

    private static readonly AddedRows Any = new((_, _) => true);

    private readonly Func<string, int, bool> _in;

    private AddedRows(Func<string, int, bool> isIn) => _in = isIn;

    /// <param name="tableCode">Code of the table.</param>
    /// <param name="month">Number of the month of the calculation. A month never calculated has read no row yet.</param>
    public bool In(string tableCode, int month) => _in(tableCode, month);

    /// <summary>The rows added since each month of the year was calculated.</summary>
    /// <param name="db">Context.</param>
    /// <param name="readers">What the methodologies of the document read.</param>
    /// <param name="changed">Changed columns.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="rows">The rows the change was written in; <c>null</c> - not known, so any added row counts.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// One command, and only if a new row would change the answer for one of the changes: most scripts name all they take. Rows are compared by their key: a
    /// row has another id in each month. By the code of the table: a month may stand on another version of the template.
    /// </remarks>
    public static async Task<AddedRows> ReadAsync(
        EcrDbContext db, MethodologyReaders readers, IReadOnlyCollection<ChangedNames> changed, long documentId, int year,
        IReadOnlyCollection<(int PeriodKey, long RowId)>? rows, CancellationToken ct)
    {
        if (!changed.Any(c => c.HasMonthsOfTables
                              && Enumerable.Range(1, 12).Any(m => !readers.OfTablesIn(c, m, None).SetEquals(readers.OfTablesIn(c, m, Any)))))
        {
            return None;
        }

        var known = rows is not null;
        var asked = JsonSerializer.Serialize((rows ?? []).Select(r => new { P = r.PeriodKey, R = r.RowId }));
        var found = await db.Database
            .SqlQuery<AddedIn>(
                $"""
                SET NOCOUNT ON;
                DECLARE @runs TABLE (PeriodKey int NOT NULL PRIMARY KEY, AsOf datetime2(7) NOT NULL);
                INSERT @runs (PeriodKey, AsOf)
                SELECT r.PeriodKey, MAX(COALESCE(r.InputsAsOfUtc, r.StartedAt))
                  FROM doc.Document AS d
                  JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                    ON r.ProjectId = d.ProjectId AND r.PeriodKey BETWEEN {(year * 100) + 1} AND {(year * 100) + 12} AND r.Status = N'Current'
                   AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
                 WHERE d.Id = {documentId}
                 GROUP BY r.PeriodKey;
                DECLARE @from datetime2(7) = (SELECT MIN(AsOf) FROM @runs);
                WITH Added AS (
                    SELECT t.Code, MAX(rc.ChangedAt) AS ChangedAt
                      FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS k(m)
                      JOIN aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                        ON rc.DocumentId = {documentId} AND rc.PeriodKey = {year * 100} + k.m AND rc.ChangedAt > @from
                      JOIN cfg.TableDef AS t ON t.Id = rc.TableDefId
                     WHERE rc.Action = {(byte)RowChangeAction.Added}
                       AND ({known} = CAST(0 AS bit)
                            OR rc.RowKey IN (SELECT w.RowKey
                                               FROM OPENJSON({asked}) WITH (P int, R bigint) AS a
                                               JOIN doc.TableRow AS w ON w.PeriodKey = a.P AND w.Id = a.R))
                     GROUP BY t.Code)
                SELECT r.PeriodKey % 100 AS MonthNumber, CAST(NULL AS nvarchar(128)) AS TableCode
                  FROM @runs AS r
                UNION ALL
                SELECT r.PeriodKey % 100, a.Code
                  FROM @runs AS r
                  JOIN Added AS a ON a.ChangedAt > r.AsOf
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var calculated = found.Where(f => f.TableCode is null).Select(f => f.MonthNumber).ToHashSet();
        var added = found.Where(f => f.TableCode is not null).Select(f => (f.TableCode!.ToUpperInvariant(), f.MonthNumber)).ToHashSet();
        return new AddedRows((table, month) => !calculated.Contains(month) || added.Contains((table.ToUpperInvariant(), month)));
    }

    /// <param name="MonthNumber">A calculated month.</param>
    /// <param name="TableCode">A table that got a row after that; <c>null</c> - only says that the month is calculated.</param>
    private sealed record AddedIn(int MonthNumber, string? TableCode);
}
