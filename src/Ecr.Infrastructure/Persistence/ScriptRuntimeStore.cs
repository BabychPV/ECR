using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Реалізація <see cref="IScriptRuntimeStore"/> над <see cref="EcrDbContext"/> (MS, план §13.1, §13.9).
/// </summary>
/// <remarks>
/// ⛔ No read here has a limit (fx-silent-limits-recalc): the answer decides which months and tables are recalculated, and what
/// is cut from it silently keeps the old number. Every read is by key or of a small table, only ids and codes; a long list of ids
/// goes in portions (<see cref="IdPortions"/>).
/// </remarks>
public sealed class ScriptRuntimeStore(EcrDbContext db) : IScriptRuntimeStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string>> GetTemplateCodesAsync(
        IReadOnlyCollection<int> templateVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateVersionIds);
        if (templateVersionIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        var ids = templateVersionIds.Distinct().ToList();
        var rows = await (
                from v in db.TemplateVersions.AsNoTracking()
                join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                where ids.Contains(v.Id)
                orderby v.Id
                select new { v.Id, t.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.Id, r => r.Code);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetReadTableCodesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyIds.Distinct().ToList();
        var codes = await IdPortions.ReadAsync(
                ids,
                portion => (
                        from r in db.MethodologyReadTables.AsNoTracking()
                        join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                        where portion.Contains(v.MethodologyId)
                              && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        select r.TableCode)
                    .Distinct(),
                ct)
            .ConfigureAwait(false);

        return [.. codes.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReadTableReader>> GetReadersOfTablesAsync(
        IReadOnlyCollection<string> tableCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableCodes);
        if (tableCodes.Count == 0)
        {
            return [];
        }

        var codes = tableCodes.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

        // PR5 AC-7: once per press when a job cache is open.
        return await CalculationJobCache.SharedReadAsync(
                "table-readers:" + string.Join('\u001f', codes).ToUpperInvariant(),
                () => ReadReadersOfTablesAsync(codes, ct),
                ct)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ReadTableReader>> ReadReadersOfTablesAsync(List<string> codes, CancellationToken ct)
    {
        var rows = await (
                from r in db.MethodologyReadTables.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                where codes.Contains(r.TableCode)
                      && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                select new { r.TableCode, v.MethodologyId })
            .Distinct()
            .OrderBy(r => r.TableCode)
            .ThenBy(r => r.MethodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new ReadTableReader(r.TableCode, r.MethodologyId))];
    }

    /// <summary>The columns the methodologies take from the tables they read by name (<see cref="MethodologyTableColumns"/>).</summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task<Dictionary<(int MethodologyId, string TableCode), IReadOnlySet<string>?>> GetTableColumnsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        => MethodologyTableColumns.OfMethodologiesAsync(db, methodologyIds, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<MethodologyEdge>> GetDependencyEdgesAsync(CancellationToken ct)
        => CalculationJobCache.SharedReadAsync(
            "dependency-edges",
            async () => (IReadOnlyList<MethodologyEdge>)await db.MethodologyDependencies
                .AsNoTracking()
                .Where(d => d.FromMethodologyId != d.ToMethodologyId)
                .OrderBy(d => d.FromMethodologyId)
                .ThenBy(d => d.ToMethodologyId)
                .Select(d => new MethodologyEdge(d.FromMethodologyId, d.ToMethodologyId))
                .ToListAsync(ct)
                .ConfigureAwait(false),
            ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> GetSourceClosureAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        => ClosureAsync(methodologyIds, towardsSources: true, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> GetReaderClosureAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        => ClosureAsync(methodologyIds, towardsSources: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> GetBoundTableDefIdsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyIds.Distinct().ToList();
        var tables = await IdPortions.ReadAsync(
                ids,
                portion => db.CalculationBindings
                    .AsNoTracking()
                    .Where(b => b.IsActive && portion.Contains(b.MethodologyId))
                    .Select(b => b.TableDefId)
                    .Distinct(),
                ct)
            .ConfigureAwait(false);

        return [.. tables.Distinct().Order()];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReadTableReader>> GetReadTablesOfEachAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        var found = await IdPortions.ReadAsync(
                methodologyIds.Distinct().ToList(),
                portion => (
                        from r in db.MethodologyReadTables.AsNoTracking()
                        join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                        where portion.Contains(v.MethodologyId)
                              && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        select new { r.TableCode, v.MethodologyId })
                    .Distinct(),
                ct)
            .ConfigureAwait(false);

        return [.. found.Select(r => new ReadTableReader(r.TableCode, r.MethodologyId))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyTable>> GetBoundTablesOfEachAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        var found = await IdPortions.ReadAsync(
                methodologyIds.Distinct().ToList(),
                portion => db.CalculationBindings
                    .AsNoTracking()
                    .Where(b => b.IsActive && portion.Contains(b.MethodologyId))
                    .Select(b => new { b.MethodologyId, b.TableDefId })
                    .Distinct(),
                ct)
            .ConfigureAwait(false);

        return [.. found.Select(b => new MethodologyTable(b.MethodologyId, b.TableDefId))];
    }

    /// <summary>The methodologies reached over the "reads the results of" edges, in one direction, with the given ones.</summary>
    /// <remarks>
    /// ⛔ The edges are read once and walked here. Asking the server step by step cost a command for every link of a chain, and
    /// a step of 10,000 methodologies sent them all back as one list and did not end in 30 seconds.
    /// </remarks>
    private async Task<IReadOnlyList<int>> ClosureAsync(
        IReadOnlyCollection<int> methodologyIds, bool towardsSources, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);

        var seen = new SortedSet<int>(methodologyIds);
        if (seen.Count == 0)
        {
            return [];
        }

        var edges = await GetDependencyEdgesAsync(ct).ConfigureAwait(false);
        var next = towardsSources
            ? edges.ToLookup(e => e.FromMethodologyId, e => e.ToMethodologyId)
            : edges.ToLookup(e => e.ToMethodologyId, e => e.FromMethodologyId);

        // Ends by itself: only a methodology not seen yet goes on, so a loop in the data does not repeat.
        var pending = new Queue<int>(seen);
        while (pending.TryDequeue(out var id))
        {
            foreach (var reached in next[id])
            {
                if (seen.Add(reached))
                {
                    pending.Enqueue(reached);
                }
            }
        }

        return [.. seen];
    }
}
