using System.Globalization;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="IRegistryFieldReaderStore"/>
/// <remarks>
/// The text filters are only a shortcut and are wider than needed: a registry field is read by <c>REGFIELD(</c> or <c>ROW.</c>,
/// and a script can also call a library that does it (<c>import</c>).
/// </remarks>
public sealed class RegistryFieldReaderStore(EcrDbContext db) : IRegistryFieldReaderStore
{
    private const string Binary = "Latin1_General_BIN2";

    /// <inheritdoc />
    public async Task<IReadOnlyList<TemplateReaderText>> ListTemplateReadersAsync(CancellationToken ct)
    {
        var formulas = await (
                from formula in db.FormulaDefs.AsNoTracking()
                where !formula.IsDeleted
                      && (EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(formula.Expression), Binary), "%REGFIELD%")
                          || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(formula.Expression), Binary), "%ROW.%"))
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !table.IsDeleted && !sheet.IsDeleted && version.Status == TemplateVersionStatus.Published
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                select new
                {
                    VersionId = version.Id, formula.Id, formula.Expression, formula.Dialect, Template = template.Code, version.Version,
                    Sheet = sheet.Code, Table = table.Code,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        var rules = await (
                from rule in db.ValidationRules.AsNoTracking()
                where rule.IsActive
                      && (EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(rule.Expression), Binary), "%REGFIELD%")
                          || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(rule.Expression), Binary), "%ROW.%"))
                join table in db.TableDefs.AsNoTracking() on rule.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !table.IsDeleted && !sheet.IsDeleted && version.Status == TemplateVersionStatus.Published
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                select new
                {
                    VersionId = version.Id, rule.Id, rule.Expression, Template = template.Code, version.Version,
                    Sheet = sheet.Code, Table = table.Code,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. formulas.Select(f => new TemplateReaderText(
                f.VersionId, UsageKinds.TemplateFormula, Text(f.Id), f.Expression, f.Dialect,
                $"{f.Template} v{f.Version}: {f.Sheet}.{f.Table}")),
            .. rules.Select(r => new TemplateReaderText(
                r.VersionId, UsageKinds.ValidationRule, Text(r.Id), r.Expression, ExpressionDialect.Template,
                $"{r.Template} v{r.Version}: {r.Sheet}.{r.Table}")),
        ];
    }

    /// <inheritdoc />
    public async Task<ILookup<int, LookupColumn>> ListLookupColumnsAsync(
        IReadOnlyCollection<int> templateVersionIds, CancellationToken ct)
    {
        var columns = await (
                from column in db.ColumnDefs.AsNoTracking()
                where !column.IsDeleted && column.DataType == CellDataType.Lookup && column.LookupRegistryDefId != null
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where !table.IsDeleted && !sheet.IsDeleted && templateVersionIds.Contains(sheet.TemplateVersionId)
                join registry in db.RegistryDefs.AsNoTracking() on column.LookupRegistryDefId equals registry.Id
                select new { sheet.TemplateVersionId, column.Code, Registry = registry.Code, RegistryId = registry.Id })
            .ToListAsync(ct).ConfigureAwait(false);

        var header = await (
                from field in db.HeaderFieldDefs.AsNoTracking()
                where !field.IsDeleted && field.DataType == CellDataType.Lookup && field.LookupRegistryDefId != null
                      && templateVersionIds.Contains(field.TemplateVersionId)
                join registry in db.RegistryDefs.AsNoTracking() on field.LookupRegistryDefId equals registry.Id
                select new { field.TemplateVersionId, field.Code, Registry = registry.Code, RegistryId = registry.Id })
            .ToListAsync(ct).ConfigureAwait(false);

        return columns
            .Select(c => (c.TemplateVersionId, Column: new LookupColumn(c.Code, c.Registry, c.RegistryId, HasDefault: false)))
            .Concat(header.Select(h => (
                h.TemplateVersionId,
                Column: new LookupColumn(TemplateRegistryUses.HeaderColumnCode(h.Code), h.Registry, h.RegistryId, HasDefault: false))))
            .ToLookup(c => c.TemplateVersionId, c => c.Column);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyReaderVersion>> ListMethodologyVersionsAsync(
        IReadOnlyCollection<int> registryDefIds, CancellationToken ct)
        => await (
                from version in db.MethodologyVersions.AsNoTracking()
                where version.Status == TemplateVersionStatus.Published
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                select new MethodologyReaderVersion(
                    version.Id,
                    version.MethodologyId,
                    owner.Code,
                    version.Version,
                    version.EffectiveFrom,
                    version.Engine == MethodologyEngine.Script,
                    version.Engine == MethodologyEngine.Script && version.ScriptText != null
                    && db.RegistryUses.Any(u => u.SourceKind == RegistryUse.MethodologyVersionSource
                                                && u.SourceId == version.Id && registryDefIds.Contains(u.RegistryDefId))
                    && (EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), Binary), "%REGFIELD%")
                        || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), Binary), "%ROW.%")
                        || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), Binary), "%IMPORT%"))))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryPathUse>> ListRecordedPathUsesAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        var methodology = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.MethodologyVersionSource && use.FieldPath != null
                      && methodologyVersionIds.Contains(use.SourceId)
                join version in db.MethodologyVersions.AsNoTracking() on use.SourceId equals version.Id
                where version.Engine != MethodologyEngine.Script // a script is read from its text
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

        // DOCVALUE picks rows of another document by a field of a registry entry: a read of that field too.
        var fromMethodologies = await (
                from edge in db.FormulaDependencies.AsNoTracking()
                where edge.SourceRegistryField != null && edge.SourceRegistryDefId != null && edge.MethodologyVersionId != null
                      && methodologyVersionIds.Contains(edge.MethodologyVersionId.Value)
                join version in db.MethodologyVersions.AsNoTracking() on edge.MethodologyVersionId equals version.Id
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                select new
                {
                    RegistryDefId = edge.SourceRegistryDefId!.Value, edge.SourceRegistryField, version.Id, version.MethodologyId,
                    version.Version, owner.Code,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        var fromTemplates = await (
                from edge in db.FormulaDependencies.AsNoTracking()
                where edge.SourceRegistryField != null && edge.SourceRegistryDefId != null
                join formula in db.FormulaDefs.AsNoTracking() on edge.FormulaDefId equals formula.Id
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !formula.IsDeleted && !table.IsDeleted && !sheet.IsDeleted && version.Status == TemplateVersionStatus.Published
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                select new
                {
                    RegistryDefId = edge.SourceRegistryDefId!.Value, edge.SourceRegistryField, formula.Id, Template = template.Code,
                    version.Version, Sheet = sheet.Code, Table = table.Code,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. fromMethodologies.Select(m => new RegistryPathUse(
                m.RegistryDefId, m.SourceRegistryField!, UsageKinds.MethodologyFormula, Text(m.Id) + ":source",
                $"{m.Code} v{m.Version}", "/admin/methodologies/" + Text(m.MethodologyId) + "/versions")),
            .. fromTemplates.Select(f => new RegistryPathUse(
                f.RegistryDefId, f.SourceRegistryField!, UsageKinds.TemplateFormula, Text(f.Id),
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
    public async Task<IReadOnlyList<(string OwnerCode, RegistryRuleDef Rule)>> ListFieldRulesAsync(CancellationToken ct)
    {
        var rules = await (
                from rule in db.RegistryRuleDefs.AsNoTracking()
                where rule.IsActive
                      && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(rule.Expression), Binary), "%REGFIELD%")
                join owner in db.RegistryDefs.AsNoTracking() on rule.RegistryDefId equals owner.Id
                where owner.IsActive
                select new { owner.Code, Rule = rule })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rules.Select(r => (r.Code, r.Rule))];
    }

    /// <inheritdoc />
    public async Task<DateOnly?> EarliestOpenMonthAsync(DateTime utcNow, CancellationToken ct)
    {
        var open = await db.Periods.AsNoTracking()
            .Where(p => p.State == PeriodState.Open || p.State == PeriodState.Grace
                        || (p.ReopenedUntil != null && p.ReopenedUntil > utcNow))
            .MinAsync(p => (DateOnly?)p.PeriodStart, ct).ConfigureAwait(false);

        // One document can be reopened while its month stays closed for the others.
        var reopened = await (
                from reopen in db.DocumentPeriodReopens.AsNoTracking()
                where reopen.ClosedAt == null && reopen.OpenUntil > utcNow
                join document in db.Documents.AsNoTracking() on reopen.DocumentId equals document.Id
                join period in db.Periods.AsNoTracking()
                    on new { document.ProjectId, Key = reopen.PeriodKeyValue }
                    equals new { period.ProjectId, Key = period.PeriodKeyValue }
                select (DateOnly?)period.PeriodStart)
            .MinAsync(ct).ConfigureAwait(false);

        return reopened is { } r && (open is null || r < open) ? r : open;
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
