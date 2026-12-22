// src/Ecr.Infrastructure/Persistence/RegistryUseStore.cs
using System.Text.Json;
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
        db.RegistryUses.AddRange(
            wanted.Select(u => RegistryUse.ForMethodologyFormula(methodologyVersionId, u.FormulaCode!, u.RegistryDefId, fieldPath: null)));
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
}