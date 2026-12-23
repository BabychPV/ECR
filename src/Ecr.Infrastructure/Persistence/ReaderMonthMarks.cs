using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-missed-month-looks-current: the mark "this month read a number that is newer now" on the runs of the reader months, and its text for
/// the readers of staleness.
/// </summary>
/// <remarks>
/// <para>
/// Without it a month is out of date only by its own inputs. Its job can be lost, cancelled or fail, and an approved month gets none at all:
/// the month kept the old number and looked current.
/// </para>
/// <para>
/// The mark names the sheets that read the number. A run takes over the mark of the run before it only for the sheets it left out
/// (<see cref="PartialRunInheritance"/>): the others were calculated with the new number.
/// </para>
/// </remarks>
internal static class ReaderMonthMarks
{
    /// <summary>Marks the current runs of the reader months of a document. One statement for all of them; call it in the switch of the owner.</summary>
    /// <param name="db">Context of the job.</param>
    /// <param name="documentId">The document.</param>
    /// <param name="readers">Reader months with the sheets that read.</param>
    /// <param name="at">Now (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task MarkAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<(int PeriodKey, int SheetDefId)> readers, DateTime at, CancellationToken ct)
    {
        if (readers.Count == 0)
        {
            return;
        }

        var marks = JsonSerializer.Serialize(readers.Distinct().Select(r => new { p = r.PeriodKey, s = r.SheetDefId }));
        var marked = await db.Database
            .ExecuteSqlAsync(
                $"""
                UPDATE r
                   SET ReadNumbersChangedAtUtc = COALESCE(r.ReadNumbersChangedAtUtc, {at}),
                       ReadNumbersChangedSheets =
                           (SELECT CONCAT(N'[', STRING_AGG(CAST(u.SheetDefId AS nvarchar(max)), N','), N']')
                              FROM (SELECT CAST(j.value AS int) AS SheetDefId FROM OPENJSON(COALESCE(r.ReadNumbersChangedSheets, N'[]')) AS j
                                    UNION
                                    SELECT m.s FROM OPENJSON({marks}) WITH (p int, s int) AS m WHERE m.p = r.PeriodKey) AS u)
                  FROM doc.Document AS d
                  JOIN calc.CalculationRun AS r
                    ON r.ProjectId = d.ProjectId AND r.DocumentId = d.Id AND r.Status = N'Current'
                   AND r.PeriodKey IN (SELECT m.p FROM OPENJSON({marks}) WITH (p int) AS m)
                 WHERE d.Id = {documentId}
                """,
                ct)
            .ConfigureAwait(false);
        if (marked > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, readers.Select(r => (r.PeriodKey, documentId)).Distinct());
        }
    }

    /// <summary>
    /// Lines "document, moment" of the marked months - a branch of the staleness query of a whole month; more conditions may follow. A run
    /// of the whole project after it counts instead of the document's own.
    /// </summary>
    /// <param name="period">Period as it is written in the statement (a parameter).</param>
    public static string Branch(string period) => $"""
        SELECT mk.DocumentId AS DocumentId, mk.ReadNumbersChangedAtUtc AS At
          FROM calc.CalculationRun AS mk
         WHERE mk.PeriodKey = {period} AND mk.ReadNumbersChangedAtUtc IS NOT NULL AND mk.Status = N'Current' AND mk.DocumentId IS NOT NULL
           AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS nw
                            WHERE nw.ProjectId = mk.ProjectId AND nw.PeriodKey = mk.PeriodKey AND nw.DocumentId IS NULL
                              AND nw.Status = N'Current' AND nw.Id > mk.Id)
        """;

    /// <summary>The moment of the mark of a run, only if one of the asked tables is on a sheet that reads.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>.</param>
    /// <param name="filterTables">Parameter: whether tables are asked for at all.</param>
    /// <param name="tables">Parameter: JSON array of the tables.</param>
    public static string Moment(string run, string filterTables, string tables) => $"""
        CASE WHEN {run}.ReadNumbersChangedAtUtc IS NOT NULL
                  AND ({filterTables} = CAST(0 AS bit)
                       OR EXISTS (SELECT 1
                                    FROM OPENJSON({tables}) AS mt
                                    JOIN cfg.TableDef AS md ON md.Id = CAST(mt.value AS int)
                                    JOIN OPENJSON({run}.ReadNumbersChangedSheets) AS ms ON CAST(ms.value AS int) = md.SheetDefId))
             THEN {run}.ReadNumbersChangedAtUtc END
        """;
}
