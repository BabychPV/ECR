// src/Ecr.Infrastructure/Persistence/ApprovableMonths.cs
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Months of a year in the calendar of a project (ascending) and those of them that could get an approval now.</summary>
/// <param name="Months">All months of the year.</param>
/// <param name="CouldBeApproved">Months a write that shows in the whole year has to lock.</param>
internal sealed record ApprovableMonths(IReadOnlyList<int> Months, IReadOnlyList<int> CouldBeApproved)
{
    /// <summary>No calendar.</summary>
    public static readonly ApprovableMonths None = new([], []);

    /// <summary>The calendars of the documents by year. Two queries, whatever the number of documents.</summary>
    /// <param name="db">Context.</param>
    /// <param name="utcNow">Now.</param>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A month can get an approval while a write runs only when it can be submitted (it isn't closed and has begun) or is
    /// submitted already, also when closed. The stored state may lag behind the clock, so a month that has begun counts whatever
    /// is stored, unless it is closed. The rest has nothing to protect and isn't locked.
    /// </remarks>
    public static async Task<Dictionary<(long DocumentId, int Year), ApprovableMonths>> LoadAsync(
        EcrDbContext db, DateTime utcNow, List<long> documentIds, CancellationToken ct)
    {
        var submitted = (await db.ApprovalStates
                .AsNoTracking()
                .Where(a => documentIds.Contains(a.DocumentId) && a.Status == DocumentStatus.Submitted)
                .Select(a => new { a.DocumentId, a.PeriodKey })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(a => (a.DocumentId, a.PeriodKey))
            .ToHashSet();
        var months = await (
                from d in db.Documents.AsNoTracking()
                join p in db.Periods.AsNoTracking() on d.ProjectId equals p.ProjectId
                where documentIds.Contains(d.Id)
                select new { d.Id, p.PeriodKeyValue, p.State, p.PeriodStart })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // One day more: the project may be ahead of UTC.
        var begun = DateOnly.FromDateTime(utcNow).AddDays(1);
        return months
            .GroupBy(m => (m.Id, new PeriodKey(m.PeriodKeyValue).Year))
            .ToDictionary(
                g => g.Key,
                g => new ApprovableMonths(
                    [.. g.Select(m => m.PeriodKeyValue).Order()],
                    [.. g.Where(m => submitted.Contains((m.Id, m.PeriodKeyValue))
                                     || (m.State != PeriodState.Closed && (m.State != PeriodState.Scheduled || m.PeriodStart <= begun)))
                        .Select(m => m.PeriodKeyValue).Order()]));
    }
}
