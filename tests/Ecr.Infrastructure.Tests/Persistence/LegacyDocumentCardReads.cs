// tests/Ecr.Infrastructure.Tests/Persistence/LegacyDocumentCardReads.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The reads of the document card as they were before perf-doc-card, word for word: the old rule that
/// <see cref="DocumentCardSameAnswerTests"/> compares the new one with. Do not change them together with the product code.
/// </summary>
internal static class LegacyDocumentCardReads
{
    /// <summary>The columns with late edits of the document: <c>DISTINCT</c> made the server read every late edit.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month; <c>null</c> - any.</param>
    public static async Task<IReadOnlyList<int>> LateEditColumnsAsync(EcrDbContext db, long documentId, int? period)
    {
        var late = period is { } periodKey
            ? db.Database.SqlQuery<LateEditColumn>($"""
                SELECT DISTINCT c.DocumentId, c.ColumnDefId
                  FROM aud.CellChange AS c
                 WHERE c.IsLateEdit = 1
                   AND c.PeriodKey = {periodKey}
                """)
            : db.Database.SqlQuery<LateEditColumn>($"""
                SELECT DISTINCT c.DocumentId, c.ColumnDefId
                  FROM aud.CellChange AS c
                 WHERE c.IsLateEdit = 1
                """);
        return await late.Where(l => l.DocumentId == documentId).Select(l => l.ColumnDefId).ToListAsync();
    }

    /// <summary>One month: the runs and the changes, then always the registries.</summary>
    public static async Task<CalculationFreshness> FreshnessAsync(
        EcrDbContext db, long documentId, int periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        var filterTables = tableDefIds is not null;
        var tablesJson = JsonSerializer.Serialize(tableDefIds ?? []);
        var rows = await db.Database
            .SqlQuery<FreshnessRow>($"""
                SELECT TOP (1)
                       r.Id AS RunId, r.StartedAt AS StartedAt,
                       COALESCE(r.InputsAsOfUtc, r.StartedAt) AS InputsAsOf,
                       r.FinishedAt AS CalculatedAt,
                       (SELECT MAX(v.At) FROM (VALUES
                       ((SELECT MAX(c.ChangedAt)
                          FROM aud.CellChange AS c
                         WHERE c.DocumentId = {documentId}
                           AND c.PeriodKey = {periodKey}
                           AND c.ChangedAt > r.StartedAt
                           AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                           AND ({filterTables} = CAST(0 AS bit)
                                OR EXISTS (SELECT 1
                                             FROM cfg.ColumnDef AS cd
                                            WHERE cd.Id = c.ColumnDefId
                                              AND cd.TableDefId IN (SELECT CAST(j.value AS int)
                                                                      FROM OPENJSON({tablesJson}) AS j))))),
                       ((SELECT MAX(rc.ChangedAt)
                          FROM aud.RowChange AS rc
                         WHERE rc.DocumentId = {documentId}
                           AND rc.PeriodKey = {periodKey}
                           AND rc.ChangedAt > r.StartedAt
                           AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                           AND ({filterTables} = CAST(0 AS bit)
                                OR rc.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({tablesJson}) AS j))))
                       ) AS v (At)) AS InputsChangedAt
                  FROM doc.Document AS d
                  JOIN calc.CalculationRun AS r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))
                    ON r.ProjectId = d.ProjectId
                   AND (r.DocumentId IS NULL OR r.DocumentId = d.Id)
                  CROSS APPLY (SELECT TOP (1) 1 AS One
                                 FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                WHERE cr.PeriodKey = {periodKey}
                                  AND cr.DocumentId = d.Id
                                  AND cr.CalculationRunId = r.Id) AS has
                 WHERE d.Id = {documentId}
                   AND r.Status = N'Current'
                   AND r.PeriodKey = {periodKey}
                 ORDER BY r.Id DESC
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return new CalculationFreshness(null, null);
        }
        var row = rows[0] with
        {
            StartedAt = DateTime.SpecifyKind(rows[0].StartedAt, DateTimeKind.Utc),
            InputsAsOf = DateTime.SpecifyKind(rows[0].InputsAsOf, DateTimeKind.Utc),
            CalculatedAt = Utc(rows[0].CalculatedAt),
            InputsChangedAt = Utc(rows[0].InputsChangedAt),
        };
        var changed = filterTables
            ? []
            : await db.Database
                .SqlQuery<RegistryChangeRow>($"""
                    SELECT TOP (50) rd.Code AS Code, rd.DataChangedAt AS ChangedAt
                      FROM (SELECT DISTINCT u.RegistryDefId AS RegistryDefId
                              FROM (SELECT DISTINCT TOP (2147483647) cr.MethodologyVersionId AS MethodologyVersionId
                                      FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                     WHERE cr.PeriodKey = {periodKey}
                                       AND cr.DocumentId = {documentId}
                                       AND cr.CalculationRunId = {row.RunId}) AS mv
                              JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = mv.MethodologyVersionId) AS used
                      JOIN cfg.RegistryDef AS rd ON rd.Id = used.RegistryDefId
                     WHERE rd.DataChangedAt > {row.InputsAsOf}
                     ORDER BY rd.Code
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

        changed = [.. changed.Select(c => c with { ChangedAt = DateTime.SpecifyKind(c.ChangedAt, DateTimeKind.Utc) })];

        var inputsChangedAt = changed.Count == 0
            ? row.InputsChangedAt
            : new[] { row.InputsChangedAt, changed.Max(c => c.ChangedAt) }.Max();

        return new CalculationFreshness(row.CalculatedAt, inputsChangedAt, [.. changed.Select(c => c.Code)]);
    }

    /// <summary>Several months: the same in two commands.</summary>
    public static async Task<IReadOnlyDictionary<int, CalculationFreshness>> FreshnessManyAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Distinct().Order().ToList();
        var result = new Dictionary<int, CalculationFreshness>();
        if (keys.Count == 0)
        {
            return result;
        }

        var filterTables = tableDefIds is not null;
        var tablesJson = JsonSerializer.Serialize(tableDefIds ?? []);
        var periodsJson = JsonSerializer.Serialize(keys);

        var rows = await db.Database
            .SqlQuery<PeriodFreshnessRow>($"""
                SELECT p.PeriodKey AS PeriodKey,
                       x.RunId AS RunId, x.InputsAsOf AS InputsAsOf, x.CalculatedAt AS CalculatedAt,
                       x.InputsChangedAt AS InputsChangedAt
                  FROM (SELECT CAST(j.value AS int) AS PeriodKey FROM OPENJSON({periodsJson}) AS j) AS p
                 OUTER APPLY (
                       SELECT TOP (1)
                              r.Id AS RunId,
                              COALESCE(r.InputsAsOfUtc, r.StartedAt) AS InputsAsOf,
                              r.FinishedAt AS CalculatedAt,
                              (SELECT MAX(v.At) FROM (VALUES
                              ((SELECT MAX(c.ChangedAt)
                                 FROM aud.CellChange AS c
                                WHERE c.DocumentId = {documentId}
                                  AND c.PeriodKey = p.PeriodKey
                                  AND c.ChangedAt > r.StartedAt
                                  AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                                  AND ({filterTables} = CAST(0 AS bit)
                                       OR EXISTS (SELECT 1
                                                    FROM cfg.ColumnDef AS cd
                                                   WHERE cd.Id = c.ColumnDefId
                                                     AND cd.TableDefId IN (SELECT CAST(t.value AS int)
                                                                             FROM OPENJSON({tablesJson}) AS t))))),
                              ((SELECT MAX(rc.ChangedAt)
                                 FROM aud.RowChange AS rc
                                WHERE rc.DocumentId = {documentId}
                                  AND rc.PeriodKey = p.PeriodKey
                                  AND rc.ChangedAt > r.StartedAt
                                  AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                                  AND ({filterTables} = CAST(0 AS bit)
                                       OR rc.TableDefId IN (SELECT CAST(t.value AS int) FROM OPENJSON({tablesJson}) AS t))))
                              ) AS v (At)) AS InputsChangedAt
                         FROM doc.Document AS d
                         JOIN calc.CalculationRun AS r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))
                           ON r.ProjectId = d.ProjectId
                          AND (r.DocumentId IS NULL OR r.DocumentId = d.Id)
                         CROSS APPLY (SELECT TOP (1) 1 AS One
                                        FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                       WHERE cr.PeriodKey = p.PeriodKey
                                         AND cr.DocumentId = d.Id
                                         AND cr.CalculationRunId = r.Id) AS has
                        WHERE d.Id = {documentId}
                          AND r.Status = N'Current'
                          AND r.PeriodKey = p.PeriodKey
                        ORDER BY r.Id DESC) AS x
                """)
            .OrderBy(r => r.PeriodKey)
            .Take(keys.Count)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var runs = rows.Where(r => r.RunId is not null).ToList();
        var registryByPeriod = new Dictionary<int, List<RegistryChangeRow>>();
        if (!filterTables && runs.Count > 0)
        {
            var runsJson = JsonSerializer.Serialize(runs.Select(r => new
            {
                run = r.RunId!.Value,
                period = r.PeriodKey,
                asOf = r.InputsAsOf!.Value.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture),
            }));
            var changes = await db.Database
                .SqlQuery<PeriodRegistryChangeRow>($"""
                    SELECT z.PeriodKey AS PeriodKey, z.Code AS Code, z.ChangedAt AS ChangedAt
                      FROM (SELECT rr.PeriodKey AS PeriodKey, rd.Code AS Code, rd.DataChangedAt AS ChangedAt,
                                   ROW_NUMBER() OVER (PARTITION BY rr.PeriodKey ORDER BY rd.Code) AS Rn
                              FROM OPENJSON({runsJson}) WITH (RunId bigint '$.run', PeriodKey int '$.period', AsOf datetime2 '$.asOf') AS rr
                             CROSS APPLY (SELECT DISTINCT u.RegistryDefId AS RegistryDefId
                                            FROM (SELECT DISTINCT TOP (2147483647) cr.MethodologyVersionId AS MethodologyVersionId
                                                    FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                                   WHERE cr.PeriodKey = rr.PeriodKey
                                                     AND cr.DocumentId = {documentId}
                                                     AND cr.CalculationRunId = rr.RunId) AS mv
                                            JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = mv.MethodologyVersionId) AS used
                              JOIN cfg.RegistryDef AS rd ON rd.Id = used.RegistryDefId AND rd.DataChangedAt > rr.AsOf) AS z
                     WHERE z.Rn <= 50
                    """)
                .OrderBy(c => c.PeriodKey).ThenBy(c => c.Code)
                .Take(50 * runs.Count)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var change in changes)
            {
                if (!registryByPeriod.TryGetValue(change.PeriodKey, out var list))
                {
                    registryByPeriod[change.PeriodKey] = list = [];
                }

                list.Add(new RegistryChangeRow(change.Code, DateTime.SpecifyKind(change.ChangedAt, DateTimeKind.Utc)));
            }
        }

        foreach (var row in rows)
        {
            if (row.RunId is null)
            {
                result[row.PeriodKey] = new CalculationFreshness(null, null);
                continue;
            }

            var changed = (registryByPeriod.GetValueOrDefault(row.PeriodKey) ?? []).OrderBy(c => c.Code, StringComparer.Ordinal).Take(50).ToList();
            var inputs = Utc(row.InputsChangedAt);
            var inputsChangedAt = changed.Count == 0 ? inputs : new[] { inputs, changed.Max(c => c.ChangedAt) }.Max();
            result[row.PeriodKey] = new CalculationFreshness(Utc(row.CalculatedAt), inputsChangedAt, [.. changed.Select(c => c.Code)]);
        }

        return result;
    }

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed record LateEditColumn(long DocumentId, int ColumnDefId);

    private sealed record FreshnessRow(
        long RunId, DateTime StartedAt, DateTime InputsAsOf, DateTime? CalculatedAt, DateTime? InputsChangedAt);

    private sealed record PeriodFreshnessRow(
        int PeriodKey, long? RunId, DateTime? InputsAsOf, DateTime? CalculatedAt, DateTime? InputsChangedAt);

    private sealed record RegistryChangeRow(string Code, DateTime ChangedAt);

    private sealed record PeriodRegistryChangeRow(int PeriodKey, string Code, DateTime ChangedAt);
}
