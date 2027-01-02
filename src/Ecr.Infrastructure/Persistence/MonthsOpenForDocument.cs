using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Closed months that are open for one document: what the jobs of the sources have to know besides the state of the month.</summary>
/// <remarks>
/// F425. The jobs looked at <c>doc.Period.State</c> alone, so a sheet returned in such a month got no number of its source, and the button that
/// asks for the newest values did nothing. Whether a sheet of the document may be written (approved, submitted) is decided by the writer as before.
/// </remarks>
internal static class MonthsOpenForDocument
{
    /// <summary>The exceptions in force, by the rule of <see cref="DocumentPeriodReopen.IsActiveAt"/>.</summary>
    /// <param name="db">Context.</param>
    /// <param name="now">Moment (UTC).</param>
    public static IQueryable<DocumentPeriodReopen> OpenForDocument(this EcrDbContext db, DateTime now)
        => db.DocumentPeriodReopens.AsNoTracking().Where(x => x.ClosedAt == null && x.OpenUntil > now);

    /// <summary>Whether numbers of a source may come into a month in this state.</summary>
    /// <param name="state">State of the month for the document.</param>
    public static bool TakesNumbers(PeriodState? state) => state is PeriodState.Open or PeriodState.Grace;
}
