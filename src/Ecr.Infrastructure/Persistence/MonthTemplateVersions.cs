// src/Ecr.Infrastructure/Persistence/MonthTemplateVersions.cs
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A month of the documents of one template in one project: what the template version of a month depends on.</summary>
internal sealed record ProjectTemplateMonth
{
    /// <summary>Project.</summary>
    public required int ProjectId { get; init; }

    /// <summary>Template of the document; <c>null</c> - the main template of the project.</summary>
    public required int? TemplateId { get; init; }

    /// <summary>Period key.</summary>
    public required int PeriodKey { get; init; }
}

/// <summary>Template versions of many document months, each asked once per project, template and month.</summary>
/// <remarks>
/// This is the read of the versions from <c>FullyApprovedMonths</c> (#1516), taken out so that every caller has one.
/// <para>
/// ⛔ The version is a scalar function: in a query over tables, sheets or results it runs for each of their rows, inside one statement,
/// where a number of commands does not show it. Here the months are made distinct first and the function stands over them.
/// </para>
/// </remarks>
internal static class MonthTemplateVersions
{
    /// <summary>Versions of <paramref name="months"/>; <c>null</c> - the month has no version.</summary>
    /// <param name="db">The context.</param>
    /// <param name="months">The months, repeated as often as the caller finds them.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Dictionary<(int ProjectId, int? TemplateId, int PeriodKey), int?>> FindAsync(
        EcrDbContext db, IQueryable<ProjectTemplateMonth> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(months);
        return (await months
                .Distinct()
                .Select(m => new
                {
                    m.ProjectId,
                    m.TemplateId,
                    m.PeriodKey,
                    // No version for the month - the function gives NULL.
                    VersionId = (int?)(m.TemplateId == null
                        ? EcrDbContext.VersionOf(m.ProjectId, m.PeriodKey)
                        : EcrDbContext.TemplateVersionOf(m.ProjectId, m.TemplateId.Value, m.PeriodKey)),
                })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(v => (v.ProjectId, v.TemplateId, v.PeriodKey), v => v.VersionId);
    }
}
