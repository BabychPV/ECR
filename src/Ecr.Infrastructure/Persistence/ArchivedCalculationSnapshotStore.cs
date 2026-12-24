// src/Ecr.Infrastructure/Persistence/ArchivedCalculationSnapshotStore.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ project-window stage 7, §10.4 (P6): reading the snapshot of calculated values of an archived period
/// (<see cref="IArchivedCalculationSnapshot"/>). The snapshot is written only by <c>arc.usp_ArchiveYear</c> (P4); here — only
/// <c>SELECT</c> (the service reads <c>arc.*</c> via <c>db_datareader</c>, no new <c>GRANT</c> needed).
/// </summary>
/// <remarks>
/// ⚠ Period markers (<c>arc.CalcSnapshotPeriod</c>, a row per archived month) are cached for
/// <see cref="MarkerLifetime"/>: the question "does the period have a snapshot" is asked by every table slice with calculated columns —
/// the hottest read of the system. A marker appears and disappears only together with moving/restoring a year (the nightly window):
/// right after the move the live and snapshot numbers are the same, so a short delay shows nothing different.
/// </remarks>
public sealed class ArchivedCalculationSnapshotStore(EcrDbContext db, IMemoryCache? memory = null) : IArchivedCalculationSnapshot
{
    /// <summary>How long the list of periods with a snapshot marker lives in memory.</summary>
    public static readonly TimeSpan MarkerLifetime = TimeSpan.FromSeconds(30);

    /// <summary>The document numbers ceiling per period — the same as in the live read (<see cref="CalculationResultStore.MaxResults"/>).</summary>
    private const int Ceiling = CalculationResultStore.MaxResults;

    private const string MarkerCacheKey = "arc-calc-snapshot-periods";

    /// <inheritdoc />
    public void InvalidatePeriodMarkers() => memory?.Remove(MarkerCacheKey);

    /// <inheritdoc />
    public async Task<bool> IsSnapshotPeriodAsync(int periodKey, CancellationToken ct)
    {
        if (memory is not null && memory.TryGetValue(MarkerCacheKey, out HashSet<int>? known) && known is not null)
        {
            return known.Contains(periodKey);
        }

        var all = (await db.Database
            .SqlQueryRaw<int>("SELECT PeriodKey AS Value FROM arc.CalcSnapshotPeriod")
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();
        memory?.Set(MarkerCacheKey, all, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = MarkerLifetime,
            Size = 1,
        });
        return all.Contains(periodKey);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnResultBinding>> GetColumnResultBindingsAsync(
        int periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var sql = $"""
            SELECT b.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson
              FROM arc.CalcSnapshotBinding AS b
             WHERE b.PeriodKey = @periodKey AND b.IsActive = 1 AND b.TableDefId IN ({List(tableDefIds.Distinct())})
             ORDER BY b.Id
            """;
        var bindings = await db.Database
            .SqlQueryRaw<BindingRow>(sql, new SqlParameter("@periodKey", periodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (bindings.Count == 0)
        {
            return [];
        }

        // Methodology versions are a reference, not period data: the same selection as for live bindings (MethodologyStore).
        var methodologyIds = bindings.Select(b => b.MethodologyId).Distinct().ToList();
        var versions = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId))
            .OrderBy(v => v.Id)
            .Select(v => new { v.Id, v.MethodologyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byMethodology = versions.ToLookup(v => v.MethodologyId, v => v.Id);

        return bindings.ConvertAll(b => new ColumnResultBinding(
            b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson, [.. byMethodology[b.MethodologyId]]));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CurrentResultFilter? filter, CancellationToken ct)
    {
        if (filter is not null && (filter.OutputCodes.Count == 0 || filter.MethodologyVersionIds.Count == 0))
        {
            return [];
        }

        var runs = await SnapshotRunsAsync(db, documentId, [periodKey], ct).ConfigureAwait(false);
        var runIds = CurrentRunSelection.Effective(runs, documentId, periodKey).Select(r => r.Id).ToList();
        if (runIds.Count == 0)
        {
            return [];
        }

        var parameters = new List<SqlParameter>
        {
            new("@documentId", documentId),
            new("@periodKey", periodKey),
        };
        var narrow = string.Empty;
        if (filter is not null)
        {
            var outputs = filter.OutputCodes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < outputs.Count; i++)
            {
                parameters.Add(new SqlParameter($"@o{i.ToString(CultureInfo.InvariantCulture)}", outputs[i]));
            }

            var instances = filter.TableInstanceIds.Count == 0
                ? string.Empty
                : $" OR r.TableInstanceId IN ({List(filter.TableInstanceIds.Distinct())})";
            narrow = $"""
                 AND r.MethodologyVersionId IN ({List(filter.MethodologyVersionIds.Distinct())})
                   AND r.OutputCode IN ({string.Join(',', outputs.Select((_, i) => "@o" + i.ToString(CultureInfo.InvariantCulture)))})
                   AND (r.TableInstanceId IS NULL{instances})
                """;
        }

        var sql = $"""
            SELECT TOP ({CalculationResultStore.LimitOf(Ceiling, filter) + 1}) r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId,
                   CAST(r.SubstanceEntryId AS bigint) AS SubstanceEntryId, r.TableInstanceId
              FROM arc.CalculationResult AS r
             WHERE r.PeriodKey = @periodKey AND r.DocumentId = @documentId AND r.CalculationRunId IN ({List(runIds)}){narrow}
             ORDER BY r.SourceRowKey, r.OutputCode, r.TableInstanceId, r.SubstanceEntryId
            """;
        var rows = await db.Database
            .SqlQueryRaw<CalculationResultRow>(sql, [.. parameters])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (filter is null
                ? rows.Count > Ceiling
                : CalculationResultStore.AnyTableOver(Ceiling, rows.Select(r => (r.TableInstanceId, 1L))))
        {
            // ⛔ D2-05, like the live read: some numbers are false sums.
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Результатів документа {documentId} за період {periodKey} більше за {Ceiling}: показати їх частково означало б показати хибні суми.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.resultsTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["max"] = Ceiling,
                });
        }

        return rows;
    }

    /// <summary>
    /// Snapshot runs of the document's project by period (<c>arc.CalcSnapshotRun</c> — only those that were <c>Current</c> at the time of
    /// the move): the document's own and whole-project runs. The completion time — from the live <c>calc.CalculationRun</c>
    /// (runs are not moved), so that the year overview shows the same "calculated" as before the move.
    /// </summary>
    internal static async Task<List<CurrentRunRow>> SnapshotRunsAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        if (periodKeys.Count == 0)
        {
            return [];
        }

        var sql = $"""
            SELECT sr.Id, sr.DocumentId, sr.PeriodKey, live.FinishedAt
              FROM arc.CalcSnapshotRun AS sr
             INNER JOIN doc.Document AS d ON d.Id = @documentId AND d.ProjectId = sr.ProjectId
              LEFT JOIN calc.CalculationRun AS live ON live.Id = sr.Id
             WHERE sr.PeriodKey IN ({List(periodKeys.Distinct())}) AND sr.Status = N'Current'
               AND (sr.DocumentId = @documentId OR sr.DocumentId IS NULL)
            """;
        return await db.Database
            .SqlQueryRaw<CurrentRunRow>(sql, new SqlParameter("@documentId", documentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The archive state of the year-overview periods — in one query: <c>HasSnapshot</c> — the snapshot marker; <c>IsArchived</c> — the last
    /// completed run of the log that covered the period — a move (<c>IArchivedYearCheck</c>: the partition is shared, a restore
    /// cancels the move).
    /// </summary>
    internal static async Task<(HashSet<int> Archived, HashSet<int> Snapshot)> PeriodStatesAsync(
        EcrDbContext db, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        if (periodKeys.Count == 0)
        {
            return ([], []);
        }

        var values = string.Join(", ", periodKeys.Distinct().Select(k => "(" + k.ToString(CultureInfo.InvariantCulture) + ")"));
        var sql = $"""
            SELECT k.PeriodKey,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = k.PeriodKey)
                             THEN 1 ELSE 0 END AS bit) AS HasSnapshot,
                   CAST(CASE WHEN (SELECT TOP (1) r.Direction FROM itg.ArchiveRun AS r
                                    WHERE r.Status = N'Completed' AND r.FromPeriodKey <= k.PeriodKey AND r.ToPeriodKey >= k.PeriodKey
                                    ORDER BY r.StartedAt DESC, r.Id DESC) = N'{Domain.Entities.Integration.ArchiveRun.ToArchive}'
                             THEN 1 ELSE 0 END AS bit) AS IsArchived
              FROM (VALUES {values}) AS k (PeriodKey)
            """;
        var rows = await db.Database.SqlQueryRaw<PeriodStateRow>(sql).ToListAsync(ct).ConfigureAwait(false);
        return (
            [.. rows.Where(r => r.IsArchived || r.HasSnapshot).Select(r => r.PeriodKey)],
            [.. rows.Where(r => r.HasSnapshot).Select(r => r.PeriodKey)]);
    }

    private static string List(IEnumerable<int> values) => string.Join(',', values.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    private static string List(IEnumerable<long> values) => string.Join(',', values.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    private sealed record BindingRow(int Id, int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, string MatchJson);

    private sealed record PeriodStateRow(int PeriodKey, bool HasSnapshot, bool IsArchived);
}
