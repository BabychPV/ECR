// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Formulas.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// F210: what the formulas of an approved sheet read of other months of the year. Which months: the rule of the calculation itself
/// (<see cref="CrossPeriodReaders"/>). What was changed: the comparison of the methodologies, in the same command.
/// </content>
/// <remarks>
/// Not marked: an approved month whose total of the year became another one, or whose number is made of such a total (<see cref="YearTotals"/>: the
/// total belongs to the year, not to the month), and a value of another sheet of the same month, also one that was calculated from another month:
/// the pass of the formulas works that number out and marks it itself, for the original and for each copy (<c>ApprovedMonthMarks</c>).
/// <para>
/// A number that a person typed over such a total does mark, however many records follow it. Whether the approved number was a typed one is read from
/// the journal: where its record has gone to the archive, a number typed again and taken away marks nothing.
/// </para>
/// <para>
/// A mark too many: a table with its months in rows and in columns (a cell counts for the month of its row and for the one of its column), and a table
/// where only some rows have a month (a total over it does not count as one).
/// </para>
/// </remarks>
internal static partial class ApprovedReadsMark
{
    private const string FormulasKind = "approved-formula-reads";

    /// <summary>A column of which more rows than this are read by name counts as read in every row: a mark too many, never one that is missing.</summary>
    private const int NamedRows = 500;

    private const int MonthsOfYear = 12;

    /// <summary>
    /// What the formulas read, for the approvals of the sheets that read another month. Months: bit m for the record of month m. SheetCopyId: the copy
    /// whose rows are read, 0 - the original. RowSet: the rows that are read by name, NULL - any. Typed: a total of the year, only what a person
    /// typed over it counts.
    /// </summary>
    private const string FormulaReadsSql =
        """
        DECLARE @f TABLE (N int NOT NULL, ColumnDefId int NOT NULL, Months int NOT NULL, SheetCopyId bigint NOT NULL, RowSet int NULL,
                          RowMark bigint NULL, TableDefId int NOT NULL, Typed bit NOT NULL, PRIMARY KEY (N, ColumnDefId, Typed));
        INSERT INTO @f (N, ColumnDefId, Months, SheetCopyId, RowSet, RowMark, TableDefId, Typed)
        SELECT N, C, M, Y, S, R, T, E FROM OPENJSON(@formulas) WITH (N int, C int, M int, Y bigint, S int, R bigint, T int, E bit);

        DECLARE @named TABLE (RowSet int NOT NULL, RowKey nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (RowSet, RowKey));
        INSERT INTO @named (RowSet, RowKey)
        SELECT DISTINCT S, K COLLATE DATABASE_DEFAULT FROM OPENJSON(@formulaRows) WITH (S int, K nvarchar(100));
        """
        + ColumnsReadSql + "@f" + ColumnsReadEndSql + "\n" + TypedReadSql;

    /// <summary>
    /// The records that typed a value over a calculated one or took it away (<c>@h</c>), each with the record of people before it. Usually there are few.
    /// </summary>
    private const string TypedReadSql =
        """

        DECLARE @h TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL,
                          TakenAway bit NOT NULL, HandBefore datetime2(3) NULL, OriginBefore nvarchar(32) NULL,
                          PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id));
        INSERT INTO @h (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id, TakenAway, HandBefore, OriginBefore)
        SELECT x.PeriodKey, x.TableRowId, x.ColumnDefId, x.ChangedAt, x.Id,
        """
        + " CASE WHEN x.Origin = N'" + CellChangeOrigins.FormulaRestored + "' THEN 1 ELSE 0 END, x.HandBefore, x.OriginBefore\n"
        + """
          FROM (SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, w.ChangedAt, w.Id, w.Origin,
                       LAG(w.ChangedAt) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId ORDER BY w.ChangedAt, w.Id) AS HandBefore,
                       LAG(w.Origin) OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId ORDER BY w.ChangedAt, w.Id) AS OriginBefore
                  FROM @w AS w
                 WHERE w.Origin NOT IN (
        """
        + CellChangeOrigins.NotInputOriginsSql + ")) AS x\n"
        + "         WHERE x.Origin IN (N'" + CellChangeOrigins.FormulaOverride + "', N'" + CellChangeOrigins.FormulaRestored + "')\nOPTION (RECOMPILE);";

    /// <summary>
    /// The end of the window (<see cref="WindowSql"/>): in a month with more records than it holds, all records of the cells that a person typed over a total
    /// or took such a number away from. Without them a calculation, which writes thousands, would hide the number; to count the month as changed instead
    /// would mark after every calculation. They are few, and their origin stands in the index of the month, so only their own cells are looked up.
    /// </summary>
    private const string TypedOlderSql =
        """
        IF @typed <> 0
        INSERT INTO @w (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id, Origin, Was, IsNow, RunMonth, RunStart, Older)
        SELECT z.PeriodKey, z.TableRowId, ISNULL(e.K, z.ColumnDefId), z.ChangedAt, z.Id, z.Origin, z.OldValue, z.NewValue,
               SUBSTRING(q.Mark, 2, 1), SUBSTRING(q.Mark, 3, 8), 1
          FROM (SELECT DISTINCT m.PeriodKey, x.TableRowId, x.ColumnDefId
                  FROM (SELECT PeriodKey FROM @w WHERE @typed & POWER(2, PeriodKey % 100) <> 0 GROUP BY PeriodKey HAVING COUNT(*) > @rows) AS m
                 CROSS APPLY (SELECT i.ChangedAt, i.Id
                                FROM aud.CellChange AS i WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                               WHERE i.DocumentId = @document AND i.PeriodKey = m.PeriodKey AND i.ChangedAt > @since
                                 AND i.Origin IN (N'
        """
        + CellChangeOrigins.FormulaOverride + "', N'" + CellChangeOrigins.FormulaRestored + "')) AS c\n"
        + """
                  JOIN aud.CellChange AS x ON x.ChangedAt = c.ChangedAt AND x.Id = c.Id) AS s
          JOIN aud.CellChange AS z WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
            ON z.DocumentId = @document AND z.TableRowId = s.TableRowId AND z.ColumnDefId = s.ColumnDefId AND z.ChangedAt > @since AND z.PeriodKey = s.PeriodKey
          LEFT JOIN @same AS e ON e.C = z.ColumnDefId
         CROSS APPLY (SELECT CASE WHEN z.Origin = N'
        """
        + CellChangeOrigins.Recalculation + "' AND z.CorrelationId LIKE N'" + CalculationMark.Pattern + "' THEN z.CorrelationId END AS Mark) AS q\n"
        + " WHERE (z.ChangedAt > @calculationsSince OR z.Origin NOT IN (" + CellChangeOrigins.NotInputOriginsSql + "))\n"
        + """
           AND NOT EXISTS (SELECT 1 FROM @w AS w
                            WHERE w.PeriodKey = z.PeriodKey AND w.TableRowId = z.TableRowId AND w.ColumnDefId = ISNULL(e.K, z.ColumnDefId)
                              AND w.ChangedAt = z.ChangedAt AND w.Id = z.Id)
        OPTION (RECOMPILE, LOOP JOIN);

        """;

    /// <summary>
    /// Of a total: the value is a typed one, or a typed one was approved and is taken away. No calculation writes over a typed value, so the first record
    /// after the approval that is not of one tells what was approved (<see cref="TypedReadSql"/>): taken away - a typed number. Typed - either; then the
    /// last such record before the approval tells it, by the key of the cell where the window does not hold it. That is asked only for a cell where a
    /// number was typed and taken away since.
    /// </summary>
    private const string TypedSql =
        """
                  AND (k.Typed = 0 OR v.LastTyped = 1
                       OR EXISTS (
                          SELECT 1
                            FROM @h AS h
                           WHERE h.PeriodKey = v.PeriodKey AND h.TableRowId = v.TableRowId AND h.ColumnDefId = v.ColumnDefId
                             AND h.ChangedAt > t.Since AND (h.HandBefore IS NULL OR h.HandBefore <= t.Since)
        """
        + "\n                     AND (h.TakenAway = 1 OR N'" + CellChangeOrigins.FormulaOverride + "' = ISNULL(h.OriginBefore, (\n"
        + """
                                  SELECT TOP (1) b.Origin
                                    FROM (SELECT v.ColumnDefId AS C UNION SELECT o.C FROM @same AS o WHERE o.K = v.ColumnDefId) AS n
                                   CROSS APPLY (SELECT TOP (1) j.Origin, j.ChangedAt, j.Id
                                                  FROM aud.CellChange AS j WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                                 WHERE j.DocumentId = @document AND j.TableRowId = v.TableRowId AND j.ColumnDefId = n.C
                                                   AND j.PeriodKey = v.PeriodKey AND j.ChangedAt <= t.Since
        """
        + "\n                                           AND j.Origin NOT IN (" + CellChangeOrigins.NotInputOriginsSql + ")\n"
        + """
                                                 ORDER BY j.ChangedAt DESC, j.Id DESC) AS b
                                   ORDER BY b.ChangedAt DESC, b.Id DESC)))))
        """;

    /// <summary>
    /// As <see cref="DiffersSelectSql"/>, for the formulas: only the months they read, and only the rows. A row that is gone counts, nothing tells
    /// its name any more.
    /// </summary>
    private const string FormulaDiffersSql =
        """
        UNION ALL
        SELECT t.N, h.Since
          FROM @t AS t
         CROSS APPLY (
               SELECT TOP (1) v.Since
                 FROM @f AS k
                INNER HASH JOIN
        """
        + "\n" + ChangedCellsSql + "\n"
        + """
                WHERE k.N = t.N AND v.PeriodKey / 100 = t.PeriodKey / 100 AND k.Months & POWER(2, v.PeriodKey % 100) <> 0
                  AND NOT EXISTS (SELECT 1
                                    FROM doc.TableRow AS r WITH (FORCESEEK)
                                    JOIN doc.TableInstance AS i WITH (FORCESEEK) ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                                   WHERE r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
                                     AND (ISNULL(i.SheetCopyId, 0) <> k.SheetCopyId
                                          OR (k.RowSet IS NOT NULL
                                              AND NOT EXISTS (SELECT 1 FROM @named AS x WHERE x.RowSet = k.RowSet AND x.RowKey = r.RowKey))))
        """
        + "\n" + TypedSql
        + "\n" + LateRowSql + "\n"
        + """
                ORDER BY v.Since
               ) AS h
        UNION ALL
        SELECT t.N, t.Since
          FROM @t AS t
          JOIN @f AS k ON k.N = t.N AND k.ColumnDefId = 0
         WHERE EXISTS (SELECT 1 FROM @o AS o
                        WHERE o.PeriodKey / 100 = t.PeriodKey / 100 AND k.Months & POWER(2, o.PeriodKey % 100) <> 0
                          AND o.Oldest > t.CalculationsSince)
        """;

    /// <summary>
    /// What the formulas read, by template version of the approved sheets; empty - nothing is approved, <c>null</c> - not known without the versions.
    /// One command. The rest is kept with the version (<see cref="IMetadataCache.GetDerivedAsync{T}"/>): the graph of the formulas, which the calculation
    /// of an edit needs too, is read once for each revision.
    /// </summary>
    private static async Task<IReadOnlyDictionary<int, FormulasOfVersion>?> FormulasAsync(
        EcrDbContext db, long documentId, IMetadataCache? metadata, IMonthColumnRouter? router, CancellationToken ct)
    {
        if (metadata is null)
        {
            return null;
        }

        var versions = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.DocumentId == documentId && a.Status == DocumentStatus.Approved)
            .Join(db.SheetDefs, a => a.SheetDefId, s => s.Id, (a, s) => new
            {
                Id = s.TemplateVersionId,
                ByMonths = db.Documents.Any(d => d.Id == a.DocumentId
                                                   && db.Projects.Any(p => p.Id == d.ProjectId && p.PeriodKind == PeriodKind.Monthly)),
            })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var formulas = new Dictionary<int, FormulasOfVersion>();
        foreach (var version in versions)
        {
            formulas[version.Id] = await FormulasOfAsync(db, version.Id, version.ByMonths, metadata, router, ct).ConfigureAwait(false);
        }

        return formulas;
    }

    /// <summary>What the formulas of one version read, kept with the version.</summary>
    /// <param name="db">Context.</param>
    /// <param name="versionId">Template version.</param>
    /// <param name="ofYear">C06: nothing is kept once a year in a project that does not go by months, and the number of its period is no month.</param>
    /// <param name="metadata">The versions of the template.</param>
    /// <param name="router">Router of the columns.</param>
    /// <param name="ct">Cancellation token.</param>
    private static Task<FormulasOfVersion> FormulasOfAsync(
        EcrDbContext db, int versionId, bool ofYear, IMetadataCache metadata, IMonthColumnRouter? router, CancellationToken ct)
    {
        // The setting says which columns are kept once a year, so what was made without it is not the answer with it.
        var kind = router is { AllVersions: true } ? FormulasKind + "-setting" : FormulasKind;
        var graph = new TemplateVersionStore(db, metadata);
        return metadata.GetDerivedAsync(
            versionId,
            ofYear ? kind : kind + "-periods",
            async token =>
            {
                var snapshot = await metadata.GetAsync(versionId, token).ConfigureAwait(false);
                return FormulasOfVersion.Of(
                    snapshot,
                    await graph.ListFormulaDependenciesAsync(versionId, token).ConfigureAwait(false),
                    snapshot.HasActiveRollupOrCheck ? await graph.ListTableRelationsAsync(versionId, token).ConfigureAwait(false) : [],
                    router,
                    ofYear);
            },
            ct);
    }

    /// <summary>
    /// The versions of the targets that have no methodology at all: nothing of one is read for them. Asked only if a target reads by a formula;
    /// otherwise every target has a methodology.
    /// </summary>
    private static async Task<HashSet<int>> VersionsWithoutMethodologyAsync(EcrDbContext db, List<Target> targets, CancellationToken ct)
    {
        if (!targets.Exists(t => t.FormulaMonths != 0))
        {
            return [];
        }

        var versions = targets.Select(t => t.TemplateVersionId).Distinct().ToList();
        var bound = await db.SheetDefs
            .AsNoTracking()
            .Where(s => versions.Contains(s.TemplateVersionId)
                        && db.TableDefs.Any(t => t.SheetDefId == s.Id && db.CalculationBindings.Any(b => b.IsActive && b.TableDefId == t.Id)))
            .Select(s => s.TemplateVersionId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. versions.Except(bound)];
    }

    /// <summary>The structure of a version without a methodology, from memory.</summary>
    private static VersionReads StructureOf(TemplateVersionSnapshot snapshot)
    {
        var tables = snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToList();
        return new VersionReads(tables, [.. tables.SelectMany(t => t.Columns)], [], [], []);
    }

    /// <summary>
    /// When the first row that a formula of the approved sheet may read in another month was deleted; <c>null</c> - none. The deletion of a row leaves
    /// no record of its cells. A row that was added has records of its values, and one without values changes no number. A formula reads the tables of its
    /// own sheet in its own copy and those of another sheet in the original.
    /// </summary>
    private static DateTime? RowsGone(
        FormulasOfVersion formulas, VersionReads version, Target target, List<RowsChanged> rows, RowApprovals approvals, bool routed)
    {
        DateTime? first = null;
        foreach (var change in rows.Where(r => r.Was && r.Since == target.Since && r.PeriodKey / 100 == target.PeriodKey / 100 && !(r.At >= first)))
        {
            if (version.Tables.Find(t => t.Code == change.TableCode) is { } table
                && (change.PeriodKey != target.PeriodKey || table.SheetDefId != target.SheetDefId)
                && (change.SheetCopyId is not { } copy || copy == (table.SheetDefId == target.SheetDefId ? target.SheetCopyId ?? 0 : 0))
                && ShowsOtherRows(change, table, target.PeriodKey, approvals)
                && formulas.ReadsRows(target, table.Id, change.PeriodKey % 100, routed, change.ByMonth && KeepsRowsByMonth(table, approvals.IsOfYear(table))))
            {
                first = change.At;
            }
        }

        return first;
    }

    /// <summary>The page of an approved month as its formulas see it.</summary>
    /// <param name="Month">Number of the month.</param>
    /// <param name="IsCopy">A copy of the sheet: every month keeps its values itself.</param>
    /// <param name="Routed">The document is one of <see cref="SharedMonthColumns.RoutedAsync"/>.</param>
    private readonly record struct ReaderPage(int Month, bool IsCopy, bool Routed)
    {
        public static ReaderPage Of(Target target, bool routed) => new(target.PeriodKey % 100, target.SheetCopyId is not null, routed);
    }

    /// <summary>Where the rows of a table are to be found in another one.</summary>
    /// <param name="Tables">Tables whose rows are in a number elsewhere.</param>
    /// <param name="Made">What formulas and relations fill, by the table and the column they take it from; column 0 - any of the table.</param>
    /// <param name="Totals">Those of the filled columns that are totals of the year.</param>
    /// <param name="IsUnknown">There are formulas, and nothing says what any of them reads.</param>
    private sealed record RowsElsewhere(HashSet<int> Tables, ILookup<(int TableDefId, int ColumnDefId), int> Made, HashSet<int> Totals, bool IsUnknown);

    /// <summary>The columns that the formulas of a version read of another month, by the sheet of the formula. Only what may be read at all is kept.</summary>
    private sealed class FormulasOfVersion
    {
        private readonly Dictionary<int, Dictionary<int, ColumnRead>> _sheets;
        private readonly Dictionary<(int SheetDefId, ReaderPage Page), (int All, int Calculated, int Typed)> _months = [];

        private readonly RowsElsewhere _elsewhere;

        private FormulasOfVersion(Dictionary<int, Dictionary<int, ColumnRead>> sheets, RowsElsewhere elsewhere)
        {
            _elsewhere = elsewhere;
            _sheets = [];
            foreach (var (sheet, columns) in sheets)
            {
                var read = new Dictionary<int, ColumnRead>();
                foreach (var page in Pages())
                {
                    var (calculated, typed) = (0, 0);
                    foreach (var (id, column) in columns)
                    {
                        var (ofColumn, ofTyped) = (column.Months(page, typed: false), column.Months(page, typed: true));
                        if ((ofColumn | ofTyped) != 0)
                        {
                            calculated |= ofColumn;
                            typed |= ofTyped;
                            read[id] = column;
                        }
                    }

                    if ((calculated | typed) != 0)
                    {
                        _months[(sheet, page)] = (calculated | typed, calculated, typed);
                    }
                }

                if (read.Count > 0)
                {
                    _sheets[sheet] = read;
                }
            }
        }

        /// <summary>The sheets with a formula that reads another month.</summary>
        public List<int> Sheets => [.. _sheets.Keys];

        /// <summary>The months whose records count for an approved sheet, bit m for month m.</summary>
        public int MonthsOf(Target target, bool routed) => _months.GetValueOrDefault((target.SheetDefId, ReaderPage.Of(target, routed))).All;

        /// <summary>Those of which a record counts whoever wrote it: more records than were looked at mark the sheet.</summary>
        /// <remarks>
        /// Also for a table where each month has rows of its own, although a formula that reads its own month there reads nothing of an earlier one. The records
        /// that were not looked at don't say which version changed them, and in another version the months may share the rows of that table. So an approved
        /// month may get a mark too many when an earlier month has more than <see cref="WindowRows"/> records since the approval; it never misses one.
        /// </remarks>
        public int MonthsOfAnyRecord(Target target, bool routed)
            => _months.GetValueOrDefault((target.SheetDefId, ReaderPage.Of(target, routed))).Calculated;

        /// <summary>Those of which it reads a total that a person may type over.</summary>
        public int MonthsOfTyped(Target target, bool routed) => _months.GetValueOrDefault((target.SheetDefId, ReaderPage.Of(target, routed))).Typed;

        /// <summary>How the sheet reads the column; <c>null</c> - not of another month.</summary>
        public ColumnRead? Of(int sheetDefId, int columnDefId)
            => _sheets.TryGetValue(sheetDefId, out var columns) ? columns.GetValueOrDefault(columnDefId) : null;

        /// <summary>
        /// Whether the rows of the table are in a number elsewhere: a formula of another table reads it, or a formula reads it in another month. Also where
        /// that is not known: the version has formulas, and nothing says what they read. What a relation sums up: <see cref="MadeOf"/>.
        /// </summary>
        public bool IsReadOutside(int tableDefId) => _elsewhere.IsUnknown || _elsewhere.Tables.Contains(tableDefId);

        /// <summary>The columns that formulas and sums of relations fill from the column.</summary>
        public IEnumerable<int> MadeOf(ColumnDef column)
            => _elsewhere.Made[(column.TableDefId, column.Id)].Concat(_elsewhere.Made[(column.TableDefId, 0)]);

        /// <summary>A total of the year: no approved month is out of date for one (<see cref="YearTotals"/>).</summary>
        public bool IsTotalOfYear(int columnDefId) => _elsewhere.Totals.Contains(columnDefId);

        /// <summary>Whether a row of the table that is gone from the month may be missing in what the approved sheet reads.</summary>
        /// <param name="target">The approved sheet.</param>
        /// <param name="tableDefId">Table.</param>
        /// <param name="month">Month of the row.</param>
        /// <param name="routed">The document is one of <see cref="SharedMonthColumns.RoutedAsync"/>.</param>
        /// <param name="byMonth">Each month has rows of its own (<see cref="KeepsRowsByMonth"/>).</param>
        public bool ReadsRows(Target target, int tableDefId, int month, bool routed, bool byMonth)
        {
            var page = ReaderPage.Of(target, routed);
            return _sheets.TryGetValue(target.SheetDefId, out var columns)
                   && columns.Values.Any(c => c.TableDefId == tableDefId && c.Months(page, typed: false, byMonth) is var months and not 0
                                              && c.RowsOf(page, typed: false, byMonth) is null
                                              && ((c.IsShared(page) && !byMonth) || (months & (1 << month)) != 0));
        }

        public static FormulasOfVersion Of(
            TemplateVersionSnapshot snapshot, IReadOnlyList<FormulaDependency> dependencies, IReadOnlyList<TableRelationDef> relations,
            IMonthColumnRouter? router, bool mayBeOfYear)
        {
            var tables = snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToDictionary(t => t.Id);
            var formulas = tables.Values
                .SelectMany(t => t.Formulas.Where(f => f is { IsDeleted: false, IsSnapshot: false }))
                .ToDictionary(f => f.Id);
            var totals = YearTotals.Of(snapshot, dependencies);
            var cells = new FilledCells(snapshot, totals);
            var sheets = new Dictionary<int, Dictionary<int, ColumnRead>>();
            var readOutside = new HashSet<int>();
            var made = new HashSet<(int TableDefId, int ColumnDefId, int Into)>();
            foreach (var dependency in dependencies)
            {
                if (dependency.FormulaDefId is not { } formulaId || !formulas.TryGetValue(formulaId, out var formula)
                    || dependency.TableDefId is not { } tableId || !tables.TryGetValue(tableId, out var source))
                {
                    continue;
                }

                if (formula.TableDefId != tableId || dependency.PeriodOffset is not (null or 0))
                {
                    readOutside.Add(tableId);
                }

                foreach (var into in tables[formula.TableDefId].Columns.Where(c => formula.ColumnDefId is null || formula.ColumnDefId == c.Id))
                {
                    made.Add((tableId, dependency.ReadsWholeTable() ? 0 : dependency.ColumnDefId ?? 0, into.Id));
                }

                var sheet = tables[formula.TableDefId].SheetDefId;
                if (!sheets.TryGetValue(sheet, out var columns))
                {
                    sheets[sheet] = columns = [];
                }

                foreach (var column in source.Columns.Where(c => dependency.ReadsColumn(c.Id)))
                {
                    if (!columns.TryGetValue(column.Id, out var read))
                    {
                        columns[column.Id] = read = new ColumnRead(
                            column, source.SheetDefId == sheet, snapshot, router, mayBeOfYear && snapshot.YearLayout);
                    }

                    read.Add(cells.Read(formula, tables[formula.TableDefId], dependency, source, column), dependency.RowKey);
                }
            }

            foreach (var sum in relations.Where(r => r is { IsActive: true, RelationKind: TableRelationKind.Rollup }))
            {
                var code = RelationSpecParser.ParseRollup(sum.MapJson) is { IsOk: true, Value.TargetColumn: { } column } ? column : null;
                foreach (var into in tables.GetValueOrDefault(sum.TargetTableDefId)?.Columns.Where(c => code is null || c.Code == code) ?? [])
                {
                    made.Add((sum.SourceTableDefId, 0, into.Id));
                }
            }

            var ofMonths = tables.Values.Where(t => KeepsRowsByMonth(t, snapshot.YearLayout)).SelectMany(t => t.Columns).Select(c => c.Id).ToHashSet();
            var elsewhere = new RowsElsewhere(
                readOutside, made.ToLookup(m => (m.TableDefId, m.ColumnDefId), m => m.Into),
                [.. made.Select(m => m.Into).Distinct().Where(c => !ofMonths.Contains(c) && totals.IsRead(c, null))], formulas.Count > 0 && dependencies.Count == 0);
            var rows = new Dictionary<HashSet<string>, HashSet<string>>(HashSet<string>.CreateSetComparer());
            foreach (var read in sheets.Values.SelectMany(columns => columns.Values))
            {
                read.ShareRows(rows);
            }

            return new FormulasOfVersion(sheets, elsewhere);
        }

        /// <summary>Every month, the original and a copy, with the setting and without it.</summary>
        private static IEnumerable<ReaderPage> Pages()
            => Enumerable.Range(0, MonthsOfYear * 4).Select(i => new ReaderPage(1 + (i / 4), (i & 1) != 0, (i & 2) != 0));
    }

    /// <summary>How a formula reads a column.</summary>
    /// <param name="Readers">Year: the months whose cells the formula fills, bit m for month m; a cell of no month belongs to no approval.</param>
    /// <param name="OnPage">Where every month keeps its own cells: the formula fills one of them that is no total of the year.</param>
    /// <param name="Kind"><c>FormulaDependency.DependsOnKind</c>.</param>
    /// <param name="Offset"><c>FormulaDependency.PeriodOffset</c>.</param>
    /// <param name="Named">The formula names the column; <c>false</c> - it may be in the condition of the rows.</param>
    /// <param name="RowMonth">The month of the row that is read, 0 - rows of any month; <c>null</c> - the row has no month.</param>
    /// <param name="OfTotal">What is read is a total of the year.</param>
    /// <param name="MayBeTyped">And a person may type a number over it.</param>
    /// <param name="OnlyMonths">The months of the columns the formula fills, if it fills no column without a month; otherwise 0.</param>
    private readonly record struct Edge(
        int Readers, bool OnPage, byte Kind, short? Offset, bool Named, int? RowMonth, bool OfTotal, bool MayBeTyped, int OnlyMonths);

    /// <summary>The cells the formulas of a version fill: which month each belongs to.</summary>
    private sealed class FilledCells(TemplateVersionSnapshot snapshot, YearTotals totals)
    {
        private readonly Dictionary<int, Dictionary<int, byte>> _rowMonths = [];
        private readonly Dictionary<int, (int OfColumns, int OfRows, int Only)> _months = [];
        private readonly Dictionary<(int ColumnDefId, string? RowKey), (bool IsTotal, bool MayBeTyped)> _totals = [];

        /// <summary>The months of the rows of the table, by row; empty - the table does not hold its months in rows.</summary>
        private Dictionary<int, byte> RowMonthsOf(TableDef table)
        {
            if (!_rowMonths.TryGetValue(table.Id, out var months))
            {
                _rowMonths[table.Id] = months = [];
                if (RowMonths.Has(table))
                {
                    foreach (var row in table.Rows.Where(r => !r.IsDeleted))
                    {
                        if (RowMonths.Of(snapshot, table.Id, row.RowKeyValue) is { } month)
                        {
                            months[row.Id] = month;
                        }
                    }
                }
            }

            return months;
        }

        public Edge Read(FormulaDef formula, TableDef table, FormulaDependency dependency, TableDef source, ColumnDef column)
        {
            // A row of a month that reads its own row reads nothing of another month.
            var ownRow = dependency is { RowKey: null, FilterJson: null } && source.Id == table.Id;
            int? rowMonth = RowMonthsOf(source).Count == 0
                ? null
                : dependency.RowKey is { } key ? RowMonths.Of(snapshot, source.Id, key) : 0;
            if (!_months.TryGetValue(formula.Id, out var months))
            {
                var filled = MonthsOfColumns(formula, table).ToList();

                // Where each month has rows of its own, the page of every month has its own cell, also in the column of a month.
                _months[formula.Id] = months = KeepsRowsByMonth(table, snapshot.YearLayout)
                    ? (Bits(Enumerable.Range(1, MonthsOfYear)), 0, 0)
                    : (Bits(filled), Bits(MonthsOfRows(formula, table)), filled.Contains(0) ? 0 : Bits(filled));
            }

            if (!_totals.TryGetValue((column.Id, dependency.RowKey), out var total))
            {
                // Where each month has rows of its own, each has a number of its own too: no total of the year, whatever it adds up.
                var isTotal = !KeepsRowsByMonth(source, snapshot.YearLayout) && totals.IsRead(column.Id, dependency.RowKey);
                _totals[(column.Id, dependency.RowKey)] = total = (isTotal, isTotal && totals.MayBeTyped(column.Id, dependency.RowKey));
            }

            return new Edge(
                ownRow ? months.OfColumns : months.OfColumns | months.OfRows,
                OnPage: KeepsRowsByMonth(table, snapshot.YearLayout) || !totals.IsMadeBy(formula.Id),
                dependency.DependsOnKind,
                dependency.PeriodOffset,
                dependency.ColumnDefId == column.Id,
                rowMonth,
                total.IsTotal,
                total.MayBeTyped,
                months.Only);
        }

        private static int Bits(IEnumerable<int> months) => months.Aggregate(0, (bits, month) => month == 0 ? bits : bits | (1 << month));

        /// <summary>The month of each column the formula fills, 0 - a column without one.</summary>
        private static IEnumerable<int> MonthsOfColumns(FormulaDef formula, TableDef table)
            => table.Columns
                .Where(c => !c.IsDeleted && (formula.ColumnDefId is null || formula.ColumnDefId == c.Id))
                .Select(c => c is { IsMonthColumn: true, MonthNumber: { } month } ? (int)month : 0);

        private IEnumerable<int> MonthsOfRows(FormulaDef formula, TableDef table)
            => RowMonthsOf(table).Where(r => formula.RowDefId is null || formula.RowDefId == r.Key).Select(r => (int)r.Value);
    }

    /// <summary>A column that formulas of one sheet read.</summary>
    private sealed class ColumnRead(ColumnDef column, bool ownSheet, TemplateVersionSnapshot snapshot, IMonthColumnRouter? router, bool ofYear)
    {
        /// <summary>The rows of each way to read the column, by name; <c>null</c> - any row.</summary>
        private readonly Dictionary<Edge, HashSet<string>?> _edges = [];
        private readonly bool _ofYear = ofYear;
        private readonly bool _setting = router is { AllVersions: true };
        private readonly bool _shared = SharedMonthColumns.IsShared(router, ofYear, routed: false, snapshot, column);
        private readonly bool _sharedIfRouted = SharedMonthColumns.IsShared(router, ofYear, routed: true, snapshot, column);
        private readonly int? _month = column.IsMonthColumn ? column.MonthNumber : null;

        /// <summary>Table of the column.</summary>
        public int TableDefId { get; } = column.TableDefId;

        /// <summary>The column is on the sheet of the formula.</summary>
        public bool OwnSheet { get; } = ownSheet;

        public void Add(Edge edge, string? rowKey)
        {
            if (!_edges.TryGetValue(edge, out var rows))
            {
                _edges[edge] = rows = new HashSet<string>(StringComparer.Ordinal);
            }

            if (rowKey is null || rows is { Count: >= NamedRows })
            {
                _edges[edge] = null;
            }
            else
            {
                rows?.Add(rowKey);
            }
        }

        /// <summary>A sum over the same rows of many columns keeps their names once.</summary>
        /// <param name="known">The sets of the version so far.</param>
        public void ShareRows(Dictionary<HashSet<string>, HashSet<string>> known)
        {
            foreach (var (edge, rows) in _edges.ToList())
            {
                if (rows is not null && !known.TryAdd(rows, rows))
                {
                    _edges[edge] = known[rows];
                }
            }
        }

        /// <summary>One month keeps the value for the whole year.</summary>
        public bool IsShared(ReaderPage page) => (page.Routed ? _sharedIfRouted : _shared) && !IsOfCopy(page);

        /// <summary>
        /// The months whose records of the column count for the page, bit m for month m; 0 - none. Its own records never count: they are what was approved.
        /// </summary>
        /// <remarks>
        /// In a year the page of a month shows the cells of all months, so there only the formulas of its own cells count. A value kept once
        /// a year has its records in the month of its column, one of no month in the first month.
        /// </remarks>
        /// <param name="page">Page.</param>
        /// <param name="typed">Where a total of the year is read: only what a person typed over it counts.</param>
        /// <param name="byMonth">Each month has rows of its own, also in a year (<see cref="KeepsRowsByMonth"/>).</param>
        public int Months(ReaderPage page, bool typed, bool byMonth = false)
            => _edges.Keys.Aggregate(0, (months, edge) => IsTotalOfYear(edge, page) == typed ? months | MonthsOf(edge, page, byMonth) : months);

        /// <summary>The rows that the page reads, by name; <c>null</c> - any row.</summary>
        /// <param name="page">Page.</param>
        /// <param name="typed">As for <see cref="Months"/>.</param>
        /// <param name="byMonth">As for <see cref="Months"/>.</param>
        public HashSet<string>? RowsOf(ReaderPage page, bool typed, bool byMonth = false)
        {
            HashSet<string>? all = null;
            var own = false;
            foreach (var (_, rows) in _edges.Where(e => IsTotalOfYear(e.Key, page) == typed && MonthsOf(e.Key, page, byMonth) != 0))
            {
                if (rows is null)
                {
                    return null;
                }

                if (all is null)
                {
                    all = rows;
                }
                else if (!ReferenceEquals(all, rows))
                {
                    if (!own)
                    {
                        all = new HashSet<string>(all, StringComparer.Ordinal);
                        own = true;
                    }

                    all.UnionWith(rows);
                }
            }

            return all;
        }

        private bool IsOfCopy(ReaderPage page) => page.IsCopy && OwnSheet;

        /// <summary>The total of the year: decided for all months at once, no month is out of date for what a calculation makes of it.</summary>
        private bool IsTotalOfYear(Edge edge, ReaderPage page)
            => edge.OfTotal && (IsShared(page) || (_setting && page.Routed && !IsOfCopy(page)));

        private int MonthsOf(Edge edge, ReaderPage page, bool byMonth)
        {
            if (_ofYear && !page.IsCopy ? (edge.Readers & (1 << page.Month)) == 0 : !edge.OnPage)
            {
                return 0;
            }

            var shared = IsShared(page) && !byMonth;
            if (shared && edge.OnlyMonths != 0 && (edge.OnlyMonths & (1 << page.Month)) == 0 && !(_ofYear && !page.IsCopy))
            {
                return 0; // A column of another month: what it reads is the same on every page, and it belongs to the page of its month.
            }

            if (IsTotalOfYear(edge, page) && !edge.MayBeTyped)
            {
                return 0;
            }

            if (shared && _month is not null && !edge.Named)
            {
                return 0;
            }

            if (shared && _month is null && edge.RowMonth is { } row)
            {
                // A year keeps the rows of all months in its first month. The rows of the approved one are locked, also in January.
                return row != page.Month && CrossPeriodReaders.ReadsKeptOncePerYear(edge.Kind, edge.Offset, page.Month, row)
                    ? (2 << page.Month) - 2
                    : 0;
            }

            var months = 0;
            for (var source = 1; source <= MonthsOfYear; source++)
            {
                var reads = shared
                    ? (_month is { } own ? own == source : source <= page.Month)
                      && CrossPeriodReaders.ReadsKeptOncePerYear(edge.Kind, edge.Offset, page.Month, source)
                    : CrossPeriodReaders.ReadsOtherMonth(edge.Kind, edge.Offset, page.Month, source);
                if (reads && !(OwnSheet && source == page.Month))
                {
                    months |= 1 << source;
                }
            }

            return months;
        }
    }

    /// <summary>A line of <c>@f</c> (<see cref="FormulaReadsSql"/>).</summary>
    private sealed record FormulaPair(int N, int C, int M, long Y, int? S, long? R, int T, bool E);

    /// <summary>A line of <c>@named</c>.</summary>
    private sealed record NamedRow(int S, string K);

    /// <summary>The parameters of <see cref="FormulaReadsSql"/>.</summary>
    private sealed class FormulaPairs
    {
        private readonly List<FormulaPair> _pairs = [];
        private readonly List<NamedRow> _rows = [];
        private readonly Dictionary<string, int> _sets = new(StringComparer.Ordinal);

        public bool Any => _pairs.Count > 0;

        /// <summary>Column 0: a month with more records than were looked at.</summary>
        public void AddMonths(int n, int months)
        {
            if (months != 0)
            {
                _pairs.Add(new FormulaPair(n, 0, months, 0, null, null, 0, false));
            }
        }

        public void Add(int n, int column, Target target, ColumnRead? read, bool routed, long? rowMark, bool byMonth)
        {
            if (read is null)
            {
                return;
            }

            var page = ReaderPage.Of(target, routed);
            var copy = read.OwnSheet ? target.SheetCopyId : null;
            foreach (var typed in new[] { false, true })
            {
                if (read.Months(page, typed, byMonth) is var months and not 0)
                {
                    // The mark of the rows is of the original sheet.
                    _pairs.Add(new FormulaPair(
                        n, column, months, copy ?? 0, SetOf(read.RowsOf(page, typed, byMonth)), copy is null ? rowMark : null, read.TableDefId, typed));
                }
            }
        }

        public object[] Parameters()
            => Any
                ?
                [
                    new SqlParameter("@formulas", JsonSerializer.Serialize(_pairs)),
                    new SqlParameter("@formulaRows", JsonSerializer.Serialize(_rows)),
                ]
                : [];

        /// <summary>The number of a set of rows: a sum over the same rows of many columns names them once.</summary>
        private int? SetOf(HashSet<string>? rows)
        {
            if (rows is null)
            {
                return null;
            }

            var key = string.Join('\n', rows.Order(StringComparer.Ordinal));
            if (!_sets.TryGetValue(key, out var set))
            {
                _sets[key] = set = _sets.Count + 1;
                _rows.AddRange(rows.Select(r => new NamedRow(set, r)));
            }

            return set;
        }
    }
}
