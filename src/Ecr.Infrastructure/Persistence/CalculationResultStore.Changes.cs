using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>✎ B79: whether the new run changed the numbers of the methodologies (the basis of the "recalculated after submission" marker).</content>
public sealed partial class CalculationResultStore
{
    /// <summary>
    /// Triples "methodology : table instance : output" where the set of numbers of the new run (<c>@newRun</c>) and of the current runs
    /// (<c>@current</c>, JSON array) differs: a symmetric difference by two <c>EXCEPT</c>. Both sides are a seek on
    /// <c>(PeriodKey, DocumentId, CalculationRunId)</c>, like reading the current one. One string column
    /// (<c>methodology:instance:numbers:output</c>, the instance is empty for a result without one), so as not to introduce a type for the query.
    /// </summary>
    private const string ChangedResultsSql = """
        WITH fresh AS (
            SELECT mv.MethodologyId, r.TableInstanceId, r.SourceRowKey, r.OutputCode, r.Kind, r.SubstanceEntryId, r.UnitId, r.Value
              FROM calc.CalculationResult r
              JOIN calc.MethodologyVersion mv ON mv.Id = r.MethodologyVersionId
             WHERE r.PeriodKey = @periodKey AND r.DocumentId = @documentId AND r.CalculationRunId = @newRun
               AND mv.MethodologyId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@methodologies) j)),
        actual AS (
            SELECT mv.MethodologyId, r.TableInstanceId, r.SourceRowKey, r.OutputCode, r.Kind, r.SubstanceEntryId, r.UnitId, r.Value
              FROM calc.CalculationResult r
              JOIN calc.MethodologyVersion mv ON mv.Id = r.MethodologyVersionId
             WHERE r.PeriodKey = @periodKey AND r.DocumentId = @documentId
               AND r.CalculationRunId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@current) j)
               AND mv.MethodologyId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@methodologies) j))
        SELECT CONCAT(d.MethodologyId, N':', d.TableInstanceId, N':',
                      COUNT(DISTINCT CONCAT(d.SourceRowKey, N'|', d.OutputCode, N'|', d.Kind, N'|', d.SubstanceEntryId)), N':', d.OutputCode) AS Value
          FROM ((SELECT * FROM fresh EXCEPT SELECT * FROM actual)
                UNION ALL
                (SELECT * FROM actual EXCEPT SELECT * FROM fresh)) d
         GROUP BY d.MethodologyId, d.TableInstanceId, d.OutputCode
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChangedResultScope>> ChangedResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return [];
        }

        var periodKey = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.Id == calculationRunId)
            .Select(r => r.PeriodKey)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) ?? 0;

        // The same "what is current now" selection as in ReadCurrentAsync and the carry-over; the new run itself is not current yet.
        // No current one - an empty array: every number of the new run then "was added".
        // ⛔ D-560: runs and numbers are two queries; a switch + cleanup between them would give a comparison with already
        // deleted numbers (a false "changed"). So the current runs are re-read after the comparison and, if they changed,
        // the comparison is repeated (up to ReadAttempts), as in ReadCurrentCoreAsync.
        List<string> changed = [];
        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            var current = await CurrentRunIdsAsync(documentId, periodKey, calculationRunId, ct).ConfigureAwait(false);

            changed = await db.Database
                .SqlQueryRaw<string>(
                    ChangedResultsSql,
                    new SqlParameter("@periodKey", periodKey),
                    new SqlParameter("@documentId", documentId),
                    new SqlParameter("@newRun", calculationRunId),
                    new SqlParameter("@current", System.Text.Json.JsonSerializer.Serialize(current)),
                    new SqlParameter("@methodologies", System.Text.Json.JsonSerializer.Serialize(methodologyIds)))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var after = await CurrentRunIdsAsync(documentId, periodKey, calculationRunId, ct).ConfigureAwait(false);
            if (current.Order().SequenceEqual(after.Order()))
            {
                break;
            }
        }

        return [.. changed.Select(ParseChangedScope)];
    }

    /// <summary>Parses the <c>methodology:instance:numbers:output</c> row of the <see cref="ChangedResultsSql"/> query.</summary>
    private static ChangedResultScope ParseChangedScope(string value)
    {
        var parts = value.Split(':', 4);
        return new ChangedResultScope(
            int.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture),
            parts[1].Length == 0 ? null : long.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture),
            parts[3]);
    }
}
