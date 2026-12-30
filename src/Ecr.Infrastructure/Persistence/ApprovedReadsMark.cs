using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-approved-month-mark: the methodologies of an approved sheet are not calculated again, so nobody knows whether their number would be another
/// one today. What is known: a value they read, of another month of the year or of another sheet of the same month, is not the one it was at the
/// approval. The month is then shown as out of date, with the approved numbers in place.
/// </summary>
/// <remarks>
/// A comparison of two states, not a list of events: the old value of the first journal record after the approval against the new value of the last
/// one, among the newest <see cref="WindowRows"/> records of each month. Nothing is written, so nothing is lost by a failed run,
/// and a value that was changed back leaves no mark. What people changed is compared from the calculation of the approved numbers on: such a change may
/// have taken its moment before the approval and its commit after it. What a calculation wrote is compared from the approval on, which has judged all
/// that was committed before it (⚠ not one that was being committed just then); of an approval confirmed with old numbers from their calculation on
/// too, so what was wrong at the approval stays marked
/// (<see cref="ApprovedNumbersMoment"/>). The reference moves to the last
/// recalculation of the approved sheet by an administrator. Numbers of methodologies are not in the journal: the run that changes one an approved
/// sheet may read writes how it was and how it is (<see cref="MonthNumbers"/>), and that is compared the same way, all records since the approval.
/// A later month counts only for a script that may read it: which months, its text says (<see cref="ScriptMonthIndexes"/>).
/// Records of the approved sheet itself never mark its own month: it is locked, and what it holds is what was approved. The exception is a year
/// table with its months in rows, kept in the first month: an approval locks the rows of its own month only.
/// No methodology calculates a copy of a sheet or reads one: an approved copy is marked only by what its formulas read, and a change on a page of a copy is
/// nothing to the methodologies of the originals.
/// Rows added or deleted since the approval are compared the same way (<see cref="RowsAsync"/>), and so is the version of each methodology that
/// is valid for the month (<see cref="VersionsAsync"/>). A formula of the template that reads another month is compared the same way
/// (<see cref="FormulasOfVersion"/>). A record of the very moment of the approval belongs to it; the next millisecond counts.
/// </remarks>
internal static partial class ApprovedReadsMark
{
    /// <summary>An answer is computed again when the journal or an approval of the document changes; other changes wait this long.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>A marked month with the moment of a change that still stands.</summary>
    /// <param name="PeriodKey">The month.</param>
    /// <param name="Since">The moment of the change.</param>
    /// <param name="Versions">Methodologies with another version than at the approval, when the mark is about versions; else it is about data.</param>
    /// <param name="Cause">Of a month with all its marks: what they say together.</param>
    internal sealed record Live(
        int PeriodKey, DateTime Since, IReadOnlyList<ApprovedVersionChange>? Versions = null, ApprovedReadsCause? Cause = null);

    /// <summary>
    /// An approved sheet of a month that has a methodology, or a formula that reads another month. What people change counts after
    /// <paramref name="Since"/>, what a calculation writes after <paramref name="CalculationsSince"/> (<see cref="ApprovedNumbersMoment"/>). A column newer than <paramref name="NumbersAt"/>, when it was
    /// approved or calculated again after that, is not in it; <c>null</c> - not known.
    /// </summary>
    internal sealed record Target(
        int PeriodKey, int SheetDefId, long? SheetCopyId, int TemplateVersionId, DateTime Since, DateTime CalculationsSince, bool OtherMonths,
        DateTime? NumbersAt)
    {
        /// <summary>The months its formulas read a value of, bit m for month m (<see cref="FormulasOfVersion"/>); 0 - none.</summary>
        public int FormulaMonths { get; init; }

        /// <summary>Those of which it reads a total that a person may type over.</summary>
        public int TypedMonths { get; init; }

        /// <summary>Something of the sheet may read a later month.</summary>
        public bool ReadsLater => OtherMonths || FormulaMonths >> ((PeriodKey % 100) + 1) != 0;
    }

    /// <summary>The last recalculation of an approved sheet, or all records of one kind since the first approval together.</summary>
    internal sealed record Recorded(string CorrelationId, DateTime At, long Records, long Newest);

    /// <summary>What was recorded since the first approval, by kind; <c>null</c> - nothing, so it is not looked at.</summary>
    /// <param name="Numbers">Numbers of methodologies.</param>
    /// <param name="Versions">Versions of methodologies.</param>
    /// <param name="Rows">Rows added or deleted, by month: a record of a later month matters only to a sheet that may read it.</param>
    /// <param name="Approvals">
    /// Every approved original sheet, with its month and its last return. It says which late rows a month does not have, so an approval or a return
    /// of a sheet that is only read changes the answer too.
    /// </param>
    internal sealed record SinceApproval(
        Recorded? Numbers, Recorded? Versions, IReadOnlyList<(int PeriodKey, Recorded Of)> Rows, IReadOnlyList<Recorded> Approvals);

    private const string NumbersLine = "|numbers";
    private const string RowsLine = "|rows:";
    private const string ApprovalLine = "|approval:";
    private const string VersionsLine = "|versions";

    internal sealed record Differs(int N, DateTime Since);

    /// <param name="DocumentId">Document.</param>
    /// <param name="AllVersions"><see cref="IMonthColumnRouter.AllVersions"/>: with the setting switched another row counts as late.</param>
    internal sealed record CacheKey(long DocumentId, bool AllVersions);

    /// <summary>
    /// The state the answer was made of. <paramref name="Last"/> is the last approved month alone: other sheets of it may still be open, and
    /// their edits matter only when an approved sheet of that month reads another sheet, or one of an earlier month may read it.
    /// <paramref name="Later"/> are the months after it: each matters only when an approved sheet may read it.
    /// </summary>
    internal sealed record Stamp(string Before, string Last, IReadOnlyList<(int Month, string Newest)> Later);

    /// <summary>An answer with the state it was made of; <paramref name="ReadsLater"/>: the later months it depends on, bit m for month m.</summary>
    internal sealed record Kept(Stamp Stamp, bool ReadsLast, int ReadsLater, IReadOnlyList<Live> Months)
    {
        public bool Holds(Stamp now)
            => Stamp.Before == now.Before && (!ReadsLast || Stamp.Last == now.Last) && Read(Stamp).SequenceEqual(Read(now));

        private IEnumerable<(int Month, string Newest)> Read(Stamp stamp) => stamp.Later.Where(m => (ReadsLater & (1 << m.Month)) != 0);
    }

    /// <summary>One comparison at a time per document (striped, so bounded): those who wait take the answer of the first.</summary>
    private static readonly SemaphoreSlim[] Gates = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>
    /// The recalculations of approved sheets, and one line for each kind of change since the first approval (for rows: one for each month): how many
    /// records there are and the newest one. The versions are those of the methodologies bound on the approved sheets and of any library.
    /// Then the approvals of the original sheets, from the index of the document alone; a return says when it was.
    /// </summary>
    /// <remarks>
    /// Both seeks are named, from the sheet to its tables to their bindings: without them, or with the second alone, the server read the bindings of
    /// all templates, once for each version, on every question.
    /// </remarks>
    private static readonly string RecordedSql = $"""
        SELECT c.CorrelationId AS CorrelationId, MAX(c.ChangedAt) AS At, CAST(0 AS bigint) AS Records, CAST(0 AS bigint) AS Newest
          FROM aud.StructureChange AS c
         WHERE c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId LIKE @head + N'%'
         GROUP BY c.CorrelationId
        UNION ALL
        SELECT N'{NumbersLine}', MAX(c.ChangedAt), COUNT_BIG(*), MAX(c.Id)
          FROM aud.StructureChange AS c
         WHERE c.EntityType = @entityType AND c.Operation = @numbers AND c.CorrelationId LIKE @numbersHead + N'%' AND c.ChangedAt > @calculationsSince
        HAVING COUNT_BIG(*) > 0
        UNION ALL
        SELECT CONCAT(N'{RowsLine}', c.PeriodKey), MAX(c.ChangedAt), COUNT_BIG(*), MAX(c.Id)
          FROM aud.RowChange AS c
         WHERE c.DocumentId = @document AND c.ChangedAt > @since AND {RowOrigins("c")}
         GROUP BY c.PeriodKey
        UNION ALL
        SELECT N'{VersionsLine}', MAX(v.PublishedAt), COUNT_BIG(*), MAX(v.Id)
          FROM calc.MethodologyVersion AS v
         WHERE v.PublishedAt > @since AND v.Status {InForce}
           AND v.MethodologyId IN (SELECT b.MethodologyId
                                     FROM OPENJSON(@sheets) AS j
                                     JOIN cfg.TableDef AS t WITH (FORCESEEK (UQ_TableDef (SheetDefId))) ON t.SheetDefId = CAST(j.[value] AS int)
                                     JOIN cfg.CalculationBinding AS b WITH (FORCESEEK (IX_CalculationBinding_Table (TableDefId))) ON b.TableDefId = t.Id
                                    WHERE b.IsActive = 1
                                   UNION
                                   SELECT i.ImportedMethodologyId FROM calc.MethodologyImport AS i)
        HAVING COUNT_BIG(*) > 0
        UNION ALL
        SELECT CONCAT(N'{ApprovalLine}', a.SheetDefId, N':', a.PeriodKey), ISNULL(a.ReopenedAt, '0001-01-01'), CAST(1 AS bigint), a.Id
          FROM wf.ApprovalState AS a
         WHERE a.DocumentId = @document AND a.SheetCopyId IS NULL AND a.Status = @approved
        """;

    /// <summary>
    /// The newest journal record of every month up to the last approved one of the year. Only those records can change the
    /// answer, so entering data in a later month does not throw the kept answer away.
    /// </summary>
    /// <remarks>
    /// One seek per month and partition. A plain "newest of the month" is not one: the journal is partitioned by the moment, so the
    /// server scans it backwards until it meets a record of the month, and for a month without records it reads all of it
    /// (339,713 pages on a copy with 175,938 records of one document, 110 this way). Partitions that end before the first approval hold nothing an
    /// answer is made of: each cost two pages for each of the 12 months, 312 pages with 13 months of journal, 24 for the one that is left.
    /// </remarks>
    internal const string NewestSql = """
        IF EXISTS (SELECT 1 FROM sys.partitions WHERE object_id = OBJECT_ID(N'aud.CellChange') AND index_id = 1)
        SELECT CONCAT(m.v, N'=', CONVERT(nvarchar(33), MAX(n.ChangedAt), 126)) AS [Value]
          FROM (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS m (v)
         CROSS JOIN (SELECT s.partition_number AS P FROM sys.partitions AS s
                      WHERE s.object_id = OBJECT_ID(N'aud.CellChange') AND s.index_id = 1
                        AND s.partition_number >= $PARTITION.pf_AuditByMonth(@since)) AS p
         CROSS APPLY (SELECT TOP (1) c.ChangedAt
                        FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey)))
                       WHERE m.v <= @last AND c.DocumentId = @document AND c.PeriodKey = @year * 100 + m.v
                         AND $PARTITION.pf_AuditByMonth(c.ChangedAt) = p.P
                       ORDER BY c.ChangedAt DESC) AS n
         GROUP BY m.v
         ORDER BY m.v
        ELSE
        -- The account can read the journal but not its metadata: no partition list, so the index range of the months is read.
        SELECT CONCAT(c.PeriodKey % 100, N'=', CONVERT(nvarchar(33), MAX(c.ChangedAt), 126)) AS [Value]
          FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId)))
         WHERE c.DocumentId = @document AND c.PeriodKey > @year * 100 AND c.PeriodKey <= @year * 100 + @last
         GROUP BY c.PeriodKey
         ORDER BY c.PeriodKey
        """;

    /// <summary>
    /// How many of the newest journal records of one month are looked at; what a calculation wrote before the first approval is not one of them. A month
    /// with more records after the approval and no difference among these counts as changed: the price of a reading does not grow with the journal, at
    /// worst a mark is one too many. ⚠ Between the calculation and the approval it is the other way round: of a month with more records than this since
    /// the calculation, but not since the approval, the older ones are not looked at and the month is not named for them, so a change that was being
    /// saved during the approval is missed when that many records follow it.
    /// </summary>
    internal const int WindowRows = 2000;

    private const string CalcOrigins = "(N'" + CellChangeOrigins.CalcError + "', N'" + CellChangeOrigins.CalcErrorResolved + "')";

    /// <summary>
    /// The newest records of every month up to the last approved one, of all months where an approved sheet reads others. Only their keys are
    /// chosen from the index of the month; the records are looked up after the cut, so a long journal costs index entries and not rows. The index
    /// is named: for a month without records the server would otherwise walk the journal of all documents backwards.
    /// </summary>
    private const string WindowSql =
        """
        -- Month, RunFrom, RunTo: which marks of a calculation (CalculationMark) are of the one the approval stands for; a mark is compared, not taken apart.
        DECLARE @t TABLE (N int NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, Since datetime2(7) NOT NULL, CalculationsSince datetime2(7) NOT NULL, Month nchar(1) COLLATE Latin1_General_BIN2 NOT NULL,
                          RunFrom nchar(8) COLLATE Latin1_General_BIN2 NOT NULL, RunTo nchar(8) COLLATE Latin1_General_BIN2 NOT NULL);
        INSERT INTO @t (N, PeriodKey, Since, CalculationsSince, Month, RunFrom, RunTo)
        SELECT N, PeriodKey, Since, CalculationsSince, Month, RunFrom, RunTo
          FROM OPENJSON(@targets) WITH (N int, PeriodKey int, Since datetime2(7), CalculationsSince datetime2(7), Month nchar(1), RunFrom nchar(8), RunTo nchar(8));

        -- The columns that another version of the template has under another id: one cell, whichever version its month stood on when it was changed.
        DECLARE @same TABLE (C int NOT NULL PRIMARY KEY, K int NOT NULL);
        INSERT INTO @same (C, K) SELECT C, K FROM OPENJSON(@common) WITH (C int, K int);

        DECLARE @w TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL,
                          Id bigint NOT NULL, Origin nvarchar(32) NOT NULL, Was nvarchar(1000) NULL, IsNow nvarchar(1000) NULL,
                          RunMonth nchar(1) COLLATE Latin1_General_BIN2 NULL, RunStart nchar(8) COLLATE Latin1_General_BIN2 NULL,   -- of the calculation that wrote the record
                          Older bit NOT NULL DEFAULT 0,   -- not of the window: looked for by its cell (TypedOlderSql)
                          PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id));
        INSERT INTO @w (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id, Origin, Was, IsNow, RunMonth, RunStart)
        SELECT m.PeriodKey, x.TableRowId, ISNULL(e.K, x.ColumnDefId), x.ChangedAt, x.Id, x.Origin, x.OldValue, x.NewValue,
               SUBSTRING(q.Mark, 2, 1), SUBSTRING(q.Mark, 3, 8)
          FROM (SELECT y.Y * 100 + v.V AS PeriodKey
                  FROM (SELECT PeriodKey / 100 AS Y, MAX(PeriodKey % 100) AS Last FROM @t GROUP BY PeriodKey / 100) AS y
                  JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS v (V) ON v.V <= y.Last OR @later = 1) AS m
         CROSS APPLY (SELECT TOP (@rows + 1) k.ChangedAt, k.Id
                        FROM aud.CellChange AS k WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                       WHERE k.DocumentId = @document AND k.PeriodKey = m.PeriodKey AND k.ChangedAt > @since
                         AND (k.ChangedAt > @calculationsSince OR k.Origin NOT IN (
        """
        + CellChangeOrigins.NotInputOriginsSql
        + """
        ))
                       ORDER BY k.ChangedAt DESC, k.Id DESC) AS c
          JOIN aud.CellChange AS x ON x.ChangedAt = c.ChangedAt AND x.Id = c.Id
          LEFT JOIN @same AS e ON e.C = x.ColumnDefId
         CROSS APPLY (SELECT CASE WHEN x.Origin = N'
        """
        + CellChangeOrigins.Recalculation + "' AND x.CorrelationId LIKE N'" + CalculationMark.Pattern + "' THEN x.CorrelationId END AS Mark) AS q\n"
        + "OPTION (RECOMPILE, LOOP JOIN);\n" + TypedOlderSql;

    /// <summary>The written columns of the window, and 0 where a month has more records than the window: it is named whatever they hold.</summary>
    internal const string ColumnsSql =
        WindowSql + "SELECT ColumnDefId AS [Value] FROM @w WHERE Origin NOT IN " + CalcOrigins
        + " UNION SELECT 0 FROM @w GROUP BY PeriodKey HAVING COUNT(*) > @rows;";

    /// <summary>What the sheets read, and <c>@k</c>: the columns that are read at all.</summary>
    private const string ReadsSql =
        """
        DECLARE @c TABLE (N int NOT NULL, ColumnDefId int NOT NULL, SameMonth bit NOT NULL, Later int NOT NULL, OtherRows bit NOT NULL,
                          RowMark bigint NULL, TableDefId int NOT NULL, OwnMonth bit NOT NULL, PRIMARY KEY (N, ColumnDefId));
        -- Later: the later months the sheet reads the column of, bit m for month m. OtherRows: it reads the rows of other months, kept in its own.
        -- RowMark: a row with a higher id came after the approval. TableDefId: the table in the version of the approved month.
        -- OwnMonth: each month has rows of its own, and the sheet comes by those of its month only.
        INSERT INTO @c (N, ColumnDefId, SameMonth, Later, OtherRows, RowMark, TableDefId, OwnMonth)
        SELECT N, C, S, L, R, M, T, ISNULL(O, 0)
          FROM OPENJSON(@columns) WITH (N int, C int, S bit, L int, R bit, M bigint, T int, O bit);

        DECLARE @m TABLE (RowDefId int NOT NULL PRIMARY KEY, MonthNumber int NOT NULL);
        INSERT INTO @m (RowDefId, MonthNumber) SELECT R, M FROM OPENJSON(@rowMonths) WITH (R int, M int);

        DECLARE @k TABLE (ColumnDefId int NOT NULL PRIMARY KEY, TableDefId int NOT NULL, IsText bit NOT NULL);
        """
        + ColumnsReadSql + "@c" + ColumnsReadEndSql;

    /// <summary>Adds the columns of the table that follows (<c>@c</c>, <c>@f</c>) to <c>@k</c>.</summary>
    private const string ColumnsReadSql =
        "\nINSERT INTO @k (ColumnDefId, TableDefId, IsText)\n"
        + "SELECT d.Id, d.TableDefId, CASE WHEN d.DataType = " + TextType + " THEN 1 ELSE 0 END\n"
        + "  FROM (SELECT DISTINCT ColumnDefId FROM ";

    private const string ColumnsReadEndSql =
        """
        ) AS c
          JOIN cfg.ColumnDef AS d ON d.Id = c.ColumnDefId
         WHERE NOT EXISTS (SELECT 1 FROM @k AS k WHERE k.ColumnDefId = d.Id)
        OPTION (RECOMPILE, LOOP JOIN);
        """;

    /// <summary>The value <c>x.Value</c> is not the last one <c>x.Last</c> of the cell; <c>k</c> is the column.</summary>
    private const string OtherThanLastSql =
        " COLLATE Latin1_General_BIN2 <> ISNULL(x.Last, N'') COLLATE Latin1_General_BIN2\n"
        + "        AND NOT (k.IsText = 0 AND TRY_CONVERT(decimal(38,12), x.Value) IS NOT NULL AND TRY_CONVERT(decimal(38,12), x.Last) IS NOT NULL\n"
        + "                 AND TRY_CONVERT(decimal(38,12), x.Value) = TRY_CONVERT(decimal(38,12), x.Last))";

    /// <summary>The record <c>w</c> holds a value that a person or a load wrote, not one of a calculation.</summary>
    private const string IsTypedSql =
        "CASE WHEN w.Origin IN (N'" + CellChangeOrigins.Recalculation + "', N'" + CellChangeOrigins.FormulaRestored + "') THEN 0 ELSE 1 END";

    /// <summary>
    /// Every record of the window is compared here, once, with the last value of its cell, however many approvals there are; for an approval only what
    /// differs is looked through (<see cref="ChangedCellsSql"/>).
    /// </summary>
    /// <remarks>
    /// What is compared is what was before the record. A record is the first one after an approval when it came after it and the one before it did not;
    /// what people write and what a calculation writes count from two moments, so the last one of each kind before the record is kept.
    /// The records of a calculation that an approval stands for are compared with what they WROTE. They are kept by its start (<c>@u</c>), only
    /// those of such a calculation, so usually there are none and nothing is read for them.
    /// </remarks>
    private const string ComparedSql =
        """

        -- ByRun: a calculation wrote it. HandBefore, RunBefore: the last record of the cell before it, of people and of a calculation. LastAt: its last one.
        -- LastTyped: the value of today is one that a person or a load wrote.
        DECLARE @d TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL,
                          ByRun bit NOT NULL, HandBefore datetime2(3) NULL, RunBefore datetime2(3) NULL, LastAt datetime2(3) NOT NULL, TableDefId int NOT NULL,
                          LastTyped bit NOT NULL, PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id));
        INSERT INTO @d (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id, ByRun, HandBefore, RunBefore, LastAt, TableDefId, LastTyped)
        SELECT x.PeriodKey, x.TableRowId, x.ColumnDefId, x.ChangedAt, x.Id, x.ByRun, x.HandBefore, x.RunBefore, x.LastAt, k.TableDefId, x.LastTyped
          FROM @k AS k
          JOIN (SELECT y.PeriodKey, y.TableRowId, y.ColumnDefId, y.ChangedAt, y.Id, y.ByRun, y.Was AS Value,
                       LAG(y.HandAt) OVER (PARTITION BY y.PeriodKey, y.TableRowId, y.ColumnDefId ORDER BY y.ChangedAt, y.Id) AS HandBefore,
                       LAG(y.RunAt) OVER (PARTITION BY y.PeriodKey, y.TableRowId, y.ColumnDefId ORDER BY y.ChangedAt, y.Id) AS RunBefore,
                       FIRST_VALUE(y.IsNow) OVER (PARTITION BY y.PeriodKey, y.TableRowId, y.ColumnDefId ORDER BY y.ChangedAt DESC, y.Id DESC
                                                  ROWS UNBOUNDED PRECEDING) AS Last,
                       FIRST_VALUE(y.ChangedAt) OVER (PARTITION BY y.PeriodKey, y.TableRowId, y.ColumnDefId ORDER BY y.ChangedAt DESC, y.Id DESC
                                                      ROWS UNBOUNDED PRECEDING) AS LastAt,
                       FIRST_VALUE(y.IsTyped) OVER (PARTITION BY y.PeriodKey, y.TableRowId, y.ColumnDefId ORDER BY y.ChangedAt DESC, y.Id DESC
                                                    ROWS UNBOUNDED PRECEDING) AS LastTyped
                  FROM (SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, w.ChangedAt, w.Id, w.Was, w.IsNow, z.ByRun, z.IsTyped,
                               MAX(CASE WHEN z.ByRun = 0 THEN w.ChangedAt END) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId
                                                                                     ORDER BY w.ChangedAt, w.Id ROWS UNBOUNDED PRECEDING) AS HandAt,
                               MAX(CASE WHEN z.ByRun = 1 THEN w.ChangedAt END) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId
                                                                                     ORDER BY w.ChangedAt, w.Id ROWS UNBOUNDED PRECEDING) AS RunAt
                          FROM @w AS w
                         CROSS APPLY (SELECT CASE WHEN w.Origin = N'
        """
        + CellChangeOrigins.Recalculation + "' THEN 1 ELSE 0 END AS ByRun, " + IsTypedSql + " AS IsTyped) AS z\n"
        + "                 WHERE w.Origin NOT IN " + CalcOrigins + ") AS y) AS x ON x.ColumnDefId = k.ColumnDefId\n"
        + " WHERE ISNULL(x.Value, N'')" + OtherThanLastSql + "\n"
        + """
        OPTION (RECOMPILE, HASH JOIN);

        -- The calculations that an approval stands for, among those that wrote something of the window.
        DECLARE @r TABLE (RunStart nchar(8) COLLATE Latin1_General_BIN2 NOT NULL, RunMonth nchar(1) COLLATE Latin1_General_BIN2 NOT NULL,
                          PRIMARY KEY (RunStart, RunMonth));
        INSERT INTO @r (RunStart, RunMonth)
        SELECT w.RunStart, w.RunMonth
          FROM @w AS w
         WHERE w.RunMonth IS NOT NULL
         GROUP BY w.RunStart, w.RunMonth
        HAVING EXISTS (SELECT 1 FROM @t AS t WHERE w.RunMonth <= t.Month AND w.RunStart BETWEEN t.RunFrom AND t.RunTo)
        OPTION (RECOMPILE);

        DECLARE @u TABLE (RunStart nchar(8) COLLATE Latin1_General_BIN2 NOT NULL, RunMonth nchar(1) COLLATE Latin1_General_BIN2 NOT NULL,
                          PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL,
                          LastAt datetime2(3) NOT NULL, Differs bit NOT NULL, TableDefId int NOT NULL, LastTyped bit NOT NULL,
                          PRIMARY KEY (RunStart, RunMonth, PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id));
        IF EXISTS (SELECT 1 FROM @r)
        INSERT INTO @u (RunStart, RunMonth, PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id, LastAt, Differs, TableDefId, LastTyped)
        SELECT x.RunStart, x.RunMonth, x.PeriodKey, x.TableRowId, x.ColumnDefId, x.ChangedAt, x.Id, x.LastAt,
        """
        + "\n       CASE WHEN ISNULL(x.Value, N'')" + OtherThanLastSql + " THEN 1 ELSE 0 END, k.TableDefId, x.LastTyped\n"
        + """
          FROM @r AS r
          JOIN (SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, w.ChangedAt, w.Id, w.RunStart, w.RunMonth, w.IsNow AS Value,
                       FIRST_VALUE(w.IsNow) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId ORDER BY w.ChangedAt DESC, w.Id DESC
                                                  ROWS UNBOUNDED PRECEDING) AS Last,
                       FIRST_VALUE(w.ChangedAt) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId ORDER BY w.ChangedAt DESC, w.Id DESC
                                                      ROWS UNBOUNDED PRECEDING) AS LastAt,
                       FIRST_VALUE(z.IsTyped) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId ORDER BY w.ChangedAt DESC, w.Id DESC
                                                    ROWS UNBOUNDED PRECEDING) AS LastTyped
                  FROM @w AS w
        """
        + "\n                 CROSS APPLY (SELECT " + IsTypedSql + " AS IsTyped) AS z\n"
        + """
                 WHERE w.Origin NOT IN
        """
        + " " + CalcOrigins + ") AS x ON x.RunStart = r.RunStart AND x.RunMonth = r.RunMonth\n"
        + """
          JOIN @k AS k ON k.ColumnDefId = x.ColumnDefId
        OPTION (RECOMPILE, HASH JOIN);

        -- The months with more records than are looked at, with the oldest one that was.
        DECLARE @o TABLE (PeriodKey int NOT NULL PRIMARY KEY, Oldest datetime2(3) NOT NULL);
        INSERT INTO @o (PeriodKey, Oldest) SELECT PeriodKey, MIN(ChangedAt) FROM @w WHERE Older = 0 GROUP BY PeriodKey HAVING COUNT(*) > @rows;
        """;

    /// <summary>The document <c>@document</c> has a copy of a sheet. One seek by <c>IX_DocumentSheet_Document</c>: a copy is of the document of its original.</summary>
    /// <remarks>
    /// F352: not a join of the originals with their copies. While there are few copies the server begins with all of them, of every document, and it keeps
    /// to that when there are thousands: the statistics of the copies are renewed by the changes of the whole table.
    /// </remarks>
    internal const string HasCopiesSql =
        "EXISTS (SELECT 1 FROM doc.DocumentSheet AS n WHERE n.DocumentId = @document AND n.CopyOfId IS NOT NULL)";

    /// <summary>
    /// <c>@z</c>: the rows of the changed cells that are on a page of a copy. Empty, and nothing is read for it, in a document without copies. A row that is
    /// gone is not in it: it counts for everybody.
    /// </summary>
    private const string CopiesSql =
        """

        DECLARE @z TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, PRIMARY KEY (PeriodKey, TableRowId));
        IF
        """
        + " " + HasCopiesSql + "\n"
        + """
            INSERT INTO @z (PeriodKey, TableRowId)
            SELECT r.PeriodKey, r.Id
              FROM (SELECT d.PeriodKey, d.TableRowId FROM @d AS d UNION SELECT u.PeriodKey, u.TableRowId FROM @u AS u) AS c
              JOIN doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id))) ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id))) ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.SheetCopyId IS NOT NULL
            OPTION (RECOMPILE, LOOP JOIN);
        """;

    /// <summary>The cell <c>v</c> is on no page of a copy: a methodology reads the originals, its own sheet and the others.</summary>
    private const string OfOriginalSql =
        """
                  AND NOT EXISTS (SELECT 1 FROM @z AS z WHERE z.PeriodKey = v.PeriodKey AND z.TableRowId = v.TableRowId)
        """;

    /// <summary>The records of the calculation that the approval <c>t</c> stands for; as <see cref="ApprovedNumbersMoment.IsStart"/>, a millisecond on either side.</summary>
    private const string OwnRecordSql =
        "u.RunStart BETWEEN t.RunFrom AND t.RunTo AND u.RunMonth <= t.Month AND u.ChangedAt > t.CalculationsSince";

    /// <summary>
    /// The cells whose value of today is not the one the approval <c>t</c> stands for, as <c>v</c>: with the old value of the first record since, or, where
    /// the calculation of the approved numbers wrote the cell itself, with what it wrote last. <c>TableDefId</c> is the table of the column,
    /// <c>LastTyped</c> says that no calculation wrote the value of today.
    /// </summary>
    /// <remarks>
    /// ⛔ The joins by hash are named, and with them the order: what the sheet reads is hashed once and the records that differ go past it. A seek for each
    /// of them costs the records times the sheets.
    /// </remarks>
    private const string ChangedCellsSql =
        """
                      (SELECT d.PeriodKey, d.TableRowId, d.ColumnDefId, d.TableDefId, d.ChangedAt AS Since, d.LastTyped
                         FROM (SELECT DISTINCT u.PeriodKey, u.TableRowId, u.ColumnDefId FROM @u AS u WHERE
        """
        + " " + OwnRecordSql + ") AS own\n"
        + """
                        RIGHT HASH JOIN @d AS d ON d.PeriodKey = own.PeriodKey AND d.TableRowId = own.TableRowId AND d.ColumnDefId = own.ColumnDefId
                        WHERE own.PeriodKey IS NULL AND d.LastAt > t.Since
                          AND d.ChangedAt > CASE WHEN d.ByRun = 1 THEN t.CalculationsSince ELSE t.Since END
                          AND (d.HandBefore IS NULL OR d.HandBefore <= t.Since) AND (d.RunBefore IS NULL OR d.RunBefore <= t.CalculationsSince)
                       UNION ALL
                       SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, w.TableDefId, w.LastAt, w.LastTyped
                         FROM (SELECT u.PeriodKey, u.TableRowId, u.ColumnDefId, u.TableDefId, u.LastAt, u.LastTyped, u.Differs,
                                      ROW_NUMBER() OVER (PARTITION BY u.PeriodKey, u.TableRowId, u.ColumnDefId ORDER BY u.Id DESC) AS R
                                 FROM @u AS u
                                WHERE
        """
        + " " + OwnRecordSql + ") AS w\n"
        + "                WHERE w.R = 1 AND w.Differs = 1 AND w.LastAt > t.Since) AS v ON v.ColumnDefId = k.ColumnDefId";

    /// <summary>The row of the cell <c>v</c> is no part of the approved month <c>t</c>; <c>k</c> says the mark of its rows.</summary>
    /// <remarks>
    /// ⛔ The months are rows of their own and come first. The joins by hash (<see cref="ChangedCellsSql"/>) fix the order of all joins, and on partitioned tables
    /// the server has no plan for a seek by <c>IN (month, (SELECT ...))</c> then: error 8622, only when it runs.
    /// </remarks>
    private const string LateRowSql =
        """
                  -- LateRowRule: a later row is no part of the approved month, but for a row of the template and for one the month still has. A row
                  -- without a month is late like any other; one of the template keeps its month, so June counts where the rows of June are read.
                  -- The mark is of the original: a row of a copy is not held against it.
                  AND (k.RowMark IS NULL OR v.TableRowId <= k.RowMark
                       OR EXISTS (SELECT 1 FROM @z AS z WHERE z.PeriodKey = v.PeriodKey AND z.TableRowId = v.TableRowId)
                       OR EXISTS (SELECT 1
                                    FROM doc.TableRow AS r WITH (FORCESEEK)
                                   WHERE r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
                                     AND (r.RowDefId IS NOT NULL
                                          OR EXISTS (SELECT 1
                                                       -- The month's own copy, or the row itself: the first month of the year holds it.
                                                       FROM (SELECT t.PeriodKey AS P
                                                             UNION ALL
                                                             SELECT MIN(p.PeriodKey)
                                                               FROM doc.Document AS e
                                                               JOIN doc.Period AS p ON p.ProjectId = e.ProjectId
                                                              WHERE e.Id = @document AND p.PeriodKey / 100 = t.PeriodKey / 100) AS y
                                                       JOIN doc.TableInstance AS i WITH (FORCESEEK) ON i.PeriodKey = y.P
                                                       JOIN doc.TableRow AS h WITH (FORCESEEK) ON h.PeriodKey = i.PeriodKey AND h.TableInstanceId = i.Id
                                                      WHERE i.DocumentId = @document AND i.TableDefId IN (v.TableDefId, k.TableDefId)
                                                        AND i.SheetCopyId IS NULL AND h.RowKey = r.RowKey AND h.IsDeleted = 0
                                                        AND h.Id <= k.RowMark))))
        """;

    /// <summary>
    /// For every approved sheet the earliest changed cell of an earlier month, or of another sheet of its own month, among the newest records: its value
    /// is not the one of the first record after the approval. The earliest, since the page says since when the numbers are old. If the calculation
    /// the approval stands for wrote the cell itself, what it wrote is compared, not what was before it (<see cref="CalculationMark"/>). Then the
    /// sheets whose window was too small to say. The journal is read for the window only: where the window holds every record after an approval, the
    /// first one of a cell is in it; where it doesn't, the sheet is named by the second part anyway.
    /// </summary>
    private const string DiffersSelectSql =
        """
        SELECT t.N AS N, h.Since AS Since
          FROM @t AS t
         CROSS APPLY (
               SELECT TOP (1) v.Since
                 FROM @c AS k
                INNER HASH JOIN
        """
        + "\n" + ChangedCellsSql + "\n"
        + """
                WHERE k.N = t.N
                  AND ((v.PeriodKey < t.PeriodKey AND k.OwnMonth = 0) OR (v.PeriodKey = t.PeriodKey AND k.SameMonth = 1)
                       OR (v.PeriodKey = t.PeriodKey AND k.OtherRows = 1
                           -- A row that is gone counts: nothing tells its month any more. Not a late one, see below: the month never had it.
                           AND NOT EXISTS (SELECT 1 FROM doc.TableRow AS r WITH (FORCESEEK) LEFT JOIN @m AS m ON m.RowDefId = r.RowDefId
                                            WHERE r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
                                              AND ISNULL(m.MonthNumber, t.PeriodKey % 100) = t.PeriodKey % 100))
                       OR (v.PeriodKey > t.PeriodKey AND k.Later & POWER(2, v.PeriodKey % 100) <> 0))
                  AND v.PeriodKey / 100 = t.PeriodKey / 100
        """
        + "\n" + OfOriginalSql + "\n" + LateRowSql + "\n"
        + """
                ORDER BY v.Since
               ) AS h
        UNION ALL
        SELECT t.N, t.Since
          FROM @t AS t
          JOIN @c AS k ON k.N = t.N AND k.ColumnDefId = 0
         WHERE EXISTS (SELECT 1 FROM @o AS o
                        WHERE (o.PeriodKey < t.PeriodKey + (k.SameMonth | k.OtherRows)
                               OR (o.PeriodKey > t.PeriodKey AND k.Later & POWER(2, o.PeriodKey % 100) <> 0))
                          AND o.PeriodKey / 100 = t.PeriodKey / 100 AND o.Oldest > t.CalculationsSince)
        """;

    private const string DiffersEndSql = "\nOPTION (RECOMPILE);";

    internal const string DiffersSql = WindowSql + ReadsSql + "\n" + ComparedSql + "\n" + CopiesSql + "\n" + DiffersSelectSql + DiffersEndSql;

    /// <summary>The same with the sheets whose formulas read another month (<see cref="FormulaDiffersSql"/>); one command, one window.</summary>
    internal const string DiffersWithFormulasSql =
        WindowSql + ReadsSql + "\n" + FormulaReadsSql + "\n" + ComparedSql + "\n" + CopiesSql + "\n" + DiffersSelectSql + "\n" + FormulaDiffersSql
        + DiffersEndSql;

    /// <summary>
    /// <see cref="Domain.Enums.CellDataType.String"/>: a text column is compared letter by letter, elsewhere <c>0.5</c> is <c>0.50</c>.
    /// </summary>
    private const string TextType = "0";

    /// <summary>
    /// The marked months of a document. Without an approved sheet: one short query. With one, but without a methodology and without a formula that reads
    /// another month: two.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="monthCodes">Names of months in columns.</param>
    /// <param name="cache">Keeps the answer while the journal and the approvals stay; <c>null</c> - computed every time.</param>
    /// <param name="metadata">The versions of the template; <c>null</c> - neither a month on another version nor what the formulas read is known.</param>
    /// <param name="columnRenames">Columns that a move renamed.</param>
    /// <param name="router">Router of the columns; <c>null</c> - as with <c>Collection:MonthColumnRouting</c> off.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<Live>> LiveAsync(
        EcrDbContext db, long documentId, MonthColumnCodes monthCodes, IMemoryCache? cache, IMetadataCache? metadata, IColumnRenameMap? columnRenames,
        IMonthColumnRouter? router, CancellationToken ct)
    {
        var formulas = await FormulasAsync(db, documentId, metadata, router, ct).ConfigureAwait(false);
        if (formulas is { Count: 0 })
        {
            return []; // Nothing is approved.
        }

        var (targets, since) = await TargetsAsync(db, documentId, formulas, ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return [];
        }

        if (cache is null)
        {
            return (await CompareAsync(db, documentId, targets, since, formulas, monthCodes, metadata, columnRenames, router, ct)
                .ConfigureAwait(false)).Months;
        }

        var key = new CacheKey(documentId, router is { AllVersions: true });
        var stamp = await StampAsync(db, documentId, targets, since, ct).ConfigureAwait(false);
        if (cache.TryGetValue(key, out Kept? kept) && kept?.Holds(stamp) == true)
        {
            return kept.Months;
        }

        var gate = Gates[(int)((ulong)documentId % (ulong)Gates.Length)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (cache.TryGetValue(key, out kept) && kept?.Holds(stamp) == true)
            {
                return kept.Months;
            }

            var (months, readsLast, readsLater) = await CompareAsync(
                    db, documentId, targets, since, formulas, monthCodes, metadata, columnRenames, router, ct)
                .ConfigureAwait(false);
            cache.Set(key, new Kept(stamp, readsLast, readsLater, months), Lifetime);
            return months;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(List<Target> Targets, SinceApproval Since)> TargetsAsync(
        EcrDbContext db, long documentId, IReadOnlyDictionary<int, FormulasOfVersion>? formulas, CancellationToken ct)
    {
        var readers = (formulas?.Values ?? []).SelectMany(f => f.Sheets).ToList();
        var bound = db.CalculationBindings.Where(b => b.IsActive);

        // No methodology calculates a copy: only its formulas may read something.
        System.Linq.Expressions.Expression<Func<Domain.Entities.Workflow.ApprovalState, bool>> isTarget = readers.Count == 0
            ? a => a.SheetCopyId == null
                   && db.TableInstances.Any(i => i.DocumentId == documentId && i.PeriodKeyValue == a.PeriodKey && i.SheetCopyId == null
                                              && db.TableDefs.Any(t => t.Id == i.TableDefId && t.SheetDefId == a.SheetDefId)
                                              && bound.Any(b => b.TableDefId == i.TableDefId))
            : a => db.TableInstances.Any(i => i.DocumentId == documentId && i.PeriodKeyValue == a.PeriodKey && i.SheetCopyId == a.SheetCopyId
                                              && db.TableDefs.Any(t => t.Id == i.TableDefId && t.SheetDefId == a.SheetDefId)
                                              && (readers.Contains(a.SheetDefId)
                                                  || (a.SheetCopyId == null && bound.Any(b => b.TableDefId == i.TableDefId))));

        // By table and code, and named: asked without the seek, the server read the columns of all templates for one approved sheet.
        var columnsByCode = db.ColumnDefs.FromSqlRaw("SELECT x.* FROM cfg.ColumnDef AS x WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))");
        var approved = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.DocumentId == documentId && a.Status == Domain.Enums.DocumentStatus.Approved)
            .Where(isTarget)
            .Join(ApprovedNumbersMoment.OfDocument(db, documentId), a => a.Id, m => m.Id, (a, m) => new { Approval = a, m.Since, m.CalculationsSince })
            .Join(db.SheetDefs, a => a.Approval.SheetDefId, s => s.Id, (a, s) => new Target(
                a.Approval.PeriodKey, a.Approval.SheetDefId, a.Approval.SheetCopyId, s.TemplateVersionId, a.Since ?? DateTime.MinValue,
                a.CalculationsSince ?? DateTime.MinValue,
                // May a script of the sheet read another month: it says so, its reads are not recorded, or it reads a table or a library.
                db.CalculationBindings.Any(b => b.IsActive && db.TableDefs.Any(t => t.Id == b.TableDefId && t.SheetDefId == a.Approval.SheetDefId)
                    && db.MethodologyVersions.Any(v => v.MethodologyId == b.MethodologyId && v.Engine == Domain.Enums.MethodologyEngine.Script
                        && (!db.MethodologyReadFields.Any(f => f.MethodologyVersionId == v.Id)
                            || db.MethodologyReadFields.Any(f => f.MethodologyVersionId == v.Id && (f.OtherMonths || f.FieldCode == "*"))
                            // By the code of the column of a later month: the record of the read does not say that it is one.
                            || db.MethodologyReadFields.Any(f => f.MethodologyVersionId == v.Id && columnsByCode.Any(c =>
                                c.TableDefId == b.TableDefId && c.Code == f.FieldCode && c.IsMonthColumn && !c.IsDeleted
                                && c.MonthNumber > a.Approval.PeriodKey % 100))
                            || db.MethodologyReadTables.Any(r => r.MethodologyVersionId == v.Id)
                            || db.MethodologyImports.Any(i => i.MethodologyVersionId == v.Id)))),
                a.Approval.ApprovedAt))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (approved.Count == 0)
        {
            return (approved, new SinceApproval(null, null, [], []));
        }

        // An administrator calculated the approved sheet again: its numbers are of that moment.
        var recorded = await db.Database
                .SqlQueryRaw<Recorded>(
                    RecordedSql,
                    new SqlParameter("@head", FormattableString.Invariant($"{RecalculationSkips.AuditCorrelationPrefix}{documentId}:")),
                    new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
                    new SqlParameter("@operation", RecalculationSkips.AuditRecalculatedApproved),
                    new SqlParameter("@numbers", MonthNumbers.Operation),
                    new SqlParameter("@numbersHead", MonthNumbers.Head(documentId)),
                    new SqlParameter("@document", documentId),
                    new SqlParameter("@approved", (byte)Domain.Enums.DocumentStatus.Approved),
                    new SqlParameter("@sheets", JsonSerializer.Serialize(approved.Select(t => t.SheetDefId).Distinct())),
                    new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = approved.Min(t => t.Since) },
                    new SqlParameter("@calculationsSince", System.Data.SqlDbType.DateTime2) { Value = approved.Min(t => t.CalculationsSince) })
                .ToListAsync(ct)
                .ConfigureAwait(false);
        Recorded? LineOf(string kind) => recorded.Find(r => r.CorrelationId == kind);
        var again = recorded.Where(r => r.Records == 0).ToDictionary(r => r.CorrelationId, r => r.At, StringComparer.Ordinal);

        List<Target> targets =
        [
            .. approved
                .Select(t => again.TryGetValue(
                                 RecalculationSkips.AuditCorrelation(documentId, t.SheetDefId, t.PeriodKey, t.SheetCopyId), out var at)
                             && at > t.CalculationsSince
                    ? t with { Since = at, CalculationsSince = at, NumbersAt = at > t.NumbersAt ? at : t.NumbersAt }
                    : t)
                .Select(t => formulas?.GetValueOrDefault(t.TemplateVersionId) is { } read
                    ? t with { FormulaMonths = read.MonthsOf(t, routed: true), TypedMonths = read.MonthsOfTyped(t, routed: true) }
                    : t)
                .OrderBy(t => t.PeriodKey)
                .ThenBy(t => t.SheetDefId)
                .ThenBy(t => t.SheetCopyId),
        ];
        List<(int, Recorded)> rows =
        [
            .. recorded
                .Where(r => r.CorrelationId.StartsWith(RowsLine, StringComparison.Ordinal))
                .Select(r => (int.Parse(r.CorrelationId.AsSpan(RowsLine.Length), NumberStyles.None, CultureInfo.InvariantCulture), r))
                .OrderBy(r => r.Item1),
        ];
        List<Recorded> approvals =
        [
            .. recorded
                .Where(r => r.CorrelationId.StartsWith(ApprovalLine, StringComparison.Ordinal))
                .OrderBy(r => r.CorrelationId, StringComparer.Ordinal),
        ];
        return (targets, new SinceApproval(LineOf(NumbersLine), LineOf(VersionsLine), rows, approvals));
    }

    private static async Task<Stamp> StampAsync(
        EcrDbContext db, long documentId, List<Target> targets, SinceApproval since, CancellationToken ct)
    {
        var before = new List<string>();
        var last = new List<string>();
        var later = new List<(int Month, string Newest)>();
        var otherMonths = targets.Exists(t => t.ReadsLater);
        foreach (var year in targets.Select(t => new PeriodKey(t.PeriodKey)).GroupBy(k => k.Year))
        {
            var lastMonth = year.Max(k => k.Sequence);
            void Add(int number, string entry)
            {
                if (number > lastMonth)
                {
                    later.Add((number, entry));
                }
                else
                {
                    (number == lastMonth ? last : before).Add(entry);
                }
            }

            foreach (var (periodKey, of) in since.Rows.Where(r => r.PeriodKey / 100 == year.Key))
            {
                Add(periodKey % 100, FormattableString.Invariant($"rows {periodKey}: {of.Records}, {of.Newest}, {of.At:O}"));
            }

            var newest = await db.Database
                .SqlQueryRaw<string>(
                    NewestSql,
                    new SqlParameter("@document", documentId),
                    new SqlParameter("@year", year.Key),
                    new SqlParameter("@last", otherMonths ? 12 : lastMonth),
                    new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var month in newest)
            {
                var number = int.Parse(month.AsSpan(0, month.IndexOf('=', StringComparison.Ordinal)), NumberStyles.None, CultureInfo.InvariantCulture);
                Add(number, FormattableString.Invariant($"{year.Key}:{month}"));
            }
        }

        return new Stamp(
            JsonSerializer.Serialize(new { targets, before, since.Numbers, since.Versions, since.Approvals }),
            JsonSerializer.Serialize(last), later);
    }

    /// <returns>
    /// The marked months, whether the last approved month is read (from another sheet of it, or as a later month), and the later months that are read.
    /// </returns>
    private static async Task<(IReadOnlyList<Live> Months, bool ReadsLast, int ReadsLater)> CompareAsync(
        EcrDbContext db, long documentId, List<Target> targets, SinceApproval since, IReadOnlyDictionary<int, FormulasOfVersion>? formulas,
        MonthColumnCodes monthCodes, IMetadataCache? metadata, IColumnRenameMap? columnRenames, IMonthColumnRouter? router, CancellationToken ct)
    {
        var same = SameColumns.None;
        object[] Window() =>
        [
            new SqlParameter("@document", documentId),
            new SqlParameter("@targets", JsonSerializer.Serialize(targets.Select((t, n) => new
            {
                N = n, t.PeriodKey, t.Since, t.CalculationsSince, Month = CalculationMark.MonthOf(t.PeriodKey),
                RunFrom = CalculationMark.StartOf(t.Since, -1), RunTo = CalculationMark.StartOf(t.Since, 1),
            }))),
            new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) },
            new SqlParameter("@calculationsSince", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.CalculationsSince) },
            new SqlParameter("@rows", WindowRows),
            new SqlParameter("@later", targets.Exists(t => t.ReadsLater)),
            new SqlParameter("@typed", targets.Aggregate(0, (months, t) => months | t.TypedMonths)),
            new SqlParameter("@common", JsonSerializer.Serialize(same.Common.Select(c => new { C = c.Key, K = c.Value }))),
        ];

        var written = (await db.Database.SqlQueryRaw<int>(ColumnsSql, Window()).ToListAsync(ct).ConfigureAwait(false)).Order().ToList();
        var numbers = since.Numbers is null
            ? []
            : await MonthNumbers.ReadAsync(db, documentId, [.. targets.Select(t => t.CalculationsSince).Distinct()], ct).ConfigureAwait(false);
        var rows = since.Rows.Count == 0 ? [] : await RowsAsync(db, documentId, targets, ct).ConfigureAwait(false);
        if (written.Count == 0 && numbers.Count == 0 && rows.Count == 0 && since.Versions is null)
        {
            // What the sheets read was not looked at: the next record of the last month or of a later one asks again.
            return ([], true, ~0);
        }

        // Which of the written columns each approved sheet may read; column 0: the sheet reads an earlier month at all. SameMonth: the
        // column is on another sheet, so its value in the approved month itself counts too.
        var runtime = new ScriptRuntimeStore(db);
        var withoutMethodology = await VersionsWithoutMethodologyAsync(db, targets, ct).ConfigureAwait(false);
        var edges = targets.TrueForAll(t => withoutMethodology.Contains(t.TemplateVersionId))
            ? []
            : await runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
        var routed = targets.Exists(t => t.FormulaMonths != 0)
                     && (await SharedMonthColumns.RoutedAsync(router, [documentId], ct).ConfigureAwait(false)).Contains(documentId);
        var formulaReads = new FormulaPairs();
        var versions = new Dictionary<int, VersionReads>();
        var sheets = new Dictionary<(int, int, int), List<(int Column, bool SameMonth, bool OtherRows)>>();
        var pairs = new List<object>();
        var marks = new List<Live>();
        var rowReads = new Dictionary<(int Version, int Sheet, int Month, int Table), bool>();
        var approvals = written.Count == 0 && rows.Count == 0
            ? RowApprovals.None
            : await YearApprovalsAsync(db, documentId, targets, router, ct).ConfigureAwait(false);
        var lateColumns = written.Count == 0 && numbers.Count == 0
            ? new LateColumns([])
            : await LateColumnsAsync(db, documentId, targets, ct).ConfigureAwait(false);
        var lastMonths = targets.GroupBy(t => t.PeriodKey / 100).Select(y => y.Max(t => t.PeriodKey)).ToHashSet();
        var readsLast = false;
        var readsLater = 0;
        foreach (var id in targets.Select(t => t.TemplateVersionId).Distinct())
        {
            versions[id] = withoutMethodology.Contains(id) && metadata is not null
                ? StructureOf(await metadata.GetAsync(id, ct).ConfigureAwait(false))
                : await VersionAsync(db, id, documentId, monthCodes, edges, ct).ConfigureAwait(false);
        }

        same = await SameColumnsAsync(db, documentId, versions, written.Union(numbers.Select(c => c.ColumnDefId)), metadata, columnRenames, ct)
            .ConfigureAwait(false);
        written = [.. written.Select(same.Of).Distinct().Order()];
        numbers = [.. numbers.Select(c => c with { ColumnDefId = same.Of(c.ColumnDefId) })];

        var newVersions = since.Versions is null || versions.Values.All(v => v.Bound.Count == 0)
            ? null
            : await VersionsAsync(db, documentId, targets, versions, ct).ConfigureAwait(false);
        for (var n = 0; n < targets.Count; n++)
        {
            var target = targets[n];
            var version = versions[target.TemplateVersionId];
            var isCopy = target.SheetCopyId is not null;
            if (!isCopy && newVersions?.Of(target, version) is { Count: > 0 } changed)
            {
                marks.Add(new Live(target.PeriodKey, changed.Min(c => c.PublishedAt), changed));
            }

            if (!isCopy && await RowsReadAsync(db, runtime, edges, version, target, rows, approvals, formulas?.GetValueOrDefault(target.TemplateVersionId), rowReads, ct)
                    .ConfigureAwait(false)
                is { } rowsSince)
            {
                marks.Add(new Live(target.PeriodKey, rowsSince));
            }

            if (target.FormulaMonths != 0 && formulas?.GetValueOrDefault(target.TemplateVersionId) is { } ofFormulas)
            {
                var months = ofFormulas.MonthsOf(target, routed);
                readsLater |= months;
                readsLast |= lastMonths.Any(m => m / 100 == target.PeriodKey / 100 && (months & (1 << (m % 100))) != 0);
                if (written.Contains(0))
                {
                    formulaReads.AddMonths(n, ofFormulas.MonthsOfAnyRecord(target, routed));
                }

                foreach (var column in written.Where(c => c != 0))
                {
                    var own = same.In(target.TemplateVersionId, column);
                    if (!lateColumns.IsOlderThanRead(target, own))
                    {
                        formulaReads.Add(
                            n, column, target, ofFormulas.Of(target.SheetDefId, own), routed, RowMarkOf(version, own, target.PeriodKey, approvals),
                            TableWithRowsByMonth(version, own, same.ByMonth.Contains(column), approvals) is not null);
                    }
                }

                if (RowsGone(ofFormulas, version, target, rows, approvals, routed) is { } gone)
                {
                    marks.Add(new Live(target.PeriodKey, gone));
                }
            }

            if (isCopy)
            {
                continue; // The rest is what methodologies read.
            }

            var month = version.MonthThatCounts(target.SheetDefId, target.PeriodKey);
            if (!sheets.TryGetValue((target.TemplateVersionId, target.SheetDefId, month), out var read))
            {
                sheets[(target.TemplateVersionId, target.SheetDefId, month)] = read = [];
                if (await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, month, [.. version.Columns.Select(c => c.Id)], ct)
                        .ConfigureAwait(false))
                {
                    var ownTables = version.Tables.Where(t => t.SheetDefId == target.SheetDefId).Select(t => t.Id).ToHashSet();
                    var elsewhere = version.Columns.Where(c => !ownTables.Contains(c.TableDefId)).Select(c => c.Id).ToHashSet();
                    var inRows = version.Columns.Where(c => ownTables.Contains(c.TableDefId) && version.TablesWithRowMonths.Contains(c.TableDefId))
                        .Select(c => c.Id)
                        .ToHashSet();
                    read.Add((
                        0, await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, month, elsewhere, ct).ConfigureAwait(false),
                        await ReadsRowsAsync(runtime, edges, version, target.SheetDefId, inRows, ct).ConfigureAwait(false)));
                    foreach (var column in written.Union(numbers.Select(c => c.ColumnDefId)).Where(c => c != 0))
                    {
                        var own = same.In(target.TemplateVersionId, column);
                        if (await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, month, [own], ct).ConfigureAwait(false))
                        {
                            read.Add((
                                column, elsewhere.Contains(own),
                                inRows.Contains(own)
                                && await ReadsRowsAsync(runtime, edges, version, target.SheetDefId, [own], ct).ConfigureAwait(false)));
                        }
                    }
                }
            }

            readsLast |= lastMonths.Contains(target.PeriodKey) && read.Exists(c => c.Column == 0 && (c.SameMonth || c.OtherRows));
            var ofNumbers = numbers.Count == 0 ? [] : MonthNumbers.Differ(numbers, target.CalculationsSince, target.PeriodKey);
            foreach (var (column, sameMonth, otherRows) in read)
            {
                var own = same.In(target.TemplateVersionId, column);
                if (lateColumns.IsOlder(target, own))
                {
                    continue;
                }

                // A row that only its own month has: the value counts where that month is the approved one.
                var ownMonth = TableWithRowsByMonth(version, own, same.ByMonth.Contains(column), approvals) is { } byMonth
                               && !await SeesOtherMonthsAsync(
                                       runtime, edges, version, formulas?.GetValueOrDefault(target.TemplateVersionId), target, byMonth, [own], ct)
                                   .ConfigureAwait(false);
                var later = target.OtherMonths && !ownMonth
                    ? await LaterAsync(db, runtime, edges, version, target, own, ct).ConfigureAwait(false)
                    : 0;
                readsLater |= later;
                readsLast |= lastMonths.Any(m => m / 100 == target.PeriodKey / 100 && (later & (1 << (m % 100))) != 0);
                pairs.Add(new
                {
                    N = n, C = column, S = sameMonth, L = later, R = otherRows, M = RowMarkOf(version, own, target.PeriodKey, approvals),
                    T = version.Columns.Find(c => c.Id == own)?.TableDefId ?? 0, O = ownMonth,
                });
                marks.AddRange(ofNumbers
                    .Where(c => c.ColumnDefId == column && c.PeriodKey / 100 == target.PeriodKey / 100
                                && ((c.PeriodKey < target.PeriodKey && !ownMonth) || (c.PeriodKey == target.PeriodKey && sameMonth)
                                    || (c.PeriodKey > target.PeriodKey && (later & (1 << (c.PeriodKey % 100))) != 0)))
                    .Select(c => new Live(target.PeriodKey, c.At)));
            }
        }

        if (written.Count > 0 && (pairs.Count > 0 || formulaReads.Any))
        {
            marks.AddRange((await db.Database
                    .SqlQueryRaw<Differs>(
                        formulaReads.Any ? DiffersWithFormulasSql : DiffersSql,
                        [
                            .. Window(), .. formulaReads.Parameters(), new SqlParameter("@columns", JsonSerializer.Serialize(pairs)),
                            new SqlParameter("@rowMonths", JsonSerializer.Serialize(
                                versions.Values.SelectMany(v => v.RowMonths).Select(r => new { R = r.Key, M = (int)r.Value }))),
                        ])
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .Select(h => new Live(targets[h.N].PeriodKey, h.Since)));
        }

        return (
            [
                .. marks
                    .GroupBy(m => m.PeriodKey)
                    .Select(g => new Live(g.Key, g.Min(m => m.Since), Cause: CauseOf([.. g])))
                    .OrderBy(m => m.PeriodKey),
            ],
            readsLast,
            readsLater);
    }

    /// <summary>What a template version and the methodologies bound to it read; loaded once for all its sheets.</summary>
    internal sealed record VersionReads(
        List<TableDef> Tables,
        List<ColumnDef> Columns,
        List<RecalculationJob.OwnerReaderBinding> Bound,
        Dictionary<int, RecalculationJob.ScriptFieldReads> Fields,
        Dictionary<int, IReadOnlyList<string>> Names)
    {
        /// <summary>The month of a row of a table that holds its months in rows, by <c>cfg.RowDef.Id</c>.</summary>
        public Dictionary<int, byte> RowMonths { get; init; } = [];

        /// <summary>The tables of <see cref="RowMonths"/>.</summary>
        public HashSet<int> TablesWithRowMonths { get; init; } = [];

        private readonly HashSet<int> _sheetsWithNumbersOfOneMonth =
            [.. Tables.Where(t => Bound.Exists(b => b.TableDefId == t.Id && b.OnlyMonth is not null)).Select(t => t.SheetDefId)];

        /// <summary>The month to ask <see cref="ReadsChangedAsync"/> for; 0 - every month of the sheet has the same answer.</summary>
        /// <param name="sheetDefId">Sheet.</param>
        /// <param name="periodKey">Its month.</param>
        public int MonthThatCounts(int sheetDefId, int periodKey)
            => _sheetsWithNumbersOfOneMonth.Contains(sheetDefId) ? new PeriodKey(periodKey).Sequence : 0;

        /// <summary>Methodologies that read a table by name, per set of tables.</summary>
        public Dictionary<string, IReadOnlyList<ReadTableReader>> Readers { get; } = new(StringComparer.Ordinal);

        /// <summary>Where the numbers made of a table with rows of each month go to (<see cref="MadeOutsideAsync"/>), by the changed columns.</summary>
        public Dictionary<string, IReadOnlyList<ColumnDef>?> MadeOutside { get; } = new(StringComparer.Ordinal);

        /// <summary>The columns a bound methodology takes from a table it reads by name; <c>null</c> - not known.</summary>
        public Dictionary<(int MethodologyId, string TableCode), IReadOnlySet<string>?> TableColumns { get; } = [];

        /// <summary>For which months the scripts read a column, by methodology; asked for only if one may read a later month.</summary>
        public Dictionary<int, Dictionary<string, MonthIndexes>?>? Indexes { get; set; }
    }

    /// <param name="db">Context.</param>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="documentId">Document; <c>null</c> - not known, so every number counts in every month.</param>
    /// <param name="monthCodes">Names of months in columns.</param>
    /// <param name="edges">Which methodology depends on which.</param>
    /// <param name="ct">Cancellation token.</param>
    private static async Task<VersionReads> VersionAsync(
        EcrDbContext db, int templateVersionId, long? documentId, MonthColumnCodes monthCodes, IReadOnlyList<MethodologyEdge> edges,
        CancellationToken ct)
    {
        var tables = await db.TableDefs
            .AsNoTracking()
            .Include(t => t.Columns)
            .Where(t => !t.IsDeleted && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == templateVersionId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var tableIds = tables.Select(t => t.Id).ToList();
        var copied = MonthColumnReads.CopiedSheets(db, documentId ?? 0);
        var bindings = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && tableIds.Contains(b.TableDefId))
            .Select(b => new
            {
                b.TableDefId,
                b.ColumnDefId,
                b.MethodologyId,
                OnePage = documentId != null
                          && db.TemplateVersions.Any(v => v.Id == templateVersionId && v.Layout == Domain.Enums.TemplateLayout.YearWithMonthColumns)
                          && !db.TableDefs.Any(t => t.Id == b.TableDefId && copied.Contains(t.SheetDefId)),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var fields = await RecalculationJob
            .ScriptFieldReadsAsync(
                db, RecalculationJob.DefaultReadFieldsCap, [.. bindings.Select(b => b.MethodologyId).Distinct()], ct)
            .ConfigureAwait(false);
        var bound = MonthColumnReads.Bound(
            bindings.Select(b => (b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OnePage)), tables, fields, edges);
        var links = (await db.MonthInputAliases
                .AsNoTracking()
                .Where(a => tableIds.Contains(a.TableDefId))
                .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(a => a.TableDefId, a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId));
        var columns = tables.SelectMany(t => t.Columns).ToList();
        var names = columns.ToDictionary(c => c.Id, c => new MonthColumnNames(links[c.TableDefId], monthCodes).NamesOf(c));
        var (rowMonths, tablesWithRowMonths) = await RowMonthsAsync(db, tables, ct).ConfigureAwait(false);
        return new VersionReads(tables, columns, bound, fields, names) { RowMonths = rowMonths, TablesWithRowMonths = tablesWithRowMonths };
    }

    /// <summary>
    /// Whether a methodology bound on the sheet may read, from an earlier month or from another sheet, one of the changed values or a number made of one: a table it
    /// reads by name, a source methodology, or a field of its own table. A script whose reads are not known counts as reading it.
    /// </summary>
    /// <remarks>
    /// <c>month</c>: the month the sheet was approved for, 0 - any (<see cref="VersionReads.MonthThatCounts"/>). What it doesn't show is not its number.
    /// Numbers of methodologies are not compared. A methodology that reads a changed column, of any month, makes its own columns changed too, so
    /// that a month which reads only its numbers is still named.
    /// </remarks>
    private static async Task<bool> ReadsChangedAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, int sheetDefId, int month, HashSet<int> changed,
        CancellationToken ct)
    {
        var sheetTables = version.Tables.Where(t => t.SheetDefId == sheetDefId).Select(t => t.Id).ToHashSet();
        var onSheet = version.Bound.Where(b => sheetTables.Contains(b.TableDefId) && (month == 0 || WorksIn(b, month))).ToList();
        if (onSheet.Count == 0)
        {
            return false;
        }

        return await ReachAsync(runtime, edges, version, changed, ct).ConfigureAwait(false) is { } reach
               && onSheet.Any(b => reach.Readers.Contains(b.MethodologyId) || reach.Consumers.Contains(b.MethodologyId)
                                   || reach.Columns.Exists(c => c.TableDefId == b.TableDefId
                                                                && (version.Fields.TryGetValue(b.MethodologyId, out var reads)
                                                                    ? reads.ReadsForeign(c, version.Names[c.Id], b.OnlyMonth)
                                                                    : !c.IsMonthColumn)));
    }

    /// <summary>What a change reaches.</summary>
    /// <param name="Columns">The changed columns and those made of them.</param>
    /// <param name="Readers">Bound methodologies that read one of them by the name of its table.</param>
    /// <param name="Consumers">Methodologies that take the results of a methodology that fills one of them.</param>
    private sealed record Reach(List<ColumnDef> Columns, HashSet<int> Readers, HashSet<int> Consumers);

    /// <summary>Everything made of the changed columns, step by step; <c>null</c> - the version has none of them.</summary>
    private static async Task<Reach?> ReachAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, HashSet<int> changed, CancellationToken ct)
    {
        var affected = version.Columns.Where(c => changed.Contains(c.Id)).Select(c => c.Id).ToHashSet();
        if (affected.Count == 0)
        {
            return null;
        }

        bool IsMadeOf(RecalculationJob.OwnerReaderBinding binding, ColumnDef column)
            => !version.Fields.TryGetValue(binding.MethodologyId, out var reads)
               || reads.Reads(column, version.Names[column.Id], binding.OnlyMonth);

        while (true)
        {
            var current = version.Columns.Where(c => affected.Contains(c.Id)).ToList();
            var currentTables = current.Select(c => c.TableDefId).ToHashSet();
            var codeOf = version.Tables.Where(t => currentTables.Contains(t.Id)).ToDictionary(t => t.Id, t => t.Code);
            string[] codes = [.. codeOf.Values.Distinct().Order(StringComparer.Ordinal)];
            var ofTables = await ReadersOfTablesAsync(runtime, version, codes, ct).ConfigureAwait(false);
            var readers = await ReadersOfAsync(
                    runtime, version, ofTables, current.ToLookup(c => codeOf[c.TableDefId], StringComparer.OrdinalIgnoreCase), ct)
                .ConfigureAwait(false);

            var producers = version.Bound.Where(b => affected.Contains(b.ColumnDefId)).Select(b => b.MethodologyId).ToHashSet();
            var consumers = edges.Where(e => producers.Contains(e.ToMethodologyId)).Select(e => e.FromMethodologyId).ToHashSet();

            var next = version.Bound
                .Where(b => !affected.Contains(b.ColumnDefId)
                            && (readers.Contains(b.MethodologyId) || consumers.Contains(b.MethodologyId)
                                || current.Exists(c => c.TableDefId == b.TableDefId && IsMadeOf(b, c))))
                .Select(b => b.ColumnDefId)
                .ToList();
            if (next.Count == 0)
            {
                return new Reach(current, readers, consumers);
            }

            affected.UnionWith(next);
        }
    }

    /// <summary>
    /// F338.1: the bound methodologies that take one of the columns from a table they read by name. A script whose columns are not known takes any.
    /// </summary>
    private static async Task<HashSet<int>> ReadersOfAsync(
        ScriptRuntimeStore runtime, VersionReads version, IReadOnlyList<ReadTableReader> ofTables, ILookup<string, ColumnDef> columns, CancellationToken ct)
    {
        var bound = version.Bound.Select(b => b.MethodologyId).ToHashSet();
        var readers = ofTables.Where(r => bound.Contains(r.MethodologyId)).ToList();
        var known = version.TableColumns.Keys.Select(k => k.MethodologyId).ToHashSet();
        var missing = readers.Select(r => r.MethodologyId).Where(id => !known.Contains(id)).Distinct().ToList();
        if (missing.Count > 0)
        {
            foreach (var (table, taken) in await runtime.GetTableColumnsAsync(missing, ct).ConfigureAwait(false))
            {
                version.TableColumns[table] = taken;
            }
        }

        return
        [
            .. readers
                .Where(r => version.TableColumns.GetValueOrDefault((r.MethodologyId, r.TableCode.ToUpperInvariant())) is not { } taken
                            || columns[r.TableCode].Any(c => taken.Contains(c.Code) || version.Names[c.Id].Any(taken.Contains)))
                .Select(r => r.MethodologyId),
        ];
    }
}
