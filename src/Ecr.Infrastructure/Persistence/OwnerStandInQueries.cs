// src/Ecr.Infrastructure/Persistence/OwnerStandInQueries.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Who works in place of the owners of documents: for letters and for the names on the page.</summary>
/// <remarks>⛔ Names people only. What a person may do in a document is decided by the access service, over the same entries.</remarks>
internal static class OwnerStandInQueries
{
    /// <summary>The people of the entries in force today, by the days of each project; one statement for any number of documents.</summary>
    /// <param name="db">Database.</param>
    /// <param name="documentIds">Documents.</param>
    /// <param name="utcNow">The moment (UTC).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<DocumentStandIn>> OfDocumentsAsync(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, DateTime utcNow, CancellationToken ct)
    {
        var ids = documentIds.ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        // The day in any time zone; the day of the project itself is asked below.
        var day = DateOnly.FromDateTime(utcNow);
        var (dayBefore, dayAfter) = (day.AddDays(-1), day.AddDays(1));
        var found = await (from d in db.Documents.AsNoTracking()
                           join s in db.OwnerStandIns.AsNoTracking()
                               on new { d.ProjectId, OwnerUserId = d.CreatedByUserId } equals new { s.ProjectId, s.OwnerUserId }
                           join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                           join u in db.Users.AsNoTracking() on s.StandInUserId equals u.Id
                           where ids.Contains(d.Id) && s.EndedAt == null && s.FirstDay <= dayAfter && s.LastDay >= dayBefore
                                 && p.DocumentAccessMode == DocumentAccessMode.OwnerScoped && u.IsActive
                                 && (s.AllDocuments || db.OwnerStandInDocuments.Any(c => c.StandInId == s.Id && c.DocumentId == d.Id))
                           orderby d.Id, u.Id
                           select new { d.Id, d.ProjectId, p.TimeZoneId, p.Status, UserId = u.Id, u.DisplayName, s.MayApprove, s.FirstDay, s.LastDay })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var days = new RoleValidityCalendar(
            utcNow, [.. found.DistinctBy(e => e.ProjectId).Select(e => new RoleValidityProject(e.ProjectId, e.TimeZoneId, e.Status))]);
        return
        [
            .. found
                .Where(e => days.TodayIn(e.ProjectId) is var today && e.FirstDay <= today && today <= e.LastDay)
                .Select(e => new DocumentStandIn(e.Id, e.UserId, e.DisplayName, e.MayApprove)),
        ];
    }
}
