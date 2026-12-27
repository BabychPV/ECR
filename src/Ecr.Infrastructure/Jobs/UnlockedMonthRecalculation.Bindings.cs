using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using SheetMonth = Ecr.Infrastructure.Jobs.OutOfDateMarks.SheetMonth;

namespace Ecr.Infrastructure.Jobs;

/// <summary>fx-binding-change-marks-months: the calculation settings that changed while the months could not be calculated.</summary>
public sealed partial class UnlockedMonthRecalculation
{
    /// <summary>
    /// Sheets of months with a table whose bindings, or the row filter of a methodology bound to it, changed after the last full calculation
    /// of the month. The change itself marks the months it reaches, but it queues only the open ones, and a year in the archive it does not
    /// reach at all. Also a table whose result columns the publication of a template version connected: that marks only the months that could be
    /// calculated then (G08).
    /// </summary>
    /// <remarks>
    /// The project is locked meanwhile: at most four commands, whatever the number of documents, months and changes. An approved sheet is
    /// left out: it holds its bindings and its numbers. Whether a month may be calculated at all (its window, the archive) is decided by the
    /// caller, <see cref="ICalculationTrigger.FilterRecalculableAsync"/>. A change of a methodology
    /// that was not published yet alters nothing by itself: its publication is found by <see cref="FindOlderThanMethodologiesAsync"/>.
    /// </remarks>
    internal static async Task<List<SheetMonth>> FindOlderThanBindingsAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var runs = await RunsAsync(db, scope, ct).ConfigureAwait(false);
        if (runs.Count == 0)
        {
            return [];
        }

        var oldest = runs.Min(r => r.StartedAt);
        var changes = await db.Database
            .SqlQuery<ChangedTable>($"""
                SELECT x.TableDefId, t.SheetDefId, MAX(x.ChangedAt) AS ChangedAt
                  FROM (SELECT b.TableDefId, sc.ChangedAt
                          FROM aud.StructureChange AS sc
                          JOIN cfg.CalculationBinding AS b ON b.Id = sc.EntityId
                         WHERE sc.EntityType = {CalculationBindingChange.BindingEntityType} AND sc.ChangedAt > {oldest}
                           AND JSON_VALUE(sc.NewJson, '$.publishedMethodology') = 'true'
                        UNION ALL
                        SELECT b.TableDefId, sc.ChangedAt
                          FROM aud.StructureChange AS sc
                          JOIN cfg.CalculationBinding AS b ON b.MethodologyId = sc.EntityId AND b.IsActive = 1
                         WHERE sc.EntityType = {CalculationBindingChange.RowFilterEntityType} AND sc.ChangedAt > {oldest}
                        UNION ALL
                        SELECT TRY_CAST(j.[value] AS int), pe.ChangedAt
                          FROM aud.PublicationEvent AS pe
                         CROSS APPLY OPENJSON(CASE WHEN ISJSON(pe.ResultDiffJson) = 1 THEN pe.ResultDiffJson END, '$.tableDefIds') AS j
                         WHERE pe.EntityType = N'TemplateVersion' AND pe.ChangedAt > {oldest}) AS x
                  JOIN cfg.TableDef AS t ON t.Id = x.TableDefId
                 GROUP BY x.TableDefId, t.SheetDefId
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (changes.Count == 0)
        {
            return [];
        }

        var tablesJson = JsonSerializer.Serialize(changes.Select(c => c.TableDefId));
        var tables = await db.Database
            .SqlQuery<DocumentTableYear>($"""
                SELECT DISTINCT ti.DocumentId, ti.PeriodKey / 100 AS PeriodYear, ti.TableDefId
                  FROM doc.Period AS p
                  JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                 CROSS APPLY (SELECT TOP (2147483647) i.DocumentId, i.PeriodKey, i.TableDefId
                                FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id) AS ti
                 INNER HASH JOIN (SELECT CAST(j.[value] AS int) AS Id FROM OPENJSON({tablesJson}) AS j) AS changed ON changed.Id = ti.TableDefId
                 WHERE p.ProjectId = {scope.ProjectId} AND ({scope.DocumentId} IS NULL OR d.Id = {scope.DocumentId})
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var sheetsJson = JsonSerializer.Serialize(changes.Select(c => c.SheetDefId).Distinct());
        var approved = (await db.Database
                .SqlQuery<ApprovedMonth>($"""
                    SELECT a.DocumentId, a.PeriodKey, a.SheetDefId
                      FROM wf.ApprovalState AS a
                      JOIN doc.Document AS d ON d.Id = a.DocumentId
                      JOIN cfg.SheetDef AS s ON s.Id = a.SheetDefId
                      JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.WorkflowMode = 0
                     WHERE d.ProjectId = {scope.ProjectId} AND a.Status = 2 AND a.SheetCopyId IS NULL
                       AND a.SheetDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({sheetsJson}) AS j)
                       AND NOT EXISTS (SELECT 1 FROM doc.DocumentSheet AS copy
                                         JOIN cfg.SheetDef AS named ON named.Id = copy.SheetDefId AND named.Code = s.Code
                                        WHERE copy.DocumentId = a.DocumentId AND copy.CopyOrdinal > 1)
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(a => (a.DocumentId, a.PeriodKey, a.SheetDefId)).ToHashSet();

        var changeOf = changes.ToDictionary(c => c.TableDefId, c => (c.SheetDefId, At: DateTime.SpecifyKind(c.ChangedAt, DateTimeKind.Utc)));
        var ofMonth = runs.ToLookup(r => (r.DocumentId, r.PeriodKey));
        var monthsOfYear = runs.Select(r => r.PeriodKey).Distinct().ToLookup(p => p / 100);
        var older = new HashSet<SheetMonth>();
        foreach (var table in tables)
        {
            var (sheet, at) = changeOf[table.TableDefId];
            foreach (var period in monthsOfYear[table.PeriodYear])
            {
                // As for the methodologies: a run without a document covers every document, without a full run the month is not trusted.
                var covering = ofMonth[(table.DocumentId, period)].Concat(ofMonth[(null, period)]).ToList();
                if (covering.Count > 0 && !approved.Contains((table.DocumentId, period, sheet)) && (covering.Max(r => r.CalculatedAt) is not { } calculatedAt || at > calculatedAt))
                {
                    older.Add(new SheetMonth(table.DocumentId, period, sheet));
                }
            }
        }

        return [.. older];
    }

    private sealed record ApprovedMonth(long DocumentId, int PeriodKey, int SheetDefId);

    private sealed record ChangedTable(int TableDefId, int SheetDefId, DateTime ChangedAt);

    private sealed record DocumentTableYear(long DocumentId, int PeriodYear, int TableDefId);
}
