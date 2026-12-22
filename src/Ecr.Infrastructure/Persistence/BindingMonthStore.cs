using System.Runtime.CompilerServices;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IBindingMonthStore"/>: one statement per question.</summary>
/// <remarks>
/// ⚠ The rule of the month (table in the same year, current run, no saved snapshot, original sheet not approved) is the rule of
/// <see cref="StaleBindingChanges"/>: a month that is queued or counted here is a month that is marked there.
/// </remarks>
public sealed class BindingMonthStore(EcrDbContext db) : IBindingMonthStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(int tableDefId, CancellationToken ct)
        => await db.Database
            .SqlQuery<CalculatedTableMonth>(FormattableStringFactory.Create($$"""
                SELECT d.Id AS DocumentId, pe.PeriodKey AS PeriodKey, pe.PeriodEnd AS PeriodEnd,
                       CAST(CASE WHEN EXISTS (SELECT 1
                                                FROM {{SheetOfTable}}
                                                JOIN wf.ApprovalState AS a ON a.SheetDefId = sd.Id
                                               WHERE td.Id = {0}
                                                 AND a.DocumentId = d.Id
                                                 AND a.PeriodKey = pe.PeriodKey
                                                 AND a.SheetCopyId IS NULL
                                                 AND a.Status = 2) THEN 1 ELSE 0 END AS bit) AS Approved
                  FROM (SELECT DISTINCT ti.DocumentId AS DocumentId, ti.PeriodKey / 100 AS Yr
                          FROM doc.TableInstance AS ti
                         WHERE ti.TableDefId = {0}) AS y
                  JOIN doc.Document AS d ON d.Id = y.DocumentId
                  JOIN doc.Period AS pe
                    ON pe.ProjectId = d.ProjectId
                   AND pe.PeriodKey BETWEEN y.Yr * 100 + 1 AND y.Yr * 100 + 99
                 WHERE EXISTS (SELECT 1
                                 FROM calc.CalculationRun AS r
                                WHERE r.ProjectId = d.ProjectId
                                  AND r.PeriodKey = pe.PeriodKey
                                  AND r.Status = N'Current'
                                  AND (r.DocumentId = d.Id OR r.DocumentId IS NULL))
                   AND {{StaleBindingChanges.NoSnapshot("pe.PeriodKey")}}
                """, tableDefId))
            .OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// Three ways a number can change, all by results that the current run already holds:
    /// (a) results of the bound output; (b) the month columns of calculated rows are shown by the code of the column for any methodology
    /// bound to the table, so the last binding of a methodology carries them all; (c) results without a table instance (runs before
    /// instances were recorded): the next run calculates an approved sheet that has no results of its own, so a switched on binding would
    /// bring a new number into it.
    /// Results without an instance count for every table: it is not known whose they are.
    /// </remarks>
    public async Task<IReadOnlyList<SignedSheetMonth>> ListSignedWithNumbersAsync(
        BindingNumbersQuestion change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        return await db.Database
            .SqlQuery<SignedSheetMonth>(FormattableStringFactory.Create($$"""
                SELECT a.DocumentId AS DocumentId, a.PeriodKey AS PeriodKey, a.SheetDefId AS SheetDefId, a.SheetCopyId AS SheetCopyId,
                       CAST(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END AS bit) AS Approved, sd.TemplateVersionId AS TemplateVersionId
                  FROM {{SheetOfTable}}
                  JOIN wf.ApprovalState AS a ON a.SheetDefId = sd.Id AND a.Status IN (1, 2)
                 WHERE td.Id = {0}
                   AND {{StaleBindingChanges.NoSnapshot("a.PeriodKey")}}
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
            .OrderByDescending(s => s.Approved).ThenBy(s => s.DocumentId).ThenBy(s => s.PeriodKey).ThenBy(s => s.SheetCopyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>The start of a run is stored in whole milliseconds, cut down: a run of the same millisecond may look older than the change.</remarks>
    public async Task<bool> RunOverlapsAsync(int tableDefId, DateTime since, bool alsoRunning, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT CASE WHEN EXISTS (
                         SELECT 1
                           FROM calc.CalculationRun AS r
                          WHERE r.Status IN (N'Running', N'Current')
                            AND (r.StartedAt >= {since.AddMilliseconds(-1)} OR ({alsoRunning} = CAST(1 AS bit) AND r.Status = N'Running'))
                            AND EXISTS (SELECT 1
                                          FROM doc.Document AS d
                                          JOIN doc.TableInstance AS ti ON ti.DocumentId = d.Id AND ti.TableDefId = {tableDefId}
                                         WHERE d.ProjectId = r.ProjectId AND (r.DocumentId IS NULL OR r.DocumentId = d.Id)))
                       THEN 1 ELSE 0 END AS Value
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;

    /// <inheritdoc />
    public async Task<IReadOnlyList<AddedBindingApprovedMonths>> ListApprovedOfAddedAsync(
        int methodologyId, int added, int max, CancellationToken ct)
        => await db.Database
            .SqlQuery<AddedBindingApprovedMonths>(FormattableStringFactory.Create($$"""
                SELECT m.TableCode AS TableCode, m.ColumnCode AS ColumnCode, m.OutputCode AS OutputCode,
                       COUNT(*) AS ApprovedMonths, SUM(m.HasNumber) AS WithNumbers,
                       CONCAT(MAX(CASE WHEN m.Ord = 1 THEN {{Example("")}} END), MAX(CASE WHEN m.Ord = 2 THEN {{Example(", ")}} END),
                              MAX(CASE WHEN m.Ord = 3 THEN {{Example(", ")}} END)) AS Examples
                  FROM (SELECT s.BindingId AS BindingId, s.TableCode AS TableCode, s.ColumnCode AS ColumnCode, s.OutputCode AS OutputCode,
                               s.DocumentId AS DocumentId, s.PeriodKey AS PeriodKey,
                               ROW_NUMBER() OVER (PARTITION BY s.BindingId ORDER BY s.DocumentId, s.PeriodKey) AS Ord,
                               CASE WHEN EXISTS (SELECT 1
                                                   FROM {{CurrentResultsOf("s")}}
                                                  WHERE {{OfTable("s.TableDefId")}}
                                                    AND v.MethodologyId = {1} AND cr.OutputCode = s.OutputCode)
                                    THEN 1 ELSE 0 END AS HasNumber
                          FROM (SELECT DISTINCT n.Id AS BindingId, n.TableDefId AS TableDefId, td.Code AS TableCode, cd.Code AS ColumnCode,
                                       n.OutputCode AS OutputCode, a.DocumentId AS DocumentId, a.PeriodKey AS PeriodKey
                                  FROM (SELECT TOP ({0}) b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode
                                          FROM cfg.CalculationBinding AS b
                                         WHERE b.MethodologyId = {1}
                                         ORDER BY b.Id DESC) AS n
                                  JOIN cfg.ColumnDef AS cd ON cd.Id = n.ColumnDefId
                                  JOIN {{SheetOfTable}} ON td.Id = n.TableDefId
                                  JOIN wf.ApprovalState AS a ON a.SheetDefId = sd.Id AND a.Status = 2
                                 WHERE {{StaleBindingChanges.NoSnapshot("a.PeriodKey")}}) AS s) AS m
                 GROUP BY m.BindingId, m.TableCode, m.ColumnCode, m.OutputCode
                """, added, methodologyId))
            .OrderBy(m => m.TableCode).ThenBy(m => m.ColumnCode).ThenBy(m => m.OutputCode)
            .Take(max)
            .ToListAsync(ct)
            .ConfigureAwait(false);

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

    private static string Example(string before) => $"CONCAT(N'{before}document ', m.DocumentId, N' month ', m.PeriodKey)";

    private static string OfTable(string tableDefId) => $"""
        (cr.TableInstanceId IS NULL
         OR EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                     WHERE ti.Id = cr.TableInstanceId AND ti.PeriodKey = cr.PeriodKey AND ti.TableDefId = {tableDefId}))
        """;
}
