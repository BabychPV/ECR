using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ project-window (етап 7, порція 2, P7a): <see cref="IArchiveTransferStore"/> — лише читання.</summary>
/// <param name="db">Контекст.</param>
public sealed class ArchiveTransferStore(EcrDbContext db) : IArchiveTransferStore
{
    /// <summary>Стеля вибірки проєктів (правило 6): тисячі проєктів з періодами — уже не майданчик, а помилка імпорту.</summary>
    public const int MaxProjects = 5_000;

    /// <summary>Стеля вибірки меж: рік — 13 меж.</summary>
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
