using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IProjectYearsReader"/>: один <c>SELECT DISTINCT</c> по періодах проєктів.</summary>
public sealed class ProjectYearsReader(EcrDbContext db) : IProjectYearsReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListYearsAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectIds);

        if (projectIds.Count == 0)
        {
            return [];
        }

        var ids = projectIds.ToArray();
        return await db.Periods.AsNoTracking()
            .Where(p => ids.Contains(p.ProjectId))
            .Select(p => p.PeriodKeyValue / 100)
            .Distinct()
            .OrderByDescending(year => year)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
