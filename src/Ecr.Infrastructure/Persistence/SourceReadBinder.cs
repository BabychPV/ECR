using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ no-hardcode PR3: коди з опису ребер <c>DOCVALUE</c> (<see cref="FormulaDependency.DescribeSourceRead"/>) → id. Шаблон —
/// за кодом; таблиця — серед таблиць ПОТОЧНОЇ опублікованої версії шаблону-джерела (найпізніша публікація, як у переліку
/// шаблонів-джерел редактора); довідник R — за кодом. Чого не знайдено — ребро стає «усі таблиці» (консервативно).
/// </summary>
internal static class SourceReadBinder
{
    /// <summary>Прив'язує описані ребра; ребра методологій без відомого шаблону повертаються як непридатні.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="edges">Ребра виду 6 з описом читання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ребра, шаблон яких не знайдено (їх не зберігати: CHECK <c>CK_FDep_SourceDocument</c>).</returns>
    public static async Task<IReadOnlyList<FormulaDependency>> BindAsync(
        EcrDbContext db, IReadOnlyCollection<FormulaDependency> edges, CancellationToken ct)
    {
        var described = edges
            .Where(e => e.DependsOnKind == FormulaDependency.SourceDocumentKind && e.SourceTableKind is not null && e.RowKey is not null)
            .ToList();
        if (described.Count == 0)
        {
            return [];
        }

        var unknownCodes = described.Where(e => e.SourceTemplateId is null).Select(e => e.RowKey!).Distinct().ToList();
        var templateIds = unknownCodes.Count == 0
            ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            : (await db.Templates.AsNoTracking().Where(t => unknownCodes.Contains(t.Code))
                    .Select(t => new { t.Id, t.Code }).ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(t => t.Code, t => t.Id, StringComparer.OrdinalIgnoreCase);
        var unbound = new List<FormulaDependency>();
        foreach (var edge in described.Where(e => e.SourceTemplateId is null))
        {
            if (templateIds.TryGetValue(edge.RowKey!, out var id))
            {
                edge.BindSourceTemplate(id);
            }
            else
            {
                unbound.Add(edge);
            }
        }

        var bound = described.Where(e => e.SourceTemplateId is not null).ToList();
        var templates = bound.Select(e => e.SourceTemplateId!.Value).Distinct().ToList();
        var versions = (await db.TemplateVersions.AsNoTracking()
                .Where(v => templates.Contains(v.TemplateId) && v.Status == TemplateVersionStatus.Published)
                .Select(v => new { v.Id, v.TemplateId, v.PublishedAt })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(v => v.TemplateId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First().Id);
        var versionIds = versions.Values.ToList();
        var tables = (await (
                    from s in db.SheetDefs.AsNoTracking()
                    where versionIds.Contains(s.TemplateVersionId) && !s.IsDeleted
                    join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                    where !d.IsDeleted
                    select new { s.TemplateVersionId, d.Id, d.Code })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(t => (t.TemplateVersionId, Code: t.Code.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Min(t => t.Id));

        var registryCodes = bound.Where(e => e.SourceRegistryCode is not null).Select(e => e.SourceRegistryCode!).Distinct().ToList();
        var registries = registryCodes.Count == 0
            ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            : (await db.RegistryDefs.AsNoTracking().Where(r => registryCodes.Contains(r.Code))
                    .Select(r => new { r.Id, r.Code }).ToListAsync(ct).ConfigureAwait(false))
                .GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Min(r => r.Id), StringComparer.OrdinalIgnoreCase);

        foreach (var edge in bound)
        {
            int? table = edge.SourceTableCode is { } code
                         && versions.TryGetValue(edge.SourceTemplateId!.Value, out var version)
                         && tables.TryGetValue((version, code.ToUpperInvariant()), out var tableId)
                ? tableId
                : null;
            int? registry = edge.SourceRegistryCode is { } r && registries.TryGetValue(r, out var registryId) ? registryId : null;
            edge.BindSourceRead(table, registry);
        }

        return unbound;
    }
}
