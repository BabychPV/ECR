using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ calc-pi-2b: stored rows of the reference streams for <c>STREAMVALUE</c> - one query per binding (all streams together),
/// without tracking.
/// </summary>
public sealed class CalcSubjectReferenceRowStore(EcrDbContext db) : ICalcSubjectReferenceRows
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectReferenceRow>> ReadAsync(
        IReadOnlyCollection<string> streamCodes, DateTime until, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(streamCodes);
        if (streamCodes.Count == 0)
        {
            return [];
        }

        // Codes are compared by the database collation (case-insensitive), like the rest of the lookups by Code.
        string[] codes = [.. streamCodes.Distinct(StringComparer.OrdinalIgnoreCase)];
        return await (
                from row in db.CalcSubjectSourceRows.AsNoTracking()
                join subject in db.CalcSubjects.AsNoTracking() on row.CalcSubjectId equals subject.Id
                // ✎ PERF-2: AsOfTime = COALESCE(RowDate, SourceTime) - the same expression, but searchable by index.
                where codes.Contains(subject.Code) && row.AsOfTime < until
                select new CalcSubjectReferenceRow(subject.Code, row.RowKey, row.SourceTime, row.RowDate, row.ValuesJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
