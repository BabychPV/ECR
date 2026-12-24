// src/Ecr.Infrastructure/Persistence/MonthTemplateVersions.cs
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Template versions of many document months, each asked once per project, template and month.</summary>
/// <remarks>
/// This is the read of the versions from <c>FullyApprovedMonths</c> (#1516), taken out so that every caller has one.
/// <para>
/// ⛔ The version is a scalar function: in a query over tables, sheets or results it runs for each of their rows, inside one statement,
/// where a number of commands does not show it. Here the months are made distinct first and the function stands over them.
/// </para>
/// <para>
/// ⛔ The caller gives the project and template it has already read, not a query over <c>doc.Document</c>: a document that changes its
/// template between two commands would be asked about under one template and looked for under the other, and drop out in silence.
/// </para>
/// </remarks>
internal static class MonthTemplateVersions
{
    /// <summary>Versions of <paramref name="months"/>; <c>null</c> - the month has no version.</summary>
    /// <param name="db">The context.</param>
    /// <param name="months">Project, template (<c>null</c> - the main template of the project) and month, repeated as often as the caller finds them.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Dictionary<(int ProjectId, int? TemplateId, int PeriodKey), int?>> FindAsync(
        EcrDbContext db, IEnumerable<(int ProjectId, int? TemplateId, int PeriodKey)> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(months);
        var asked = months.Distinct().Select(m => new { p = m.ProjectId, t = m.TemplateId, k = m.PeriodKey }).ToList();
        if (asked.Count == 0)
        {
            return [];
        }

        // One parameter, so one plan for any number of months.
        var json = JsonSerializer.Serialize(asked);
        return (await db.Database
                .SqlQuery<VersionRow>($"""
                    SELECT m.p AS ProjectId, m.t AS TemplateId, m.k AS PeriodKey,
                           CASE WHEN m.t IS NULL THEN [doc].[fn_VersionOf](m.p, m.k)
                                ELSE [doc].[fn_TemplateVersionOf](m.p, m.t, m.k) END AS VersionId
                      FROM OPENJSON({json}) WITH (p int, t int, k int) AS m
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(v => (v.ProjectId, v.TemplateId, v.PeriodKey), v => v.VersionId);
    }

    private sealed record VersionRow(int ProjectId, int? TemplateId, int PeriodKey, int? VersionId);
}
