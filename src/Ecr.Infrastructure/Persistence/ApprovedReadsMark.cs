using System.Text.Json;
using Ecr.Application.Calculations;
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
/// one today. What is known: a value they read, of an earlier month of the year or of another sheet of the same month, is not the one it was at the
/// approval. The month is then shown as out of date, with the approved numbers in place.
/// </summary>
/// <remarks>
/// A comparison of two states, not a list of events: the old value of the first journal record after the approval against the new value of the last
/// one, among the newest <see cref="WindowRows"/> records of each month. Nothing is written, so nothing is lost by a failed run,
/// and a value that was changed back leaves no mark. The reference moves to the last
/// recalculation of the approved sheet by an administrator. Numbers of methodologies are not in the journal and are not compared.
/// Records of the approved sheet itself never mark its own month: it is locked, and what it holds is what was approved.
/// </remarks>
internal static class ApprovedReadsMark
{
    /// <summary>An answer is computed again when the journal or an approval of the document changes; other changes wait this long.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>A marked month with the moment of a change that still stands.</summary>
    internal sealed record Live(int PeriodKey, DateTime Since);

    /// <summary>An approved sheet of a month that has a methodology.</summary>
    internal sealed record Target(int PeriodKey, int SheetDefId, long? SheetCopyId, int TemplateVersionId, DateTime Since);

    internal sealed record Recalculated(string CorrelationId, DateTime At);

    internal sealed record Differs(int N, DateTime Since);

    internal sealed record CacheKey(long DocumentId);

    /// <summary>
    /// The state the answer was made of. <paramref name="Last"/> is the last approved month alone: other sheets of it may still be open, and
    /// their edits matter only when an approved sheet of that month reads another sheet.
    /// </summary>
    internal sealed record Stamp(string Before, string Last);

    internal sealed record Kept(Stamp Stamp, bool ReadsLast, IReadOnlyList<Live> Months)
    {
        public bool Holds(Stamp now) => Stamp.Before == now.Before && (!ReadsLast || Stamp.Last == now.Last);
    }

    /// <summary>One comparison at a time per document (striped, so bounded): those who wait take the answer of the first.</summary>
    private static readonly SemaphoreSlim[] Gates = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    private const string RecalculatedSql =
        "SELECT c.CorrelationId AS CorrelationId, MAX(c.ChangedAt) AS At FROM aud.StructureChange AS c "
        + "WHERE c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId LIKE @head + N'%' GROUP BY c.CorrelationId";

    /// <summary>
    /// The newest journal record of every month up to the last approved one of the year. Only those records can change the
    /// answer, so entering data in a later month does not throw the kept answer away.
    /// </summary>
    /// <remarks>
    /// One seek per month and partition. A plain "newest of the month" is not one: the journal is partitioned by the moment, so the
    /// server scans it backwards until it meets a record of the month, and for a month without records it reads all of it
    /// (339,713 pages on a copy with 175,938 records of one document, 110 this way).
    /// </remarks>
    internal const string NewestSql = """
        IF EXISTS (SELECT 1 FROM sys.partitions WHERE object_id = OBJECT_ID(N'aud.CellChange') AND index_id = 1)
        SELECT CONCAT(m.v, N'=', CONVERT(nvarchar(33), MAX(n.ChangedAt), 126)) AS [Value]
          FROM (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS m (v)
         CROSS JOIN (SELECT s.partition_number AS P FROM sys.partitions AS s
                      WHERE s.object_id = OBJECT_ID(N'aud.CellChange') AND s.index_id = 1) AS p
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
    /// How many of the newest journal records of one month are looked at. A month with more records after the approval and no
    /// difference among these counts as changed: the price of a reading does not grow with the journal, at worst a mark is one too many.
    /// </summary>
    internal const int WindowRows = 2000;

    private const string CalcOrigins = "(N'" + CellChangeOrigins.CalcError + "', N'" + CellChangeOrigins.CalcErrorResolved + "')";

    /// <summary>
    /// The newest records of every month up to the last approved one. Only their keys are chosen from the index of the month; the records are
    /// looked up after the cut, so a long journal costs index entries and not rows.
    /// </summary>
    private const string WindowSql =
        """
        DECLARE @t TABLE (N int NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, Since datetime2(7) NOT NULL);
        INSERT INTO @t (N, PeriodKey, Since)
        SELECT N, PeriodKey, Since FROM OPENJSON(@targets) WITH (N int, PeriodKey int, Since datetime2(7));

        DECLARE @w TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL,
                          Id bigint NOT NULL, Origin nvarchar(32) NOT NULL, Was nvarchar(1000) NULL, IsNow nvarchar(1000) NULL,
                          PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id));
        INSERT INTO @w (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id, Origin, Was, IsNow)
        SELECT m.PeriodKey, x.TableRowId, x.ColumnDefId, x.ChangedAt, x.Id, x.Origin, x.OldValue, x.NewValue
          FROM (SELECT y.Y * 100 + v.V AS PeriodKey
                  FROM (SELECT PeriodKey / 100 AS Y, MAX(PeriodKey % 100) AS Last FROM @t GROUP BY PeriodKey / 100) AS y
                  JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS v (V) ON v.V <= y.Last) AS m
         CROSS APPLY (SELECT TOP (@rows + 1) k.ChangedAt, k.Id
                        FROM aud.CellChange AS k
                       WHERE k.DocumentId = @document AND k.PeriodKey = m.PeriodKey AND k.ChangedAt > @since
                       ORDER BY k.ChangedAt DESC, k.Id DESC) AS c
          JOIN aud.CellChange AS x ON x.ChangedAt = c.ChangedAt AND x.Id = c.Id
        OPTION (RECOMPILE, LOOP JOIN);

        """;

    /// <summary>The written columns of the window, and 0 where a month has more records than the window: it is named whatever they hold.</summary>
    internal const string ColumnsSql =
        WindowSql + "SELECT ColumnDefId AS [Value] FROM @w WHERE Origin NOT IN " + CalcOrigins
        + " UNION SELECT 0 FROM @w GROUP BY PeriodKey HAVING COUNT(*) > @rows;";

    /// <summary>
    /// For every approved sheet the first cell of an earlier month, or of another sheet of its own month, among the newest records, whose value is not the one of the first record
    /// after the approval: the reading stops at the first hit. Then the sheets whose window was too small to say. The journal is read for the
    /// window only: where the window holds every record after an approval, the first one of a cell is in it; where it doesn't, the sheet is
    /// named by the second part anyway.
    /// </summary>
    internal const string DiffersSql =
        WindowSql
        + """
        DECLARE @c TABLE (N int NOT NULL, ColumnDefId int NOT NULL, SameMonth bit NOT NULL, PRIMARY KEY (N, ColumnDefId));
        INSERT INTO @c (N, ColumnDefId, SameMonth) SELECT N, C, S FROM OPENJSON(@columns) WITH (N int, C int, S bit);

        DECLARE @n TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL,
                          IsNow nvarchar(1000) NULL, PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT INTO @n (PeriodKey, TableRowId, ColumnDefId, ChangedAt, IsNow)
        SELECT x.PeriodKey, x.TableRowId, x.ColumnDefId, x.ChangedAt, x.IsNow
          FROM (SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, w.ChangedAt, w.IsNow,
                       ROW_NUMBER() OVER (PARTITION BY w.PeriodKey, w.TableRowId, w.ColumnDefId ORDER BY w.ChangedAt DESC, w.Id DESC) AS R
                  FROM @w AS w
                 WHERE w.Origin NOT IN
        """
        + " " + CalcOrigins + ") AS x\n"
        + """
         WHERE x.R = 1;

        SELECT t.N AS N, h.Since AS Since
          FROM @t AS t
         CROSS APPLY (
               SELECT TOP (1) f.ChangedAt AS Since
                 FROM @n AS v
                 JOIN @c AS k ON k.N = t.N AND k.ColumnDefId = v.ColumnDefId
                 JOIN cfg.ColumnDef AS d ON d.Id = v.ColumnDefId
                CROSS APPLY (SELECT TOP (1) c.Was AS OldValue, c.ChangedAt
                               FROM @w AS c
                              WHERE c.PeriodKey = v.PeriodKey AND c.TableRowId = v.TableRowId AND c.ColumnDefId = v.ColumnDefId
                                AND c.ChangedAt > t.Since AND c.Origin NOT IN
        """
        + " " + CalcOrigins + "\n"
        + """
                              ORDER BY c.ChangedAt, c.Id) AS f
                WHERE v.PeriodKey <= t.PeriodKey AND (v.PeriodKey < t.PeriodKey OR k.SameMonth = 1)
                  AND v.PeriodKey / 100 = t.PeriodKey / 100 AND v.ChangedAt > t.Since
                  AND ISNULL(f.OldValue, N'') COLLATE Latin1_General_BIN2 <> ISNULL(v.IsNow, N'') COLLATE Latin1_General_BIN2
        """
        + "\n           AND NOT (d.DataType <> " + TextType + " AND TRY_CONVERT(decimal(38,12), f.OldValue) IS NOT NULL"
        + " AND TRY_CONVERT(decimal(38,12), v.IsNow) IS NOT NULL AND TRY_CONVERT(decimal(38,12), f.OldValue) = TRY_CONVERT(decimal(38,12), v.IsNow))\n"
        + """
               ) AS h
        UNION ALL
        SELECT t.N, t.Since
          FROM @t AS t
         WHERE EXISTS (SELECT 1 FROM @w AS w
                         JOIN @c AS k ON k.N = t.N AND k.ColumnDefId = 0
                        WHERE w.PeriodKey <= t.PeriodKey AND (w.PeriodKey < t.PeriodKey OR k.SameMonth = 1)
                          AND w.PeriodKey / 100 = t.PeriodKey / 100
                        GROUP BY w.PeriodKey
                       HAVING COUNT(*) > @rows AND MIN(w.ChangedAt) > t.Since)
        OPTION (RECOMPILE, LOOP JOIN);
        """;

    /// <summary>
    /// <see cref="Domain.Enums.CellDataType.String"/>: a text column is compared letter by letter, elsewhere <c>0.5</c> is <c>0.50</c>.
    /// </summary>
    private const string TextType = "0";

    /// <summary>The marked months of a document. Without an approved sheet with a methodology: one short query.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="monthCodes">Names of months in columns.</param>
    /// <param name="cache">Keeps the answer while the journal and the approvals stay; <c>null</c> - computed every time.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<Live>> LiveAsync(
        EcrDbContext db, long documentId, MonthColumnCodes monthCodes, IMemoryCache? cache, CancellationToken ct)
    {
        var targets = await TargetsAsync(db, documentId, ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return [];
        }

        if (cache is null)
        {
            return (await CompareAsync(db, documentId, targets, monthCodes, ct).ConfigureAwait(false)).Months;
        }

        var key = new CacheKey(documentId);
        var stamp = await StampAsync(db, documentId, targets, ct).ConfigureAwait(false);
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

            var (months, readsLast) = await CompareAsync(db, documentId, targets, monthCodes, ct).ConfigureAwait(false);
            cache.Set(key, new Kept(stamp, readsLast, months), Lifetime);
            return months;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<List<Target>> TargetsAsync(EcrDbContext db, long documentId, CancellationToken ct)
    {
        var approved = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.DocumentId == documentId && a.Status == Domain.Enums.DocumentStatus.Approved
                        && db.TableInstances.Any(i => i.DocumentId == documentId && i.PeriodKeyValue == a.PeriodKey && i.SheetCopyId == a.SheetCopyId
                                                      && db.TableDefs.Any(t => t.Id == i.TableDefId && t.SheetDefId == a.SheetDefId)
                                                      && db.CalculationBindings.Any(b => b.IsActive && b.TableDefId == i.TableDefId)))
            .Join(db.SheetDefs, a => a.SheetDefId, s => s.Id, (a, s) => new Target(
                a.PeriodKey, a.SheetDefId, a.SheetCopyId, s.TemplateVersionId, a.ApprovedAt ?? DateTime.MinValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (approved.Count == 0)
        {
            return approved;
        }

        // An administrator calculated the approved sheet again: its numbers are of that moment.
        var again = (await db.Database
                .SqlQueryRaw<Recalculated>(
                    RecalculatedSql,
                    new SqlParameter("@head", FormattableString.Invariant($"{RecalculationSkips.AuditCorrelationPrefix}{documentId}:")),
                    new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
                    new SqlParameter("@operation", RecalculationSkips.AuditRecalculatedApproved))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(r => r.CorrelationId, r => r.At, StringComparer.Ordinal);

        return
        [
            .. approved
                .Select(t => again.TryGetValue(
                                 RecalculationSkips.AuditCorrelation(documentId, t.SheetDefId, t.PeriodKey, t.SheetCopyId), out var at)
                             && at > t.Since
                    ? t with { Since = at }
                    : t)
                .OrderBy(t => t.PeriodKey)
                .ThenBy(t => t.SheetDefId)
                .ThenBy(t => t.SheetCopyId),
        ];
    }

    private static async Task<Stamp> StampAsync(EcrDbContext db, long documentId, List<Target> targets, CancellationToken ct)
    {
        var before = new List<string>();
        var last = new List<string>();
        foreach (var year in targets.Select(t => new PeriodKey(t.PeriodKey)).GroupBy(k => k.Year))
        {
            var lastMonth = year.Max(k => k.Sequence);
            var newest = await db.Database
                .SqlQueryRaw<string>(
                    NewestSql,
                    new SqlParameter("@document", documentId),
                    new SqlParameter("@year", year.Key),
                    new SqlParameter("@last", lastMonth))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var ofLast = FormattableString.Invariant($"{lastMonth}=");
            foreach (var month in newest)
            {
                (month.StartsWith(ofLast, StringComparison.Ordinal) ? last : before)
                    .Add(FormattableString.Invariant($"{year.Key}:{month}"));
            }
        }

        return new Stamp(JsonSerializer.Serialize(new { targets, before }), JsonSerializer.Serialize(last));
    }

    /// <returns>The marked months, and whether an approved sheet of the last approved month reads another sheet.</returns>
    private static async Task<(IReadOnlyList<Live> Months, bool ReadsLast)> CompareAsync(
        EcrDbContext db, long documentId, List<Target> targets, MonthColumnCodes monthCodes, CancellationToken ct)
    {
        object[] Window() =>
        [
            new SqlParameter("@document", documentId),
            new SqlParameter("@targets", JsonSerializer.Serialize(targets.Select((t, n) => new { N = n, t.PeriodKey, t.Since }))),
            new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) },
            new SqlParameter("@rows", WindowRows),
        ];

        var written = (await db.Database.SqlQueryRaw<int>(ColumnsSql, Window()).ToListAsync(ct).ConfigureAwait(false)).Order().ToList();
        if (written.Count == 0)
        {
            // What the sheets read was not looked at: the next record of the last month asks again.
            return ([], true);
        }

        // Which of the written columns each approved sheet may read; column 0: the sheet reads an earlier month at all. SameMonth: the
        // column is on another sheet, so its value in the approved month itself counts too.
        var runtime = new ScriptRuntimeStore(db);
        var edges = await runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
        var versions = new Dictionary<int, VersionReads>();
        var sheets = new Dictionary<(int, int), List<(int Column, bool SameMonth)>>();
        var pairs = new List<object>();
        var lastMonths = targets.GroupBy(t => t.PeriodKey / 100).Select(y => y.Max(t => t.PeriodKey)).ToHashSet();
        var readsLast = false;
        for (var n = 0; n < targets.Count; n++)
        {
            var target = targets[n];
            if (!sheets.TryGetValue((target.TemplateVersionId, target.SheetDefId), out var read))
            {
                if (!versions.TryGetValue(target.TemplateVersionId, out var version))
                {
                    versions[target.TemplateVersionId] = version = await VersionAsync(db, target.TemplateVersionId, monthCodes, ct)
                        .ConfigureAwait(false);
                }

                sheets[(target.TemplateVersionId, target.SheetDefId)] = read = [];
                if (await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, [.. version.Columns.Select(c => c.Id)], ct)
                        .ConfigureAwait(false))
                {
                    var ownTables = version.Tables.Where(t => t.SheetDefId == target.SheetDefId).Select(t => t.Id).ToHashSet();
                    var elsewhere = version.Columns.Where(c => !ownTables.Contains(c.TableDefId)).Select(c => c.Id).ToHashSet();
                    read.Add((0, await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, elsewhere, ct).ConfigureAwait(false)));
                    foreach (var column in written)
                    {
                        if (await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, [column], ct).ConfigureAwait(false))
                        {
                            read.Add((column, elsewhere.Contains(column)));
                        }
                    }
                }
            }

            readsLast |= lastMonths.Contains(target.PeriodKey) && read.Exists(c => c.Column == 0 && c.SameMonth);
            pairs.AddRange(read.Select(c => (object)new { N = n, C = c.Column, S = c.SameMonth }));
        }

        if (pairs.Count == 0)
        {
            return ([], readsLast);
        }

        var hits = await db.Database
            .SqlQueryRaw<Differs>(DiffersSql, [.. Window(), new SqlParameter("@columns", JsonSerializer.Serialize(pairs))])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return (
            [
                .. hits
                    .GroupBy(h => targets[h.N].PeriodKey)
                    .Select(g => new Live(g.Key, g.Min(h => h.Since)))
                    .OrderBy(m => m.PeriodKey),
            ],
            readsLast);
    }

    /// <summary>What a template version and the methodologies bound to it read; loaded once for all its sheets.</summary>
    internal sealed record VersionReads(
        List<TableDef> Tables,
        List<ColumnDef> Columns,
        List<RecalculationJob.OwnerReaderBinding> Bound,
        Dictionary<int, RecalculationJob.ScriptFieldReads> Fields,
        Dictionary<int, IReadOnlyList<string>> Names)
    {
        /// <summary>Methodologies that read a table by name, per set of tables.</summary>
        public Dictionary<string, HashSet<int>> Readers { get; } = new(StringComparer.Ordinal);
    }

    private static async Task<VersionReads> VersionAsync(
        EcrDbContext db, int templateVersionId, MonthColumnCodes monthCodes, CancellationToken ct)
    {
        var tables = await db.TableDefs
            .AsNoTracking()
            .Include(t => t.Columns)
            .Where(t => !t.IsDeleted && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == templateVersionId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var tableIds = tables.Select(t => t.Id).ToList();
        var bound = (await db.CalculationBindings
                .AsNoTracking()
                .Where(b => b.IsActive && tableIds.Contains(b.TableDefId))
                .Select(b => new { b.TableDefId, b.ColumnDefId, b.MethodologyId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(b => new RecalculationJob.OwnerReaderBinding(b.TableDefId, b.ColumnDefId, b.MethodologyId))
            .ToList();
        var fields = await RecalculationJob
            .ScriptFieldReadsAsync(
                db, RecalculationJob.DefaultReadFieldsCap, [.. bound.Select(b => b.MethodologyId).Distinct()], ct)
            .ConfigureAwait(false);
        var links = (await db.MonthInputAliases
                .AsNoTracking()
                .Where(a => tableIds.Contains(a.TableDefId))
                .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(a => a.TableDefId, a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId));
        var columns = tables.SelectMany(t => t.Columns).ToList();
        var names = columns.ToDictionary(c => c.Id, c => new MonthColumnNames(links[c.TableDefId], monthCodes).NamesOf(c));
        return new VersionReads(tables, columns, bound, fields, names);
    }

    /// <summary>
    /// Whether a methodology bound on the sheet may read, from an earlier month or from another sheet, one of the changed values or a number made of one: a table it
    /// reads by name, a source methodology, or a field of its own table. A script whose reads are not known counts as reading it.
    /// </summary>
    /// <remarks>
    /// Numbers of methodologies are not compared. A methodology that reads a changed column, of any month, makes its own columns changed too, so
    /// that a month which reads only its numbers is still named.
    /// </remarks>
    private static async Task<bool> ReadsChangedAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, int sheetDefId, HashSet<int> changed,
        CancellationToken ct)
    {
        var sheetTables = version.Tables.Where(t => t.SheetDefId == sheetDefId).Select(t => t.Id).ToHashSet();
        var onSheet = version.Bound.Where(b => sheetTables.Contains(b.TableDefId)).ToList();
        if (onSheet.Count == 0)
        {
            return false;
        }

        var affected = version.Columns.Where(c => changed.Contains(c.Id)).Select(c => c.Id).ToHashSet();
        if (affected.Count == 0)
        {
            return false;
        }

        bool ReadsAnyMonth(int methodologyId, ColumnDef column)
            => !version.Fields.TryGetValue(methodologyId, out var reads)
               || reads.All
               || (column.IsMonthColumn
                   ? version.Names[column.Id].Any(reads.Fields.ContainsKey)
                   : reads.Fields.ContainsKey(column.Code));

        while (true)
        {
            var current = version.Columns.Where(c => affected.Contains(c.Id)).ToList();
            var currentTables = current.Select(c => c.TableDefId).ToHashSet();
            string[] codes = [.. version.Tables.Where(t => currentTables.Contains(t.Id)).Select(t => t.Code).Distinct().Order(StringComparer.Ordinal)];
            var key = string.Join('\n', codes);
            if (!version.Readers.TryGetValue(key, out var readers))
            {
                version.Readers[key] = readers = (await runtime.GetReadersOfTablesAsync(codes, ct).ConfigureAwait(false))
                    .Select(r => r.MethodologyId)
                    .ToHashSet();
            }

            var producers = version.Bound.Where(b => affected.Contains(b.ColumnDefId)).Select(b => b.MethodologyId).ToHashSet();
            var consumers = edges.Where(e => producers.Contains(e.ToMethodologyId)).Select(e => e.FromMethodologyId).ToHashSet();

            var next = version.Bound
                .Where(b => !affected.Contains(b.ColumnDefId)
                            && (readers.Contains(b.MethodologyId) || consumers.Contains(b.MethodologyId)
                                || current.Exists(c => c.TableDefId == b.TableDefId && ReadsAnyMonth(b.MethodologyId, c))))
                .Select(b => b.ColumnDefId)
                .ToList();
            if (next.Count == 0)
            {
                return onSheet.Any(b => readers.Contains(b.MethodologyId) || consumers.Contains(b.MethodologyId)
                                        || current.Exists(c => c.TableDefId == b.TableDefId
                                                               && (version.Fields.TryGetValue(b.MethodologyId, out var reads)
                                                                   ? reads.ReadsForeign(c, version.Names[c.Id])
                                                                   : !c.IsMonthColumn)));
            }

            affected.UnionWith(next);
        }
    }
}
