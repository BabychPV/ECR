using System.Globalization;
using System.Numerics;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-month-rows-two-numbers: why a table with its months in rows may not become one table of the year (<see cref="RowMonthFill"/>). After the
/// change every month shows the numbers of the first month, so every copy there is must already show them: an approved month must not change by
/// itself, and an open one must not get an older number that nobody marks. When in doubt the table stays, and the nightly check names the reason.
/// </summary>
internal static class RowMonthFillDoubts
{
    /// <summary>
    /// Setting: the most seconds one table is compared. All cells of all copies are read, about half a second for a document with 80,000 of them.
    /// The fill holds the documents meanwhile and the application does not answer yet; the nightly check has other rules. Beyond it the table stays,
    /// which is always safe: an installation with many documents raises it for one update.
    /// </summary>
    public const string CompareSecondsKey = "Jobs:RowMonths:CompareSeconds";

    /// <summary>The seconds without a setting.</summary>
    public const int DefaultCompareSeconds = 15;

    private const int Typed = 1;
    private const int Manual = 2;
    private const int Archived = 3;
    private const int Differs = 4;
    private const int NotCompared = 5;

    /// <summary>The seconds from the setting; without a valid one, <see cref="DefaultCompareSeconds"/>.</summary>
    /// <param name="configuration">Configuration of the service.</param>
    public static int ReadCompareSeconds(IConfiguration? configuration)
        => int.TryParse(configuration?[CompareSecondsKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 1
            ? seconds
            : DefaultCompareSeconds;

    /// <summary>The reason to name; <c>null</c> - nothing is lost and no month changes.</summary>
    /// <param name="db">Context; for the fill, in the transaction that holds the documents of the table.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="compareSeconds">The most seconds of the comparison (<see cref="CompareSecondsKey"/>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>Typed values come first: they are what a person has to save before anything else is done with the table.</remarks>
    public static async Task<RowMonthDoubt?> FindAsync(EcrDbContext db, int tableDefId, int compareSeconds, CancellationToken ct)
    {
        var definition = await OfDefinitionAsync(db, tableDefId, ct).ConfigureAwait(false);
        var copies = await OfCopiesAsync(db, tableDefId, definition is null, compareSeconds, ct).ConfigureAwait(false);
        if (copies.Exists(c => c.Kind == Typed))
        {
            var typed = string.Join(", ", copies.Where(c => c.Kind == Typed).Select(c => c.PeriodKey).Order());
            return new("MONTHS_IN_ROWS_TYPED", $"values were typed into {typed}, not into the first month of the year", typed);
        }

        if (definition is not null)
        {
            return definition;
        }

        if (copies.MinBy(c => c.Kind) is not { } copy)
        {
            return null;
        }

        var month = (copy.Kind == Differs ? OtherMonth(copy) : copy.PeriodKey).ToString(CultureInfo.InvariantCulture);
        return copy.Kind switch
        {
            Manual => ManualNumber,
            Archived => new("MONTHS_IN_ROWS_ARCHIVED", $"month {month} is in the archive with a copy of its own", month),
            Differs => new("MONTHS_IN_ROWS_DIFFERS", $"{month} shows other numbers than the first month of its year", month),
            _ => new("MONTHS_IN_ROWS_NOT_COMPARED", "its months are too many to compare within " + CompareSecondsKey),
        };
    }

    /// <summary>
    /// A person may type a number in place of such a formula, or has done it. In one table of the year only a calculated column allows that
    /// (<c>PatchCellsHandler.RefuseRoutedInput</c>): the number could neither be typed nor taken back any more.
    /// </summary>
    private static RowMonthDoubt ManualNumber => new(
        "MONTHS_IN_ROWS_MANUAL",
        "a formula of a cell in a column people type into allows a manual number, which a table of the whole year does not take");

    private static async Task<RowMonthDoubt?> OfDefinitionAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
    {
        // Kept once, the table is calculated in the first month: a formula that asks for the opened month would answer for that one.
        if (await db.FormulaDefs.AnyAsync(f => f.TableDefId == tableDefId && !f.IsDeleted && f.Expression.Contains("[Period"), ct).ConfigureAwait(false))
        {
            return new("MONTHS_IN_ROWS_PERIOD_FORMULA", "a formula depends on the opened month");
        }

        // The results of a methodology belong to one month and one sheet: they have no row of the year to be protected by.
        if (await db.CalculationBindings.AnyAsync(b => b.IsActive && b.TableDefId == tableDefId, ct).ConfigureAwait(false))
        {
            return new("MONTHS_IN_ROWS_METHODOLOGY", "a methodology gives results in it");
        }

        return await db.FormulaDefs.AnyAsync(
                f => f.TableDefId == tableDefId && f.Scope == FormulaScope.Cell && f.AllowManualOverride && !f.IsDeleted
                     && db.ColumnDefs.Any(c => c.Id == f.ColumnDefId && c.TableDefId == tableDefId
                                               && c.DataType != CellDataType.Formula && c.DataType != CellDataType.Calculated),
                ct)
            .ConfigureAwait(false)
            ? ManualNumber
            : null;
    }

    /// <summary>The first month whose copy is not like the one of the first month of the year.</summary>
    private static int OtherMonth(CopyDoubt found)
    {
        var first = 1 << (found.PeriodKey % 100);
        var others = (found.Same & first) != 0 ? found.Compared & ~found.Same : found.Same;
        return others == 0 ? found.PeriodKey : (found.PeriodKey / 100 * 100) + BitOperations.TrailingZeroCount(others);
    }

    /// <summary>
    /// What the copies say: a value typed outside the first month, a manual number, a month in the archive, or - only when none of these is there -
    /// a month whose copy differs in anything that is shown: a row, a value of any type, whether it is calculated or typed in place of a formula, a
    /// formula error. An open month counts like an approved one: when the first month is approved and an input changes, only the open copies are
    /// calculated again, and theirs are the newer numbers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One command. It begins with the documents of the template and goes to their copies by month and document, so the documents of others cost
    /// nothing. Each copy is read once: what is the same is grouped, and a group has to hold every month of the document (a bit each). A document
    /// that differs ends the reading. A copy of the sheet keeps its months apart and does not count. FORCESEEK: while a table is small the server
    /// reads all of it instead, and keeps that plan when the table has grown. The row of a manual number is asked for by TOP (1) after the number:
    /// as a join the server may begin with the rows, and then reads those of everybody in the month.
    /// A document from before it knew its template is found by its project (UQ_Document); by the empty template it would be those of everybody.
    /// </para>
    /// <para>
    /// A month without a copy is no difference while it and the first month are open: it was never opened. When one of them is submitted or approved
    /// it is: nothing says that the kept numbers of the first month are those of today. Old states of a version without approval count as well: a
    /// table too many stays as it is, never one too few.
    /// </para>
    /// </remarks>
    private static async Task<List<CopyDoubt>> OfCopiesAsync(EcrDbContext db, int tableDefId, bool compare, int compareSeconds, CancellationToken ct)
    {
        // The command ends by itself; the time of an ordinary one must not end it before.
        var ordinary = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(compareSeconds + 60);
        try
        {
            return await ReadCopiesAsync(db, tableDefId, compare, compareSeconds, ct).ConfigureAwait(false);
        }
        finally
        {
            db.Database.SetCommandTimeout(ordinary);
        }
    }

    private static async Task<List<CopyDoubt>> ReadCopiesAsync(EcrDbContext db, int tableDefId, bool compare, int compareSeconds, CancellationToken ct)
        => await db.Database
            .SqlQuery<CopyDoubt>(
                $"""
                 DECLARE @copies TABLE (DocumentId bigint, PeriodKey int, InstanceId bigint, FirstKey int, Bit int, PRIMARY KEY (DocumentId, PeriodKey));
                 INSERT INTO @copies
                 SELECT d.Id, p.PeriodKey, i.Id, first.PeriodKey, POWER(2, p.PeriodKey % 100)
                   FROM (SELECT v.TemplateId, t.SheetDefId
                           FROM cfg.TableDef AS t
                           JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                           JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                          WHERE t.Id = {tableDefId}) AS own
                  CROSS APPLY (SELECT x.Id, x.ProjectId FROM doc.Document AS x WITH (FORCESEEK) WHERE x.TemplateId = own.TemplateId
                               UNION ALL
                               SELECT x.Id, x.ProjectId
                                 FROM cfg.TemplateVersion AS main
                                 JOIN doc.Project AS project ON project.TemplateVersionId = main.Id
                                 JOIN doc.Document AS x WITH (FORCESEEK (UQ_Document (ProjectId))) ON x.ProjectId = project.Id AND x.TemplateId IS NULL
                                WHERE main.TemplateId = own.TemplateId) AS d
                   JOIN doc.Period AS p WITH (FORCESEEK) ON p.ProjectId = d.ProjectId
                  CROSS APPLY (SELECT MIN(f.PeriodKey) AS PeriodKey FROM doc.Period AS f WITH (FORCESEEK)
                                WHERE f.ProjectId = d.ProjectId AND f.PeriodKey / 100 = p.PeriodKey / 100) AS first
                   LEFT JOIN doc.TableInstance AS i WITH (FORCESEEK)
                     ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id AND i.TableDefId = {tableDefId} AND i.SheetCopyId IS NULL
                  WHERE i.Id IS NOT NULL OR p.PeriodKey = first.PeriodKey
                     OR EXISTS (SELECT 1 FROM wf.ApprovalState AS a WITH (FORCESEEK)
                                 WHERE a.DocumentId = d.Id AND a.SheetDefId = own.SheetDefId AND a.PeriodKey IN (p.PeriodKey, first.PeriodKey)
                                   AND a.SheetCopyId IS NULL AND a.Status IN ({(byte)DocumentStatus.Submitted}, {(byte)DocumentStatus.Approved}))
                 OPTION (FORCE ORDER, LOOP JOIN);

                 DECLARE @found TABLE (Kind int, PeriodKey int, Same int, Compared int);
                 INSERT INTO @found
                 SELECT DISTINCT {Typed}, c.PeriodKey, 0, 0
                   FROM @copies AS c
                  WHERE c.PeriodKey > c.FirstKey
                    AND EXISTS (SELECT 1 FROM doc.TableRow AS r
                                  JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.IsCalculated = 0 AND v.IsEmpty = 0
                                 WHERE r.PeriodKey = c.PeriodKey AND r.TableInstanceId = c.InstanceId AND r.IsDeleted = 0)
                 OPTION (FORCE ORDER, LOOP JOIN);
                 INSERT INTO @found
                 SELECT TOP (1) {Manual}, c.PeriodKey, 0, 0
                   FROM @copies AS c
                   JOIN doc.CellFormulaOverride AS o WITH (FORCESEEK) ON o.PeriodKey = c.PeriodKey AND o.TableInstanceId = c.InstanceId
                   JOIN cfg.ColumnDef AS typed ON typed.Id = o.ColumnDefId
                  WHERE typed.DataType NOT IN ({(byte)CellDataType.Formula}, {(byte)CellDataType.Calculated})
                 OPTION (FORCE ORDER, LOOP JOIN);

                 INSERT INTO @found
                 SELECT TOP (1) {Archived}, i.PeriodKey, 0, 0 FROM arc.TableInstance AS i WHERE i.TableDefId = {tableDefId} ORDER BY i.PeriodKey;

                 DECLARE @until datetime2 = DATEADD(SECOND, {compareSeconds}, SYSUTCDATETIME());
                 DECLARE @document bigint = (SELECT MIN(DocumentId) FROM @copies WHERE InstanceId IS NOT NULL);
                 WHILE {compare} = 1 AND @document IS NOT NULL AND SYSUTCDATETIME() < @until AND NOT EXISTS (SELECT 1 FROM @found)
                 BEGIN
                     WITH shown AS
                     (
                         SELECT c.FirstKey, c.Bit, r.RowKey, v.ColumnDefId, v.ValueString, v.ValueNumeric, v.ValueDate, v.ValueBool,
                                v.ValueRegistryEntryId, v.ValueUnitId, v.IsCalculated, CAST(NULL AS nvarchar(max)) AS Reason
                           FROM @copies AS c
                           JOIN doc.TableRow AS r WITH (FORCESEEK) ON r.PeriodKey = c.PeriodKey AND r.TableInstanceId = c.InstanceId AND r.IsDeleted = 0
                           LEFT JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.IsEmpty = 0
                          WHERE c.DocumentId = @document
                         UNION ALL
                         SELECT c.FirstKey, c.Bit, r.RowKey, o.ColumnDefId, NULL, NULL, NULL, NULL, NULL, NULL, NULL, N'manual:' + o.Reason
                           FROM @copies AS c
                           JOIN doc.CellFormulaOverride AS o WITH (FORCESEEK) ON o.PeriodKey = c.PeriodKey AND o.TableInstanceId = c.InstanceId
                          CROSS APPLY (SELECT TOP (1) x.RowKey FROM doc.TableRow AS x
                                        WHERE x.PeriodKey = o.PeriodKey AND x.Id = o.TableRowId AND x.IsDeleted = 0) AS r
                          WHERE c.DocumentId = @document
                         UNION ALL
                         SELECT c.FirstKey, c.Bit, e.RowKey, e.ColumnDefId, NULL, NULL, NULL, NULL, NULL, NULL, NULL, e.Kind + N':' + e.ErrorCode
                           FROM @copies AS c
                           JOIN calc.FormulaError AS e WITH (FORCESEEK) ON e.DocumentId = c.DocumentId AND e.PeriodKey = c.PeriodKey AND e.SheetCopyId IS NULL
                          WHERE c.DocumentId = @document AND e.TableDefId = {tableDefId}
                     )
                     INSERT INTO @found
                     SELECT TOP (1) {Differs}, g.FirstKey, g.Bits, every.Bits
                       FROM (SELECT s.FirstKey, SUM(s.Bit) AS Bits
                               FROM shown AS s
                              GROUP BY s.FirstKey, s.RowKey, s.ColumnDefId, s.ValueString, s.ValueNumeric, s.ValueDate, s.ValueBool,
                                       s.ValueRegistryEntryId, s.ValueUnitId, s.IsCalculated, s.Reason) AS g
                       JOIN (SELECT c.FirstKey, SUM(c.Bit) AS Bits FROM @copies AS c WHERE c.DocumentId = @document GROUP BY c.FirstKey) AS every
                         ON every.FirstKey = g.FirstKey
                      WHERE g.Bits <> every.Bits
                     OPTION (LOOP JOIN, HASH GROUP);
                     SET @document = (SELECT MIN(DocumentId) FROM @copies WHERE InstanceId IS NOT NULL AND DocumentId > @document);
                 END;
                 IF {compare} = 1 AND @document IS NOT NULL AND NOT EXISTS (SELECT 1 FROM @found)
                     INSERT INTO @found VALUES ({NotCompared}, 0, 0, 0);
                 SELECT Kind, PeriodKey, Same, Compared FROM @found;
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>One thing the copies say.</summary>
    /// <param name="Kind">Which.</param>
    /// <param name="PeriodKey">Month; for a difference, the first month of the year.</param>
    /// <param name="Same">Months that show the same, a bit each.</param>
    /// <param name="Compared">Months that were compared, a bit each.</param>
    private sealed record CopyDoubt(int Kind, int PeriodKey, int Same, int Compared);
}

/// <summary>Why a table may not become one table of the year.</summary>
/// <param name="Finding">Code of the finding of the nightly check, with its own text and advice.</param>
/// <param name="Reason">For the log.</param>
/// <param name="Periods">The months it is about.</param>
internal sealed record RowMonthDoubt(string Finding, string Reason, string? Periods = null);
