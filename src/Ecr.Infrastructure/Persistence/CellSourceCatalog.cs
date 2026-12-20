using Ecr.Application.Documents.CellSources;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603 (step 5): implementation of <see cref="ICellSourceCatalog"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ Bindings are changed by the step 3 API WITHOUT raising the version revision: its handlers reset the version cache
/// (<see cref="InvalidateTableAsync"/>) after the commit, and the set anyway lives no longer than the revision window (<c>shortLived</c>) -
/// insurance for other instances to which the reset did not reach.
/// </remarks>
public sealed class CellSourceCatalog(EcrDbContext db, IMetadataCache metadata) : ICellSourceCatalog
{
    /// <summary>Kind of the version's derived data in the cache (<see cref="IMetadataCache.GetDerivedAsync{T}"/>).</summary>
    public const string DerivedKind = "d603-cell-bindings";

    /// <inheritdoc />
    public Task<CellSourceBindingSet> ForVersionAsync(int templateVersionId, CancellationToken ct)
        => metadata.GetDerivedAsync(
            templateVersionId,
            DerivedKind,
            token => LoadAsync(templateVersionId, token),
            ct,
            shortLived: _ => true);

    /// <inheritdoc />
    public async Task InvalidateTableAsync(int tableDefId, CancellationToken ct)
    {
        // One query: table → sheet → version (the PK of both).
        var versionId = await (
                from t in db.TableDefs.AsNoTracking()
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where t.Id == tableDefId
                select (int?)s.TemplateVersionId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (versionId is { } id)
        {
            await metadata.InvalidateAsync(id, ct).ConfigureAwait(false);
        }
    }

    private async Task<CellSourceBindingSet> LoadAsync(int templateVersionId, CancellationToken ct)
    {
        // ⚠ One query per version: bindings → table → version sheet. IX_CellSourceBinding_Table - a seek.
        var rows = await (
                from b in db.CellSourceBindings.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on b.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where b.IsActive && s.TemplateVersionId == templateVersionId
                select b)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Count == 0
            ? CellSourceBindingSet.None
            : new CellSourceBindingSet(rows.Select(b => new CellSourceBindingFact(
                b.Id, b.TableDefId, b.ColumnDefId, b.RowKey, b.Aggregation, b.IsStep, b.Window, b.AllowManualOverride)));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadValuesAsync(
        long tableInstanceId, int periodKey, CancellationToken ct)
    {
        // ⚠ Equality on the PK_CellSourceValue prefix (TableInstanceId, PeriodKey) - a range seek, one query.
        var rows = await db.CellSourceValues.AsNoTracking()
            .Where(v => v.TableInstanceId == tableInstanceId && v.PeriodKey == periodKey)
            .Select(v => new { v.BindingId, v.Value, v.PercentGood, v.WindowStartUtc, v.WindowEndUtc, v.FoldedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(
            v => v.BindingId,
            v => new CellSourceValueFact(
                v.BindingId,
                v.Value,
                v.PercentGood,
                DateTime.SpecifyKind(v.WindowStartUtc, DateTimeKind.Utc),
                DateTime.SpecifyKind(v.WindowEndUtc, DateTimeKind.Utc),
                DateTime.SpecifyKind(v.FoldedAt, DateTimeKind.Utc)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Raw SQL in the CURRENT transaction of the context: <c>UPDLOCK, HOLDLOCK</c> on the value rows until the return commits;
    /// one command per batch (bindings - as a JSON parameter).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, decimal?>> LockValuesAsync(
        long tableInstanceId, int periodKey, IReadOnlyCollection<int> bindingIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindingIds);

        var result = new Dictionary<int, decimal?>();
        if (bindingIds.Count == 0)
        {
            return result;
        }

        var ids = bindingIds.Distinct().ToArray();
        var json = System.Text.Json.JsonSerializer.Serialize(ids);
        var rows = await db.Database
            .SqlQuery<LockedValue>(
                $"""
                 SELECT v.BindingId, v.Value
                   FROM OPENJSON({json}) WITH (b int '$') AS j
                  INNER LOOP JOIN ext.CellSourceValue AS v WITH (UPDLOCK, HOLDLOCK)
                     ON v.TableInstanceId = {tableInstanceId} AND v.PeriodKey = {periodKey} AND v.BindingId = j.b
                 """)
            .OrderBy(v => v.BindingId)
            .Take(ids.Length)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            result[row.BindingId] = row.Value;
        }

        return result;
    }

    private sealed record LockedValue(int BindingId, decimal? Value);
}
