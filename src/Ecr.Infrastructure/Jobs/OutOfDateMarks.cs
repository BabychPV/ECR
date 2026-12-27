// src/Ecr.Infrastructure/Jobs/OutOfDateMarks.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Functions;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The one writer of "the results of this sheet in this month are out of date": an entry of <c>aud.RowChange</c> without a row, one per SHEET,
/// document and month, at the first table of the sheet. The readers of the entries see it as an input change newer than the last run, so a
/// run that starts later takes the mark away, and a run of one sheet does not lift the mark of another (<see cref="Origins"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ ONE list of origins: <see cref="Origins"/> is what <see cref="MarkAsync"/> accepts and what <c>RecalculationJob.OtherSheetIsMarkedAsync</c>
/// reads. An origin written by <see cref="MarkAsync"/> that is not in the list throws, so a new origin cannot be written and then be unseen by
/// the job: the list is the only place to add it (test <c>OutOfDateMarksTests</c>).
/// </para>
/// <para>
/// A changed setting and a published version (<see cref="CellChangeOrigins.CalculationSettings"/>, <see cref="CellChangeOrigins.MethodologyPublished"/>) also mark a month
/// whose first calculation is going on: it may have read what was there before, and no other entry says so. If that run fails, the month has a mark and no numbers;
/// it reads as never calculated, and the next calculation takes the mark away.
/// </para>
/// <para>
/// Not marked: a month without a current run and an approved sheet (no calculation would touch it), except for
/// <see cref="CellChangeOrigins.ReadByOtherMonth"/> of an edit: there the number stays and the mark says that its input is another one now. The formulas of
/// a lost job (<see cref="CellChangeOrigins.FormulasNotWorkedOut"/>) are marked in every month: an edit works them out without any run. So does an edit
/// with a formula that reads the header or the name of its sheet: after <see cref="CellChangeOrigins.HeaderChanged"/> and
/// <see cref="CellChangeOrigins.SheetNameChanged"/> a sheet with such a stored value is marked without a run too. A version
/// without approval has no approved sheets: an old approved state of its document protects nothing, the calculation goes over it.
/// </para>
/// </remarks>
public static class OutOfDateMarks
{
    /// <summary>Entries per statement. ⛔ Above about 5,000 locks of one statement the server locks the whole journal.</summary>
    public const int PortionSize = 1000;

    /// <summary>A sheet of a document in one month.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="SheetDefId">Sheet.</param>
    public readonly record struct SheetMonth(long DocumentId, int PeriodKey, int SheetDefId);

    /// <summary>
    /// The origins of the entries of this kind (a row-less entry, <c>Action = 3</c>). <c>VersionMigration</c> is written by the migration of a
    /// version itself, <c>RegistryChanged</c> by the job of <c>RegistryMonthMarks</c>; the others by <see cref="MarkAsync"/>.
    /// </summary>
    public static IReadOnlyList<string> Origins { get; } =
    [
        CellChangeOrigins.SheetReturned,
        CellChangeOrigins.MethodologyPublished,
        CellChangeOrigins.VersionMigration,
        CellChangeOrigins.RegistryChanged,
        CellChangeOrigins.CalculationSettings,
        CellChangeOrigins.ReadByOtherMonth,
        CellChangeOrigins.FormulasNotWorkedOut,
        CellChangeOrigins.HeaderChanged,
        CellChangeOrigins.SheetNameChanged,
    ];

    /// <summary>The place in <see cref="MarkAsync"/> of the condition that marks a month without a run by what is stored in it.</summary>
    private const string StoredHere = "/*without a run: stored*/";

    /// <summary>The place in <see cref="MarkAsync"/> of <see cref="GoingRead"/>, right after the documents are entered.</summary>
    private const string GoingReadHere = "/*runs that go on: read*/";

    /// <summary>The place in <see cref="MarkAsync"/> of <see cref="Going"/>.</summary>
    private const string GoingHere = "/*without a run: going on*/";

    /// <summary>The place in <see cref="MarkAsync"/> of <see cref="Current"/>.</summary>
    private const string CurrentHere = "/*without a run: current*/";

    /// <summary>
    /// The month has a present run: that of the document, and only without it that of the whole project. In this order and each by its key: joined by OR
    /// the server chose, asked for both or read the runs of all documents of the month.
    /// </summary>
    private const string Current = """
        OR CASE WHEN EXISTS (SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                              WHERE r.ProjectId = @project AND r.PeriodKey = m.p AND r.Status = N'Current' AND r.DocumentId = m.d) THEN 1
                WHEN EXISTS (SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                              WHERE r.ProjectId = @project AND r.PeriodKey = m.p AND r.Status = N'Current' AND r.DocumentId IS NULL) THEN 1
                ELSE 0 END = 1
        """;

    /// <summary>
    /// The runs of the project and of the documents asked for that go on; the runs of its other documents are not kept. ⛔ Read before the
    /// current ones and not in one condition with them: a run that ends in between is found by one of the two. A run that begins later waits
    /// for the documents entered here (<see cref="JournalOrder"/>) and reads the change.
    /// </summary>
    private const string GoingRead = """
        DECLARE @going TABLE (DocumentId bigint NULL, PeriodKey int NOT NULL);
        INSERT @going (DocumentId, PeriodKey)
        SELECT NULL, r.PeriodKey
          FROM calc.CalculationRun AS r WITH (FORCESEEK (IX_CalculationRun_Running (StartedAt)))
         WHERE r.Status = N'Running' AND r.StartedAt >= '20000101' AND r.ProjectId = @project AND r.PeriodKey IS NOT NULL AND r.DocumentId IS NULL
         UNION ALL
        SELECT r.DocumentId, r.PeriodKey
          FROM calc.CalculationRun AS r WITH (FORCESEEK (IX_CalculationRun_Running (StartedAt)))
         INNER HASH JOIN (SELECT DISTINCT o.d FROM OPENJSON(@sheets) WITH (d bigint) AS o) AS asked ON asked.d = r.DocumentId
         WHERE r.Status = N'Running' AND r.StartedAt >= '20000101' AND r.ProjectId = @project AND r.PeriodKey IS NOT NULL;
        """;

    /// <summary>A run of the document or of its project goes on in the month.</summary>
    private const string Going =
        "OR EXISTS (SELECT 1 FROM @going AS g WHERE g.PeriodKey = m.p AND (g.DocumentId = m.d OR g.DocumentId IS NULL))";

    /// <summary>The place in <see cref="Stored"/> of the condition for the formula <c>hf</c>.</summary>
    private const string ReadsHere = "/*without a run: reads*/";

    /// <summary>The formula <c>hf</c> reads the header (<c>DependencyExtractor.KindHeader</c>).</summary>
    private static readonly string ReadsHeader =
        $"EXISTS (SELECT 1 FROM cfg.FormulaDependency AS hd WHERE hd.FormulaDefId = hf.Id AND hd.DependsOnKind = {DependencyExtractor.KindHeader})";

    /// <summary>The formula <c>hf</c> may show the name of its sheet: by its text, the rule of <c>SheetDisplayNames.MayUse</c>.</summary>
    private const string ReadsSheetName = $"hf.Expression LIKE N'%{FunctionRegistry.SheetNameFunction}%'";

    /// <summary>
    /// The sheet <c>m</c> has a stored value of a live formula with <see cref="ReadsHere"/>, in the month of the table <c>ti</c>. Only the tables with such a
    /// formula are read, up to the first value. A formula that has stored no value (empty, or an error) is not found: there is no old number to submit.
    /// </summary>
    private const string Stored = """
        OR EXISTS (SELECT 1
                     FROM cfg.TableDef AS ht
                     JOIN cfg.FormulaDef AS hf ON hf.TableDefId = ht.Id AND hf.IsDeleted = 0 AND /*without a run: reads*/
                     JOIN doc.TableInstance AS hi ON hi.PeriodKey = ti.PeriodKey AND hi.DocumentId = m.d AND hi.TableDefId = ht.Id
                     JOIN doc.TableRow AS hr ON hr.PeriodKey = hi.PeriodKey AND hr.TableInstanceId = hi.Id AND hr.IsDeleted = 0
                     JOIN doc.CellValue AS hc ON hc.PeriodKey = hr.PeriodKey AND hc.TableRowId = hr.Id AND hc.IsCalculated = 1
                                             AND (hf.ColumnDefId IS NULL OR hc.ColumnDefId = hf.ColumnDefId)
                    WHERE ht.SheetDefId = m.s)
        """;

    /// <summary>The place of <see cref="IsOfOtherMonth"/> for the entry <c>rc</c> in the text given to <see cref="Written"/>.</summary>
    internal const string OfOtherMonthHere = "/*mark of another month: rc*/";

    /// <summary>
    /// SQL condition: the entry of <c>aud.RowChange</c> is the mark "a number this month reads changed in another month". It is no change of a
    /// row: it says something about its own month only, until a run of that month that starts later. Every question "was a row added or deleted"
    /// leaves it out with this text.
    /// </summary>
    /// <remarks>
    /// The origin alone: it is only ever written by <see cref="MarkAsync"/>, without a row, and <c>IX_RowChange_Document</c> has it. <c>Action</c>
    /// is not in that index and would cost a lookup for every entry.
    /// <para>
    /// ⛔ The other <see cref="Origins"/> stay changes for the whole document. No recalculation writes them, so none repeats by itself; what they
    /// tell about (a returned sheet, a setting, a publication, a registry, a migration) wakes the whole document by a record of its own anyway;
    /// an entry of a migration stands for rows; and what a lost job of formulas had already written is not known.
    /// </para>
    /// </remarks>
    /// <param name="entry">Alias of the entry; a constant of the code, never a value.</param>
    internal static string IsOfOtherMonth(string entry) => $"{entry}.Origin = N'{CellChangeOrigins.ReadByOtherMonth}'";

    /// <summary>
    /// The command with <see cref="IsOfOtherMonth"/> in its places. Written into the text of a command with parameters, it would be sent as one.
    /// </summary>
    /// <param name="sql">The command, with <see cref="OfOtherMonthHere"/>.</param>
    internal static FormattableString Written(FormattableString sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return FormattableStringFactory.Create(
            sql.Format.Replace(OfOtherMonthHere, IsOfOtherMonth("rc"), StringComparison.Ordinal), sql.GetArguments());
    }

    /// <summary>Says that the results of the sheets are out of date, until a run that starts later.</summary>
    /// <param name="db">Context (its transaction, if any).</param>
    /// <param name="clock">Clock of the entry.</param>
    /// <param name="projectId">Project of the documents.</param>
    /// <param name="sheets">Sheets of documents in months.</param>
    /// <param name="origin">One of <see cref="Origins"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="openOnly">Approved sheets get no entry although the origin allows it: something else decides about them.</param>
    /// <param name="at">Moment of the entry; <c>null</c> - now. A run that starts later than this takes the entry away.</param>
    /// <returns>How many entries were written.</returns>
    /// <exception cref="ArgumentException">The origin is not in <see cref="Origins"/>.</exception>
    public static async Task<int> MarkAsync(
        EcrDbContext db, IClock clock, int projectId, IReadOnlyCollection<SheetMonth> sheets, string origin, CancellationToken ct,
        bool openOnly = false, DateTime? at = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(sheets);
        RequireListed(origin);

        var withoutRun = origin == CellChangeOrigins.FormulasNotWorkedOut;
        var approvedToo = withoutRun || (origin == CellChangeOrigins.ReadByOtherMonth && !openOnly);
        var stored = origin switch
        {
            CellChangeOrigins.HeaderChanged => Stored.Replace(ReadsHere, ReadsHeader, StringComparison.Ordinal),
            CellChangeOrigins.SheetNameChanged => Stored.Replace(ReadsHere, ReadsSheetName, StringComparison.Ordinal),
            _ => string.Empty,
        };
        var (goingRead, going) = origin is CellChangeOrigins.MethodologyPublished or CellChangeOrigins.CalculationSettings
            ? (GoingRead, Going)
            : (string.Empty, string.Empty);
        var marked = 0;
        var now = at ?? clock.UtcNow;

        // A mark tells about a change that is not in the journal by itself (a setting, a published version): never earlier than the start of a run that
        // has not read it. A moment that the caller names is meant as it is: a run that is already there may take the mark away.
        FormattableString InOrder(FormattableString sql) => JournalOrder.Ordered(
            FormattableStringFactory.Create(
                sql.Format
                    .Replace(StoredHere, stored, StringComparison.Ordinal)
                    .Replace(GoingReadHere, goingRead, StringComparison.Ordinal)
                    .Replace(CurrentHere, Current, StringComparison.Ordinal)
                    .Replace(GoingHere, going, StringComparison.Ordinal),
                sql.GetArguments()),
            "@now", at is null ? "SELECT o.d AS DocumentId, o.p AS PeriodKey, @now AS ChangedAt FROM OPENJSON(@sheets) WITH (d bigint, p int) AS o" : JournalOrder.NoMonths,
            "m.d", "m.p");
        foreach (var portion in sheets.OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey).ThenBy(m => m.SheetDefId).Chunk(PortionSize))
        {
            var json = JsonSerializer.Serialize(portion.Select(m => new { d = m.DocumentId, p = m.PeriodKey, s = m.SheetDefId }));
            var own = await db.Database
                .ExecuteSqlAsync(
                    InOrder($"""
                    SET NOCOUNT ON;
                    DECLARE @now datetime2(3) = {now}, @sheets nvarchar(max) = {json}, @project int = {projectId};
                    /*journal: enter*/
                    /*runs that go on: read*/
                    SET NOCOUNT OFF;
                    INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                          Action, ChangedByUserId, Origin, CorrelationId)
                    SELECT /*journal: moment*/, m.d, m.p, ti.Id, ti.TableDefId, 0, N'', 3, 0, {origin}, NULL
                      FROM OPENJSON(@sheets) WITH (d bigint, p int, s int) AS m
                     CROSS APPLY (SELECT TOP (1) i.Id, i.TableDefId, i.PeriodKey
                                    FROM doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                    JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                                   WHERE i.PeriodKey = m.p AND i.DocumentId = m.d AND t.SheetDefId = m.s
                                     AND ({approvedToo} = 1 OR NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                                                       JOIN cfg.SheetDef AS s ON s.Id = a.SheetDefId
                                                       JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                                                                                    AND v.WorkflowMode <> {(byte)WorkflowMode.None}
                                                      WHERE a.DocumentId = m.d AND a.SheetDefId = m.s AND a.PeriodKey = m.p
                                                        AND ISNULL(a.SheetCopyId, 0) = ISNULL(i.SheetCopyId, 0)
                                                        AND a.Status = {(byte)DocumentStatus.Approved}))
                                   ORDER BY t.Ordinal, i.Id) AS ti
                     WHERE ({withoutRun} = 1
                            /*without a run: current*/
                            /*without a run: going on*/
                            /*without a run: stored*/)
                    OPTION (RECOMPILE)
                    """),
                    ct)
                .ConfigureAwait(false);

            marked += own;
            if (own == portion.Length)
            {
                continue; // At most one entry per sheet: every sheet has its mark and nothing is left for the second read.
            }

            // The sheets that found no table in their month (a year template may have none there): ONE more read for what is left, by the
            // first table of the sheet in the twelve months of the year: one forced seek of
            // UQ_TableInstance per month (a division of the key cannot seek and read the whole table: 14,000 reads per sheet). A mark that is not written is the error the marks are there to close.
            marked += await db.Database
                .ExecuteSqlAsync(
                    InOrder($"""
                    SET NOCOUNT ON;
                    DECLARE @now datetime2(3) = {now}, @sheets nvarchar(max) = {json}, @project int = {projectId};
                    /*journal: enter*/
                    /*runs that go on: read*/
                    SET NOCOUNT OFF;
                    INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                          Action, ChangedByUserId, Origin, CorrelationId)
                    SELECT /*journal: moment*/, m.d, m.p, ti.Id, ti.TableDefId, 0, N'', 3, 0, {origin}, NULL
                      FROM OPENJSON(@sheets) WITH (d bigint, p int, s int) AS m
                     CROSS APPLY (SELECT TOP (1) i.Id, i.TableDefId, i.PeriodKey
                                    FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS k(n)
                                    JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                      ON i.PeriodKey = (m.p / 100) * 100 + k.n AND i.DocumentId = m.d
                                    JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                                   WHERE t.SheetDefId = m.s
                                     AND ({approvedToo} = 1 OR NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                                                       JOIN cfg.SheetDef AS s ON s.Id = a.SheetDefId
                                                       JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                                                                                    AND v.WorkflowMode <> {(byte)WorkflowMode.None}
                                                      WHERE a.DocumentId = m.d AND a.SheetDefId = m.s AND a.PeriodKey = m.p
                                                        AND ISNULL(a.SheetCopyId, 0) = ISNULL(i.SheetCopyId, 0)
                                                        AND a.Status = {(byte)DocumentStatus.Approved}))
                                   ORDER BY t.Ordinal, i.PeriodKey, i.Id) AS ti
                     WHERE NOT EXISTS (SELECT 1 FROM doc.TableInstance AS own WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                         JOIN cfg.TableDef AS ot ON ot.Id = own.TableDefId
                                        WHERE own.DocumentId = m.d AND own.PeriodKey = m.p AND ot.SheetDefId = m.s)
                       AND ({withoutRun} = 1
                            /*without a run: current*/
                            /*without a run: going on*/
                            /*without a run: stored*/)
                    OPTION (RECOMPILE)
                    """),
                    ct)
                .ConfigureAwait(false);
        }

        if (marked > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, sheets.Select(m => (m.PeriodKey, m.DocumentId)).Distinct());
        }

        return marked;
    }

    /// <summary>Refuses an origin the readers do not know.</summary>
    /// <param name="origin">Origin of an entry.</param>
    /// <exception cref="ArgumentException">The origin is not in <see cref="Origins"/>.</exception>
    public static void RequireListed(string origin)
    {
        if (!Origins.Contains(origin, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"The origin '{origin}' is not in OutOfDateMarks.Origins: the job that reads the marks would not see it.", nameof(origin));
        }
    }
}
