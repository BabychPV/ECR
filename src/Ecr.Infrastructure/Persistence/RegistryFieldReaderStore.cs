using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="IRegistryFieldReaderStore"/>
public sealed class RegistryFieldReaderStore(EcrDbContext db) : IRegistryFieldReaderStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryPathUse>> ListCurrentPathUsesAsync(CancellationToken ct)
    {
        // One query per kind of reader. A path that names no field (null) is a read of the registry as a whole.
        var formulas = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.TemplateFormulaSource && use.FieldPath != null
                join formula in db.FormulaDefs.AsNoTracking() on use.SourceId equals formula.Id
                where !formula.IsDeleted
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !table.IsDeleted && !sheet.IsDeleted && version.Status == TemplateVersionStatus.Published
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                select new
                {
                    use.RegistryDefId, use.FieldPath, formula.Id, Template = template.Code, version.Version, VersionId = version.Id,
                    Sheet = sheet.Code, Table = table.Code, TemplateId = template.Id,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        // The newest published version of every methodology is the one that is written next; older ones are history.
        var methodology = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.MethodologyVersionSource && use.FieldPath != null
                join version in db.MethodologyVersions.AsNoTracking() on use.SourceId equals version.Id
                where version.Status == TemplateVersionStatus.Published
                      && !db.MethodologyVersions.Any(newer => newer.MethodologyId == version.MethodologyId
                                                              && newer.Status == TemplateVersionStatus.Published
                                                              && (newer.PublishedAt > version.PublishedAt
                                                                  || (newer.PublishedAt == version.PublishedAt && newer.Id > version.Id)))
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                select new
                {
                    use.RegistryDefId, use.FieldPath, use.FormulaCode, version.Id, version.MethodologyId, version.Version, owner.Code,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        var rules = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.RegistryRuleSource && use.FieldPath != null
                join rule in db.RegistryRuleDefs.AsNoTracking() on use.SourceId equals rule.Id
                where rule.IsActive
                join owner in db.RegistryDefs.AsNoTracking() on rule.RegistryDefId equals owner.Id
                where owner.IsActive
                select new { use.RegistryDefId, use.FieldPath, rule.Id, Owner = owner.Code, Rule = rule.Code })
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. formulas.Select(f => new RegistryPathUse(
                f.RegistryDefId, f.FieldPath!, UsageKinds.TemplateFormula, Text(f.Id),
                $"{f.Template} v{f.Version}: {f.Sheet}.{f.Table}", null)),
            .. methodology.Select(m => new RegistryPathUse(
                m.RegistryDefId, m.FieldPath!, UsageKinds.MethodologyFormula, Text(m.Id) + ":" + m.FormulaCode,
                $"{m.Code} v{m.Version}" + (m.FormulaCode is null ? string.Empty : "." + m.FormulaCode),
                "/admin/methodologies/" + Text(m.MethodologyId) + "/versions")),
            .. rules.Select(r => new RegistryPathUse(
                r.RegistryDefId, r.FieldPath!, UsageKinds.RegistryRule, Text(r.Id), r.Owner + "." + r.Rule,
                "/admin/registries/" + r.Owner + "/definition")),
        ];
    }

    /// <inheritdoc />
    public Task<int> CountEntriesWithValueAsync(int registryFieldDefId, CancellationToken ct)
        => db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryFieldDefId == registryFieldDefId)
            .Select(v => v.RegistryEntryId)
            .Distinct()
            .CountAsync(ct);

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);
}
