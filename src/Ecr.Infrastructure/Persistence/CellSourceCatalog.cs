using Ecr.Application.Documents.CellSources;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603 (step 5): implementation of <see cref="ICellSourceCatalog"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ Bindings are changed by the step 3 API WITHOUT raising the version revision: its handlers reset the version cache
/// (<see cref="InvalidateTableAsync"/>) after the commit, and the set anyway lives no longer than the revision window (<c>shortLived</c>) -
/// insurance for other instances to which the reset did not reach. A number typed there meanwhile gets its mark from the next fold
/// (<c>MaterializeCollectedDataJob.TypedMeanwhile</c>).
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
    public async Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadRoutedValuesAsync(
        long documentId, int tableDefId, IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ownerPeriods);

        // Seeks only: UQ_TableInstance (PeriodKey, DocumentId, TableDefId, SheetCopyId), then the prefix of PK_CellSourceValue. An instance
        // has values of the bindings of its own month, so little of another month is read and left out here.
        var periods = ownerPeriods.Values.Distinct().ToList();
        var rows = await (
                from i in db.TableInstances.AsNoTracking()
                where periods.Contains(i.PeriodKeyValue) && i.DocumentId == documentId && i.TableDefId == tableDefId && i.SheetCopyId == null
                join v in db.CellSourceValues.AsNoTracking()
                    on new { TableInstanceId = i.Id, PeriodKey = i.PeriodKeyValue } equals new { v.TableInstanceId, v.PeriodKey }
                select new { v.PeriodKey, v.BindingId, v.Value, v.PercentGood, v.WindowStartUtc, v.WindowEndUtc, v.FoldedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Where(v => ownerPeriods.TryGetValue(v.BindingId, out var owner) && owner == v.PeriodKey)
            .ToDictionary(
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
    public async Task<IReadOnlyDictionary<int, decimal?>> LockRoutedValuesAsync(
        long documentId, int tableDefId, IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ownerPeriods);

        if (ownerPeriods.Count == 0)
        {
            return new Dictionary<int, decimal?>();
        }

        var json = System.Text.Json.JsonSerializer.Serialize(ownerPeriods.Select(o => new { b = o.Key, p = o.Value }));
        var rows = await db.Database
            .SqlQuery<LockedValue>(
                $"""
                 SELECT v.BindingId, v.Value
                   FROM OPENJSON({json}) WITH (b int '$.b', p int '$.p') AS j
                  INNER LOOP JOIN doc.TableInstance AS i
                     ON i.PeriodKey = j.p AND i.DocumentId = {documentId} AND i.TableDefId = {tableDefId} AND i.SheetCopyId IS NULL
                  INNER LOOP JOIN ext.CellSourceValue AS v WITH (UPDLOCK, HOLDLOCK)
                     ON v.TableInstanceId = i.Id AND v.PeriodKey = j.p AND v.BindingId = j.b
                 """)
            .OrderBy(v => v.BindingId)
            .Take(ownerPeriods.Count)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.BindingId, r => r.Value);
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
