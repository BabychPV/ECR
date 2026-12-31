// src/Ecr.Infrastructure/Persistence/CalculationBindingStore.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Implementation of <see cref="ICalculationBindingStore"/> over <see cref="EcrDbContext"/>.
/// </summary>
public sealed class CalculationBindingStore(EcrDbContext db) : ICalculationBindingStore
{
    /// <summary>Default ceiling of DISTINCT "output × scale" pairs (<see cref="OutputScalePairsCap"/>): above it the read refuses.</summary>
    /// <remarks>
    /// ⛔ fx-publish-duplicate-binding: no read of this store is cut silently. Binding ROWS are thousands per methodology and
    /// per template version (every template version keeps its own copies), so a row cut hid the live version's bindings:
    /// the publish inserted them again (500, <c>UQ_CalculationBinding</c>). Reads are complete and stay narrowed by key
    /// (methodology, template version, table ids) — never the whole table.
    /// </remarks>
    private const int MaxBindings = 5_000;

    /// <summary>
    /// ✎ calc-speedup-2 AC-2: ceiling of DISTINCT "output × scale" pairs per methodology. More is a refusal, not a silent
    /// truncation. Set by a test only.
    /// </summary>
    internal int OutputScalePairsCap { get; init; } = MaxBindings;

    /// <summary>
    /// ✎ DESIGN-calc-speedup P1: tag of the SQL command for lookup-column registries (single and batch) - tests and DMVs
    /// (<c>sys.dm_exec_query_stats</c>) measure the "≤ 1 per task" ceiling by it.
    /// </summary>
    public const string LookupRegistryIdsTag = "ECR calc: lookup registry ids";

    /// <summary>✎ DESIGN-calc-speedup P1: tag of the SQL command for output scales (single and batch).</summary>
    public const string OutputScalesTag = "ECR calc: output scales";

    /// <summary>Tag of the SQL command for the columns in another unit than their result.</summary>
    public const string OutputColumnUnitsTag = "ECR calc: units of result columns";

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Tracked deliberately: exactly this row is changed in place by a repeated <c>PUT</c>,
    /// and <c>AsNoTracking</c> would leave the change saved nowhere - while
    /// "create anew" would change the <c>Id</c> that is already referenced.
    /// </remarks>
    public async Task<CalculationBinding?> FindAsync(
        int columnDefId, int methodologyId, string outputCode, CancellationToken ct)
        => await db.CalculationBindings
            .FirstOrDefaultAsync(
                b => b.ColumnDefId == columnDefId
                     && b.MethodologyId == methodologyId
                     && b.OutputCode == outputCode,
                ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationBinding>> ListAsync(
        int methodologyId, CancellationToken ct)
        => await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.MethodologyId == methodologyId)
            .OrderBy(b => b.ColumnDefId)
            .ThenBy(b => b.OutputCode)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ A deleted column does not fit: a binding to it has a <c>TableDefId</c>,
    /// but there is nowhere to put the value - <c>GetTableSliceHandler</c> does not return
    /// soft-deleted columns.
    /// </remarks>
    public async Task<BoundColumnRef?> FindColumnAsync(int columnDefId, CancellationToken ct)
        => await db.ColumnDefs
            .AsNoTracking()
            .Where(c => c.Id == columnDefId && !c.IsDeleted)
            .Select(c => new BoundColumnRef(c.TableDefId, c.Code, c.DataType, c.HeaderL10n, c.UnitId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>The columns are found through the bindings, not through a list of ids: thousands of ids would travel as parameters.</remarks>
    public async Task<IReadOnlyDictionary<int, string>> ListBoundColumnCodesAsync(int methodologyId, CancellationToken ct)
        => await db.ColumnDefs
            .AsNoTracking()
            .Where(c => !c.IsDeleted
                        && db.CalculationBindings.Any(b => b.MethodologyId == methodologyId && b.ColumnDefId == c.Id))
            .Select(c => new { c.Id, c.Code })
            .ToDictionaryAsync(c => c.Id, c => c.Code, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<BindingFact>> ListBindingFactsAsync(int methodologyId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.MethodologyId == methodologyId
                join column in db.ColumnDefs.AsNoTracking() on binding.ColumnDefId equals column.Id
                orderby binding.ColumnDefId, binding.OutputCode
                select new BindingFact(
                    binding.Id, column.TableDefId, column.Id, column.Code, column.DataType, column.IsMonthColumn, column.MonthNumber,
                    column.IsDeleted, binding.OutputCode, binding.MatchJson, binding.IsActive, column.UnitId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<BoundTable>> ListBoundTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => tableDefIds.Count == 0
            ? []
            : await (
                    from table in db.TableDefs.AsNoTracking()
                    where tableDefIds.Contains(table.Id)
                    join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                    join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                    join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                    orderby table.Id
                    select new BoundTable(
                        table.Id, table.Code, table.NameL10n, table.IsDeleted || sheet.IsDeleted,
                        new BoundTemplateVersion(
                            version.Id, template.Id, template.Code, template.NameL10n, version.Version, version.Status, version.PublishedAt)))
                .ToListAsync(ct)
                .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableMonthLink>> ListOutputMonthLinksAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> outputCodes, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var links = await (
                from link in db.MonthInputAliases.AsNoTracking()
                where tableDefIds.Contains(link.TableDefId)
                join column in db.ColumnDefs.AsNoTracking() on link.ColumnDefId equals column.Id
                where !column.IsDeleted && (column.DataType == CellDataType.Calculated || outputCodes.Contains(link.Alias))
                orderby link.TableDefId, link.ColumnDefId
                select new { link.TableDefId, link.Alias, link.MonthNumber, link.ColumnDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. links.Select(l => new TableMonthLink(l.TableDefId, new(l.Alias, l.MonthNumber, l.ColumnDefId)))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BoundTemplateVersion>> ListCurrentTemplateVersionsAsync(
        IReadOnlyCollection<int> templateIds, CancellationToken ct)
    {
        if (templateIds.Count == 0)
        {
            return [];
        }

        var published = await (
                from version in db.TemplateVersions.AsNoTracking()
                where templateIds.Contains(version.TemplateId) && version.Status == TemplateVersionStatus.Published
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                select new BoundTemplateVersion(
                    version.Id, template.Id, template.Code, template.NameL10n, version.Version, version.Status, version.PublishedAt))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. published
            .GroupBy(v => v.TemplateId)
            .Select(g => g.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First())];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, BoundTableName>> ListTableNamesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return new Dictionary<int, BoundTableName>();
        }

        var rows = await db.TableDefs
            .AsNoTracking()
            .Where(t => tableDefIds.Contains(t.Id))
            .OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.Code, t.NameL10n })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.Id, r => new BoundTableName(r.Code, r.NameL10n));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Domain.ValueObjects.LocalizedText>> ListColumnNamesAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> columnCodes, CancellationToken ct)
    {
        var result = new Dictionary<string, Domain.ValueObjects.LocalizedText>(StringComparer.OrdinalIgnoreCase);
        if (tableDefIds.Count == 0 || columnCodes.Count == 0)
        {
            return result;
        }

        var tables = tableDefIds.Distinct().ToArray();
        var codes = columnCodes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var rows = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tables.Contains(c.TableDefId) && codes.Contains(c.Code) && !c.IsDeleted)
            .OrderByDescending(c => c.TableDefId)
            .Select(c => new { c.Code, c.HeaderL10n })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The newer table (larger Id) goes first: its name wins.
        foreach (var row in rows)
        {
            result.TryAdd(row.Code, row.HeaderL10n);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> ListLookupRegistryCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var rows = await (
                from column in db.ColumnDefs.AsNoTracking()
                where tableDefIds.Contains(column.TableDefId) && !column.IsDeleted && column.LookupRegistryDefId != null
                join registry in db.RegistryDefs.AsNoTracking() on column.LookupRegistryDefId equals registry.Id
                select new { ColumnCode = column.Code, RegistryCode = registry.Code })
            .OrderBy(r => r.ColumnCode)
            .ThenBy(r => r.RegistryCode)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.ColumnCode, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(r => r.RegistryCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().RegistryCode, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A default of a fixed row is stored as JSON "column code → text": a table with any such row counts for all its lookup columns.
    /// Bounded by the bound tables, without a cut: a column left out would be a registry use left out.
    /// </remarks>
    public async Task<IReadOnlyList<LookupColumn>> ListLookupColumnsAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var tables = tableDefIds.Distinct().ToList();
        return await (
                from column in db.ColumnDefs.AsNoTracking()
                where tables.Contains(column.TableDefId) && !column.IsDeleted
                join registry in db.RegistryDefs.AsNoTracking() on column.LookupRegistryDefId equals (int?)registry.Id
                let hasDefault = (column.DefaultValue != null && column.DefaultValue != "")
                                 || db.RowDefs.Any(r => r.TableDefId == column.TableDefId && r.CellDefaultsJson != null)
                select new { column.Code, Registry = registry.Code, registry.Id, HasDefault = hasDefault })
            .Distinct()
            .OrderBy(c => c.Code).ThenBy(c => c.Id)
            .Select(c => new LookupColumn(c.Code, c.Registry, c.Id, c.HasDefault))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LookupColumn>> ListHeaderLookupsAsync(
        int methodologyId, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        var tables = tableDefIds.Distinct().ToList();
        var versions =
            from table in db.TableDefs.AsNoTracking()
            where tables.Contains(table.Id)
                  || (from binding in db.CalculationBindings
                      join target in db.ColumnDefs on binding.ColumnDefId equals target.Id
                      where binding.MethodologyId == methodologyId
                      select target.TableDefId).Contains(table.Id)
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            select sheet.TemplateVersionId;
        var fields = await (
                from field in db.HeaderFieldDefs.AsNoTracking()
                where !field.IsDeleted && versions.Contains(field.TemplateVersionId)
                join registry in db.RegistryDefs.AsNoTracking() on field.LookupRegistryDefId equals (int?)registry.Id
                select new { field.Code, Registry = registry.Code, registry.Id })
            .Distinct()
            .OrderBy(f => f.Code).ThenBy(f => f.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return fields.ConvertAll(f => new LookupColumn(TemplateRegistryUses.HeaderColumnCode(f.Code), f.Registry, f.Id, HasDefault: false));
    }

    /// <inheritdoc />
    /// <remarks>
    /// "Last published" is by <c>PublishedAt</c> (then <c>Id</c>), not by the <c>Version</c> string
    /// ("1.0.10.0" &lt; "1.0.9.0" lexicographically) and not by <c>Id</c> alone: a clone draft created earlier may
    /// be published later.
    /// </remarks>
    public async Task<IReadOnlyList<int>> ListLiveTableDefIdsAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var rows = await (
                from table in db.TableDefs.AsNoTracking()
                where tableDefIds.Contains(table.Id)
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                orderby table.Id
                select new { TableDefId = table.Id, VersionId = version.Id, version.TemplateId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var templateIds = rows.Select(r => r.TemplateId).Distinct().ToList();
        var published = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => templateIds.Contains(v.TemplateId) && v.Status == TemplateVersionStatus.Published)
            .Select(v => new { v.Id, v.TemplateId, v.PublishedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var latestByTemplate = published
            .GroupBy(v => v.TemplateId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First().Id);

        var result = new List<int>();
        foreach (var group in rows.GroupBy(r => r.TemplateId))
        {
            var onLive = latestByTemplate.TryGetValue(group.Key, out var liveVersionId)
                ? group.Where(r => r.VersionId == liveVersionId).ToList()
                : [];

            result.AddRange((onLive.Count > 0 ? onLive : [.. group]).Select(r => r.TableDefId));
        }

        result.Sort();
        return result.Distinct().ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> ListColumnCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<string>>();
        }

        // ✎ D-571: no limit: nine yearly Land tables of 590 columns each are already above 5 000, and a truncated list gave a false 0438
        // on real columns.
        var rows = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tableDefIds.Contains(c.TableDefId) && !c.IsDeleted)
            .OrderBy(c => c.TableDefId)
            .ThenBy(c => c.Ordinal)
            .ThenBy(c => c.Id)
            .Select(c => new { c.TableDefId, c.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ D-571: the month alias (cfg.MonthInputAlias, LAND-YEAR L2a) is also an argument name of the table: CalculationInputBuilder
        // adds it to the row arguments (WithAliases). Without it the 0438 check refused to publish the methodologies of the yearly template.
        var aliases = await db.MonthInputAliases
            .AsNoTracking()
            .Where(a => tableDefIds.Contains(a.TableDefId))
            .Select(a => new { a.TableDefId, Code = a.Alias })
            .Distinct()
            .OrderBy(a => a.TableDefId)
            .ThenBy(a => a.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Concat(aliases)
            .GroupBy(r => r.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g.Select(r => r.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ The join goes through <c>ColumnDef → TableDef → SheetDef</c>, because
    /// <c>cfg.CalculationBinding</c> has no <c>TemplateVersionId</c> of its own.
    /// A selection by the binding's <c>TableDefId</c> alone would be shorter and wrong:
    /// the address of a value is a column, and it is the column's membership of the version that is asked.
    /// </remarks>
    public async Task<IReadOnlySet<int>> ListBoundColumnIdsAsync(
        int templateVersionId, CancellationToken ct)
    {
        var ids = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                join table in db.TableDefs.AsNoTracking()
                    on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking()
                    on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                select column.Id)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return ids.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UnpublishedMethodologyBinding>> ListBindingsToUnpublishedMethodologiesAsync(
        int templateVersionId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                join table in db.TableDefs.AsNoTracking()
                    on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking()
                    on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                join methodology in db.Methodologies.AsNoTracking()
                    on binding.MethodologyId equals methodology.Id
                where !db.MethodologyVersions.Any(v => v.MethodologyId == binding.MethodologyId
                                                       && v.Status == TemplateVersionStatus.Published)
                orderby methodology.Code, table.Code, column.Code, binding.OutputCode
                select new UnpublishedMethodologyBinding(
                    methodology.Id, methodology.Code, table.Code, column.Code, binding.OutputCode))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ calc-speedup-2 AC-2: DISTINCT "output × scale" pairs are read, not binding rows. Rows were truncated at
    /// <c>TOP(5000)</c> by <c>Id</c>, and an output scale could silently vanish (on Land methodology 17 has 5 796 active
    /// rows and only 18 pairs, so a refusal by rows would have stopped its calculation).
    /// </remarks>
    /// <exception cref="InvalidOperationException">There are more distinct pairs than the ceiling.</exception>
    public async Task<IReadOnlyDictionary<string, byte?>> ListOutputScalesAsync(
        int methodologyId, CancellationToken ct)
    {
        var rows = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.MethodologyId == methodologyId && binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                select new { binding.OutputCode, column.Scale })
            .Distinct()
            .OrderBy(r => r.OutputCode).ThenBy(r => r.Scale)
            .Take(OutputScalePairsCap + 1)
            .TagWith(OutputScalesTag)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count > OutputScalePairsCap)
        {
            throw TooManyOutputScales(methodologyId);
        }

        // ⚠ Codes are compared case-insensitively: `MethodologyOutput.Code`
        // and `CalculationBinding.OutputCode` are the same `EcrCode`, which
        // the DBMS matches by its collation, and .NET by default does not.
        // Ordinal here would mean "no binding" over a difference in a single letter.
        return rows
            .GroupBy(r => r.OutputCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,

                // A column without a scale asks for all digits - and it wins.
                g => g.Any(r => r.Scale is null) ? (byte?)null : g.Max(r => r.Scale),
                StringComparer.OrdinalIgnoreCase);
    }

    private InvalidOperationException TooManyOutputScales(int methodologyId)
        => new($"Методологія {methodologyId}: різних пар «вихід × масштаб» більше за {OutputScalePairsCap} — "
               + "масштаби виходів не обрізаються мовчки.");

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListLookupRegistryIdsAsync(int methodologyId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.MethodologyId == methodologyId
                join target in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals target.Id
                join column in db.ColumnDefs.AsNoTracking()
                    on target.TableDefId equals column.TableDefId
                where !column.IsDeleted && column.LookupRegistryDefId != null
                select column.LookupRegistryDefId!.Value)
            .Distinct()
            .OrderBy(id => id)
            .TagWith(LookupRegistryIdsTag)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Semantics of a single call without narrowing: all bindings of the methodology (inactive ones too, D-556), all template versions,
    /// the table of the target column → its lookup columns, not deleted. First DISTINCT (methodology, table), then columns -
    /// so expanding thousands of bindings of one methodology is not multiplied by the table's columns (measurement DESIGN-calc-speedup §3.3:
    /// 45 single calls 11.7 s → one batch 0.74 s, the same result).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListLookupRegistryIdsForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<int>>();
        }

        var ids = methodologyIds.Distinct().ToList();
        var tables = (
                from binding in db.CalculationBindings.AsNoTracking()
                where ids.Contains(binding.MethodologyId)
                join target in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals target.Id
                select new { binding.MethodologyId, target.TableDefId })
            .Distinct();

        var rows = await (
                from table in tables
                join column in db.ColumnDefs.AsNoTracking()
                    on table.TableDefId equals column.TableDefId
                where !column.IsDeleted && column.LookupRegistryDefId != null
                select new { table.MethodologyId, RegistryId = column.LookupRegistryDefId!.Value })
            .Distinct()
            .TagWith(LookupRegistryIdsTag + " (batch)")
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.MethodologyId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<int>)[.. g.Select(r => r.RegistryId).Distinct().Order()]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ calc-speedup-2 AC-2: the same DISTINCT pairs as the single call, and the same ceiling per EACH methodology. The batch takes
    /// one row more than <c>ceiling × count</c>: if it is full, at least one methodology exceeds the ceiling.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Some methodology has more distinct pairs than the ceiling.</exception>
    public async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>> ListOutputScalesForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        var ids = methodologyIds.Distinct().Order().ToList();
        var result = new Dictionary<int, IReadOnlyDictionary<string, byte?>>();
        if (ids.Count == 0)
        {
            return result;
        }

        var ceiling = (OutputScalePairsCap * ids.Count) + 1;
        var rows = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where ids.Contains(binding.MethodologyId) && binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                select new { binding.MethodologyId, binding.OutputCode, column.Scale })
            .Distinct()
            .OrderBy(r => r.MethodologyId).ThenBy(r => r.OutputCode).ThenBy(r => r.Scale)
            .Take(ceiling)
            .TagWith(OutputScalesTag + " (batch)")
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var methodology in rows.GroupBy(r => r.MethodologyId))
        {
            if (methodology.Count() > OutputScalePairsCap)
            {
                throw TooManyOutputScales(methodology.Key);
            }

            result[methodology.Key] = methodology
                .GroupBy(r => r.OutputCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,

                    // A column without a scale asks for all digits - and it wins (as in the single call).
                    g => g.Any(r => r.Scale is null) ? (byte?)null : g.Max(r => r.Scale),
                    StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// One command per job, as the scales. The bindings are made distinct first (twelve month columns are one row), then compared with what the versions
    /// declare; a methodology whose results are in the units of their columns gives no rows.
    /// </remarks>
    /// <exception cref="InvalidOperationException">There are more pairs than the ceiling.</exception>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<OutputColumnUnit>>> ListOutputColumnUnitsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        var ids = methodologyIds.Distinct().Order().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<OutputColumnUnit>>();
        }

        var pairs = (
                from binding in db.CalculationBindings.AsNoTracking()
                where ids.Contains(binding.MethodologyId) && binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted && column.DataType == CellDataType.Calculated && column.UnitId != null
                select new { binding.MethodologyId, binding.OutputCode, column.TableDefId, UnitId = column.UnitId!.Value })
            .Distinct();
        var ceiling = OutputScalePairsCap * ids.Count;
        var rows = await pairs
            .Where(p => db.MethodologyVersions.Any(v => v.MethodologyId == p.MethodologyId
                && (db.MethodologyOutputs.Any(o => o.MethodologyVersionId == v.Id && o.Code == p.OutputCode && o.UnitId != p.UnitId)
                    || db.MethodologyFormulas.Any(f => f.MethodologyVersionId == v.Id && f.Code == p.OutputCode
                                                       && f.OutputUnitId != null && f.OutputUnitId != p.UnitId)))

                // One stored number cannot be in two units: the column in the unit of the result has to be seen too, or its number would be converted.
                || pairs.Any(o => o.MethodologyId == p.MethodologyId && o.OutputCode == p.OutputCode && o.TableDefId == p.TableDefId
                                  && o.UnitId != p.UnitId))
            .OrderBy(p => p.MethodologyId).ThenBy(p => p.OutputCode).ThenBy(p => p.TableDefId).ThenBy(p => p.UnitId)
            .Take(ceiling + 1)
            .TagWith(OutputColumnUnitsTag)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count > ceiling)
        {
            throw new InvalidOperationException(
                $"More than {ceiling} result columns are in another unit than their result: the list is not cut without a word.");
        }

        return rows
            .GroupBy(r => r.MethodologyId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<OutputColumnUnit>)[.. g.Select(r => new OutputColumnUnit(r.OutputCode, r.TableDefId, r.UnitId))]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActiveColumnBinding>> ListActiveBindingsAsync(
        int templateVersionId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                join table in db.TableDefs.AsNoTracking()
                    on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking()
                    on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                join methodology in db.Methodologies.AsNoTracking()
                    on binding.MethodologyId equals methodology.Id
                orderby binding.Id
                select new ActiveColumnBinding(
                    column.Id, table.Code, column.Code, methodology.Code, binding.OutputCode, binding.MatchJson,
                    db.MethodologyVersions.Any(v => v.MethodologyId == binding.MethodologyId
                                                    && v.Status == TemplateVersionStatus.Published
                                                    && (db.MethodologyRules.Any(r => r.MethodologyVersionId == v.Id && r.IsActive)
                                                        || db.MethodologyCategoryRules.Any(r => r.MethodologyVersionId == v.Id))),
                    column.TableDefId,
                    column.DataType == CellDataType.Calculated ? column.UnitId : null,
                    column.DataType == CellDataType.Calculated
                        ? db.Units.Where(u => u.Id == column.UnitId).Select(u => u.Code).FirstOrDefault()
                        : null))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Methodologies: this one plus every methodology whose version imports it, transitively (a library reaches the
    /// documents through its importers' bindings) — one query per import hop.
    /// </para>
    /// <para>
    /// Periods: every period of the document that has any table instance, in a year in which the document has an instance
    /// of a bound table. A year-layout table (months in columns) may live only on the year anchor while its month columns
    /// are computed by period m — so the bound table's own instance periods are not enough. Only periods that have results:
    /// a Succeeded/Current/Superseded run of the document or its project (Failed-only, Running-only or never calculated —
    /// nothing to refresh). One query.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundDocumentPeriodsAsync(
        int methodologyId, DateOnly endFrom, DateOnly? endBefore, CancellationToken ct)
        => ListBoundDocumentPeriodsAsync(methodologyId, endFrom, endBefore, documentIds: null, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundDocumentPeriodsAsync(
        int methodologyId, DateOnly endFrom, DateOnly? endBefore, IReadOnlyCollection<long>? documentIds, CancellationToken ct)
    {
        var methodologyIds = await WithImportersAsync(methodologyId, ct).ConfigureAwait(false);
        if (documentIds is not null)
        {
            return await ListBoundPeriodsOfAsync(methodologyIds, endFrom, endBefore, documentIds, ct).ConfigureAwait(false);
        }

        var ids = methodologyIds.ToList();
        var instances = db.TableInstances.AsNoTracking();

        var boundYears =
            from instance in instances
            where db.CalculationBindings.Any(b => b.IsActive && ids.Contains(b.MethodologyId) && b.TableDefId == instance.TableDefId)
            select new { instance.DocumentId, Year = instance.PeriodKeyValue / 100 };

        var rows = await (
                from instance in instances
                where boundYears.Any(y => y.DocumentId == instance.DocumentId && y.Year == instance.PeriodKeyValue / 100)
                join document in db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
                join period in db.Periods.AsNoTracking()
                    on new { document.ProjectId, instance.PeriodKeyValue } equals new { period.ProjectId, period.PeriodKeyValue }
                where period.PeriodEnd >= endFrom && (endBefore == null || period.PeriodEnd < endBefore)
                // fx-publish-recalc-uncalculated: a publish refreshes results — a period with no calculation run of the
                // document or of its whole project (D-557, the calc-status rule) has nothing computed with the old version.
                // fx-publish-failed-run-counts: only a run that PRODUCED results counts (Succeeded / Current / Superseded);
                // a Failed or still Running run alone left nothing to refresh. A Failed run after a good one still counts:
                // the good run's results are what the period shows.
                where db.CalculationRuns.Any(r => r.ProjectId == document.ProjectId && r.PeriodKey == instance.PeriodKeyValue
                                                  && (r.DocumentId == instance.DocumentId || r.DocumentId == null)
                                                  && ResultStatuses.Contains(r.Status))
                select new { instance.DocumentId, instance.PeriodKeyValue, period.PeriodEnd })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows
            .OrderBy(r => r.DocumentId).ThenBy(r => r.PeriodKeyValue)
            .Select(r => new BoundDocumentPeriod(r.DocumentId, r.PeriodKeyValue, r.PeriodEnd))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListReachedTablesAsync(int methodologyId, CancellationToken ct)
    {
        var ids = (await WithImportersAsync(methodologyId, ct).ConfigureAwait(false)).ToList();
        return await db.CalculationBindings.AsNoTracking()
            .Where(b => b.IsActive && ids.Contains(b.MethodologyId))
            .Select(b => b.TableDefId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>The methodology and every one whose version imports it, transitively: one query per import hop.</summary>
    private async Task<HashSet<int>> WithImportersAsync(int methodologyId, CancellationToken ct)
    {
        var methodologyIds = new HashSet<int> { methodologyId };
        var frontier = new List<int> { methodologyId };
        while (frontier.Count > 0)   // ends by itself: only methodologies not seen yet go on
        {
            var importers = await IdPortions.ReadAsync(
                    frontier,
                    portion => (
                            from import in db.MethodologyImports.AsNoTracking()
                            where portion.Contains(import.ImportedMethodologyId)
                            join version in db.MethodologyVersions.AsNoTracking() on import.MethodologyVersionId equals version.Id
                            select version.MethodologyId)
                        .Distinct(),
                    ct)
                .ConfigureAwait(false);
            frontier = [.. importers.Where(methodologyIds.Add)];
        }

        return methodologyIds;
    }

    // From the documents to the months of their project, and every other table by its key: the query of the full list begins with the
    // instances and the runs of everybody, and the submit gate asks for one document while a publish is not divided yet.
    // The seek hints leave only this order: with small tables the server began with the months and documents of everybody again.
    // The status is a literal: the index of the current runs has it in its filter.
    private const string BoundPeriodsOfDocumentsSql = """
        /* ecr:bound-periods-of-documents */
        SELECT d.Id AS DocumentId, p.PeriodKey, p.PeriodEnd
          FROM OPENJSON(@documents) WITH (Id bigint '$') AS x
          JOIN doc.Document AS d WITH (FORCESEEK(PK_Document(Id))) ON d.Id = x.Id
          JOIN doc.Period AS p WITH (FORCESEEK(UQ_Period(ProjectId))) ON p.ProjectId = d.ProjectId
         WHERE p.PeriodEnd >= @from AND (@before IS NULL OR p.PeriodEnd < @before)
           AND EXISTS (SELECT 1 FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance(PeriodKey, DocumentId)))
                        WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id)
           AND (EXISTS (SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK(UX_CalculationRun_Current(ProjectId, PeriodKey, DocumentId)))
                         WHERE r.ProjectId = p.ProjectId AND r.PeriodKey = p.PeriodKey AND r.DocumentId = d.Id AND r.[Status] = 'Current')
             OR EXISTS (SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK(UX_CalculationRun_Current(ProjectId, PeriodKey, DocumentId)))
                         WHERE r.ProjectId = p.ProjectId AND r.PeriodKey = p.PeriodKey AND r.DocumentId IS NULL AND r.[Status] = 'Current'))
           AND EXISTS (SELECT 1
                         FROM doc.Period AS q
                         JOIN doc.TableInstance AS t WITH (FORCESEEK(UQ_TableInstance(PeriodKey, DocumentId)))
                           ON t.PeriodKey = q.PeriodKey AND t.DocumentId = d.Id
                         JOIN cfg.ColumnDef AS c ON c.TableDefId = t.TableDefId
                         JOIN cfg.CalculationBinding AS b WITH (FORCESEEK(UQ_CalculationBinding(ColumnDefId))) ON b.ColumnDefId = c.Id
                        WHERE q.ProjectId = p.ProjectId AND q.PeriodKey / 100 = p.PeriodKey / 100 AND b.IsActive = 1
                          AND b.MethodologyId IN (SELECT m.Id FROM OPENJSON(@methodologies) WITH (Id int '$') AS m))
         ORDER BY d.Id, p.PeriodKey
        """;

    /// <summary>The bound periods of some documents whose results are shown now (a current run of the document or of its project).</summary>
    private async Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundPeriodsOfAsync(
        IReadOnlyCollection<int> methodologyIds, DateOnly endFrom, DateOnly? endBefore, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<BoundPeriodRow>(
                BoundPeriodsOfDocumentsSql,
                new SqlParameter("@documents", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(documentIds) },
                new SqlParameter("@methodologies", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(methodologyIds) },
                new SqlParameter("@from", SqlDbType.Date) { Value = endFrom },
                new SqlParameter("@before", SqlDbType.Date) { Value = endBefore is { } before ? before : DBNull.Value })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => new BoundDocumentPeriod(r.DocumentId, r.PeriodKey, r.PeriodEnd))];
    }

    private sealed record BoundPeriodRow(long DocumentId, int PeriodKey, DateOnly PeriodEnd);

    /// <inheritdoc />
    public void Add(CalculationBinding binding) => db.CalculationBindings.Add(binding);

    /// <summary>Run statuses whose run produced results (<see cref="Ecr.Domain.Entities.Calculations.CalculationRun.Complete"/>, current switch).</summary>
    private static readonly string[] ResultStatuses =
        ["Succeeded", Ecr.Domain.Entities.Calculations.CalculationRun.CurrentStatus, Ecr.Domain.Entities.Calculations.CalculationRun.SupersededStatus];
}
