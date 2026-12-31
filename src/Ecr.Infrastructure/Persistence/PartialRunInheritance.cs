using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// What a run that did not calculate the whole month takes over from the run before it: a partial run never vouches for the rest of the
/// month. A full run starts these values anew.
/// </summary>
/// <remarks>
/// A partial run takes the known moment of the previous one, or the assumed one if it is unknown: with <c>NULL</c> the first partial run
/// after the column would hide a change made since the previous run. If the previous run carried older results over
/// (<c>InputsAsOfUtc</c>), the older of the two moments wins: a mark must not be missed. One comparison is enough: without
/// <c>FullAsOfUtc</c> the assumed moment is already the older one, because <c>InputsAsOfUtc</c> is never later than the start.
/// <para>
/// ⛔ The first run of a month that leaves an approved sheet out has nothing to take over, and with <c>NULL</c> its own start would count for that sheet
/// too: a change of a registry made after the approval would no longer be told. It vouches for the month since the earliest approval. What changed
/// before was approved with the sheet, and no run could ever end a mark for it (the same rule as <c>StaleFormulaRegistries.EditOnly</c>).
/// ⛔ Only a sheet that has a number the run has left as it was and whose formula reads a registry changed since the approval. A row added after the approval
/// is calculated by every run (<c>LateRowRule</c>): marked for it, the month would stay so for ever.
/// Not told: a row of the approved sheet whose formula had no stored number at the approval.
/// Which sheets they are goes into the profile of the run: the moment is one for the month, and an approved sheet that is not behind has no mark (F406).
/// A common column of a year is looked for where it is kept, in the first month (the rule of <c>SharedMonthColumns</c>): the approved sheet shows that number.
/// ⛔ Whether the first month counts is decided at the version and the column, before the rows: an ordinary template doesn't read January for each later month.
/// ⛔ The seeks are named: without them the look read the rows of every document of the month, also with fresh statistics. The order is as written: with
/// 2,000 other documents of the month the server chose another one that read 1,856 pages instead of 323.
/// The sheets are kept as text: a table variable is made and its statements are planned again for every run, some 250 pages beside the 50 of the look.
/// </para>
/// <para>
/// One statement for all such columns: the next one is one more line of its <c>SET</c>. The reader of <c>FullAsOfUtc</c> is
/// <see cref="FullCalculation"/>.
/// </para>
/// </remarks>
internal static class PartialRunInheritance
{
    /// <summary>SQL condition of a column in a table that keeps the common columns once a year: this one is kept so (<c>SharedMonthColumns</c>).</summary>
    /// <param name="column">Alias of <c>cfg.ColumnDef</c>; <c>v</c> is the version of the template.</param>
    private static string IsCommon(string column)
        => $"({column}.IsMonthColumn = 0 AND (v.Layout = {(byte)TemplateLayout.YearWithMonthColumns} "
           + $"OR {column}.DataType NOT IN ({(byte)CellDataType.Formula}, {(byte)CellDataType.Calculated})))";

    /// <summary>Fills the columns of a run before it becomes the current one.</summary>
    /// <param name="db">Context of the job.</param>
    /// <param name="runId">The run.</param>
    /// <param name="previousRunId">
    /// Current run of the same document and month before it; <c>null</c> - none: then the one of its whole project counts, and without that too a partial
    /// run stays unknown, unless a sheet of the month is approved.
    /// </param>
    /// <param name="partial">The run did not calculate everything in the month.</param>
    /// <param name="inputsWatermark">Bound of the cell log, already worked out for a partial run.</param>
    /// <param name="sourceState">State of the sources, already worked out for a partial run; <c>null</c> - unknown, the column stays.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="everyVersion">The installation keeps the common columns of every table with months in columns once a year, not only those of a year template.</param>
    /// <returns>Of the first run of a month: the approved sheets it left behind a registry (<see cref="NumbersSince.First"/>); <c>null</c> - none.</returns>
    public static async Task<string?> ApplyAsync(
        EcrDbContext db, long runId, long? previousRunId, bool partial, long? inputsWatermark, string? sourceState,
        CancellationToken ct, bool everyVersion = false)
    {
        var first = await db.Database
            .SqlQuery<string>(
                FormattableStringFactory.Create(
                    $$"""
                    -- The run before by its key: asked for inside the join, it was looked for in all runs.
                    DECLARE @before bigint = {2};
                    IF @before IS NULL
                        SELECT @before = MAX(w.Id)
                          FROM calc.CalculationRun AS r
                          JOIN calc.CalculationRun AS w WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                            ON w.ProjectId = r.ProjectId AND w.PeriodKey = r.PeriodKey AND w.DocumentId IS NULL AND w.Status = N'Current'
                         WHERE r.Id = {3};
                    DECLARE @left nvarchar(max);
                    DECLARE @firstMonth int;
                    IF @before IS NULL AND {1} = CAST(1 AS bit)
                    BEGIN
                        SELECT @firstMonth = MIN(m.PeriodKey)
                          FROM calc.CalculationRun AS r
                          JOIN doc.Project AS j ON j.Id = r.ProjectId AND j.PeriodKind = {{(byte)PeriodKind.Monthly}}
                          JOIN doc.Period AS m ON m.ProjectId = r.ProjectId AND m.PeriodKey BETWEEN r.PeriodKey / 100 * 100 AND r.PeriodKey
                         WHERE r.Id = {3};
                        SELECT @left = (
                        SELECT st.Id, st.ApprovedAt
                          FROM calc.CalculationRun AS r
                          JOIN wf.ApprovalState AS st WITH (FORCESEEK) ON st.DocumentId = r.DocumentId AND st.PeriodKey = r.PeriodKey
                         WHERE r.Id = {3} AND st.Status = 2 AND st.ApprovedAt < r.StartedAt
                           AND EXISTS (SELECT 1
                                         FROM (VALUES (st.PeriodKey), (CASE WHEN @firstMonth < st.PeriodKey AND st.SheetCopyId IS NULL THEN @firstMonth END)) AS k (PeriodKey)
                                         JOIN doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                           ON ti.PeriodKey = k.PeriodKey AND ti.DocumentId = st.DocumentId
                                         JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId AND td.SheetDefId = st.SheetDefId
                                         JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                                         JOIN cfg.TemplateVersion AS v ON v.Id = sd.TemplateVersionId
                                          AND (k.PeriodKey = st.PeriodKey
                                               OR (v.Layout = {{(byte)TemplateLayout.YearWithMonthColumns}}
                                                   AND td.LayoutKind IN ({{(byte)TableLayoutKind.MonthsInColumns}}, {{(byte)TableLayoutKind.PerPeriodInstance}}))
                                               OR ({5} = CAST(1 AS bit) AND td.LayoutKind = {{(byte)TableLayoutKind.MonthsInColumns}}))
                                         JOIN cfg.FormulaDef AS f ON f.TableDefId = td.Id AND f.IsDeleted = 0
                                         JOIN cfg.RegistryUse AS u ON u.SourceKind = 0 AND u.SourceId = f.Id
                                         JOIN cfg.RegistryDef AS rd ON rd.Id = u.RegistryDefId AND rd.DataChangedAt > st.ApprovedAt
                                         LEFT JOIN cfg.ColumnDef AS c ON c.Id = f.ColumnDefId
                                         JOIN doc.TableRow AS tr WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                                           ON tr.PeriodKey = ti.PeriodKey AND tr.TableInstanceId = ti.Id AND tr.IsDeleted = 0
                                          AND (k.PeriodKey = st.PeriodKey OR c.Id IS NULL OR {{IsCommon("c")}})
                                          AND (tr.RowDefId IS NOT NULL OR st.ApprovedRowMark IS NULL OR tr.Id <= st.ApprovedRowMark)
                                         JOIN doc.CellValue AS cv WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                                           ON cv.PeriodKey = tr.PeriodKey AND cv.TableRowId = tr.Id AND cv.IsCalculated = 1
                                          AND (f.ColumnDefId IS NULL OR cv.ColumnDefId = f.ColumnDefId)
                                         LEFT JOIN cfg.ColumnDef AS cc ON f.ColumnDefId IS NULL AND cc.Id = cv.ColumnDefId
                                        WHERE (k.PeriodKey = st.PeriodKey OR c.Id IS NOT NULL OR {{IsCommon("cc")}})
                                          AND (ti.SheetCopyId = st.SheetCopyId OR (ti.SheetCopyId IS NULL AND st.SheetCopyId IS NULL)))
                         ORDER BY st.Id
                           FOR JSON PATH)
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END;
                    DECLARE @approved datetime2(3) = (SELECT MIN(l.ApprovedAt) FROM OPENJSON(@left) WITH (ApprovedAt datetime2(3)) AS l);
                    UPDATE r
                       SET InputsCellChangeWatermark = COALESCE({0}, r.InputsCellChangeWatermark),
                           SourceStateJson = COALESCE({4}, r.SourceStateJson),
                           FullAsOfUtc = CASE WHEN {1} = CAST(0 AS bit) THEN r.StartedAt
                                              WHEN @before IS NULL THEN @approved
                                              WHEN p.InputsAsOfUtc < p.FullAsOfUtc THEN p.InputsAsOfUtc
                                              ELSE {{FullCalculation.SinceOrAssumed("p")}} END
                      FROM calc.CalculationRun AS r
                      LEFT JOIN calc.CalculationRun AS p
                        ON p.Id = @before
                     WHERE r.Id = {3};
                    SELECT CONCAT(NCHAR(123), N'"{{NumbersSince.FirstAtKey}}":"', CONVERT(nvarchar(23), r.StartedAt, 126), N'","{{NumbersSince.FirstHeldKey}}":[',
                                  STUFF((SELECT CONCAT(N',', l.Id) FROM OPENJSON(@left) WITH (Id bigint) AS l ORDER BY l.Id FOR XML PATH(N'')), 1, 1, N''), N']', NCHAR(125)) AS [Value]
                      FROM calc.CalculationRun AS r
                     WHERE r.Id = {3} AND @approved IS NOT NULL
                    """,
                    inputsWatermark, partial, previousRunId, runId, sourceState, everyVersion))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return first.SingleOrDefault();
    }
}
