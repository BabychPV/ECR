// src/Ecr.Infrastructure/DocumentDependencies/FormulaMentionCache.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.DocumentDependencies;

/// <summary>A template version formula whose text mentions the sought ASCII name (case-insensitive).</summary>
/// <param name="Id">Formula.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="ColumnDefId">Column; <c>null</c> — a row formula.</param>
/// <param name="Expression">Text.</param>
/// <param name="Dialect">Dialect.</param>
public sealed record FormulaMention(int Id, int TableDefId, int? ColumnDefId, string Expression, ExpressionDialect Dialect);

/// <summary>
/// b25: version formulas that mention a name (<c>DOCVALUE</c>, the composition registry code) — one instance per process. Until then the text
/// search across all version formulas was repeated for every issues panel, the submission gate and the dependency graph build.
/// </summary>
/// <remarks>
/// ⛔ Only versions that have left the draft state are cached: their formulas are immutable (trigger <c>cfg.TR_FormulaDef_Immutable</c>: no add,
/// no change, no delete), so there is no invalidation. A draft is read every time. The status is read BEFORE the texts. The key contains the database.
/// </remarks>
public sealed class FormulaMentionCache
{
    /// <summary>How many entries to keep (database × name × version); beyond that the cache is reset entirely.</summary>
    public const int MaxEntries = 2048;

    private readonly Ecr.Application.Common.BoundedCache<(string Scope, string Needle, int VersionId), IReadOnlyList<FormulaMention>> _entries = new(MaxEntries);

    /// <summary>How many entries are in the cache (for boundary tests).</summary>
    internal int Count => _entries.Count;

    /// <summary>Puts an entry (for boundary tests); the normal path is <see cref="GetAsync"/>.</summary>
    internal void Put(string scope, string needle, int versionId) => _entries.Set((scope, needle, versionId), []);
    private long _loads;

    /// <summary>How many times the texts had to be read from the database.</summary>
    public long Loads => Interlocked.Read(ref _loads);

    /// <summary>Version formulas that mention a name; every requested version is present in the dictionary.</summary>
    /// <param name="db">Context.</param>
    /// <param name="versionIds">Template versions.</param>
    /// <param name="needle">Name (ASCII, case-insensitive).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<FormulaMention>>> GetAsync(
        EcrDbContext db, IReadOnlyCollection<int> versionIds, string needle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(versionIds);
        ArgumentException.ThrowIfNullOrEmpty(needle);

        var upper = needle.ToUpperInvariant();
        var connection = db.Database.GetDbConnection();
        var scope = $"{connection.DataSource}|{connection.Database}";
        var result = new Dictionary<int, IReadOnlyList<FormulaMention>>();
        var missing = new List<int>();
        foreach (var versionId in versionIds.Distinct())
        {
            if (_entries.TryGetValue((scope, upper, versionId), out var known))
            {
                result[versionId] = known;
            }
            else
            {
                missing.Add(versionId);
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        // ⛔ Inside a transaction "left the draft state" may be rolled back (a publication with a failure) — we read such versions but do not store them.
        var committed = db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null;
        Interlocked.Increment(ref _loads);
        var frozen = (await db.TemplateVersions.AsNoTracking()
                .Where(v => missing.Contains(v.Id) && v.Status != TemplateVersionStatus.Draft)
                .Select(v => v.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var rows = (await (
                    from s in db.SheetDefs.AsNoTracking()
                    where missing.Contains(s.TemplateVersionId)
                    join t in db.TableDefs.AsNoTracking() on s.Id equals t.SheetDefId
                    join f in db.FormulaDefs.AsNoTracking() on t.Id equals f.TableDefId
                    where !f.IsDeleted
                          && EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), MethodologyRegistryEdges.BinaryCollation).Contains(upper)
                    orderby f.Id
                    select new { s.TemplateVersionId, f.Id, f.TableDefId, f.ColumnDefId, f.Expression, f.Dialect })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(r => r.TemplateVersionId);
        foreach (var versionId in missing)
        {
            IReadOnlyList<FormulaMention> found =
                [.. rows[versionId].Select(r => new FormulaMention(r.Id, r.TableDefId, r.ColumnDefId, r.Expression, r.Dialect))];
            result[versionId] = found;
            if (committed && frozen.Contains(versionId))
            {
                _entries.Set((scope, upper, versionId), found);
            }
        }

        return result;
    }
}
