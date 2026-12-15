// src/Ecr.Infrastructure/Persistence/ArchivedCalculationSnapshotStore.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ project-window етап 7, §10.4 (P6): читання знімка обчислених значень заархівованого періоду
/// (<see cref="IArchivedCalculationSnapshot"/>). Знімок пише лише <c>arc.usp_ArchiveYear</c> (P4); тут — тільки
/// <c>SELECT</c> (служба читає <c>arc.*</c> через <c>db_datareader</c>, нового <c>GRANT</c> не треба).
/// </summary>
/// <remarks>
/// ⚠ Маркери періодів (<c>arc.CalcSnapshotPeriod</c>, рядок на заархівований місяць) кешуються на
/// <see cref="MarkerLifetime"/>: питання «чи період зі знімком» ставить кожен зріз таблиці з обчислюваними колонками —
/// найгарячіше читання системи. Маркер з'являється й зникає лише разом із перенесенням/поверненням року (нічне вікно):
/// одразу після перенесення живі й знімкові числа однакові, тож коротка затримка нічого не показує інакше.
/// </remarks>
public sealed class ArchivedCalculationSnapshotStore(EcrDbContext db, IMemoryCache? memory = null) : IArchivedCalculationSnapshot
{
    /// <summary>Скільки живе в пам'яті перелік періодів із маркером знімка.</summary>
    public static readonly TimeSpan MarkerLifetime = TimeSpan.FromSeconds(30);

    /// <summary>Стеля чисел документа за період — та сама, що в живому читанні (<see cref="CalculationResultStore.MaxResults"/>).</summary>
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

        // Версії методологій — довідник, не дані періоду: та сама вибірка, що й у живих прив'язок (MethodologyStore).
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
            SELECT TOP ({Ceiling + 1}) r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId,
                   CAST(r.SubstanceEntryId AS bigint) AS SubstanceEntryId, r.TableInstanceId
              FROM arc.CalculationResult AS r
             WHERE r.PeriodKey = @periodKey AND r.DocumentId = @documentId AND r.CalculationRunId IN ({List(runIds)}){narrow}
             ORDER BY r.SourceRowKey, r.OutputCode, r.TableInstanceId, r.SubstanceEntryId
            """;
        var rows = await db.Database
            .SqlQueryRaw<CalculationResultRow>(sql, [.. parameters])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count > Ceiling)
        {
            // ⛔ D2-05, як і живе читання: частина чисел — хибні суми.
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
    /// Прогони знімка проєкту документа за періоди (<c>arc.CalcSnapshotRun</c> — лише ті, що були <c>Current</c> на момент
    /// перенесення): власні документні й прогони всього проєкту. Час завершення — з живого <c>calc.CalculationRun</c>
    /// (прогони не переносяться), щоб огляд року показував той самий «розраховано», що й до перенесення.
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
    /// Стан архіву періодів огляду року — одним запитом: <c>HasSnapshot</c> — маркер знімка; <c>IsArchived</c> — останній
    /// завершений прогін журналу, що покрив період, — перенесення (<c>IArchivedYearCheck</c>: партиція спільна, повернення
    /// скасовує перенесення).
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
