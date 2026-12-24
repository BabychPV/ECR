// src/Ecr.Infrastructure/Persistence/TemplateConnectionStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ITemplateConnectionStore"/> over <see cref="EcrDbContext"/>.</summary>
public sealed class TemplateConnectionStore(EcrDbContext db) : ITemplateConnectionStore
{
    /// <summary>Tag of the only command a version without unconnected columns costs.</summary>
    public const string UnconnectedTag = "ECR publish: unconnected columns";

    /// <inheritdoc />
    public async Task<IReadOnlyList<UnconnectedColumn>> ListUnconnectedColumnsAsync(int templateVersionId, CancellationToken ct)
        => await (
                from column in Unfilled()
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId && !table.IsDeleted && !sheet.IsDeleted
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                orderby sheet.Ordinal, sheet.Id, table.Ordinal, table.Id, column.Ordinal, column.Id
                select new UnconnectedColumn(
                    template.Id, template.Code, version.Layout, sheet.NameL10n, table.Id, table.Code, table.NameL10n, table.LayoutKind,
                    db.TableDefs.Any(t => t.Code == table.Code && t.Id < table.Id && !t.IsDeleted
                                          && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == templateVersionId && !s.IsDeleted)),
                    column.Id, column.HeaderL10n, column.IsMonthColumn,
                    db.CalculationBindings.Any(b => b.ColumnDefId == column.Id)))
            .TagWith(UnconnectedTag)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<LiveTable>> ListTablesAsync(
        IReadOnlyList<UnconnectedColumn> columns, int templateVersionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var ids = columns.Select(c => c.TableDefId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var all = (await db.ColumnDefs.AsNoTracking()
                .Where(c => ids.Contains(c.TableDefId) && !c.IsDeleted)
                .OrderBy(c => c.Ordinal).ThenBy(c => c.Id)
                .Select(c => new { c.TableDefId, Column = new LiveColumn(c.Id, c.Code, c.DataType, c.IsMonthColumn, c.MonthNumber, c.UnitId) })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(c => c.TableDefId, c => c.Column);
        var links = (await db.MonthInputAliases.AsNoTracking()
                .Where(a => ids.Contains(a.TableDefId))
                .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(a => a.TableDefId);

        return
        [
            .. columns.DistinctBy(c => c.TableDefId).Select(t => new LiveTable(
                t.TemplateId, t.TemplateCode, templateVersionId, t.TableDefId, t.TableCode,
                [.. all[t.TableDefId]],
                [.. links[t.TableDefId].Select(a => a.Alias).Distinct(StringComparer.OrdinalIgnoreCase)])
            {
                MonthLinks = [.. links[t.TableDefId].Select(a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId))],
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyVersionInfo>> ListMethodologyVersionsAsync(CancellationToken ct)
        => await (
                from version in db.MethodologyVersions.AsNoTracking()
                where version.Status == TemplateVersionStatus.Published || version.Status == TemplateVersionStatus.Deprecated
                join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                where methodology.IsActive && methodology.Kind != MethodologyKind.Library
                orderby methodology.Code, version.Id
                select new MethodologyVersionInfo(
                    methodology.Id, methodology.Code, methodology.NameL10n, version.Id, version.Version, version.EffectiveFrom,
                    version.Status, version.Engine, version.Level))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EarlierColumnBinding>> ListEarlierBindingsAsync(int templateVersionId, CancellationToken ct)
        => await (
                from column in Unfilled()
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                join before in db.TemplateVersions.AsNoTracking() on version.TemplateId equals before.TemplateId
                join oldSheet in db.SheetDefs.AsNoTracking()
                    on new { VersionId = before.Id, sheet.Code } equals new { VersionId = oldSheet.TemplateVersionId, oldSheet.Code }
                join oldTable in db.TableDefs.AsNoTracking()
                    on new { SheetId = oldSheet.Id, table.Code } equals new { SheetId = oldTable.SheetDefId, oldTable.Code }
                join oldColumn in db.ColumnDefs.AsNoTracking()
                    on new { TableId = oldTable.Id, column.Code } equals new { TableId = oldColumn.TableDefId, oldColumn.Code }
                join binding in db.CalculationBindings.AsNoTracking() on oldColumn.Id equals binding.ColumnDefId
                where sheet.TemplateVersionId == templateVersionId && !table.IsDeleted && !sheet.IsDeleted && before.Id < version.Id
                orderby binding.Id
                select new EarlierColumnBinding(
                    column.Id, before.Id, binding.MethodologyId, binding.OutputCode, binding.MatchJson, binding.IsActive,
                    db.MonthInputAliases.Any(n => n.ColumnDefId == column.Id
                                                  && !db.MonthInputAliases.Any(o => o.ColumnDefId == oldColumn.Id && o.Alias == n.Alias))
                    || db.MonthInputAliases.Any(o => o.ColumnDefId == oldColumn.Id
                                                     && !db.MonthInputAliases.Any(n => n.ColumnDefId == column.Id && n.Alias == o.Alias))))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// From the projects and their periods, not from the table instances: those have no index that begins with the table. The version is
    /// asked once for a project and a month, however many documents the project has.
    /// </remarks>
    public async Task<IReadOnlyList<DocumentYear>> ListDocumentYearsAsync(int templateVersionId, CancellationToken ct)
    {
        // A document without a template of its own belongs to the main template of its project.
        var months = await (
                from pair in (
                    from version in db.TemplateVersions.AsNoTracking()
                    where version.Id == templateVersionId
                    from document in db.Documents.AsNoTracking()
                    where document.TemplateId == null || document.TemplateId == version.TemplateId
                    select new { document.ProjectId, document.TemplateId }).Distinct()
                join period in db.Periods.AsNoTracking() on pair.ProjectId equals period.ProjectId
                select new { pair.ProjectId, pair.TemplateId, period.PeriodKeyValue })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var versions = await MonthTemplateVersions
            .FindAsync(db, months.Select(m => (m.ProjectId, m.TemplateId, m.PeriodKeyValue)), ct)
            .ConfigureAwait(false);
        var years = versions
            .Where(v => v.Value == templateVersionId)
            .Select(v => (v.Key.ProjectId, v.Key.TemplateId, Year: v.Key.PeriodKey / 100))
            .Distinct()
            .ToLookup(v => (v.ProjectId, v.TemplateId), v => v.Year);
        if (years.Count == 0)
        {
            return [];
        }

        var documents = await IdPortions.ReadAsync(
                years.Select(y => y.Key.ProjectId).Distinct(),
                portion => db.Documents.AsNoTracking()
                    .Where(d => portion.Contains(d.ProjectId))
                    .Select(d => new { d.Id, d.ProjectId, d.TemplateId }),
                ct)
            .ConfigureAwait(false);
        return [.. documents.OrderBy(d => d.Id).SelectMany(d => years[(d.ProjectId, d.TemplateId)].Select(y => new DocumentYear(d.Id, y)))];
    }

    /// <inheritdoc />
    public Task<string> FindTemplateCodeAsync(int templateVersionId, CancellationToken ct)
        => db.TemplateVersions.AsNoTracking()
            .Where(v => v.Id == templateVersionId)
            .Join(db.Templates.AsNoTracking(), v => v.TemplateId, t => t.Id, (_, t) => t.Code)
            .SingleAsync(ct);

    /// <inheritdoc />
    /// <remarks>Deleted at once: the new link may have the same table, name and month, and one save does not promise the order.</remarks>
    public async Task ReplaceColumnLinksAsync(
        IReadOnlyCollection<int> columnDefIds, IReadOnlyList<MonthInputAlias> chosen, IReadOnlyList<MonthInputAlias> kept, CancellationToken ct)
    {
        await db.MonthInputAliases.Where(a => columnDefIds.Contains(a.ColumnDefId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        db.MonthInputAliases.AddRange(chosen);
        if (kept.Count > 0)
        {
            // Links are read in the order of their ids, and one save does not promise the order of the ids.
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            db.MonthInputAliases.AddRange(kept);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnBinding>> ListColumnBindingsAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings
                join methodology in db.Methodologies on binding.MethodologyId equals methodology.Id
                where columnDefIds.Contains(binding.ColumnDefId)
                orderby binding.Id
                select new ColumnBinding(binding, methodology.NameL10n))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task RemoveBindingsAsync(IReadOnlyCollection<CalculationBinding> bindings, CancellationToken ct)
    {
        db.CalculationBindings.RemoveRange(bindings);
        return db.SaveChangesAsync(ct);
    }

    /// <summary>The one meaning of "nothing fills the column", as in the nightly check <c>UNBOUND_CALCULATED_COLUMN</c>.</summary>
    /// <remarks>Of every template: the caller names the version of the sheet.</remarks>
    private IQueryable<ColumnDef> Unfilled()
        => from column in db.ColumnDefs.AsNoTracking()
           where column.DataType == CellDataType.Calculated && !column.IsDeleted
                 && !db.CalculationBindings.Any(b => b.ColumnDefId == column.Id && b.IsActive)
                 && !db.FormulaDefs.Any(f => f.TableDefId == column.TableDefId && f.ColumnDefId == column.Id && !f.IsDeleted)
           select column;
}
