using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IBindingMonthStore"/>: one statement per question.</summary>
/// <param name="db">Context.</param>
/// <param name="clock">Clock of the marks; <c>null</c> - the system one.</param>
public sealed class BindingMonthStore(EcrDbContext db, IClock? clock = null) : IBindingMonthStore
{
    /// <inheritdoc />
    /// <remarks>⛔ The hash join reads the instances once; joined table by table it was the whole index for each of them.</remarks>
    public async Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => tableDefIds.Count == 0
            ? []
            : await db.Database
                .SqlQuery<CalculatedTableMonth>(FormattableStringFactory.Create($$"""
                    SELECT d.Id AS DocumentId, pe.PeriodKey AS PeriodKey, pe.PeriodEnd AS PeriodEnd, d.ProjectId AS ProjectId,
                           CAST(MIN(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END) AS bit) AS Approved
                      FROM (SELECT DISTINCT ti.DocumentId AS DocumentId, ti.PeriodKey / 100 AS Yr, td.SheetDefId AS SheetDefId,
                                   tv.WorkflowMode AS WorkflowMode
                              FROM (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON({0}) AS j) AS t
                              JOIN cfg.TableDef AS td ON td.Id = t.Id
                              JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                              JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                             INNER HASH JOIN doc.TableInstance AS ti ON ti.TableDefId = td.Id) AS y
                      JOIN doc.Document AS d ON d.Id = y.DocumentId
                      JOIN doc.Period AS pe
                        ON pe.ProjectId = d.ProjectId
                       AND pe.PeriodKey BETWEEN y.Yr * 100 + 1 AND y.Yr * 100 + 99
                      LEFT JOIN wf.ApprovalState AS a
                        ON a.DocumentId = d.Id AND a.SheetDefId = y.SheetDefId AND a.PeriodKey = pe.PeriodKey
                       AND a.SheetCopyId IS NULL AND y.WorkflowMode = 0
                     WHERE EXISTS (SELECT 1
                                     FROM calc.CalculationRun AS r
                                    WHERE r.ProjectId = d.ProjectId
                                      AND r.PeriodKey = pe.PeriodKey
                                      AND r.Status = N'Current'
                                      AND (r.DocumentId = d.Id OR r.DocumentId IS NULL))
                       AND {{NoSnapshot("pe.PeriodKey")}}
                     GROUP BY d.Id, d.ProjectId, pe.PeriodKey, pe.PeriodEnd
                    """, JsonSerializer.Serialize(tableDefIds)))
                .OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey)
                .ToListAsync(ct)
                .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task MarkAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        ArgumentNullException.ThrowIfNull(months);
        var open = months.Where(m => !m.Approved).ToList();
        if (open.Count == 0)
        {
            return;
        }

        var sheets = await db.TableDefs.AsNoTracking().Where(t => tableDefIds.Contains(t.Id)).Select(t => t.SheetDefId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var project in open.GroupBy(m => m.ProjectId).OrderBy(g => g.Key))
        {
            await OutOfDateMarks
                .MarkAsync(
                    db, clock ?? new SystemClock(), project.Key,
                    [.. project.SelectMany(m => sheets.Select(s => new OutOfDateMarks.SheetMonth(m.DocumentId, m.PeriodKey, s)))],
                    CellChangeOrigins.CalculationSettings, ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Three ways a number can change, all by results that the current run already holds:
    /// (a) results of the bound output; (b) the month columns of calculated rows are shown by the code of the column for any methodology
    /// bound to the table, so the last binding of a methodology carries them all; (c) results without a table instance (runs before
    /// instances were recorded): the next run calculates an approved sheet that has no results of its own, so a switched on binding would
    /// bring a new number into it.
    /// Results without an instance count for every table: it is not known whose they are.
    /// </remarks>
    public async Task<IReadOnlyList<ApprovedSheetNumbers>> ListApprovedWithNumbersAsync(
        BindingNumbersQuestion change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        return await db.Database
            .SqlQuery<ApprovedSheetNumbers>(FormattableStringFactory.Create($$"""
                SELECT a.DocumentId AS DocumentId, a.PeriodKey AS PeriodKey, a.SheetDefId AS SheetDefId, a.SheetCopyId AS SheetCopyId
                  FROM {{SheetOfTable}}
                  JOIN wf.ApprovalState AS a ON a.SheetDefId = sd.Id AND a.Status = 2 AND a.ApprovedBindingSetId IS NULL
                 WHERE td.Id = {0}
                   AND {{NoSnapshot("a.PeriodKey")}}
                   AND EXISTS (SELECT 1
                                 FROM {{CurrentResults}}
                                WHERE {{OfTable("{0}")}}
                                  AND ((v.MethodologyId = {2}
                                        AND (cr.OutputCode = {3}
                                             OR (EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc
                                                          WHERE mc.TableDefId = {0} AND mc.IsMonthColumn = 1 AND mc.Code = cr.OutputCode)
                                                 AND NOT EXISTS (SELECT 1 FROM cfg.CalculationBinding AS o
                                                                  WHERE o.TableDefId = {0} AND o.MethodologyId = {2} AND o.IsActive = 1
                                                                    AND NOT (o.ColumnDefId = {1} AND o.OutputCode = {3})))))
                                       OR ({4} = CAST(1 AS bit)
                                           AND cr.TableInstanceId IS NULL
                                           AND NOT EXISTS (SELECT 1
                                                             FROM calc.CalculationResult AS own
                                                             JOIN doc.TableInstance AS oi
                                                               ON oi.Id = own.TableInstanceId AND oi.PeriodKey = own.PeriodKey
                                                              AND oi.TableDefId = {0}
                                                            WHERE own.CalculationRunId = r.Id
                                                              AND own.PeriodKey = a.PeriodKey
                                                              AND own.DocumentId = a.DocumentId))))
                """, change.TableDefId, change.ColumnDefId, change.MethodologyId, change.OutputCode, change.SwitchesOn))
            .OrderBy(s => s.DocumentId).ThenBy(s => s.PeriodKey).ThenBy(s => s.SheetCopyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>The start of a run is stored in whole milliseconds, cut down: a run of the same millisecond may look older than the
    /// change. A run of a whole year names no month: it counts when its project has one of the tables in any month.</remarks>
    public async Task<bool> RunOverlapsAsync(IReadOnlyCollection<int> tableDefIds, DateTime since, bool alsoRunning, CancellationToken ct)
    {
        var tables = JsonSerializer.Serialize(tableDefIds);
        return await db.Database
            .SqlQuery<int>($"""
                SELECT CASE WHEN EXISTS (
                         SELECT 1
                           FROM calc.CalculationRun AS r
                          WHERE r.Status IN (N'Running', N'Current')
                            AND (r.StartedAt >= {since.AddMilliseconds(-1)} OR ({alsoRunning} = CAST(1 AS bit) AND r.Status = N'Running'))
                            AND EXISTS (SELECT 1
                                          FROM doc.Document AS d
                                          JOIN doc.TableInstance AS ti
                                            ON ti.DocumentId = d.Id
                                           AND ti.PeriodKey BETWEEN COALESCE(r.PeriodKey / 100 * 100 + 1, 0) AND COALESCE(r.PeriodKey / 100 * 100 + 99, 999999)
                                           AND ti.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({tables}) AS j)
                                         WHERE d.ProjectId = r.ProjectId AND (r.DocumentId IS NULL OR r.DocumentId = d.Id)))
                       THEN 1 ELSE 0 END AS Value
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;
    }

    /// <summary>The month has no values saved when the year was archived: such a month shows the saved bindings.</summary>
    private static string NoSnapshot(string period)
        => $"NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS snap WHERE snap.PeriodKey = {period})";

    /// <summary>The table with its sheet, when the version has approval at all: without it an old state locks nothing.</summary>
    private const string SheetOfTable =
        "(cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId "
        + "JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.WorkflowMode = 0)";

    private static readonly string CurrentResults = CurrentResultsOf("a");

    /// <summary>Results of the current runs of the month of <paramref name="month"/> (<c>DocumentId</c>, <c>PeriodKey</c>).</summary>
    private static string CurrentResultsOf(string month) => $"""
        doc.Document AS d
        JOIN calc.CalculationRun AS r
          ON r.ProjectId = d.ProjectId AND r.PeriodKey = {month}.PeriodKey AND r.Status = N'Current'
         AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
        JOIN calc.CalculationResult AS cr
          ON cr.CalculationRunId = r.Id AND cr.PeriodKey = {month}.PeriodKey AND cr.DocumentId = {month}.DocumentId
        JOIN calc.MethodologyVersion AS v ON v.Id = cr.MethodologyVersionId AND d.Id = {month}.DocumentId
        """;

    private static string OfTable(string tableDefId) => $"""
        (cr.TableInstanceId IS NULL
         OR EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                     WHERE ti.Id = cr.TableInstanceId AND ti.PeriodKey = cr.PeriodKey AND ti.TableDefId = {tableDefId}))
        """;
}
