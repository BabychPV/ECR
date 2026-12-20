using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ project-window (stage 7, portion 2, P7a): <see cref="IArchiveTransferStore"/> — read-only.</summary>
/// <param name="db">Context.</param>
public sealed class ArchiveTransferStore(EcrDbContext db) : IArchiveTransferStore
{
    /// <summary>Project selection ceiling (rule 6): thousands of projects with periods is no longer a playground but an import error.</summary>
    public const int MaxProjects = 5_000;

    /// <summary>Boundary selection ceiling: a year has 13 boundaries.</summary>
    private const int MaxBounds = 400;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Project>> ListProjectsWithPeriodsAsync(CancellationToken ct)
        => await db.Projects
            .AsNoTracking()
            .Include(p => p.Periods)
            .Where(p => p.Periods.Any())
            .OrderBy(p => p.Id)
            .Take(MaxProjects)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> PartitionBoundsAsync(int fromKey, int toKey, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT CAST(rv.value AS int) AS Value
                FROM sys.partition_range_values rv
                JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
                WHERE pf.name = N'pf_ByPeriodKey' AND CAST(rv.value AS int) BETWEEN {fromKey} AND {toKey}
                """)
            .OrderBy(v => v)
            .Take(MaxBounds)
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
