using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ calc-pi-2b: збережені рядки довідкових потоків для <c>STREAMVALUE</c> — один запит на прив'язку (усі потоки разом),
/// без відстеження.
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

        // Порівняння кодів — колацією бази (без регістру), як і решта пошуків за Code.
        string[] codes = [.. streamCodes.Distinct(StringComparer.OrdinalIgnoreCase)];
        return await (
                from row in db.CalcSubjectSourceRows.AsNoTracking()
                join subject in db.CalcSubjects.AsNoTracking() on row.CalcSubjectId equals subject.Id
                // ✎ PERF-2: AsOfTime = COALESCE(RowDate, SourceTime) — той самий вираз, але шуканий індексом.
                where codes.Contains(subject.Code) && row.AsOfTime < until
                select new CalcSubjectReferenceRow(subject.Code, row.RowKey, row.SourceTime, row.RowDate, row.ValuesJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
