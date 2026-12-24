using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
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

    internal sealed record CacheKey(long DocumentId, string Stamp);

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

    private const string DiffersSql =
        """
        DECLARE @t TABLE (N int NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, Since datetime2(7) NOT NULL);
        INSERT INTO @t (N, PeriodKey, Since)
        SELECT N, PeriodKey, Since FROM OPENJSON(@targets) WITH (N int, PeriodKey int, Since datetime2(7));

        DECLARE @j TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL,
                          Id bigint NOT NULL, OldValue nvarchar(1000) NULL, NewValue nvarchar(1000) NULL,
                          PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId, ChangedAt, Id));
        INSERT INTO @j
        SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.ChangedAt, c.Id, c.OldValue, c.NewValue
          FROM aud.CellChange AS c
         WHERE c.DocumentId = @document AND c.PeriodKey >= @from AND c.PeriodKey < @to AND c.ChangedAt > @since

        """
        + "   AND c.Origin NOT IN (N'" + CellChangeOrigins.CalcError + "', N'" + CellChangeOrigins.CalcErrorResolved + "')\n"
        + """
        OPTION (RECOMPILE);

        SELECT t.N AS N, v.ColumnDefId AS ColumnDefId, MIN(v.ChangedAt) AS Since
          FROM @t AS t
         CROSS APPLY (SELECT j.ColumnDefId, j.ChangedAt,
                             FIRST_VALUE(j.OldValue) OVER (PARTITION BY j.PeriodKey, j.TableRowId, j.ColumnDefId ORDER BY j.ChangedAt, j.Id) AS Was,
                             FIRST_VALUE(j.NewValue) OVER (PARTITION BY j.PeriodKey, j.TableRowId, j.ColumnDefId ORDER BY j.ChangedAt DESC, j.Id DESC) AS IsNow
                        FROM @j AS j
                       WHERE j.PeriodKey < t.PeriodKey AND j.PeriodKey / 100 = t.PeriodKey / 100 AND j.ChangedAt > t.Since) AS v
         WHERE ISNULL(v.Was, N'') COLLATE Latin1_General_BIN2 <> ISNULL(v.IsNow, N'') COLLATE Latin1_General_BIN2
         GROUP BY t.N, v.ColumnDefId
        OPTION (RECOMPILE);
        """;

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

        var key = cache is null ? null : new CacheKey(documentId, await StampAsync(db, documentId, targets, ct).ConfigureAwait(false));
        if (key is not null && cache!.TryGetValue(key, out IReadOnlyList<Live>? kept) && kept is not null)
        {
            return kept;
        }

        var answer = await CompareAsync(db, documentId, targets, monthCodes, ct).ConfigureAwait(false);
        if (key is not null)
        {
            cache!.Set(key, answer, Lifetime);
        }

        return answer;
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
        var versions = new Dictionary<int, (List<TableDef> Tables, List<RecalculationJob.OwnerReaderBinding> Bound)>();
        foreach (var ofTarget in rows.GroupBy(r => r.N))
        {
            var target = targets[ofTarget.Key];
            if (marked.Exists(m => m.PeriodKey == target.PeriodKey))
            {
                continue;
            }

            if (!versions.TryGetValue(target.TemplateVersionId, out var version))
            {
                versions[target.TemplateVersionId] = version = await VersionAsync(db, target.TemplateVersionId, ct).ConfigureAwait(false);
            }

            var ids = ofTarget.Select(r => r.ColumnDefId).ToHashSet();
            var changed = version.Tables.SelectMany(t => t.Columns).Where(c => ids.Contains(c.Id)).ToList();
            if (changed.Count > 0
                && await ReadsChangedAsync(db, version.Tables, version.Bound, target.SheetDefId, changed, monthCodes, ct).ConfigureAwait(false))
            {
                marked.Add(new Live(target.PeriodKey, ofTarget.Min(r => r.Since)));
            }
        }

        return marked;
    }

    private static async Task<(List<TableDef> Tables, List<RecalculationJob.OwnerReaderBinding> Bound)> VersionAsync(
        EcrDbContext db, int templateVersionId, CancellationToken ct)
    {
        var tables = await db.TableDefs
            .AsNoTracking()
            .Include(t => t.Columns)
            .Where(t => !t.IsDeleted && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == templateVersionId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var tableIds = tables.Select(t => t.Id).ToList();
        var bound = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && tableIds.Contains(b.TableDefId))
            .Select(b => new { b.TableDefId, b.ColumnDefId, b.MethodologyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return (tables, [.. bound.Select(b => new RecalculationJob.OwnerReaderBinding(b.TableDefId, b.ColumnDefId, b.MethodologyId))]);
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
        EcrDbContext db, List<TableDef> tables, List<RecalculationJob.OwnerReaderBinding> bound, int sheetDefId, List<ColumnDef> changed,
        MonthColumnCodes monthCodes, CancellationToken ct)
    {
        var sheetTables = tables.Where(t => t.SheetDefId == sheetDefId).Select(t => t.Id).ToHashSet();
        var onSheet = bound.Where(b => sheetTables.Contains(b.TableDefId)).ToList();
        if (onSheet.Count == 0)
        {
            return false;
        }

        var runtime = new ScriptRuntimeStore(db);
        var edges = await runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
        var fieldReads = await RecalculationJob
            .ScriptFieldReadsAsync(
                db, RecalculationJob.DefaultReadFieldsCap, [.. bound.Select(b => b.MethodologyId).Distinct()], ct)
            .ConfigureAwait(false);
        var tableIds = tables.Select(t => t.Id).ToList();
        var links = (await db.MonthInputAliases
                .AsNoTracking()
                .Where(a => tableIds.Contains(a.TableDefId))
                .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(a => a.TableDefId, a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId));
        var columns = tables.SelectMany(t => t.Columns).ToList();
        var affected = changed.Select(c => c.Id).ToHashSet();

        IReadOnlyList<string> Names(ColumnDef column) => new MonthColumnNames(links[column.TableDefId], monthCodes).NamesOf(column);

        bool ReadsAnyMonth(int methodologyId, ColumnDef column)
            => !fieldReads.TryGetValue(methodologyId, out var reads)
               || reads.All
               || (column.IsMonthColumn ? Names(column).Any(reads.Fields.ContainsKey) : reads.Fields.ContainsKey(column.Code));

        while (true)
        {
            var current = columns.Where(c => affected.Contains(c.Id)).ToList();
            var currentTables = current.Select(c => c.TableDefId).ToHashSet();
            var readers = (await runtime
                    .GetReadersOfTablesAsync([.. tables.Where(t => currentTables.Contains(t.Id)).Select(t => t.Code).Distinct()], ct)
                    .ConfigureAwait(false))
                .Select(r => r.MethodologyId)
                .ToHashSet();
            var producers = bound.Where(b => affected.Contains(b.ColumnDefId)).Select(b => b.MethodologyId).ToHashSet();
            var consumers = edges.Where(e => producers.Contains(e.ToMethodologyId)).Select(e => e.FromMethodologyId).ToHashSet();

            var next = bound
                .Where(b => !affected.Contains(b.ColumnDefId)
                            && (readers.Contains(b.MethodologyId) || consumers.Contains(b.MethodologyId)
                                || current.Exists(c => c.TableDefId == b.TableDefId && ReadsAnyMonth(b.MethodologyId, c))))
                .Select(b => b.ColumnDefId)
                .ToList();
            if (next.Count == 0)
            {
                return onSheet.Any(b => readers.Contains(b.MethodologyId) || consumers.Contains(b.MethodologyId)
                                        || current.Exists(c => c.TableDefId == b.TableDefId
                                                               && (fieldReads.TryGetValue(b.MethodologyId, out var reads)
                                                                   ? reads.ReadsForeign(c, Names(c))
                                                                   : !c.IsMonthColumn)));
            }

            affected.UnionWith(next);
        }
    }
}
