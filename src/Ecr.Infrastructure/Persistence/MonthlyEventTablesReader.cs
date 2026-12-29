using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IMonthlyEventTables"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// A paused map counts too: the rows it wrote stay in their months. After a move to another version from a month on, the map stands on the
/// table of the new version while the earlier months keep the old one, so the same table is looked for in every version
/// (<see cref="MappingTargetResolver.Correspondences"/>). A document without a map costs one command.
/// </remarks>
public sealed class MonthlyEventTablesReader(EcrDbContext db) : IMonthlyEventTables
{
    /// <inheritdoc />
    public async Task<MonthlyEventTables> ReadAsync(
        long documentId, TemplateVersionSnapshot snapshot, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var tables = snapshot.YearLayout
            ? snapshot.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables)
                .Where(t => !t.IsDeleted && t.LayoutKind == TableLayoutKind.Static).Select(t => t.Id).ToHashSet()
            : [];
        if (tables.Count == 0)
        {
            return MonthlyEventTables.None;
        }

        var mapped = await (from m in db.SourceEventMaps.AsNoTracking()
                            join d in db.Documents.AsNoTracking() on m.DocumentId equals d.Id
                            join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                            where m.DocumentId == documentId && p.PeriodKind == PeriodKind.Monthly
                            select m.TableDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (mapped.Count == 0)
        {
            return MonthlyEventTables.None;
        }

        // Each side by itself, in one command: "this side or that one" makes the server build the pairs of all tables of the template first.
        var pairs = await MappingTargetResolver.Correspondences(db).Where(c => mapped.Contains(c.MapTableDefId))
            .Concat(MappingTargetResolver.Correspondences(db).Where(c => mapped.Contains(c.TableDefId)))
            .Select(c => new { c.MapTableDefId, c.TableDefId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Every table of any version that is one of these: each belongs to the table of the version on screen.
        var shownBy = new Dictionary<int, int>();
        foreach (var map in mapped)
        {
            var family = pairs.Where(p => p.MapTableDefId == map).Select(p => p.TableDefId)
                .Concat(pairs.Where(p => p.TableDefId == map).Select(p => p.MapTableDefId))
                .Append(map)
                .Distinct()
                .ToList();
            foreach (var shown in family.Where(tables.Contains))
            {
                foreach (var member in family)
                {
                    shownBy[member] = member == shown || !tables.Contains(member) ? shown : member;
                }
            }
        }

        if (shownBy.Count == 0)
        {
            return MonthlyEventTables.None;
        }

        var members = shownBy.Keys.ToList();
        var (first, last) = ((year * 100) + 1, (year * 100) + 12);
        var instances = await (from t in db.TableInstances.AsNoTracking()
                               where t.DocumentId == documentId && t.SheetCopyId == null
                                     && t.PeriodKeyValue >= first && t.PeriodKeyValue <= last && members.Contains(t.TableDefId)
                               join d in db.TableDefs.AsNoTracking() on t.TableDefId equals d.Id
                               join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                               select new { t.PeriodKeyValue, t.Id, t.TableDefId, s.TemplateVersionId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new MonthlyEventTables(
            shownBy.Values.ToHashSet(),
            [
                .. instances
                    .Select(i => new EventTableMonth(shownBy[i.TableDefId], i.PeriodKeyValue, i.Id, i.TableDefId, i.TemplateVersionId))
                    .GroupBy(i => (i.TableDefId, i.PeriodKey))
                    .Select(g => g.OrderBy(i => i.InstanceTableDefId == i.TableDefId ? 0 : 1).ThenBy(i => i.TableInstanceId).First())
                    .OrderBy(i => i.TableDefId).ThenBy(i => i.PeriodKey),
            ]);
    }
}
