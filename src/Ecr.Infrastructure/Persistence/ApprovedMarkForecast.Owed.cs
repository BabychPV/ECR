// src/Ecr.Infrastructure/Persistence/ApprovedMarkForecast.Owed.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

public sealed partial class ApprovedMarkForecast
{
    /// <summary>
    /// Document 0: a recalculation of the project or of one of its documents waits or runs. Then the months with input and a methodology on some sheet that no
    /// run has covered (<see cref="SubmissionMonthMarks"/>); the template version is found once for each template and month.
    /// </summary>
    private static readonly string OwedSql = $"""
        SELECT CAST(0 AS bigint) AS DocumentId, 0 AS PeriodKey
         WHERE EXISTS (SELECT 1 FROM doc.Document AS d
                         JOIN itg.JobProgress AS q WITH (INDEX(IX_JobProgress_Document_Active), FORCESEEK) ON q.DocumentId = d.Id
                        WHERE d.ProjectId = @project AND q.DocumentId IS NOT NULL AND q.[State] IN ('Queued', 'Running') AND q.JobCode IN (@code, @formulas))
            OR EXISTS (SELECT 1 FROM ({ProjectMonthsJobs.LiveKeysSql}) AS jobs)
            OR EXISTS (SELECT 1 FROM ({ProjectRecalcIntents.WaitingOfProjectsSql}) AS intents)
        UNION ALL
        SELECT d.Id, p.PeriodKey
          FROM doc.Period AS p
         CROSS JOIN (SELECT DISTINCT TemplateId FROM doc.Document WHERE ProjectId = @project) AS t
         CROSS APPLY (SELECT CASE WHEN t.TemplateId IS NULL THEN doc.fn_VersionOf(@project, p.PeriodKey)
                                  ELSE doc.fn_TemplateVersionOf(@project, t.TemplateId, p.PeriodKey) END AS Id) AS v
         CROSS APPLY (SELECT TOP (1) 1 AS One
                        FROM cfg.SheetDef AS s JOIN cfg.TableDef AS td ON td.SheetDefId = s.Id AND td.IsDeleted = 0
                        JOIN cfg.CalculationBinding AS b ON b.TableDefId = td.Id AND b.IsActive = 1
                       WHERE s.TemplateVersionId = v.Id) AS bound
          JOIN doc.Document AS d ON d.ProjectId = @project AND (d.TemplateId = t.TemplateId OR (d.TemplateId IS NULL AND t.TemplateId IS NULL))
         CROSS APPLY (SELECT TOP (1) 1 AS One FROM {StaleInputChanges.Journal("p.PeriodKey")} WHERE c.DocumentId = d.Id) AS typed
         WHERE p.ProjectId = @project
           AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                            WHERE r.ProjectId = @project AND r.PeriodKey = p.PeriodKey AND r.Status = N'Current' AND (r.DocumentId IS NULL OR r.DocumentId = d.Id))
        """;

    /// <summary>How many months one command asks for: those of a year.</summary>
    private const int MonthsOfCommand = 12;

    /// <summary>Whether a calculation is owed (<see cref="ApprovedMarks.CalculationOwed"/>), in a project that has approved months. Two commands for a year.</summary>
    /// <param name="move">What the move changes.</param>
    /// <param name="ct">Cancellation.</param>
    internal async Task<bool> CalculationOwedAsync(ApprovedMarkQuestion move, CancellationToken ct)
    {
        // A closed month cannot be calculated: to ask for it would be advice nobody can follow.
        var closed = move.Closed.Select(c => (c.DocumentId, c.PeriodKey.Value)).ToHashSet();
        var moved = move.Documents.ToHashSet();
        var owed = await db.Database.SqlQueryRaw<OwedMonth>(
            OwedSql, new SqlParameter("@project", move.ProjectId), new SqlParameter("@projects", string.Create(CultureInfo.InvariantCulture, $"[{move.ProjectId}]")),
            new SqlParameter("@code", JobListKinds.RecalculationJobCode), new SqlParameter("@formulas", JobListKinds.FormulaRecalculationJobCode))
            .ToListAsync(ct).ConfigureAwait(false);
        if (owed.Exists(m => m.DocumentId == 0 || IsOwed(m.DocumentId, m.PeriodKey)))
        {
            return true;
        }

        // Only the documents of the project are read, and all months of a year at once, as for the card of a document.
        foreach (var months in move.PeriodKeys.Where(p => moved.Any(d => !closed.Contains((d, p)))).Chunk(MonthsOfCommand))
        {
            var stale = await months
                .Select(p => StaleResultsByIdsQuery.ProjectDocuments(db, p, move.ProjectId).Select(r => new { r.DocumentId, PeriodKey = p }))
                .Aggregate(Queryable.Concat)
                .ToListAsync(ct).ConfigureAwait(false);
            if (stale.Exists(m => IsOwed(m.DocumentId, m.PeriodKey)))
            {
                return true;
            }
        }

        return false;

        bool IsOwed(long document, int month) => moved.Contains(document) && !closed.Contains((document, month));
    }

    private sealed record OwedMonth(long DocumentId, int PeriodKey);
}
