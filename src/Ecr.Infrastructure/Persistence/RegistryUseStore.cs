// src/Ecr.Infrastructure/Persistence/RegistryUseStore.cs
using System.Text.Json;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IRegistryUseStore"/> над <see cref="EcrDbContext"/> (RT-23b).</summary>
/// <remarks>
/// ⚠ Не зберігає сама: видалення старих ребер версії й вставка нових лягають у той самий
/// <c>SaveChanges</c> <c>IUnitOfWork</c>, що й публікація методології, — проміжного стану
/// «ребер немає» ніхто не бачить, порядок блокувань публікації не змінено.
/// </remarks>
public sealed class RegistryUseStore(EcrDbContext db) : IRegistryUseStore
{
    /// <inheritdoc />
    public async Task ReplaceMethodologyUsesAsync(
        int methodologyVersionId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uses);

        // Substances of a script version are written by the same save: they are still in the change tracker, not in the table.
        var staged = db.ChangeTracker.Entries<MethodologySubstance>()
            .Where(e => e.Entity.MethodologyVersionId == methodologyVersionId)
            .ToList();
        var added = JsonSerializer.Serialize(staged.Where(e => e.State == EntityState.Added).Select(e => e.Entity.SubstanceEntryId));
        var removed = JsonSerializer.Serialize(staged.Where(e => e.State == EntityState.Deleted).Select(e => e.Entity.Id));

        // ⚠ Лише ребра ЦІЄЇ версії методології (SourceKind = 1): ребра шаблонів (0), правил
        // довідників (2) і інших версій — не чіпаємо, навіть якщо SourceId збігся числом.
        // The same read brings the implicit uses (Id < 0, MethodologyImplicitRegistryUses): no extra command.
        var rows = await db.RegistryUses
            .FromSqlRaw(MethodologyImplicitRegistryUses.OfVersionSql, methodologyVersionId, added, removed)
            .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == methodologyVersionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var wanted = rows.Where(u => u.Id < 0).ToList();
        foreach (var row in wanted)
        {
            db.Entry(row).State = EntityState.Detached;
        }

        db.RegistryUses.RemoveRange(rows.Where(u => u.Id > 0));
        var recorded = uses.Select(u => u.RegistryDefId).ToHashSet();
        db.RegistryUses.AddRange(wanted
            .Where(u => u.FormulaCode != RegistryReadReasons.Library || !recorded.Contains(u.RegistryDefId))
            .Select(u => RegistryUse.ForMethodologyFormula(methodologyVersionId, u.FormulaCode!, u.RegistryDefId, fieldPath: null)));
        db.RegistryUses.AddRange(uses);
    }

    /// <inheritdoc />
    public async Task ReplaceRowFilterUsesAsync(int methodologyId, string? registryCode, CancellationToken ct)
    {
        var versions = db.MethodologyVersions
            .Where(v => v.MethodologyId == methodologyId && v.Status != TemplateVersionStatus.Draft)
            .Select(v => v.Id);
        db.RegistryUses.RemoveRange(await db.RegistryUses
            .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource
                        && u.FormulaCode == MethodologyImplicitRegistryUses.RowFilter
                        && versions.Contains(u.SourceId))
            .ToListAsync(ct)
            .ConfigureAwait(false));
        if (registryCode is null)
        {
            return;
        }

        var wanted = await (
                from versionId in versions
                from registry in db.RegistryDefs
                where registry.Code == registryCode
                select new { versionId, registry.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        db.RegistryUses.AddRange(wanted.Select(w => RegistryUse.ForMethodologyFormula(
            w.versionId, MethodologyImplicitRegistryUses.RowFilter, w.Id, fieldPath: null)));
    }

    /// <inheritdoc />
    public async Task ReplaceTemplateUsesAsync(int templateVersionId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uses);
        var formulas =
            from formula in db.FormulaDefs
            join table in db.TableDefs on formula.TableDefId equals table.Id
            join sheet in db.SheetDefs on table.SheetDefId equals sheet.Id
            where sheet.TemplateVersionId == templateVersionId
            select formula.Id;
        db.RegistryUses.RemoveRange(await db.RegistryUses
            .Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && formulas.Contains(u.SourceId))
            .ToListAsync(ct)
            .ConfigureAwait(false));
        db.RegistryUses.AddRange(uses);
    }

    /// <summary>Published and deprecated versions that import the library, directly or through other libraries, with their methodologies.</summary>
    /// <param name="db">Context.</param>
    /// <param name="libraryMethodologyId">Library.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<Dictionary<int, int>> ImportersOfAsync(EcrDbContext db, int libraryMethodologyId, CancellationToken ct)
    {
        var imports = await (
                from import in db.MethodologyImports.AsNoTracking()
                join version in db.MethodologyVersions.AsNoTracking() on import.MethodologyVersionId equals version.Id
                where version.Status != TemplateVersionStatus.Draft
                select new { VersionId = version.Id, version.MethodologyId, import.ImportedMethodologyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var reached = new HashSet<int> { libraryMethodologyId };
        var importers = new Dictionary<int, int>();
        for (var before = -1; before != importers.Count;)
        {
            before = importers.Count;
            foreach (var import in imports.Where(i => reached.Contains(i.ImportedMethodologyId)))
            {
                importers[import.VersionId] = import.MethodologyId;
            }

            reached.UnionWith(importers.Values);
        }

        return importers;
    }

    /// <inheritdoc />
    public async Task AddImporterUsesAsync(
        int libraryMethodologyId, IReadOnlyCollection<int> registryDefIds, bool readsCallerEntries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        if (registryDefIds.Count == 0 && !readsCallerEntries)
        {
            return;
        }

        var importers = await ImportersOfAsync(db, libraryMethodologyId, ct).ConfigureAwait(false);
        if (importers.Count == 0)
        {
            return;
        }

        var versionIds = importers.Keys.ToList();
        var known = (await db.RegistryUses.AsNoTracking()
                .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource && versionIds.Contains(u.SourceId))
                .Select(u => new { u.SourceId, u.RegistryDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(u => (Version: u.SourceId, Registry: u.RegistryDefId))
            .ToHashSet();
        var wanted = versionIds.SelectMany(v => registryDefIds.Select(r => (Version: v, Registry: r, Reason: RegistryReadReasons.Library))).ToList();
        if (readsCallerEntries)
        {
            var methodologyIds = importers.Values.Distinct().ToList();
            var lookups = await (
                    from binding in db.CalculationBindings.AsNoTracking()
                    where methodologyIds.Contains(binding.MethodologyId)
                    join column in db.ColumnDefs.AsNoTracking() on binding.TableDefId equals column.TableDefId
                    where !column.IsDeleted && column.LookupRegistryDefId != null
                    select new { binding.MethodologyId, RegistryId = column.LookupRegistryDefId!.Value })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var references = (await db.RegistryFieldDefs.AsNoTracking()
                    .Where(f => f.DataType == CellDataType.Lookup && f.RefRegistryDefId != null)
                    .Select(f => new { f.RegistryDefId, Target = f.RefRegistryDefId!.Value })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToLookup(f => f.RegistryDefId, f => f.Target);
            foreach (var (version, methodologyId) in importers)
            {
                // What the run of the importer loads (RegistrySnapshotLoader): the entry can belong to any of these.
                List<int> loaded =
                [
                    .. lookups.Where(l => l.MethodologyId == methodologyId).Select(l => l.RegistryId)
                        .Concat(known.Where(k => k.Version == version).Select(k => k.Registry)).Concat(registryDefIds).Distinct(),
                ];
                var seen = loaded.ToHashSet();
                for (var i = 0; i < loaded.Count; i++)
                {
                    loaded.AddRange(references[loaded[i]].Where(seen.Add));
                }

                wanted.AddRange(loaded.Select(r => (version, r, RegistryReadReasons.PossibleLookupColumn)));
            }
        }

        foreach (var (version, registry, reason) in wanted)
        {
            if (known.Add((version, registry)))
            {
                db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version, reason, registry, fieldPath: null));
            }
        }
    }
}