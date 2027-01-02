using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Flert;
using Ecr.Application.Registries.Nae;
using Ecr.Application.ReportDatasets;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="IRegistryFieldReaderStore"/>
/// <remarks>
/// The text filters are only a shortcut and are wider than needed: a registry field is read by <c>REGFIELD(</c> or <c>ROW.</c>,
/// and a script can also call a library that does it (<c>import</c>).
/// </remarks>
public sealed class RegistryFieldReaderStore(EcrDbContext db) : IRegistryFieldReaderStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string Binary = "Latin1_General_BIN2";

    /// <inheritdoc />
    public async Task<IReadOnlyList<TemplateReaderText>> ListTemplateReadersAsync(
        IReadOnlyDictionary<int, string> versions, CancellationToken ct)
    {
        var ids = versions.Keys.ToList();
        var formulas = await (
                from formula in db.FormulaDefs.AsNoTracking()
                where !formula.IsDeleted
                      && (EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(formula.Expression), Binary), "%REGFIELD%")
                          || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(formula.Expression), Binary), "%ROW[^A-Z0-9_]%"))
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !table.IsDeleted && !sheet.IsDeleted && ids.Contains(version.Id)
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
                          || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(rule.Expression), Binary), "%ROW[^A-Z0-9_]%"))
                join table in db.TableDefs.AsNoTracking() on rule.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !table.IsDeleted && !sheet.IsDeleted && ids.Contains(version.Id)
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
                $"{f.Template} v{f.Version}: {f.Sheet}.{f.Table}" + versions[f.VersionId])),
            .. rules.Select(r => new TemplateReaderText(
                r.VersionId, UsageKinds.ValidationRule, Text(r.Id), r.Expression, ExpressionDialect.Template,
                $"{r.Template} v{r.Version}: {r.Sheet}.{r.Table}" + versions[r.VersionId])),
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
                where version.Status == TemplateVersionStatus.Published || version.Status == TemplateVersionStatus.Deprecated
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                select new MethodologyReaderVersion(
                    version.Id,
                    version.MethodologyId,
                    owner.Code,
                    version.Version,
                    version.EffectiveFrom,
                    version.Engine == MethodologyEngine.Script,
                    version.Engine == MethodologyEngine.Script && version.ScriptText != null
                    // A library names no registry for an entry it is handed, so it has no recorded use: its text alone decides.
                    && (owner.Kind == MethodologyKind.Library
                        || db.RegistryUses.Any(u => u.SourceKind == RegistryUse.MethodologyVersionSource
                                                    && u.SourceId == version.Id && registryDefIds.Contains(u.RegistryDefId)))
                    && (EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), Binary), "%REGFIELD%")
                        || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), Binary), "%ROW[^A-Z0-9_]%")
                        || EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), Binary), "%IMPORT%")),
                    version.Status == TemplateVersionStatus.Published,
                    owner.Kind == MethodologyKind.Library))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>> ListImporterVersionsAsync(int libraryMethodologyId, CancellationToken ct)
        => (await RegistryUseStore.ImportersOfAsync(db, libraryMethodologyId, ct).ConfigureAwait(false)).Keys.ToHashSet();

    /// <inheritdoc />
    public async Task<ILookup<int, int>> ListImportsAsync(CancellationToken ct)
        => (await (
                from import in db.MethodologyImports.AsNoTracking()
                join version in db.MethodologyVersions.AsNoTracking() on import.MethodologyVersionId equals version.Id
                where version.Status != TemplateVersionStatus.Draft
                select new { import.MethodologyVersionId, import.ImportedMethodologyId })
            .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(i => i.MethodologyVersionId, i => i.ImportedMethodologyId);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FormulaText>> ListFormulaTextsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
        => await IdPortions.ReadAsync(
            methodologyVersionIds,
            portion => db.MethodologyFormulas.AsNoTracking()
                .Where(f => portion.Contains(f.MethodologyVersionId))
                .OrderBy(f => f.Id)
                .Select(f => new FormulaText(f.Id, f.MethodologyVersionId, f.Code, f.Expression)),
            ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScriptSource>> ListScriptSourcesAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        var ids = methodologyVersionIds.ToList();
        return await (
                from version in db.MethodologyVersions.AsNoTracking()
                where ids.Contains(version.Id) && version.ScriptText != null
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                select new ScriptSource(
                    version.Id, owner.Code, owner.Kind, version.Level, version.NumericMode, version.ScriptHash,
                    EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText!), Binary), "%IMPORT%")))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string>> ListScriptTextsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        var ids = methodologyVersionIds.ToList();
        return await db.MethodologyVersions.AsNoTracking()
            .Where(v => ids.Contains(v.Id) && v.ScriptText != null)
            .ToDictionaryAsync(v => v.Id, v => v.ScriptText!, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ILookup<int, LookupColumn>> ListScriptLookupColumnsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        var ids = methodologyIds.ToList();
        var columns = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where ids.Contains(binding.MethodologyId)
                join column in db.ColumnDefs.AsNoTracking() on binding.TableDefId equals column.TableDefId
                where !column.IsDeleted
                join registry in db.RegistryDefs.AsNoTracking() on column.LookupRegistryDefId equals (int?)registry.Id
                select new { binding.MethodologyId, column.Code, Registry = registry.Code, registry.Id })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return columns.OrderBy(c => c.Code, StringComparer.Ordinal).ThenBy(c => c.Id)
            .ToLookup(c => c.MethodologyId, c => new LookupColumn(c.Code, c.Registry, c.Id, HasDefault: false));
    }

    /// <inheritdoc />
    public async Task<string> LibraryStampAsync(CancellationToken ct)
    {
        var versions = await (
                from version in db.MethodologyVersions.AsNoTracking()
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                // Libraries only: a published script of another kind has an output, an importer compiles every import as a
                // library, where an output is an error, so a script that imports it never calculates.
                where owner.Kind == MethodologyKind.Library && version.Status != TemplateVersionStatus.Draft
                orderby version.Id
                select new { version.Id, owner.Code, version.Status, version.EffectiveFrom, version.Engine, version.ScriptHash })
            .ToListAsync(ct).ConfigureAwait(false);

        return string.Join(';', versions.Select(v => FormattableString.Invariant(
            $"{v.Id},{v.Code},{v.Status},{v.EffectiveFrom:O},{v.Engine},{Convert.ToHexString(v.ScriptHash ?? [])}")));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryPathUse>> ListRecordedPathUsesAsync(
        IReadOnlyDictionary<int, string> methodologyVersions, IReadOnlyDictionary<int, string> templateVersions,
        CancellationToken ct)
    {
        var methodologyVersionIds = methodologyVersions.Keys.ToList();
        var templateVersionIds = templateVersions.Keys.ToList();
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
                where !formula.IsDeleted && !table.IsDeleted && !sheet.IsDeleted && templateVersionIds.Contains(version.Id)
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                select new
                {
                    RegistryDefId = edge.SourceRegistryDefId!.Value, edge.SourceRegistryField, formula.Id, Template = template.Code,
                    version.Version, VersionId = version.Id, Sheet = sheet.Code, Table = table.Code,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. fromMethodologies.Select(m => new RegistryPathUse(
                m.RegistryDefId, m.SourceRegistryField!, UsageKinds.MethodologyFormula, Text(m.Id) + ":source",
                $"{m.Code} v{m.Version}" + methodologyVersions[m.Id], "/admin/methodologies/" + Text(m.MethodologyId) + "/versions")),
            .. fromTemplates.Select(f => new RegistryPathUse(
                f.RegistryDefId, f.SourceRegistryField!, UsageKinds.TemplateFormula, Text(f.Id),
                $"{f.Template} v{f.Version}: {f.Sheet}.{f.Table}" + templateVersions[f.VersionId], null)),
            .. methodology.Select(m => new RegistryPathUse(
                m.RegistryDefId, m.FieldPath!, UsageKinds.MethodologyFormula, Text(m.Id) + ":" + m.FormulaCode,
                $"{m.Code} v{m.Version}" + (m.FormulaCode is null ? string.Empty : "." + m.FormulaCode) + methodologyVersions[m.Id],
                "/admin/methodologies/" + Text(m.MethodologyId) + "/versions")),
            .. rules.Select(r => new RegistryPathUse(
                r.RegistryDefId, r.FieldPath!, UsageKinds.RegistryRule, Text(r.Id), r.Owner + "." + r.Rule,
                "/admin/registries/" + r.Owner + "/definition")),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsageItemDto>> ListRecordedWholeUsesAsync(
        int registryDefId, IReadOnlyDictionary<int, string> methodologyVersions, CancellationToken ct)
    {
        var ids = methodologyVersions.Keys.ToList();
        var methodology = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.MethodologyVersionSource && use.RegistryDefId == registryDefId && use.FieldPath == null
                      && use.FormulaCode != null && !use.FormulaCode.StartsWith(RegistryReadReasons.Mark) && ids.Contains(use.SourceId)
                join version in db.MethodologyVersions.AsNoTracking() on use.SourceId equals version.Id
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                select new
                {
                    use.FormulaCode, version.Id, version.MethodologyId, version.Version, owner.Code,
                    IsScript = version.Engine == MethodologyEngine.Script,
                })
            .ToListAsync(ct).ConfigureAwait(false);

        var rules = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.RegistryRuleSource && use.RegistryDefId == registryDefId && use.FieldPath == null
                join rule in db.RegistryRuleDefs.AsNoTracking() on use.SourceId equals rule.Id
                where rule.IsActive
                join owner in db.RegistryDefs.AsNoTracking() on rule.RegistryDefId equals owner.Id
                where owner.IsActive
                select new { rule.Id, Owner = owner.Code, Rule = rule.Code })
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. methodology.Select(m => new UsageItemDto(
                UsageKinds.MethodologyFormula, Text(m.Id) + (m.IsScript ? string.Empty : ":" + m.FormulaCode),
                $"{m.Code} v{m.Version}" + (m.IsScript ? string.Empty : "." + m.FormulaCode) + methodologyVersions[m.Id],
                "/admin/methodologies/" + Text(m.MethodologyId) + "/versions")),
            .. rules.Select(r => new UsageItemDto(
                UsageKinds.RegistryRule, Text(r.Id), r.Owner + "." + r.Rule, "/admin/registries/" + r.Owner + "/definition")),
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
    public async Task<IReadOnlyList<UnapprovedMonth>> ListUnapprovedMonthsAsync(DateTime utcNow, CancellationToken ct)
    {
        // Approved - every included sheet of the document (a copy has a state of its own) is approved for the month. The months
        // are those a recalculation can still reach: not closed, or of an active project, or reopened.
        var months = await (
                from document in db.Documents.AsNoTracking()
                join period in db.Periods.AsNoTracking() on document.ProjectId equals period.ProjectId
                where (period.State != PeriodState.Closed
                       || period.ReopenedUntil > utcNow
                       || db.Projects.Any(p => p.Id == period.ProjectId && p.Status == ProjectStatus.Active)
                       || db.DocumentPeriodReopens.Any(r => r.DocumentId == document.Id && r.PeriodKeyValue == period.PeriodKeyValue
                                                            && r.ClosedAt == null && r.OpenUntil > utcNow))
                      && (!db.DocumentSheets.Any(s => s.DocumentId == document.Id && s.IsIncluded)
                          || db.DocumentSheets.Any(s => s.DocumentId == document.Id && s.IsIncluded
                              && !db.ApprovalStates.Any(a => a.DocumentId == document.Id && a.SheetDefId == s.SheetDefId
                                                             && a.PeriodKey == period.PeriodKeyValue
                                                             && a.Status == DocumentStatus.Approved
                                                             && a.SheetCopyId == (s.CopyOfId == null ? (long?)null : s.Id))))
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new { document.ProjectId, document.TemplateId, period.PeriodKeyValue, period.PeriodStart, period.PeriodEnd, project.PeriodKind })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. months.Select(m => new UnapprovedMonth(m.ProjectId, m.TemplateId, m.PeriodKeyValue, m.PeriodStart, m.PeriodEnd, m.PeriodKind))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DocumentMonth>> ListDocumentMonthsAsync(
        long documentId, int periodKey, bool year, CancellationToken ct)
    {
        var first = year ? periodKey / 100 * 100 : periodKey;
        var last = year ? first + 99 : periodKey;
        var months = await (
                from document in db.Documents.AsNoTracking()
                where document.Id == documentId
                join period in db.Periods.AsNoTracking() on document.ProjectId equals period.ProjectId
                where period.PeriodKeyValue >= first && period.PeriodKeyValue <= last
                orderby period.PeriodKeyValue
                select new
                {
                    document.ProjectId,
                    document.TemplateId,
                    period.PeriodKeyValue,
                    period.PeriodStart,
                    period.PeriodEnd,
                    // The same rule as in ListUnapprovedMonthsAsync.
                    Approved = db.DocumentSheets.Any(s => s.DocumentId == document.Id && s.IsIncluded)
                               && !db.DocumentSheets.Any(s => s.DocumentId == document.Id && s.IsIncluded
                                   && !db.ApprovalStates.Any(a => a.DocumentId == document.Id && a.SheetDefId == s.SheetDefId
                                                                  && a.PeriodKey == period.PeriodKeyValue
                                                                  && a.Status == DocumentStatus.Approved
                                                                  && a.SheetCopyId == (s.CopyOfId == null ? (long?)null : s.Id))),
                })
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. months.Select(m => new DocumentMonth(
                new UnapprovedMonth(m.ProjectId, m.TemplateId, m.PeriodKeyValue, m.PeriodStart, m.PeriodEnd), m.Approved)),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DateOnly>> ListLibraryDatesAsync(CancellationToken ct)
        => await (
                from version in db.MethodologyVersions.AsNoTracking()
                join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                where owner.Kind == MethodologyKind.Library && version.EffectiveFrom != null
                      && (version.Status == TemplateVersionStatus.Published || version.Status == TemplateVersionStatus.Deprecated)
                select version.EffectiveFrom!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>> ListBoundMethodologiesAsync(
        IReadOnlyCollection<int> templateVersionIds, CancellationToken ct)
    {
        var ids = templateVersionIds.ToList();
        var bound = await (
                from binding in db.CalculationBindings.AsNoTracking()
                join table in db.TableDefs.AsNoTracking() on binding.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where ids.Contains(sheet.TemplateVersionId)
                select binding.MethodologyId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return bound.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<(string Kind, int Id), IReadOnlyList<LocalizedText>>> ListReaderNamesAsync(
        IReadOnlyCollection<int> formulaIds, IReadOnlyCollection<int> ruleIds, IReadOnlyCollection<int> methodologyVersionIds,
        CancellationToken ct)
    {
        var result = new Dictionary<(string, int), IReadOnlyList<LocalizedText>>();
        if (formulaIds.Count > 0)
        {
            var ids = formulaIds.ToList();
            var formulas = await (
                    from formula in db.FormulaDefs.AsNoTracking()
                    where ids.Contains(formula.Id)
                    join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                    join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                    from column in db.ColumnDefs.AsNoTracking().Where(c => formula.ColumnDefId == c.Id).DefaultIfEmpty()
                    select new { formula.Id, Sheet = sheet.NameL10n, Table = table.NameL10n, Column = column == null ? null : column.HeaderL10n })
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var f in formulas)
            {
                result[(UsageKinds.TemplateFormula, f.Id)] = f.Column is null ? [f.Sheet, f.Table] : [f.Sheet, f.Table, f.Column];
            }
        }

        if (ruleIds.Count > 0)
        {
            var ids = ruleIds.ToList();
            var rules = await (
                    from rule in db.ValidationRules.AsNoTracking()
                    where ids.Contains(rule.Id)
                    join table in db.TableDefs.AsNoTracking() on rule.TableDefId equals table.Id
                    join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                    select new { rule.Id, Sheet = sheet.NameL10n, Table = table.NameL10n })
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var r in rules)
            {
                result[(UsageKinds.ValidationRule, r.Id)] = [r.Sheet, r.Table];
            }
        }

        if (methodologyVersionIds.Count > 0)
        {
            var ids = methodologyVersionIds.ToList();
            var versions = await (
                    from version in db.MethodologyVersions.AsNoTracking()
                    where ids.Contains(version.Id)
                    join owner in db.Methodologies.AsNoTracking() on version.MethodologyId equals owner.Id
                    select new { version.Id, owner.NameL10n })
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var v in versions)
            {
                result[(UsageKinds.MethodologyFormula, v.Id)] = [v.NameL10n];
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<KindedPeriod>>> ListCurrentTemplateVersionsAsync(
        IReadOnlyCollection<UnapprovedMonth> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);

        var used = await DocumentDependencies.DependencyGraphProvider
            .VersionsOfMonthsAsync(db, [.. months.Select(m => (m.ProjectId, m.TemplateId, m.PeriodKey)).Distinct()], ct)
            .ConfigureAwait(false);
        var kinds = months.GroupBy(m => m.ProjectId).ToDictionary(g => g.Key, g => g.First().Kind);
        var result = used.GroupBy(v => v.VersionId).ToDictionary(
            g => g.Key,
            g => (IReadOnlyList<KindedPeriod>)
                [.. g.Select(v => new KindedPeriod(v.PeriodKey, kinds[v.ProjectId])).Distinct().OrderBy(p => p.PeriodKey).ThenBy(p => p.Kind)]);

        // What a new project or a new step would take: the newest published version of each template.
        var published = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Published)
            .Select(v => new { v.Id, v.TemplateId, v.PublishedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var template in published.GroupBy(v => v.TemplateId))
        {
            result.TryAdd(template.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First().Id, []);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsageItemDto>> ListPermitBindingReadersAsync(
        int registryDefId, string fieldCode, IReadOnlyDictionary<int, string> versions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(versions);

        var ids = versions.Keys.ToList();
        var bound = await BoundColumns()
            .Where(b => ids.Contains(b.VersionId) && b.RegistryDefId == registryDefId && b.FieldCode == fieldCode)
            .ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. bound.Select(b => new UsageItemDto(
                UsageKinds.PermitBinding, Text(b.BindingId), Place(b) + versions[b.VersionId], null)),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitBindingRead>> ListPermitBindingReadsAsync(int templateVersionId, CancellationToken ct)
    {
        var bound = await BoundColumns().Where(b => b.VersionId == templateVersionId).ToListAsync(ct).ConfigureAwait(false);
        var registryIds = bound.Select(b => b.RegistryDefId).Distinct().ToList();
        var codes = await db.RegistryDefs.AsNoTracking()
            .Where(d => registryIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.Code, ct).ConfigureAwait(false);

        return [.. bound.Select(b => new PermitBindingRead(Place(b), codes[b.RegistryDefId], b.FieldCode))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsageItemDto>> ListReportDatasetUsesAsync(
        string registryCode, string fieldCode, CancellationToken ct)
    {
        // Not picked by the text of the description: a code with a sign that JSON escapes is not in it as it is written. There are few published sources.
        var sources = await (
                from source in db.Set<ReportDatasetSource>().AsNoTracking()
                where source.JoinsJson != null || source.BaseJson != null
                join revision in db.Set<ReportDatasetRevision>().AsNoTracking() on source.RevisionId equals revision.Id
                where revision.Status == ReportDatasetRevisionStatus.Published
                join dataset in db.Set<ReportDataset>().AsNoTracking() on revision.DatasetId equals dataset.Id
                where dataset.IsActive
                select new { SourceId = source.Id, source.JoinsJson, source.BaseJson, source.RowFilterJson, DatasetId = dataset.Id, dataset.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        if (sources.Count == 0)
        {
            return [];
        }

        // F448: a source of the gas composition names a level; the registry is the one with the role of the level.
        var role = await db.RegistryDefs.AsNoTracking().Where(r => r.Code == registryCode).Select(r => r.SystemRole).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        DatasetGasLevel? gasLevel = role is not null && ReportDatasetStore.GasLevelRoles.TryGetValue(role, out var level) ? level : null;

        // A permit type and each of its tables keep their entries in a registry of their own.
        var permitTypes = (await db.PermitTypeDefs.AsNoTracking()
                .Where(t => db.RegistryDefs.Any(r => r.Id == t.HeaderRegistryDefId && r.Code == registryCode))
                .Select(t => t.Code).ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var permitTables = await db.PermitTypeTables.AsNoTracking()
            .Where(x => db.RegistryDefs.Any(r => r.Id == x.RegistryDefId && r.Code == registryCode))
            .Join(db.PermitTypeDefs.AsNoTracking(), x => x.PermitTypeDefId, t => t.Id, (x, t) => new { Type = t.Code, Table = x.Code })
            .ToListAsync(ct).ConfigureAwait(false);

        bool Reads(string? permitType, string? table, string? registry)
            => registry is not null ? string.Equals(registry, registryCode, StringComparison.OrdinalIgnoreCase)
                : permitType is not null && (table is null
                    ? permitTypes.Contains(permitType)
                    : permitTables.Exists(x => string.Equals(x.Type, permitType, StringComparison.OrdinalIgnoreCase)
                                               && string.Equals(x.Table, table, StringComparison.OrdinalIgnoreCase)));

        bool OfJoin(DatasetJoinSpec join) => join.Kind switch
        {
            ReportDatasetJoinKind.PermitHeader => Reads(join.Target?.PermitType, null, null),
            ReportDatasetJoinKind.PermitTable => Reads(join.Target?.PermitType, join.Target?.Table ?? string.Empty, null),
            ReportDatasetJoinKind.Registry => Reads(null, null, join.Target?.Registry),
            _ => false,
        };

        bool OfBase(string? json)
            => json is not null && JsonSerializer.Deserialize<DatasetBaseSpec>(json, Json) is { } start
               && (start.GasLevel is { } asked ? asked == gasLevel : Reads(start.PermitType, start.Table, start.Registry));

        static IReadOnlyList<T> Listed<T>(string? json) => json is null ? [] : JsonSerializer.Deserialize<List<T>>(json, Json) ?? [];

        var sourceIds = sources.Select(s => s.SourceId).ToList();
        var maps = (await db.Set<ReportDatasetMap>().AsNoTracking()
                .Where(m => sourceIds.Contains(m.SourceId) && m.ArgsJson != null)
                .Select(m => new { m.SourceId, m.Kind, m.ArgsJson })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(m => m.SourceId, m => DatasetMapSpec.FromArgsJson(m.Kind, m.ArgsJson));

        return
        [
            .. sources.Where(s => TakesField(
                        Listed<DatasetJoinSpec>(s.JoinsJson), OfBase(s.BaseJson), Listed<DatasetRowFilterSpec>(s.RowFilterJson), maps[s.SourceId], OfJoin, fieldCode))
                .Select(s => (s.DatasetId, s.Code))
                .Distinct()
                .Select(s => new UsageItemDto(UsageKinds.ReportDataset, Text(s.DatasetId), s.Code, null)),
        ];
    }

    /// <summary>
    /// Whether the source takes the field out of the view of the registry, which it starts from or joins as a registry, a permit type or a table of one: as a
    /// key, in the choice of its rows, or as a column of the data set. The view names a column by the code of the field (and <c>code_Code</c>,
    /// <c>code_Id</c>, <c>code_Name</c>, <c>code_Name_en</c> for a lookup, <c>code_UnitId</c> for a number with a unit).
    /// </summary>
    private static bool TakesField(
        IReadOnlyList<DatasetJoinSpec> joins, bool isBase, IReadOnlyList<DatasetRowFilterSpec> filter, IEnumerable<DatasetMapSpec> maps,
        Func<DatasetJoinSpec, bool> readsRegistry, string fieldCode)
    {
        bool IsColumn(string? column)
            => column is not null
               && (new[] { string.Empty, "_Code", "_Id", "_UnitId", "_Name" }
                       .Any(suffix => string.Equals(column, fieldCode + suffix, StringComparison.OrdinalIgnoreCase))
                   || column.StartsWith(fieldCode + "_Name_", StringComparison.OrdinalIgnoreCase));

        var ofRegistry = joins.Where(readsRegistry).ToList();
        if (ofRegistry.Any(j => (j.Keys ?? []).Any(k => IsColumn(k.Target)))
            || (isBase && (filter.Any(f => IsColumn(f.Column)) || joins.Any(j => (j.Keys ?? []).Any(k => IsColumn(k.Source))))))
        {
            return true;
        }

        var aliases = ofRegistry.Select(j => j.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return maps.Any(m => (string.IsNullOrWhiteSpace(m.Join) ? isBase : aliases.Contains(m.Join))
                             && (IsColumn(m.Column) || (m.Columns ?? []).Any(IsColumn)));
    }

    /// <summary>Columns of active bindings, with the registry of the permit table they read.</summary>
    private IQueryable<BoundColumn> BoundColumns()
        => from binding in db.PermitSheetBindings.AsNoTracking()
           where binding.IsActive
           from mapped in binding.Columns
           join permitTable in db.PermitTypeTables.AsNoTracking() on binding.PermitTypeTableId equals permitTable.Id
           join type in db.PermitTypeDefs.AsNoTracking() on binding.PermitTypeDefId equals type.Id
           join version in db.TemplateVersions.AsNoTracking() on binding.TemplateVersionId equals version.Id
           join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
           join column in db.ColumnDefs.AsNoTracking() on mapped.SheetColumnDefId equals column.Id
           join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
           join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
           where !column.IsDeleted && !table.IsDeleted && !sheet.IsDeleted
           select new BoundColumn
           {
               BindingId = binding.Id,
               VersionId = version.Id,
               RegistryDefId = permitTable.RegistryDefId,
               FieldCode = mapped.PermitFieldCode,
               PermitType = type.Code,
               PermitTable = permitTable.Code,
               Template = template.Code,
               Version = version.Version,
               Sheet = sheet.Code,
               Table = table.Code,
               Column = column.Code,
           };

    private static string Place(BoundColumn b)
        => $"{b.PermitType}.{b.PermitTable} → {b.Template} v{b.Version}: {b.Sheet}.{b.Table}.{b.Column}";

    private sealed class BoundColumn
    {
        public int BindingId { get; init; }

        public int VersionId { get; init; }

        public int RegistryDefId { get; init; }

        public required string FieldCode { get; init; }

        public required string PermitType { get; init; }

        public required string PermitTable { get; init; }

        public required string Template { get; init; }

        public required string Version { get; init; }

        public required string Sheet { get; init; }

        public required string Table { get; init; }

        public required string Column { get; init; }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsageItemDto>> ListPermitRuleReadersAsync(
        int registryDefId, string fieldCode, CancellationToken ct)
    {
        // A permit rule of a calculation stream names a flag field of the permit header of its permit type.
        var streams = await (
                from rule in db.CalcSubjectPermitRules.AsNoTracking()
                where rule.PermitFlagField == fieldCode
                join stream in db.CalcSubjects.AsNoTracking() on rule.CalcSubjectId equals stream.Id
                where stream.IsActive && stream.DeletedAt == null
                join type in db.PermitTypeDefs.AsNoTracking() on stream.PermitTypeCode equals type.Code
                where type.HeaderRegistryDefId == registryDefId
                select new { stream.Id, stream.Code })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. streams.Select(s => new UsageItemDto(UsageKinds.CalcStreamRule, Text(s.Id), s.Code, null))];
    }

    /// <inheritdoc />
    public string? ProgramWriterKey(string? registryRole, string fieldCode)
    {
        // The field lists are the ones the program's own writers create and fill, so a new field of theirs is covered here too.
        var (key, codes) = registryRole switch
        {
            NaeTreeSchema.Role => ("err.ECR-REG-0422.retireProgramNae", NaeTreeSchema.LevelByField.Keys),
            FlertCompositionSchema.StreamRole or FlertCompositionSchema.CaseRole or FlertCompositionSchema.CompositionRole
                or FlertCompositionSchema.ComponentRole
                => ("err.ECR-REG-0422.retireProgramGas", FlertRegistryProvisioner.FieldCodes(registryRole)),
            FlaringRegistryLock.LocationRole or FlaringRegistryLock.SplitRole or FlaringRegistryLock.PinRole
                => ("err.ECR-REG-0422.retireProgramFlaring", FlaringRegistryProvisioner.FieldCodes(registryRole)),
            _ => ((string?)null, Enumerable.Empty<string>()),
        };

        return codes.Contains(fieldCode, StringComparer.OrdinalIgnoreCase) ? key : null;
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
