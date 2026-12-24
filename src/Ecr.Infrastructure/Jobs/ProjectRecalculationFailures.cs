using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary><see cref="IProjectRecalculationFailures"/> over the queue: one statement, at most <see cref="MaxJobs"/> newest failed jobs.</summary>
/// <param name="db">Context.</param>
public sealed class ProjectRecalculationFailures(EcrDbContext db) : IProjectRecalculationFailures
{
    /// <summary>Failed jobs of the project whose payload is opened; each names at most <see cref="ProjectMonthsRecalculationRequest.MaxDocuments"/>.</summary>
    internal const int MaxJobs = 10;

    /// <inheritdoc />
    public async Task<ProjectRecalculationFailure?> LastAsync(int projectId, CancellationToken ct)
    {
        var target = ProjectMonthsJobs.TargetPrefixOf(projectId);
        var row = (await db.Database
                .SqlQueryRaw<FailureRow>(
                    ProjectMonthsJobs.LastFailureOfProjectSql,
                    new SqlParameter("@jobs", MaxJobs), new SqlParameter("@from", target), new SqlParameter("@to", target + "Z"),
                    new SqlParameter("@code", JobListKinds.RecalculationJobCode))
                .ToListAsync(ct).ConfigureAwait(false))
            .SingleOrDefault();

        return row is null
            ? null
            : new ProjectRecalculationFailure(DateTime.SpecifyKind(row.FailedAt, DateTimeKind.Utc), row.Documents, row.ErrorCode);
    }

    private sealed record FailureRow(DateTime FailedAt, string? ErrorCode, int Documents);
}
