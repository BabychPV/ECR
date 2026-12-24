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
/// one today. What is known: a value of an earlier month of the year that they read is not the one it was at the approval. The month is then shown
/// as out of date, with the approved numbers in place.
/// </summary>
/// <remarks>
/// A comparison of two states, not a list of events: the old value of the first journal record after the approval against the new value of the last
/// one. Nothing is written, so nothing is lost by a failed run, and a value that was changed back leaves no mark. The reference moves to the last
/// recalculation of the approved sheet by an administrator. Numbers of methodologies are not in the journal and are not compared.
/// </remarks>
internal static class ApprovedReadsMark
{
    /// <summary>An answer is computed again when the journal or an approval of the document changes; other changes wait this long.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>A marked month with the earliest of the changes that still stand.</summary>
    internal sealed record Live(int PeriodKey, DateTime Since);

    /// <summary>An approved sheet of a month that has a methodology.</summary>
    internal sealed record Target(int PeriodKey, int SheetDefId, long? SheetCopyId, int TemplateVersionId, DateTime Since);

    internal sealed record Recalculated(string CorrelationId, DateTime At);

    internal sealed record Differs(int N, int ColumnDefId, DateTime Since);

    internal sealed record CacheKey(long DocumentId);

    internal sealed record Kept(string Stamp, IReadOnlyList<Live> Months);

    /// <summary>One comparison at a time per document (striped, so bounded): those who wait take the answer of the first.</summary>
    private static readonly SemaphoreSlim[] Gates = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    private const string RecalculatedSql =
        "SELECT c.CorrelationId AS CorrelationId, MAX(c.ChangedAt) AS At FROM aud.StructureChange AS c "
        + "WHERE c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId LIKE @head + N'%' GROUP BY c.CorrelationId";

    /// <summary>The newest journal record of every month before the last approved one: one seek per month.</summary>
    private const string NewestSql = """
        SELECT CONCAT(m.v, N'=', CONVERT(nvarchar(33), n.ChangedAt, 126)) AS [Value]
          FROM (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS m (v)
         CROSS APPLY (SELECT TOP (1) c.ChangedAt FROM aud.CellChange AS c
                       WHERE c.DocumentId = @document AND c.PeriodKey = @year * 100 + m.v ORDER BY c.ChangedAt DESC) AS n
        """;

    /// <summary>
    /// Linear in the journal: the records of a cell are reduced to the first one between two neighbouring reference moments, with the newest value
    /// of the cell beside it; that record is the first one after every reference in between.
    /// </summary>
    private const string DiffersSql =
        """
        DECLARE @t TABLE (N int NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, Since datetime2(7) NOT NULL);
        INSERT INTO @t (N, PeriodKey, Since)
        SELECT N, PeriodKey, Since FROM OPENJSON(@targets) WITH (N int, PeriodKey int, Since datetime2(7));

        DECLARE @s TABLE (Since datetime2(7) NOT NULL PRIMARY KEY, I int NOT NULL);
        INSERT INTO @s (Since, I) SELECT Since, ROW_NUMBER() OVER (ORDER BY Since) FROM (SELECT DISTINCT Since FROM @t) AS d;

        DECLARE @r TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, B int NOT NULL,
                          ChangedAt datetime2(3) NOT NULL, Was nvarchar(1000) NULL, IsNow nvarchar(1000) NULL,
                          PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId, B));
        INSERT INTO @r (PeriodKey, TableRowId, ColumnDefId, B, ChangedAt, Was, IsNow)
        SELECT x.PeriodKey, x.TableRowId, x.ColumnDefId, x.B, x.ChangedAt, x.OldValue, x.IsNow
          FROM (SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, b.I AS B, c.ChangedAt, c.OldValue,
                       ROW_NUMBER() OVER (PARTITION BY c.PeriodKey, c.TableRowId, c.ColumnDefId, b.I ORDER BY c.ChangedAt, c.Id) AS F,
                       FIRST_VALUE(c.NewValue) OVER (PARTITION BY c.PeriodKey, c.TableRowId, c.ColumnDefId
                                                     ORDER BY c.ChangedAt DESC, c.Id DESC ROWS UNBOUNDED PRECEDING) AS IsNow
                  FROM aud.CellChange AS c
                 CROSS APPLY (SELECT TOP (1) s.I FROM @s AS s WHERE s.Since < c.ChangedAt ORDER BY s.Since DESC) AS b
                 WHERE c.DocumentId = @document AND c.PeriodKey >= @from AND c.PeriodKey < @to AND c.ChangedAt > @since

        """
        + "           AND c.Origin NOT IN (N'" + CellChangeOrigins.CalcError + "', N'" + CellChangeOrigins.CalcErrorResolved + "')) AS x\n"
        + """
         WHERE x.F = 1
        OPTION (RECOMPILE);

        SELECT t.N AS N, v.ColumnDefId AS ColumnDefId, MIN(v.ChangedAt) AS Since
          FROM (SELECT r.PeriodKey, r.ColumnDefId, r.ChangedAt, r.B, r.Was, r.IsNow,
                       LAG(r.B, 1, 0) OVER (PARTITION BY r.PeriodKey, r.TableRowId, r.ColumnDefId ORDER BY r.B) AS Previous
                  FROM @r AS r) AS v
          JOIN cfg.ColumnDef AS d ON d.Id = v.ColumnDefId
          JOIN (SELECT t.N, t.PeriodKey, s.I FROM @t AS t JOIN @s AS s ON s.Since = t.Since) AS t
            ON t.I > v.Previous AND t.I <= v.B AND v.PeriodKey < t.PeriodKey AND v.PeriodKey / 100 = t.PeriodKey / 100
         WHERE ISNULL(v.Was, N'') COLLATE Latin1_General_BIN2 <> ISNULL(v.IsNow, N'') COLLATE Latin1_General_BIN2
        """
        + "\n   AND NOT (d.DataType <> " + TextType + " AND TRY_CONVERT(decimal(38,12), v.Was) IS NOT NULL"
        + " AND TRY_CONVERT(decimal(38,12), v.IsNow) IS NOT NULL AND TRY_CONVERT(decimal(38,12), v.Was) = TRY_CONVERT(decimal(38,12), v.IsNow))\n"
        + """
         GROUP BY t.N, v.ColumnDefId
        OPTION (RECOMPILE);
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
            return await CompareAsync(db, documentId, targets, monthCodes, ct).ConfigureAwait(false);
        }

        var key = new CacheKey(documentId);
        var stamp = await StampAsync(db, documentId, targets, ct).ConfigureAwait(false);
        if (cache.TryGetValue(key, out Kept? kept) && kept?.Stamp == stamp)
        {
            return kept.Months;
        }

        var gate = Gates[(int)((ulong)documentId % (ulong)Gates.Length)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (cache.TryGetValue(key, out kept) && kept?.Stamp == stamp)
            {
                return kept.Months;
            }

            var answer = await CompareAsync(db, documentId, targets, monthCodes, ct).ConfigureAwait(false);
            cache.Set(key, new Kept(stamp, answer), Lifetime);
            return answer;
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

    private static async Task<string> StampAsync(EcrDbContext db, long documentId, List<Target> targets, CancellationToken ct)
    {
        var newest = new List<string>();
        foreach (var year in targets.Select(t => new PeriodKey(t.PeriodKey).Year).Distinct())
        {
            newest.AddRange(await db.Database
                .SqlQueryRaw<string>(NewestSql, new SqlParameter("@document", documentId), new SqlParameter("@year", year))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return JsonSerializer.Serialize(new { targets, newest });
    }

    private static async Task<IReadOnlyList<Live>> CompareAsync(
        EcrDbContext db, long documentId, List<Target> targets, MonthColumnCodes monthCodes, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<Differs>(
                DiffersSql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@targets", JsonSerializer.Serialize(targets.Select((t, n) => new { N = n, t.PeriodKey, t.Since }))),
                new SqlParameter("@from", targets.Min(t => t.PeriodKey) / 100 * 100),
                new SqlParameter("@to", targets.Max(t => t.PeriodKey)),
                new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var marked = new List<Live>();
        var runtime = new ScriptRuntimeStore(db);
        IReadOnlyList<MethodologyEdge>? edges = null;
        var versions = new Dictionary<int, VersionReads>();
        foreach (var ofTarget in rows.GroupBy(r => r.N))
        {
            var target = targets[ofTarget.Key];
            if (marked.Exists(m => m.PeriodKey == target.PeriodKey))
            {
                continue;
            }

            edges ??= await runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
            if (!versions.TryGetValue(target.TemplateVersionId, out var version))
            {
                versions[target.TemplateVersionId] = version = await VersionAsync(db, target.TemplateVersionId, monthCodes, ct)
                    .ConfigureAwait(false);
            }

            var ids = ofTarget.Select(r => r.ColumnDefId).ToHashSet();
            if (await ReadsChangedAsync(runtime, edges, version, target.SheetDefId, ids, ct).ConfigureAwait(false))
            {
                marked.Add(new Live(target.PeriodKey, ofTarget.Min(r => r.Since)));
            }
        }

        return marked;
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
    /// Whether a methodology bound on the sheet may read, from an earlier month, one of the changed values or a number made of one: a table it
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
