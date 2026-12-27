// src/Ecr.Infrastructure/Persistence/DocumentCalcStatusStore.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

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
    IMemoryCache? cache = null,
    IMetadataCache? metadata = null,
    IColumnRenameMap? columnRenames = null,
    IMonthColumnRouter? router = null) : IDocumentCalcStatusStore
{
    /// <summary>Стеля задач документа у відповіді (живих задач документа — одиниці; стеля — запобіжник).</summary>
    private const int MaxActive = 20;

    /// <summary>A payload of the formulas up to this size comes with the job itself: about a hundred cells, more than people edit at once by hand.</summary>
    private const int ShortPayloadBytes = 16_384;

    /// <summary>How long the answer of a long payload is kept.</summary>
    private static readonly TimeSpan LongPayloadLifetime = TimeSpan.FromMinutes(5);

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
                    .LiveAsync(db, documentId, monthCodes ?? Domain.Services.MonthColumnCodes.Default, cache, metadata, columnRenames, router, ct)
                    .ConfigureAwait(false))
                .Select(m => new StaleMonthFact(m.PeriodKey, DateTime.SpecifyKind(m.Since, DateTimeKind.Utc), m.Cause)),
        ];

    /// <inheritdoc />
    public async Task<ActiveRecalculations> ActiveAsync(long documentId, int year, CancellationToken ct)
    {
        var (code, formulas) = (JobListKinds.RecalculationJobCode, JobListKinds.FormulaRecalculationJobCode);

        // First the jobs of the project that name the document, then its own: a job that hands over in between is seen there.
        var months = await db.Database
            .SqlQueryRaw<NamedMonth>(NamedMonthsSql, new SqlParameter("@doc", documentId))
            .ToListAsync(ct).ConfigureAwait(false);
        var readAt = DateTime.SpecifyKind(months[0].ReadAt, DateTimeKind.Utc);
        var named = months
            .Where(m => m.JobId is not null && m.PeriodKey / 100 == year)
            .ToLookup(m => m.JobId!, m => m.PeriodKey!.Value);
        var live = db.JobProgresses.AsNoTracking().Where(p => p.State == Queued || p.State == Running);
        var jobs = live.Where(p => p.DocumentId == documentId && (p.JobCode == code || p.JobCode == formulas));
        if (named.Count > 0)
        {
            // One read of both, so that MaxActive is the ceiling of the whole answer; each side keeps its own index.
            var ids = named.Select(g => g.Key).ToList();
            jobs = jobs.Concat(live.Where(p => ids.Contains(p.JobId)));
        }

        // The ceiling counts the jobs of the year: a page full of jobs of other years is followed by the next one. Which year a job holds, the
        // gate alone says. By the ids already read and not by a place in the order: a job may end in between.
        var longOnes = new Dictionary<string, LongPayload>(StringComparer.Ordinal);
        var page = await PageAsync(jobs).ConfigureAwait(false);
        var rows = page.FindAll(OfYear);
        var read = page.ConvertAll(r => r.JobId);
        while (page.Count == MaxActive && rows.Count < MaxActive)
        {
            page = await PageAsync(jobs.Where(p => !read.Contains(p.JobId))).ConfigureAwait(false);
            rows.AddRange(page.FindAll(OfYear));
            read.AddRange(page.ConvertAll(r => r.JobId));
        }

        rows.RemoveRange(Math.Min(rows.Count, MaxActive), Math.Max(0, rows.Count - MaxActive));

        return new ActiveRecalculations(readAt,
        [
            .. rows.Select(r =>
            {
                var (done, total, current) = named.Contains(r.JobId) ? (null, null, MonthOf(named[r.JobId]))
                    : longOnes.TryGetValue(r.JobId, out var known) ? (null, null, known.PeriodKey) : ChainOf(r.Payload);
                return new ActiveRecalculationFact(
                    r.JobId, r.State, r.Percent, r.TargetKey, r.CreatedByUserId, r.Name, r.CreatedAt,
                    r.State == Running ? r.StartedAt : null, done, total, current);
            }),
        ]);

        async Task<List<ActiveRow>> PageAsync(IQueryable<JobProgress> of)
        {
            var found = await Facts(of).ToListAsync(ct).ConfigureAwait(false);
            await AddLongPayloadsAsync(longOnes, found, year, ct).ConfigureAwait(false);
            return found;
        }

        bool OfYear(ActiveRow row)
            => named.Contains(row.JobId)
               || (longOnes.TryGetValue(row.JobId, out var known)
                   ? known.HoldsYear
                   : SourceCascadePendingGate.JobHoldsYear(row.JobCode == formulas, row.TargetKey ?? row.JobId, row.Payload, documentId, year));
    }

    /// <summary>
    /// What the long payloads of the page say. The formulas of an edit may have <see cref="JobQueueLimits.MaxPayloadLength"/> characters of
    /// cells, and the state is asked every few seconds: each is read once and its answer kept by its size - while the job lives, cells are only
    /// added to it. Taking the cells apart in the server costs it more than sending them.
    /// </summary>
    private async Task AddLongPayloadsAsync(Dictionary<string, LongPayload> known, List<ActiveRow> page, int year, CancellationToken ct)
    {
        var unknown = new List<string>();
        foreach (var row in page.Where(r => r.LongBytes is not null))
        {
            if (cache is not null && cache.TryGetValue(LongPayloadKey(row.JobId, row.LongBytes, year), out LongPayload? kept) && kept is not null)
            {
                known[row.JobId] = kept;
            }
            else
            {
                unknown.Add(row.JobId);
            }
        }

        if (unknown.Count == 0)
        {
            return;
        }

        var payloads = await db.JobProgresses.AsNoTracking()
            .Where(p => unknown.Contains(p.JobId))
            .Select(p => new { p.JobId, p.Payload, Bytes = EF.Functions.DataLength(p.Payload) })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var row in payloads)
        {
            var answer = new LongPayload(SourceCascadePendingGate.FormulaTouchesYear(row.Payload, year), ChainOf(row.Payload).Current);
            known[row.JobId] = answer;
            cache?.Set(LongPayloadKey(row.JobId, row.Bytes, year), answer, LongPayloadLifetime);
        }
    }

    private static string LongPayloadKey(string jobId, int? bytes, int year)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"calc-long-payload:{jobId}:{bytes}:{year}");

    private IQueryable<ActiveRow> Facts(IQueryable<JobProgress> jobs)
        => jobs
            .OrderBy(p => p.CreatedAt)
            .Select(p => new ActiveRow(
                p.JobId, p.JobCode, p.State, p.Percent, p.TargetKey, p.CreatedByUserId, p.CreatedAt, p.StartedAt,
                p.JobCode == JobListKinds.FormulaRecalculationJobCode && EF.Functions.DataLength(p.Payload) > ShortPayloadBytes ? null : p.Payload,
                p.JobCode == JobListKinds.FormulaRecalculationJobCode && EF.Functions.DataLength(p.Payload) > ShortPayloadBytes
                    ? EF.Functions.DataLength(p.Payload)
                    : null,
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
    public async Task<IReadOnlyList<RecalculationFailureFact>> LastFailuresAsync(long documentId, DateTime sinceUtc, CancellationToken ct)
        => FactsOf(await db.Database
            .SqlQueryRaw<FailedRow>(LastFailuresSql, FailureParameters(documentId, sinceUtc))
            .ToListAsync(ct).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecalculationFailureFact>> LastFailuresOfYearAsync(
        long documentId, int projectId, int year, DateTime sinceUtc, CancellationToken ct)
        => FactsOf(await db.Database
            .SqlQueryRaw<FailedRow>(
                LastFailuresOfYearSql,
                [.. FailureParameters(documentId, sinceUtc), new SqlParameter("@project", projectId), new SqlParameter("@year", year)])
            .ToListAsync(ct).ConfigureAwait(false));

    private static object[] FailureParameters(long documentId, DateTime sinceUtc) =>
    [
        new SqlParameter("@doc", documentId),
        new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = sinceUtc },
        new SqlParameter("@code", JobListKinds.RecalculationJobCode),
        new SqlParameter("@formulas", JobListKinds.FormulaRecalculationJobCode),
    ];

    private static List<RecalculationFailureFact> FactsOf(List<FailedRow> rows)
        => [.. rows.OrderByDescending(r => r.UpdatedAt).Select(r => new RecalculationFailureFact(
            r.JobId, DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc), r.ErrorCode, r.CorrelationId, r.TargetKey, r.CreatedByUserId, r.PeriodKey))];

    /// <summary>The month of the job, when it is one: a reader limited to months sees only the jobs of his months.</summary>
    private static int? MonthOf(IEnumerable<int> months) => months.Distinct().ToList() is [var only] ? only : null;

    /// <summary>
    /// The failures of the document's own jobs and of the jobs of its project that name it (integ-recalc-self-heal), the newest one of each
    /// month and author. The month is read as <see cref="ChainOf"/> reads it: the step of a chain, else the month of the job.
    /// <c>CalculatedMonth</c> is empty for the job of the formulas of an edit: it works out several, and the ones it lost are marked.
    /// </summary>
    private static readonly string LastFailuresSql = $"""
        SELECT f.JobId, f.UpdatedAt, f.ErrorCode, f.CorrelationId, f.TargetKey, f.CreatedByUserId, f.PeriodKey
          FROM (SELECT failed.*, ROW_NUMBER() OVER (
                           PARTITION BY failed.PeriodKey, failed.CalculatedMonth, failed.CreatedByUserId ORDER BY failed.UpdatedAt DESC) AS Newest
                  FROM (SELECT p.JobId, p.UpdatedAt, p.ErrorCode, p.CorrelationId, p.TargetKey, p.CreatedByUserId, named.PeriodKey,
                               CASE WHEN p.JobCode = @code THEN named.PeriodKey END AS CalculatedMonth
                          FROM itg.JobProgress AS p
                         CROSS APPLY (SELECT CASE WHEN ISJSON(p.Payload) = 1
                                    THEN TRY_CAST(COALESCE(JSON_VALUE(p.Payload, '$.chainPlan[0]'), JSON_VALUE(p.Payload, '$.ChainPlan[0]'),
                                                           JSON_VALUE(p.Payload, '$.periodKey'), JSON_VALUE(p.Payload, '$.PeriodKey')) AS int)
                                    END AS PeriodKey) AS named
                         WHERE p.[State] = '{Failed}' AND p.UpdatedAt > @since AND p.DocumentId = @doc AND p.JobCode IN (@code, @formulas)
                         UNION ALL
                        SELECT project.JobId, project.UpdatedAt, project.ErrorCode, project.CorrelationId, project.TargetKey,
                               project.CreatedByUserId, project.PeriodKey, project.PeriodKey
                          FROM ({ProjectMonthsJobs.FailuresOfDocumentSql}) AS project) AS failed) AS f
         WHERE f.Newest = 1
        """;

    /// <summary>
    /// Those of a month of the year, or of no month, that no current run of the month ended after. One without a month is compared with every
    /// month of the year. A run that ended at the moment of the failure is not one after it.
    /// <para>
    /// F196: the runs are sought by the whole key, the one of the document and the one of the project in each month: by the month alone every
    /// document of the project would be read. <c>TOP (1) … IS NULL</c> says the same as NOT EXISTS, but the server must look for each failure
    /// and can't read the runs of the whole year first. The months are named here and not taken from the calendar of the project: a month without
    /// a line there would tell a failure although a later run was good.
    /// </para>
    /// </summary>
    private static readonly string LastFailuresOfYearSql = $"""
        {LastFailuresSql}
           AND (f.PeriodKey IS NULL OR f.PeriodKey / 100 = @year)
           AND (SELECT TOP (1) 1
                  FROM (SELECT f.CalculatedMonth AS PeriodKey WHERE f.CalculatedMonth IS NOT NULL
                        UNION ALL
                        SELECT @year * 100 + n.Number FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS n (Number)
                         WHERE f.CalculatedMonth IS NULL) AS pe
                 CROSS APPLY (SELECT r.FinishedAt
                                FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.ProjectId = @project AND r.PeriodKey = pe.PeriodKey AND r.[Status] = N'Current' AND r.DocumentId = @doc
                               UNION ALL
                              SELECT r.FinishedAt
                                FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.ProjectId = @project AND r.PeriodKey = pe.PeriodKey AND r.[Status] = N'Current' AND r.DocumentId IS NULL) AS run
                 WHERE run.FinishedAt > f.UpdatedAt) IS NULL
        """;

    /// <summary>A failed job as the chip needs it; <c>PeriodKey</c> - of a job that names one month.</summary>
    private sealed record FailedRow(
        string JobId, DateTime UpdatedAt, string? ErrorCode, string? CorrelationId, string? TargetKey, int? CreatedByUserId, int? PeriodKey);

    /// <summary>A live job as the chip needs it.</summary>
    private sealed record ActiveRow(
        string JobId, string JobCode, string State, int Percent, string? TargetKey, int? CreatedByUserId, DateTime? CreatedAt, DateTime? StartedAt,
        string? Payload, int? LongBytes, string? Name);

    /// <summary>What a payload that is not sent with every answer says: whether the job holds the year, and its month.</summary>
    private sealed record LongPayload(bool HoldsYear, int? PeriodKey);

    /// <summary>
    /// The moment of the reading and the months of the document named by jobs of its project: one statement, so the moment costs no trip of its
    /// own. Without such a job it is one row with the moment alone.
    /// </summary>
    private static readonly string NamedMonthsSql =
        "SELECT clock.ReadAt, months.JobId, months.PeriodKey\n  FROM (SELECT SYSUTCDATETIME() AS ReadAt) AS clock\n OUTER APPLY (\n"
        + ProjectMonthsJobs.LiveMonthsOfDocumentSql + "\n) AS months";

    /// <summary>A month of the document named by a job of the project; without a job only the moment.</summary>
    private sealed record NamedMonth(DateTime ReadAt, string? JobId, int? PeriodKey);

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
