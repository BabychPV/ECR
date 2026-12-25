// src/Ecr.Infrastructure/Persistence/DocumentCalcStatusStore.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-577 (L3): реалізація <see cref="IDocumentCalcStatusStore"/> — лише вузькі читання за наявними індексами.</summary>
/// <remarks>
/// <list type="bullet">
///   <item>застарілі місяці — той самий текст предиката, що картка (<see cref="StaleResultsByIdsQuery"/>, форма для набору),
///   ОДНИМ об'єднанням по місяцях (як <c>DocumentStore.StaleResultsYearCardAsync</c>), але з місяцем у рядку;</item>
///   <item>задачі — фільтрований <c>IX_JobProgress_Document_Active</c> (живі рядки з документом — розміру черги);</item>
///   <item>the job of the project that will queue the document - a seek in the indexes of the target (<see cref="ProjectMonthsJobs"/>);</item>
///   <item>актуальні прогони — фільтрований індекс <c>(ProjectId, PeriodKey, DocumentId) WHERE Status = 'Current'</c>;</item>
///   <item>провал — <c>IX_JobProgress_State_UpdatedAt</c> діапазоном <c>Failed</c> за добу.</item>
/// </list>
/// </remarks>
public sealed class DocumentCalcStatusStore(
    EcrDbContext db,
    Domain.Services.MonthColumnCodes? monthCodes = null,
    Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null) : IDocumentCalcStatusStore
{
    /// <summary>Стеля задач документа у відповіді (живих задач документа — одиниці; стеля — запобіжник).</summary>
    private const int MaxActive = 20;

    private const string Queued = "Queued";
    private const string Running = "Running";
    private const string Failed = "Failed";

    /// <inheritdoc />
    public async Task<IReadOnlyList<StaleMonthFact>> StaleMonthsAsync(
        long documentId, int projectId, int periodKey, int? year, CancellationToken ct)
    {
        int[] keys = year is { } y
            ? await StaleResultsYear.PeriodKeysAsync(db, y, projectId, ct).ConfigureAwait(false)
            : [periodKey];
        if (keys.Length == 0)
        {
            return [];
        }

        var rows = await keys
            .Select(k => StaleResultsByIdsQuery.Documents(db, k, [documentId]).Select(r => new { Period = k, r.Since }))
            .Aggregate(Queryable.Concat)
            .OrderBy(r => r.Period)
            .Take(keys.Length)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Kind::Unspecified з datetime2 — журнал пише UTC (L3-01).
        return [.. rows.Select(r => new StaleMonthFact(r.Period, r.Since is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : null))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StaleMonthFact>> ApprovedReadsChangedAsync(long documentId, CancellationToken ct)
        =>
        [
            .. (await ApprovedReadsMark
                    .LiveAsync(db, documentId, monthCodes ?? Domain.Services.MonthColumnCodes.Default, cache, ct)
                    .ConfigureAwait(false))
                .Select(m => new StaleMonthFact(m.PeriodKey, DateTime.SpecifyKind(m.Since, DateTimeKind.Utc))),
        ];

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActiveRecalculationFact>> ActiveAsync(long documentId, CancellationToken ct)
    {
        var code = Application.Ports.JobListKinds.RecalculationJobCode;

        // First the jobs of the project that name the document, then its own: a job that hands over in between is seen there.
        var named = (await db.Database
                .SqlQueryRaw<NamedMonth>(ProjectMonthsJobs.LiveMonthsOfDocumentSql, new SqlParameter("@doc", documentId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(m => m.JobId, m => m.PeriodKey);
        var live = db.JobProgresses.AsNoTracking().Where(p => p.State == Queued || p.State == Running);
        var jobs = live.Where(p => p.DocumentId == documentId && p.JobCode == code);
        if (named.Count > 0)
        {
            // One read of both, so that MaxActive is the ceiling of the whole answer; each side keeps its own index.
            var ids = named.Select(g => g.Key).ToList();
            jobs = jobs.Concat(live.Where(p => ids.Contains(p.JobId)));
        }

        var rows = await Facts(jobs).ToListAsync(ct).ConfigureAwait(false);

        return
        [
            .. rows.Select(r =>
            {
                var (done, total, current) = named.Contains(r.JobId) ? (null, null, MonthOf(named[r.JobId])) : ChainOf(r.Payload);
                return new ActiveRecalculationFact(
                    r.JobId, r.State, r.Percent, r.TargetKey, r.CreatedByUserId, r.Name, r.CreatedAt,
                    r.State == Running ? r.StartedAt : null, done, total, current);
            }),
        ];
    }

    private IQueryable<ActiveRow> Facts(IQueryable<JobProgress> jobs)
        => jobs
            .OrderBy(p => p.CreatedAt)
            .Select(p => new ActiveRow(
                p.JobId, p.State, p.Percent, p.TargetKey, p.CreatedByUserId, p.CreatedAt, p.StartedAt, p.Payload,
                db.Users.Where(u => u.Id == p.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault()))
            .Take(MaxActive);

    /// <inheritdoc />
    public async Task<DateTime?> CalculatedAtAsync(
        long documentId, int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Select(k => (int?)k).ToList();

        // Власний прогін документа і прогін усього проєкту (D-557: він пише числа документів свого проєкту).
        return await db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId && keys.Contains(r.PeriodKey) && r.Status == CalculationRun.CurrentStatus
                        && (r.DocumentId == documentId || r.DocumentId == null))
            .MaxAsync(r => r.FinishedAt, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RecalculationFailureFact?> LastFailureAsync(long documentId, DateTime sinceUtc, CancellationToken ct)
    {
        var code = Application.Ports.JobListKinds.RecalculationJobCode;
        // integ-recalc-self-heal: the later one of the failure of the document's own job and of a job of the project that names it.
        var row = (await db.Database
                .SqlQueryRaw<FailedRow>(
                    LastFailureSql, new SqlParameter("@doc", documentId),
                    new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = sinceUtc }, new SqlParameter("@code", code),
                    new SqlParameter("@formulas", typeof(IFormulaRecalculationJob).FullName!))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .MaxBy(p => p.UpdatedAt);
        return FactOf(row);
    }

    /// <inheritdoc />
    public async Task<RecalculationFailureFact?> LastFailureOfYearAsync(
        long documentId, int projectId, int year, DateTime sinceUtc, CancellationToken ct)
        => FactOf((await db.Database
                .SqlQueryRaw<FailedRow>(
                    LastFailureOfYearSql, new SqlParameter("@doc", documentId),
                    new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = sinceUtc },
                    new SqlParameter("@code", Application.Ports.JobListKinds.RecalculationJobCode),
                    new SqlParameter("@formulas", typeof(IFormulaRecalculationJob).FullName!),
                    new SqlParameter("@project", projectId), new SqlParameter("@year", year))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .MaxBy(p => p.UpdatedAt));

    // ✎ b30: місяць провалу — звуженому місяцями читачу провал чужого місяця не показується.
    private static RecalculationFailureFact? FactOf(FailedRow? row)
        => row is null
            ? null
            : new RecalculationFailureFact(
                row.JobId, DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc), row.ErrorCode, row.CorrelationId,
                row.TargetKey, row.CreatedByUserId, row.PeriodKey ?? ChainOf(row.Payload).Current);

    /// <summary>The month of the job, when it is one: a reader limited to months sees only the jobs of his months.</summary>
    private static int? MonthOf(IEnumerable<int> months) => months.Distinct().ToList() is [var only] ? only : null;

    private static readonly string LastFailureSql = $"""
        SELECT own.JobId, own.UpdatedAt, own.ErrorCode, own.CorrelationId, own.TargetKey, own.CreatedByUserId, own.Payload, own.PeriodKey
          FROM (SELECT TOP (1) p.JobId, p.UpdatedAt, p.ErrorCode, p.CorrelationId, p.TargetKey, p.CreatedByUserId, p.Payload,
                       CAST(NULL AS int) AS PeriodKey
                  FROM itg.JobProgress AS p
                 WHERE p.[State] = '{Failed}' AND p.UpdatedAt > @since AND p.DocumentId = @doc AND p.JobCode IN (@code, @formulas)
                 ORDER BY p.UpdatedAt DESC) AS own
        UNION ALL
        SELECT project.JobId, project.UpdatedAt, project.ErrorCode, project.CorrelationId, project.TargetKey, project.CreatedByUserId,
               project.Payload, project.PeriodKey
          FROM ({ProjectMonthsJobs.LastFailureOfDocumentSql}) AS project
        """;

    /// <summary>
    /// The month of the failure has no current run that ended after it; a month that is not known, or of another year, is compared with every
    /// month of the year. The job of the formulas of an edit counts as one without a month: it works out several, and the ones it lost are marked.
    /// </summary>
    private static string NotCalculatedSince(string failure) => $"""
        NOT EXISTS (SELECT 1
                      FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                     WHERE r.ProjectId = @project AND r.PeriodKey BETWEEN @year * 100 + 1 AND @year * 100 + 99 AND r.[Status] = N'Current'
                       AND (r.DocumentId = @doc OR r.DocumentId IS NULL) AND r.FinishedAt >= {failure}.UpdatedAt
                       AND ({failure}.PeriodKey IS NULL OR {failure}.PeriodKey / 100 <> @year OR r.PeriodKey = {failure}.PeriodKey))
        """;

    // The month is read as `ChainOf` reads it: the step of a chain, else the month of the job.
    private static readonly string LastFailureOfYearSql = $"""
        SELECT own.JobId, own.UpdatedAt, own.ErrorCode, own.CorrelationId, own.TargetKey, own.CreatedByUserId, own.Payload, own.PeriodKey
          FROM (SELECT TOP (1) f.*
                  FROM (SELECT p.JobId, p.UpdatedAt, p.ErrorCode, p.CorrelationId, p.TargetKey, p.CreatedByUserId, p.Payload,
                               CASE WHEN p.JobCode = @code AND ISJSON(p.Payload) = 1
                                    THEN TRY_CAST(COALESCE(JSON_VALUE(p.Payload, '$.chainPlan[0]'), JSON_VALUE(p.Payload, '$.ChainPlan[0]'),
                                                           JSON_VALUE(p.Payload, '$.periodKey'), JSON_VALUE(p.Payload, '$.PeriodKey')) AS int)
                               END AS PeriodKey
                          FROM itg.JobProgress AS p
                         WHERE p.[State] = '{Failed}' AND p.UpdatedAt > @since AND p.DocumentId = @doc AND p.JobCode IN (@code, @formulas)) AS f
                 WHERE {NotCalculatedSince("f")}
                 ORDER BY f.UpdatedAt DESC) AS own
        UNION ALL
        SELECT project.JobId, project.UpdatedAt, project.ErrorCode, project.CorrelationId, project.TargetKey, project.CreatedByUserId,
               project.Payload, project.PeriodKey
          FROM ({ProjectMonthsJobs.LastFailureOfDocumentSql}) AS project
         WHERE {NotCalculatedSince("project")}
        """;

    /// <summary>A failed job as the chip needs it; <c>PeriodKey</c> - of a job of the project that names one month.</summary>
    private sealed record FailedRow(
        string JobId, DateTime UpdatedAt, string? ErrorCode, string? CorrelationId, string? TargetKey, int? CreatedByUserId,
        string? Payload, int? PeriodKey);

    /// <summary>A live job as the chip needs it.</summary>
    private sealed record ActiveRow(
        string JobId, string State, int Percent, string? TargetKey, int? CreatedByUserId, DateTime? CreatedAt, DateTime? StartedAt,
        string? Payload, string? Name);

    /// <summary>A month of the document named by a job of the project.</summary>
    private sealed record NamedMonth(string JobId, string TargetKey, string State, int PeriodKey);

    /// <summary>
    /// Шкала ланцюжка року з payload кроку (черга в базі, D-561/D-564): зроблені місяці, разом, місяць кроку. Quartz (payload
    /// немає) чи не ланцюжок — порожньо; період задачі — <c>periodKey</c> payload.
    /// </summary>
    internal static (int? Done, int? Total, int? Current) ChainOf(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return (null, null, null);
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }

            int? done = Find(root, "chainDone") is { ValueKind: JsonValueKind.Array } d ? d.GetArrayLength() : null;
            int? total = Find(root, "chainTotal") is { ValueKind: JsonValueKind.Number } t ? t.GetInt32() : null;
            int? current = Find(root, "chainPlan") is { ValueKind: JsonValueKind.Array } plan && plan.GetArrayLength() > 0
                ? plan[0].GetInt32()
                : Find(root, "periodKey") is { ValueKind: JsonValueKind.Number } p ? p.GetInt32() : null;
            return (done ?? (total is null ? null : 0), total, current);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    /// <summary>Властивість без огляду на регістр (payload черги — camelCase, старі рядки — PascalCase).</summary>
    private static JsonElement? Find(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }
}
