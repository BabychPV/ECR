using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>✎ B79: whether the new run changed the numbers of the methodologies (the basis of the "recalculated after submission" marker).</content>
public sealed partial class CalculationResultStore
{
    /// <summary>
    /// Pairs "methodology : table instance" where the set of numbers of the new run (<c>@newRun</c>) and of the current runs
    /// (<c>@current</c>, JSON array) differs: a symmetric difference by two <c>EXCEPT</c>. Both sides are a seek on
    /// <c>(PeriodKey, DocumentId, CalculationRunId)</c>, like reading the current one. One string column
    /// (<c>methodology:instance</c>, the instance is empty for a result without one), so as not to introduce a type for the query.
    /// </summary>
    private const string ComparedResultsSql = """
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
        , different AS (
            (SELECT * FROM fresh EXCEPT SELECT * FROM actual)
            UNION ALL
            (SELECT * FROM actual EXCEPT SELECT * FROM fresh))

        """;

    private const string ChangedResultsSql = ComparedResultsSql + """
        SELECT DISTINCT CONCAT(d.MethodologyId, N':', d.TableInstanceId) AS Value FROM different d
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

    /// <summary>
    /// perf-chain-only-months-that-read-changes: the outputs with other numbers than in the current runs. The same comparison, but it says
    /// which output, because an output is what fills a column. The numbers of an approved table are carried over at the switch, after this
    /// question: they are in the current run only and are no change.
    /// </summary>
    private const string ChangedOutputsSql = ComparedResultsSql + """
        SELECT DISTINCT CONCAT(d.MethodologyId, N':', d.OutputCode) AS Value
          FROM different d
         WHERE d.TableInstanceId IS NULL
            OR CONCAT(d.MethodologyId, N':', d.TableInstanceId) NOT IN
               (SELECT j.[value] COLLATE DATABASE_DEFAULT FROM OPENJSON(@carried) j)
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<ChangedOutput>?> ChangedOutputsAsync(
        long calculationRunId, long documentId, int periodKey, IReadOnlyCollection<int> methodologyIds,
        IReadOnlyCollection<ResultCarryOver> carried, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        ArgumentNullException.ThrowIfNull(carried);
        string[] carriedPairs =
        [
            .. from item in carried
               where item.DocumentId == documentId
               from methodology in item.MethodologyIds
               from table in item.TableInstanceIds ?? []
               select string.Create(CultureInfo.InvariantCulture, $"{methodology}:{table}"),
        ];
        if (methodologyIds.Count == 0)
        {
            return [];
        }

        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            var current = await CurrentRunIdsAsync(documentId, periodKey, calculationRunId, ct).ConfigureAwait(false);
            var changed = await db.Database
                .SqlQueryRaw<string>(
                    ChangedOutputsSql,
                    new SqlParameter("@carried", System.Text.Json.JsonSerializer.Serialize(carriedPairs)),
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
                return [.. changed.Select(value =>
                {
                    var separator = value.IndexOf(':', StringComparison.Ordinal);
                    return new ChangedOutput(
                        int.Parse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture), value[(separator + 1)..]);
                })];
            }
        }

        // The current runs kept changing under the comparison: not known.
        return null;
    }

    /// <summary>Parses the <c>methodology:instance</c> row of the <see cref="ChangedResultsSql"/> query.</summary>
    private static ChangedResultScope ParseChangedScope(string value)
    {
        var separator = value.IndexOf(':', StringComparison.Ordinal);
        var methodologyId = int.Parse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture);
        var table = value.AsSpan(separator + 1);

        return new ChangedResultScope(
            methodologyId,
            table.IsEmpty ? null : long.Parse(table, NumberStyles.None, CultureInfo.InvariantCulture));
    }
}
