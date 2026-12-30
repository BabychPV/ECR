using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IJobProgressStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class JobProgressStore(EcrDbContext db, JobStartDelayCache? startDelay = null) : IJobProgressStore
{
    private readonly JobStartDelayCache _startDelay = startDelay ?? new JobStartDelayCache();

    /// <summary>Спроб загалом: перша + <see cref="Jobs.QuartzJobAdapter.MaxRetryAttempts"/> ретраїв (BE-08).</summary>
    private const int MaxAttempts = Jobs.QuartzJobAdapter.MaxRetryAttempts + 1;

    /// <summary>Роль процесу Api (HTTP-застосунок) в <see cref="JobProgress.InstanceId"/>.</summary>
    public const string RoleApi = "api";

    /// <summary>Роль процесу-воркера (виконавця черги задач) в <see cref="JobProgress.InstanceId"/>.</summary>
    public const string RoleWorker = "wrk";

    /// <summary>Фіксований перелік ролей. Нова роль — лише новою константою тут.</summary>
    public static IReadOnlyList<string> Roles { get; } = [RoleApi, RoleWorker];

    /// <summary>Довжина ролі — рівно три символи для КОЖНОЇ ролі.</summary>
    private const int RoleLength = 3;

    /// <summary>Скільки символів імені машини йде в <see cref="JobProgress.InstanceId"/>.</summary>
    /// <remarks>
    /// 27 + «/» + 3 (роль) + «/» + 32 (GUID «N») = 64 — рівно межа стовпця
    /// (<c>nvarchar(64)</c>, <see cref="JobProgress.MaxInstanceIdLength"/>). ⚠ Було 31
    /// до ролі (P3, ФВ-9.8): чотири символи віддано ролі й роздільнику. NetBIOS-ім'я
    /// Windows — до 15 символів, тож скорочення зачіпає хіба довгі DNS-імена Linux.
    /// </remarks>
    private const int MaxMachineNameLength = 27;

    /// <summary>Скільки перших символів довгого імені лишається перед «~» і хешем.</summary>
    /// <remarks>18 + «~» + 8 hex = 27 = <see cref="MaxMachineNameLength"/>.</remarks>
    private const int HashedNameHeadLength = 18;

    /// <summary>Скільки hex-символів хешу повного імені йде в скорочене ім'я.</summary>
    private const int HashedNameHashLength = 8;

    /// <summary>Межа імені машини в рядках СТАРОГО формату <c>{машина}/{GUID}</c> (до P3).</summary>
    private const int LegacyMaxMachineNameLength = 31;

    /// <summary>Довжина GUID у форматі «N».</summary>
    private const int GuidLength = 32;

    /// <summary>Повне ім'я цієї машини (як його повертає ОС) — для <see cref="FailPreviousInstanceAsync"/>.</summary>
    public static string CurrentHostName { get; } = Environment.MachineName;

    /// <summary>Ім'я цієї машини в тому вигляді, в якому воно стоїть в <see cref="JobProgress.InstanceId"/>.</summary>
    public static string CurrentMachineName { get; } = MachineNameOf(CurrentHostName);

    /// <summary>GUID цього процесу — генерується раз на старті.</summary>
    /// <remarks>
    /// ⚠ GUID, а не PID: Windows повторно видає PID, і новий процес із PID
    /// попереднього не відрізнив би його рядки від своїх.
    /// </remarks>
    private static readonly Guid ProcessGuid = Guid.NewGuid();

    private static readonly Lock RoleGate = new();
    private static string currentRole = RoleApi;
    private static string? currentInstanceId;

    /// <summary>Роль цього процесу; за замовчуванням <see cref="RoleApi"/>.</summary>
    public static string CurrentRole
    {
        get
        {
            lock (RoleGate)
            {
                return currentRole;
            }
        }
    }

    /// <summary>
    /// Ідентифікатор ЦЬОГО процесу: <c>{машина}/{роль}/{GUID}</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Роль — частина ідентифікатора (P3): Api й воркер на ОДНОМУ хості інакше
    /// мали б той самий префікс машини, і старт Api закривав би
    /// (<see cref="FailPreviousInstanceAsync"/>) живі задачі воркера.
    /// ⚠ Перше читання фіксує роль: рядки вже позначено нею, і зміна ролі після
    /// цього розщепила б процес на два «інстанси» (<see cref="UseRole"/> кидає).
    /// </remarks>
    public static string CurrentInstanceId
    {
        get
        {
            lock (RoleGate)
            {
                return currentInstanceId ??= InstanceIdOf(CurrentMachineName, currentRole, ProcessGuid);
            }
        }
    }

    /// <summary>
    /// Задає роль процесу. Викликати на старті хоста ДО першої задачі
    /// (воркер — <see cref="RoleWorker"/>; Api нічого не кличе — роль за замовчуванням).
    /// </summary>
    /// <param name="role">Роль із <see cref="Roles"/>.</param>
    /// <exception cref="ArgumentException">Роль не з переліку.</exception>
    /// <exception cref="InvalidOperationException">Ідентифікатор уже видано з іншою роллю.</exception>
    public static void UseRole(string role)
    {
        EnsureKnownRole(role);

        lock (RoleGate)
        {
            if (string.Equals(role, currentRole, StringComparison.Ordinal))
            {
                return;
            }

            if (currentInstanceId is not null)
            {
                throw new InvalidOperationException(
                    $"The process role is already fixed as '{currentRole}' (identifier {currentInstanceId} issued): '{role}' must be set before the first job.");
            }

            currentRole = role;
        }
    }

    /// <summary>
    /// Ім'я машини для <see cref="JobProgress.InstanceId"/>: до 27 символів — як є;
    /// довше — перші 18 символів, «~» і 8 hex SHA-256 ПОВНОГО імені (разом 27).
    /// </summary>
    /// <param name="machineName">Повне ім'я.</param>
    /// <remarks>
    /// ⛔ Не просте обрізання: хости ферми з довгими FQDN (<c>…-node-01</c>,
    /// <c>…-node-02</c>) мають спільні перші 27 символів, і обрізане ім'я
    /// збігалося б — старт одного закривав би задачі іншого як «попереднього
    /// процесу цієї машини». Хеш — SHA-256 (детермінований між процесами й
    /// перезапусками), а не <c>string.GetHashCode</c>, рандомізований на процес.
    /// Функція ідемпотентна: нормалізоване ім'я не довше 27 і повертається як є.
    /// </remarks>
    public static string MachineNameOf(string machineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);

        if (machineName.Length <= MaxMachineNameLength)
        {
            return machineName;
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(machineName));
        var hex = Convert.ToHexStringLower(hash)[..HashedNameHashLength];

        return $"{machineName[..HashedNameHeadLength]}~{hex}";
    }

    /// <summary>Ім'я машини в рядках старого формату (до P3): перші 31 символ повного імені.</summary>
    /// <param name="machineName">Повне ім'я.</param>
    public static string LegacyMachineNameOf(string machineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);
        return machineName.Length <= LegacyMaxMachineNameLength ? machineName : machineName[..LegacyMaxMachineNameLength];
    }

    /// <summary>Ідентифікатор процесу: <c>{машина}/{роль}/{GUID N}</c>.</summary>
    /// <param name="machineName">Ім'я машини (вже обрізане, <see cref="MachineNameOf"/>).</param>
    /// <param name="role">Роль із <see cref="Roles"/>.</param>
    /// <param name="process">GUID процесу.</param>
    public static string InstanceIdOf(string machineName, string role, Guid process)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(machineName.Length, MaxMachineNameLength, nameof(machineName));
        EnsureKnownRole(role);
        return $"{machineName}/{role}/{process:N}";
    }

    private static void EnsureKnownRole(string role)
    {
        if (role is null || role.Length != RoleLength || !Roles.Contains(role, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown process role '{role}': only {string.Join(", ", Roles)}.", nameof(role));
        }
    }

    /// <inheritdoc />
    public Task QueueAsync(
        string jobId, string jobCode, DateTime utcNow, CancellationToken ct, int? createdByUserId = null,
        string? correlationId = null, long? documentId = null, string? fanOutParentJobId = null)
        => UpsertAsync(
            jobId, jobCode, utcNow, entry =>
            {
                entry.Queue(utcNow, correlationId, documentId, CurrentInstanceId);

                // ✎ UAT recalc-progress: дзеркало Quartz дитини розкладу — позначка батька (`GetFanOutAsync`).
                if (fanOutParentJobId is { Length: > 0 } parent)
                {
                    entry.TagFanOutParent(parent);
                }
            },
            createdByUserId, ct);

    /// <inheritdoc />
    public Task StartAsync(
        string jobId, string jobCode, DateTime utcNow, CancellationToken ct, int attempt = 1,
        string? correlationId = null)
        => UpsertAsync(
            jobId, jobCode, utcNow, entry => entry.Begin(utcNow, attempt, correlationId, CurrentInstanceId),
            createdByUserId: null, ct);

    /// <summary>Створює або оновлює запис прогресу.</summary>
    /// <remarks>
    /// Повторний виклик із тим самим ідентифікатором — це перезапуск після
    /// збою, а не друга задача: запис оновлюється, а не дублюється.
    ///
    /// ⚠ <paramref name="createdByUserId"/> зберігається ЛИШЕ при створенні
    /// нового запису (Q-156). Перезапуск після збою (<c>StartAsync</c> на
    /// вже наявний запис) не передає автора — і не повинен: автор уже
    /// записаний першим <c>QueueAsync</c>, а другий виклик його б стер.
    /// </remarks>
    private async Task UpsertAsync(
        string jobId, string jobCode, DateTime utcNow, Action<JobProgress> apply, int? createdByUserId,
        CancellationToken ct)
    {
        var entry = await db.JobProgresses
            .FirstOrDefaultAsync(p => p.JobId == jobId, ct)
            .ConfigureAwait(false);

        if (entry is null)
        {
            entry = new JobProgress(jobId, jobCode, utcNow, createdByUserId);
            db.JobProgresses.Add(entry);
        }

        apply(entry);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReportAsync(
        string jobId, int percent, string? message, DateTime utcNow, CancellationToken ct)
    {
        var entry = await db.JobProgresses
            .FirstOrDefaultAsync(p => p.JobId == jobId, ct)
            .ConfigureAwait(false);

        // Прогрес задачі, якої немає в журналі, — не привід падати: сама
        // задача від цього не стає менш корисною.
        if (entry is null)
        {
            return;
        }

        entry.Report(percent, message, utcNow);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task FinishAsync(
        string jobId, string state, string? errorMessage, DateTime utcNow, CancellationToken ct,
        string? errorCode = null, string? errorDetails = null)
    {
        var entry = await db.JobProgresses
            .FirstOrDefaultAsync(p => p.JobId == jobId, ct)
            .ConfigureAwait(false);

        if (entry is null)
        {
            return;
        }

        // ✎ Статистика продуктивності: запуск, що ВИКОНУВАВСЯ, лишає рядок історії тим самим збереженням (один
        // легкий INSERT у тому ж пакеті). Стан читається ДО `Finish`: закриття задачі, яка лише чекала в черзі,
        // тривалості не має і в історію не йде.
        if (JobRunHistory.Records(entry.State, state))
        {
            db.JobRunHistory.Add(new JobRunHistory(
                entry.JobId, entry.JobCode, state, entry.StartedAt, utcNow, entry.CreatedAt, entry.Attempt,
                entry.CreatedByUserId, entry.DocumentId, entry.TargetKey));
        }

        entry.Finish(state, errorMessage, utcNow, errorCode, errorDetails);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> RestartAsync(string jobId, DateTime utcNow, CancellationToken ct)
    {
        var entry = await db.JobProgresses
            .FirstOrDefaultAsync(p => p.JobId == jobId, ct)
            .ConfigureAwait(false);

        if (entry is null)
        {
            return false;
        }

        // Ручний перезапуск ставить задачу в чергу ЦЬОГО процесу.
        entry.Queue(utcNow, instanceId: CurrentInstanceId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return true;
    }

    /// <summary>Рядок групування дочірніх задач за станом.</summary>
    private sealed class FanOutRow
    {
        public string State { get; set; } = string.Empty;

        public int Cnt { get; set; }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Схеми не змінено: дочірня задача несе <c>fanOutParentJobId</c> у Payload
    /// (<c>RecalculationRequest.FanOutParentJobId</c>; дзеркало Quartz — позначку
    /// <c>JobProgress.TagFanOutParent</c>) і звужується документними перерахунками. Читання — за
    /// опитуванням задачі або за кількома рядками переліку, не за всім журналом.
    /// <para>
    /// ⛔ UAT recalc-progress (08.11): тут стояло <c>Lane IS NOT NULL AND TargetKey LIKE …</c>, тобто лише рядки
    /// черги в базі. У типовому режимі Quartz дітей не знаходилось жодної, <c>FanOut</c> був <c>null</c>, і
    /// клієнт показував «перерахунок завершено» за секунду після розкладу 92 документів.
    /// </para>
    /// </remarks>
    public async Task<FanOutStatus?> GetFanOutAsync(string parentJobId, CancellationToken ct)
    {
        // ⚠ За стовпцем `FanOutParentJobId` (persisted, JSON_VALUE з Payload) і його індексом
        // `IX_JobProgress_FanOutParent`: раніше JSON_VALUE у предикаті скановував усю
        // історію (вимір 2026-10-01, 500 тис. рядків: 47 116 читань / 2,5 с → 4 читання / 14 мс).
        // Індекс навмисно НЕ фільтрований: параметризований запит фільтрований індекс не бачить.
        var rows = await db.Database
            .SqlQuery<FanOutRow>(
                $"""
                 SELECT State, COUNT(*) AS Cnt
                   FROM itg.JobProgress
                  WHERE FanOutParentJobId = {parentJobId}
                    AND (TargetKey LIKE N'IRecalculationJob~doc%'
                         OR (Lane IS NULL AND JobId LIKE N'IRecalculationJob~doc%'))
                  GROUP BY State
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var total = rows.Sum(r => r.Cnt);

        if (total == 0)
        {
            return null;
        }

        int Of(string state) => rows.Where(r => r.State == state).Sum(r => r.Cnt);

        var succeeded = Of("Succeeded");
        var skipped = succeeded == 0 ? 0 : await SkippedSheetsAsync(parentJobId, ct).ConfigureAwait(false);

        return new FanOutStatus(
            total, Of("Queued"), Of("Running"), succeeded, Of("Failed") + Of("Cancelled"), skipped);
    }

    /// <summary>Ключ підсумку журналу аркушів дочірньої задачі (<c>RecalculationJob</c>).</summary>
    private const string SheetLogKey = "jobs.recalcSheetLog";

    /// <summary>Ціль документної дитини: черга в базі — <c>TargetKey</c>, Quartz — початок <c>JobId</c>.</summary>
    private const string ChildPrefix = "IRecalculationJob~doc";

    /// <summary>
    /// Сума пропущених затверджених аркушів за підсумками <c>jobs.recalcSheetLog</c> виконаних дітей.
    /// </summary>
    /// <remarks>
    /// ⚠ Підсумок — ОСТАННЄ повідомлення дитини (<c>RecalculationJob</c>), а <c>Finish</c> повідомлення не
    /// чіпає, тож він лежить у рядку до прибирання. Дитина без пропусків підсумку не пише — вона дає 0.
    /// </remarks>
    private async Task<int> SkippedSheetsAsync(string parentJobId, CancellationToken ct)
    {
        var quoted = "\"" + SheetLogKey + "\"";

        var messages = await db.JobProgresses
            .AsNoTracking()
            .Where(p => p.FanOutParentJobId == parentJobId
                        && ((p.TargetKey != null && p.TargetKey.StartsWith(ChildPrefix))
                            || (p.Lane == null && p.JobId.StartsWith(ChildPrefix)))
                        && p.State == SucceededState
                        && p.Message != null
                        && p.Message.Contains(quoted))
            .Select(p => p.Message)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var skipped = 0;

        foreach (var message in messages)
        {
            if (JobProgressMessageCodec.TryDecode(message, out var envelope)
                && string.Equals(envelope.Key, SheetLogKey, StringComparison.Ordinal)
                && envelope.Params is { } parameters
                && parameters.TryGetValue("skipped", out var raw)
                && int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            {
                skipped += n;
            }
        }

        return skipped;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ AN-108 / P2-03: автор задачі проєктується тим самим читанням рядка — <c>GetJobStatusHandler</c> не
    /// ходить за ним удруге на кожне опитування стану.
    /// </remarks>
    public async Task<JobStatus?> FindAsync(string jobId, CancellationToken ct)
        => await db.JobProgresses
            .AsNoTracking()
            .Where(p => p.JobId == jobId)
            .Select(p => new JobStatus(
                p.JobId, p.State, p.Percent, p.Message, p.Error, p.Attempt, p.CorrelationId, MaxAttempts,
                p.CreatedAt, p.ErrorCode, p.DocumentId, null, p.CreatedByUserId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<(string? Details, string? TargetKey)?> GetErrorDetailsAsync(string jobId, CancellationToken ct)
        => await db.JobProgresses
                .AsNoTracking()
                .Where(p => p.JobId == jobId)
                .Select(p => new { p.ErrorDetails, p.TargetKey })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false) is { } row
            ? (row.ErrorDetails, row.TargetKey)
            : null;

    /// <inheritdoc />
    public async Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct)
        => await db.JobProgresses
            .AsNoTracking()
            .Where(p => p.JobId == jobId)
            .Select(p => (int?)p.CreatedByUserId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// One statement in the current transaction of the context. The range lock makes two presses at once wait for each other
    /// instead of failing on the key.
    /// Known gap: a press joins a waiting job outside a transaction, and before this statement a worker takes the job and another request
    /// supersedes it. The record stays with the old job, and the person sees it cancelled.
    /// </remarks>
    public Task MarkAskedAsync(string jobId, int userId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
            SELECT {userId}, p.JobId, SYSUTCDATETIME()
              FROM itg.JobProgress AS p
             WHERE p.JobId = {jobId}
               AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS r WITH (UPDLOCK, HOLDLOCK) WHERE r.UserId = {userId} AND r.JobId = {jobId});
            """,
            ct);

    /// <inheritdoc />
    /// <remarks>What has failed or succeeded has its own end to show; the rest is cancelled in favour of the new job, or runs and queues it.</remarks>
    public async Task PassRequestsOnAsync(IReadOnlyCollection<string> fromJobIds, string toJobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fromJobIds);

        foreach (var from in fromJobIds)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
                SELECT r.UserId, n.JobId, r.RequestedAt
                  FROM itg.JobRequest AS r
                  JOIN itg.JobProgress AS p ON p.JobId = r.JobId AND p.[State] IN (N'Queued', N'Running', N'Cancelled')
                  JOIN itg.JobProgress AS n ON n.JobId = {toJobId}
                 WHERE r.JobId = {from} AND r.JobId <> n.JobId
                   AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS b WITH (UPDLOCK, HOLDLOCK) WHERE b.UserId = r.UserId AND b.JobId = {toJobId});
                """,
                ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<bool> WasAskedByAsync(string jobId, int userId, CancellationToken ct)
        => db.JobRequests.AsNoTracking().AnyAsync(r => r.UserId == userId && r.JobId == jobId, ct);

    /// <summary>Код рутинної задачі, яку <see cref="JobListFilter.HideRoutine"/> відсікає (F4-01).</summary>
    private static readonly string FormulaRecalculationJobCode = typeof(IFormulaRecalculationJob).FullName!;

    /// <summary>Успішний кінцевий стан (<c>JobProgress.Finish</c>).</summary>
    private const string SucceededState = "Succeeded";

    /// <inheritdoc />
    public Task<int> CountAsync(JobListFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        return Matching(filter, latest: false).Aggregate((all, part) => all.Concat(part)).CountAsync(ct);
    }

    /// <summary>
    /// How many of the latest requests of a person the first page of their jobs looks at. What waits, runs or has failed in the name of the
    /// person is shown whatever its age. Without the limit a poll would read every job asked for in 30 days.
    /// </summary>
    internal const int LatestRequests = 100;

    /// <summary>
    /// The jobs that wait or run: those of the queue in the database, and those outside it. Each from an index that holds no other job.
    /// <see cref="Failed"/> are the ones that failed.
    /// </summary>
    /// <remarks>
    /// The index is named, because the server does not take it by itself: for the failed jobs it read the whole table on every poll, for the
    /// counters all jobs of the person (4 600 and 2 200 pages with 100 000 jobs).
    /// </remarks>
    private IReadOnlyList<IQueryable<JobProgress>> Active()
        =>
        [
            db.JobProgresses.FromSqlRaw(
                "SELECT x.* FROM itg.JobProgress AS x WITH (INDEX(IX_JobProgress_User_Active)) "
                + "WHERE x.Lane IS NOT NULL AND x.[State] IN ('Queued', 'Running')").AsNoTracking(),
            db.JobProgresses.FromSqlRaw(
                "SELECT x.* FROM itg.JobProgress AS x WITH (INDEX(IX_JobProgress_Own_Outside)) "
                + "WHERE x.Lane IS NULL AND x.[State] IN ('Queued', 'Running')").AsNoTracking(),
        ];

    /// <summary>The jobs that failed, from the index of the failed ones (see <see cref="Active"/>).</summary>
    private IQueryable<JobProgress> Failed()
        => db.JobProgresses.FromSqlRaw(
            "SELECT x.* FROM itg.JobProgress AS x WITH (INDEX(IX_JobProgress_Own_Failed)) WHERE x.[State] = N'Failed'").AsNoTracking();

    /// <summary>
    /// The jobs of a person: what they asked for and what was queued in their name (<see cref="JobRequest"/>).
    /// </summary>
    /// <remarks>
    /// Parts that have no job in common, each with an index of its own; a page takes its newest from each. One condition with an "or"
    /// between the two tables reads and sorts all jobs of the person on every poll.
    /// </remarks>
    private IReadOnlyList<IQueryable<JobProgress>> OwnOf(JobListFilter filter, int author, bool latest)
    {
        var jobs = Conditions(filter, db.JobProgresses.AsNoTracking());
        var requests = db.JobRequests.Where(r => r.UserId == author);
        var asked = latest
            ? requests.OrderByDescending(r => r.RequestedAt).ThenBy(r => r.JobId).Take(LatestRequests).Select(r => r.JobId)
            : requests.Select(r => r.JobId);
        if (!filter.HideRoutine)
        {
            return
            [
                jobs.Where(p => p.CreatedByUserId == author),
                jobs.Where(p => p.CreatedByUserId != author && asked.Contains(p.JobId)),
            ];
        }

        return
        [
            .. Active().Select(active => Conditions(filter, active).Where(p => p.CreatedByUserId == author)),
            Conditions(filter, Failed()).Where(p => p.CreatedByUserId == author),
            jobs.Where(p => asked.Contains(p.JobId)
                            && (p.CreatedByUserId != author || (p.State != "Queued" && p.State != "Running" && p.State != "Failed"))),
        ];
    }

    /// <summary>
    /// Jobs that match the filter, in parts without a job in common: one set of conditions for the list and for its total.
    /// </summary>
    /// <param name="filter">The filter.</param>
    /// <param name="latest">Only the first page is wanted (<see cref="LatestRequests"/>).</param>
    private IReadOnlyList<IQueryable<JobProgress>> Matching(JobListFilter filter, bool latest)
    {
        // ⚠ Автор — це `filter.CreatedByUserId`, який обробник бере з
        // `ICurrentUser`. Жодного шляху сюди з рядка запиту немає за
        // побудовою: тип не має іншого джерела.
        if (filter.CreatedByUserId is not { } author)
        {
            return [Conditions(filter, db.JobProgresses.AsNoTracking())];
        }

        // Who asked for the recalculation of a project may see which of its documents failed, whoever the first author of the schedule was.
        return filter.ParentJobId is { Length: > 0 } parent
            ? [Conditions(filter, db.JobProgresses.AsNoTracking())
                .Where(p => p.CreatedByUserId == author || db.JobRequests.Any(r => r.UserId == author && r.JobId == parent))]
            : OwnOf(filter, author, latest);
    }

    /// <summary>The conditions of the filter except whose the jobs are.</summary>
    private IQueryable<JobProgress> Conditions(JobListFilter filter, IQueryable<JobProgress> query)
    {
        // ⛔ Кожен предикат — КОН'ЮНКЦІЯ з рештою. «Мої провалені»
        // мусить означати саме це, а не «мої або провалені»: об'єднання
        // віддало б чужі задачі тому, хто права на них не має.
        if (filter.State is { Length: > 0 } state)
        {
            query = query.Where(p => p.State == state);
        }

        if (filter.JobCode is { Length: > 0 } code)
        {
            query = query.Where(p => p.JobCode == code);

            // The page of an archived project asks again and again: an identifier begins with the type of its job, so the few returns are found by the
            // key of the table and not by a scan of all jobs.
            if (string.Equals(code, typeof(IUnarchiveProjectJob).FullName, StringComparison.Ordinal))
            {
                query = query.Where(p => p.JobId.StartsWith(nameof(IUnarchiveProjectJob)));
            }
        }

        if (filter.JobCodeSuffix is { Length: > 0 } suffix)
        {
            query = query.Where(p => p.JobCode.EndsWith(suffix));
        }

        // ⛔ F4-01: рутина відсікається ДО `Take(limit)`. Фільтр після стелі (як клієнтський
        // `isShownInMyTasks`) не рятує: 50 свіжіших успішних перерахунків формул витісняли
        // готовий експорт із відповіді ще до того, як клієнт міг їх сховати. State/JobCode — у
        // INCLUDE `IX_JobProgress_CreatedBy_UpdatedAt`, тож предикат перевіряється в індексі.
        if (filter.HideRoutine && filter.CreatedByUserId is null)
        {
            query = query.Where(p => !(p.JobCode == FormulaRecalculationJobCode && p.State == SucceededState));
        }

        // ✎ UAT recalc-progress (08.11): проєкт, батько розкладу, вид — теж КОН'ЮНКЦІЇ і теж ДО `Take`.
        var recalcCode = JobListKinds.RecalculationJobCode;

        if (filter.ProjectId is { } projectId)
        {
            // Документні задачі — за проєктом документа; перерахунок проєкту — за префіксом цілі (черга в базі пише
            // її в `TargetKey`, Quartz — на початок `JobId`).
            var prefix = JobListKinds.ProjectTargetPrefix(projectId);
            var months = ProjectMonthsJobs.TargetPrefixOf(projectId);
            var returning = UnarchiveProjectTarget.KeyPrefixOf(projectId);

            query = query.Where(p =>
                (p.DocumentId != null && db.Documents.Any(d => d.Id == p.DocumentId && d.ProjectId == projectId))
                || (p.DocumentId == null
                    && (p.JobId.StartsWith(prefix) || p.JobId.StartsWith(returning)
                        || (p.TargetKey != null
                            && (p.TargetKey.StartsWith(prefix) || p.TargetKey.StartsWith(months) || p.TargetKey.StartsWith(returning))))));
        }

        if (filter.ParentJobId is { Length: > 0 } parent)
        {
            query = query.Where(p => p.FanOutParentJobId == parent);
        }

        if (filter.HideChildren)
        {
            query = query.Where(p => p.FanOutParentJobId == null);
        }

        if (string.Equals(filter.Kind, JobListKinds.ProjectRecalculation, StringComparison.Ordinal))
        {
            query = query.Where(p => p.JobCode == recalcCode && p.DocumentId == null);
        }
        else if (string.Equals(filter.Kind, JobListKinds.DocumentRecalculation, StringComparison.Ordinal))
        {
            query = query.Where(p => p.JobCode == recalcCode && p.DocumentId != null);
        }

        return query;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var recalcCode = JobListKinds.RecalculationJobCode;

        // Jobs of one moment need a fixed order, or a page could repeat one and miss another. The direction of JobId
        // follows the index that serves the filter (JobId is its last, hidden column), so the order costs no sort:
        // CreatedBy + UpdatedAt DESC is read forward, State + UpdatedAt is read backward.
        var own = filter.CreatedByUserId is not null;
        IQueryable<JobProgress> NewestOf(IQueryable<JobProgress> jobs)
        {
            var newest = jobs.OrderByDescending(p => p.UpdatedAt);
            return (own ? newest.ThenBy(p => p.JobId) : newest.ThenByDescending(p => p.JobId)).Take(limit);
        }

        IQueryable<JobProgress> After(IQueryable<JobProgress> jobs)
        {
            if (filter.Before is not { } last)
            {
                return jobs;
            }

            // "<=" first: the index is sought from the place, so a deep page reads as much as the newest one.
            var (at, id) = (last.UpdatedAt, last.JobId);
            jobs = jobs.Where(p => p.UpdatedAt <= at);
            return own
                ? jobs.Where(p => p.UpdatedAt < at || p.JobId.CompareTo(id) > 0)
                : jobs.Where(p => p.UpdatedAt < at || p.JobId.CompareTo(id) < 0);
        }

        // A narrower question may be about an old job, so it looks at all requests.
        var latest = filter with { CreatedByUserId = null, HideRoutine = false, HideChildren = false } == JobListFilter.None;
        var parts = Matching(filter, latest).Select(part => NewestOf(After(part))).ToList();
        var page = parts.Count == 1 ? parts[0] : NewestOf(parts.Aggregate((all, part) => all.Concat(part)));

        // ⚠ Лівий join: системна задача (автор null) чи видалений автор
        // лишаються в переліку з CreatedByDisplayName = null.
        var rows = await page
            .Select(p => new
            {
                Summary = new JobSummary(
                    p.JobId, p.JobCode, p.State, p.Percent, p.UpdatedAt, p.StartedAt, p.Attempt, p.CorrelationId,
                    db.Users.Where(u => u.Id == p.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                    p.Message, p.CreatedAt, p.ErrorCode, p.DocumentId, MaxAttempts, null, p.CreatedByUserId,
                    null,
                    db.Documents.Where(d => d.Id == p.DocumentId).Select(d => (int?)d.ProjectId).FirstOrDefault(),
                    null,
                    p.FanOutParentJobId,
                    null),
                p.TargetKey,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return await DecorateAsync(rows.Select(r => r.Summary.ProjectId is null
            ? r.Summary with
            {
                ProjectId = JobListKinds.ProjectIdOfTarget(r.TargetKey) ?? JobListKinds.ProjectIdOfTarget(r.Summary.JobId),
            }
            : r.Summary).ToList(), recalcCode, ct).ConfigureAwait(false);
    }

    /// <summary>Скільки батьків перерахунку проєкту в одному переліку отримують підсумок дітей.</summary>
    /// <remarks>⚠ Підсумок — окреме читання на батька; свіжі зверху, решта лишається без лічильників.</remarks>
    private const int MaxFanOutsPerList = 10;

    /// <summary>Код проєкту й підсумок дітей (перерахунок проєкту) для рядків переліку.</summary>
    private async Task<IReadOnlyList<JobSummary>> DecorateAsync(
        List<JobSummary> items, string recalcCode, CancellationToken ct)
    {
        var projectIds = items.Where(i => i.ProjectId is not null).Select(i => i.ProjectId!.Value).Distinct().ToList();

        var codes = projectIds.Count == 0
            ? new Dictionary<int, string>()
            : await db.Projects
                .AsNoTracking()
                .Where(p => projectIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Code })
                .ToDictionaryAsync(p => p.Id, p => p.Code, ct)
                .ConfigureAwait(false);

        // ✎ AC-7: «Мої задачі» називали документ числом («Document 96»). Ключ і назва — ОДНИМ читанням на перелік
        // (до `limit` рядків), не підзапитом на рядок.
        var documentIds = items.Where(i => i.DocumentId is not null).Select(i => i.DocumentId!.Value).Distinct().ToList();

        var documents = new Dictionary<long, (string Key, Ecr.Domain.ValueObjects.LocalizedText? Name)>();
        if (documentIds.Count > 0)
        {
            var found = await db.Documents
                .AsNoTracking()
                .Where(d => documentIds.Contains(d.Id))
                .Select(d => new { d.Id, d.BusinessKey, d.NameL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var d in found)
            {
                documents[d.Id] = (d.BusinessKey, d.NameL10n);
            }
        }

        var fanOuts = 0;

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];

            if (item.ProjectId is { } pid && codes.TryGetValue(pid, out var code))
            {
                item = item with { ProjectCode = code };
            }

            if (item.DocumentId is { } did && documents.TryGetValue(did, out var document))
            {
                item = item with { DocumentKey = document.Key, DocumentNameL10n = document.Name };
            }

            if (fanOuts < MaxFanOutsPerList
                && item.DocumentId is null
                && string.Equals(item.JobCode, recalcCode, StringComparison.Ordinal)
                && item.State is SucceededState or "Running")
            {
                fanOuts++;
                item = item with { FanOut = await GetFanOutAsync(item.JobId, ct).ConfigureAwait(false) };
            }

            items[i] = item;
        }

        return items;
    }

    /// <inheritdoc />
    public async Task<JobsSummary> SummarizeAsync(int? createdByUserId, DateTime utcNow, CancellationToken ct)
    {
        var since = utcNow.AddHours(-24);

        // ⛔ Автор — КОН'ЮНКЦІЯ з рештою, як у `ListRecentAsync`: «мої» не може
        // стати «мої або чужі». Значення приходить лише з `ICurrentUser`.
        var scope = db.JobProgresses.AsNoTracking();
        IQueryable<JobProgress> Counted(IQueryable<JobProgress> jobs) => jobs
            .Where(p => p.State == "Running" || p.State == "Queued"
                        || ((p.State == "Failed" || p.State == "Succeeded") && p.UpdatedAt >= since));
        var counted = Counted(scope);
        if (createdByUserId is { } author)
        {
            var week = since.AddDays(-6);

            // What is active and what has ended apart: together they read all jobs of the person, not those of the last day. Of the jobs of others
            // that the person asked for only those asked for in the last week are looked up: one that waits longer is in the list, not in the counters.
            var asked = db.JobRequests.Where(r => r.UserId == author && r.RequestedAt >= week).Select(r => r.JobId);
            var own = scope.Where(p => p.CreatedByUserId == author);
            var joined = scope.Where(p => p.CreatedByUserId != author && asked.Contains(p.JobId));
            counted = Active().Select(active => active.Where(p => p.CreatedByUserId == author)).Aggregate((all, part) => all.Concat(part))
                .Concat(own.Where(p => (p.State == "Failed" || p.State == "Succeeded") && p.UpdatedAt >= since))
                .Concat(Counted(joined));
            scope = own.Concat(joined);
        }

        // Активні рахуються без вікна (довга задача, що стартувала вчора, досі
        // «виконується»); завершені — за останню добу по `UpdatedAt` (момент
        // завершення: після `Finish` рядок більше не міняється). Іде по
        // `IX_JobProgress_State_UpdatedAt` / `IX_JobProgress_CreatedBy_UpdatedAt`.
        var counts = await counted
            .GroupBy(p => p.State)
            .Select(g => new { State = g.Key, Count = g.Count() })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        int Of(string state) => counts.Where(c => c.State == state).Select(c => c.Count).FirstOrDefault();

        // ⚠ Затримка старту — лише перша спроба (`Attempt` 1 або ще не
        // заповнений): у повторі `StartedAt` стоїть після паузи ретраю, а це не
        // очікування черги. Від'ємне (розсинхрон годинників процесів) → 0.
        // Of all jobs it is one number for everyone who may see them, so it is kept for a minute; of the own jobs it is read each time.
        Task<double?> DelayAsync(CancellationToken token) => scope
            .Where(p => p.UpdatedAt >= since
                        && p.CreatedAt != null
                        && (p.Attempt == null || p.Attempt == 1)
                        && (p.State == "Running" || p.State == "Succeeded" || p.State == "Failed"))
            .Select(p => (double?)EF.Functions.DateDiffMillisecond(p.CreatedAt!.Value, p.StartedAt))
            .AverageAsync(token);
        var latency = createdByUserId is null
            ? await _startDelay.GetAsync(utcNow, DelayAsync, ct).ConfigureAwait(false)
            : await DelayAsync(ct).ConfigureAwait(false);

        return new JobsSummary(
            Of("Running"), Of("Queued"), Of("Failed"), Of("Succeeded"),
            latency is { } ms ? (long)Math.Round(Math.Max(0, ms)) : null);
    }

    /// <inheritdoc />
    public async Task<bool> HeartbeatAsync(string jobId, DateTime utcNow, CancellationToken ct)
        // ⚠ Точковий UPDATE, а не завантаження сутності: биття трапляється
        // кожні 30 секунд на КОЖНУ активну задачу, і читати заради нього цілий
        // рядок означало б платити двома запитами за один запис одного поля.
        //
        // ⚠ Фільтр за станом обов'язковий: биття, яке спізнилося й прийшло
        // після `FinishAsync`, інакше воскресило б ознаку життя на вже
        // завершеній задачі.
        => await db.JobProgresses
            .Where(p => p.JobId == jobId && (p.State == "Running" || p.State == "Queued"))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.HeartbeatAt, utcNow), ct)
            .ConfigureAwait(false) > 0;

    /// <summary>Скільки ідентифікаторів в одному <c>IN (…)</c>.</summary>
    /// <remarks>
    /// ⚠ Порціями: черга інстанса зазвичай — одиниці задач, але <c>Contains</c>
    /// без межі на тисячі значень дає план, який SQL Server не кешує, і
    /// впирається в стелю параметрів (2100).
    /// </remarks>
    private const int KeepAliveChunk = 500;

    /// <inheritdoc />
    public async Task<int> KeepAliveAsync(
        IReadOnlyCollection<string> jobIds, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobIds);

        var touched = 0;

        foreach (var chunk in jobIds.Chunk(KeepAliveChunk))
        {
            // ⚠ Той самий фільтр стану, що в `HeartbeatAsync`: дурабельна
            // деталь провалу теж лежить у локальному планувальнику, і воскресити
            // їй биття означало б нічого — але шум у кожному прогоні.
            touched += await db.JobProgresses
                .Where(p => chunk.Contains(p.JobId) && (p.State == "Running" || p.State == "Queued"))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.HeartbeatAt, utcNow), ct)
                .ConfigureAwait(false);
        }

        return touched;
    }

    /// <inheritdoc />
    public async Task<bool> CancelActiveAsync(string jobId, DateTime utcNow, CancellationToken ct)
        // ⚠ Умовний UPDATE, а не завантаження й `Finish`: між читанням і записом
        // задача могла завершитися сама, і беззастережний запис переписав би
        // справжній результат на «скасовано». Поля — ті самі, що ставить
        // `JobProgress.Finish(state, error: null)`: без помилки, відсоток 100.
        => await db.JobProgresses
            .Where(p => p.JobId == jobId && (p.State == "Running" || p.State == "Queued"))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(p => p.State, "Cancelled")
                    .SetProperty(p => p.Error, (string?)null)
                    .SetProperty(p => p.ErrorCode, (string?)null)
                    .SetProperty(p => p.Percent, 100)
                    .SetProperty(p => p.UpdatedAt, utcNow),
                ct)
            .ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async Task<StaleJobsSummary> SummarizeStaleAsync(DateTime utcNow, CancellationToken ct)
    {
        var threshold = utcNow - IJobProgressStore.StaleAfter;

        // ⚠ Той самий предикат, що в `FailStaleAsync`, — інакше health показував
        // би одне, а прибирання робило б інше. Індекс `IX_JobProgress_Stale`
        // (State, HeartbeatAt) покриває його повністю.
        var stale = db.JobProgresses
            .AsNoTracking()
            .Where(p => (p.State == "Running" || p.State == "Queued")
                        && p.Lane == null
                        && (p.HeartbeatAt == null || p.HeartbeatAt < threshold));

        var count = await stale.CountAsync(ct).ConfigureAwait(false);
        if (count == 0)
        {
            return new StaleJobsSummary(0, null);
        }

        var oldest = await stale.MinAsync(p => p.HeartbeatAt, ct).ConfigureAwait(false);

        return new StaleJobsSummary(count, oldest);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Пошук ключа в лапках: конверт — компактний JSON (<c>JobProgressMessageCodec</c>),
    /// і ключ каталогу в ньому — рядкове значення. <c>Failed</c> за 30 діб зберігання —
    /// небагато рядків, шукаються за префіксом <c>IX_JobProgress_Stale</c> (State).
    /// </remarks>
    public Task<int> CountFailedWithMessageKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct)
        => CountWithMessageKeyAsync("Failed", messageKey, sinceUtc, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ `Message` успішної задачі переживає `Finish` (той пише лише `Error`), і `CompleteAsync`
    /// черги в базі теж його не чіпає — тому конверт, записаний задачею наприкінці, лишається
    /// в рядку до прибирання (30 діб).
    /// </remarks>
    public Task<int> CountSucceededWithMessageKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct)
        => CountWithMessageKeyAsync("Succeeded", messageKey, sinceUtc, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Останній за <c>UpdatedAt</c>, а не «чи був хоч один»: зведення йде щогодини, і
    /// налаштований транспорт має гасити жовтий наступним же прогоном, а не через добу.
    /// </remarks>
    public Task<string?> LatestSucceededMessageWithKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageKey);
        var quoted = "\"" + messageKey + "\"";

        return db.JobProgresses
            .AsNoTracking()
            .Where(p => p.State == "Succeeded" && p.UpdatedAt >= sinceUtc && p.Message != null && p.Message.Contains(quoted))
            .OrderByDescending(p => p.UpdatedAt)
            .Select(p => p.Message)
            .FirstOrDefaultAsync(ct);
    }

    private Task<int> CountWithMessageKeyAsync(string state, string messageKey, DateTime sinceUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageKey);
        var quoted = "\"" + messageKey + "\"";

        return db.JobProgresses
            .AsNoTracking()
            .CountAsync(
                p => p.State == state && p.UpdatedAt >= sinceUtc && p.Message != null && p.Message.Contains(quoted),
                ct);
    }

    /// <inheritdoc />
    public async Task<int> PurgeFinishedAsync(DateTime olderThan, int batch, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batch, 1);

        // ⚠ Предикат спирається на `IX_JobProgress_Stale` (State, HeartbeatAt):
        // биття завершеної задачі не пізніше за її завершення, тож
        // `HeartbeatAt < межа` — пошук за індексом, а не повний перегляд
        // таблиці, яка саме через відсутність прибирання й виросла.
        //
        // ⛔ `UpdatedAt < межа` — друга умова, не надмірність. Прибирання
        // покинутих закриває рядок із давнім биттям СЬОГОДНІ; без цієї умови
        // щойно закритий провал зникав би раніше, ніж його хтось побачив.
        //
        // ⚠ Порцією (`TOP`): видалення сотень тисяч рядків одним запитом
        // тримало б блокування на всій таблиці, яку в цю мить опитують екрани.
        //
        // F372: a job that is stored and waits for a person stays in the list, or nobody would know of it.
        var victims = db.JobProgresses
            .Where(p => (p.State == "Succeeded" || p.State == "Failed" || p.State == "Cancelled")
                        && !db.PendingDelayedJobs.Any(q => q.JobId == p.JobId)
                        && (p.HeartbeatAt == null || p.HeartbeatAt < olderThan)
                        && p.UpdatedAt < olderThan)
            .OrderBy(p => p.HeartbeatAt)
            .Take(batch)
            .Select(p => p.JobId);

        var purged = await db.JobProgresses
            .Where(p => victims.Contains(p.JobId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);

        // Who asked for them goes with them; what a clean-up that stopped here has left goes with the next one.
        await db.JobRequests
            .Where(r => r.RequestedAt < olderThan && !db.JobProgresses.Any(p => p.JobId == r.JobId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);

        return purged;
    }

    /// <inheritdoc />
    public async Task<int> PurgeRoutineSucceededAsync(DateTime olderThan, int batch, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batch, 1);

        // ⚠ Той самий предикат «рутини», що й `HideRoutine` у `ListRecentAsync` (код задачі формул + Succeeded), і
        // та сама порційність, що в `PurgeFinishedAsync`. `IX_JobProgress_Stale (State, HeartbeatAt)` дає пошук за
        // `State = Succeeded`; `UpdatedAt < межа` — щоб щойно закрита рутина не зникала раніше межі.
        var code = FormulaRecalculationJobCode;
        var victims = db.JobProgresses
            .Where(p => p.State == SucceededState && p.JobCode == code && p.UpdatedAt < olderThan
                        && !db.JobRequests.Any(r => r.JobId == p.JobId)) // what a person asked for is no routine
            .OrderBy(p => p.HeartbeatAt)
            .Take(batch)
            .Select(p => p.JobId);

        return await db.JobProgresses
            .Where(p => victims.Contains(p.JobId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> FailStaleAsync(string reason, DateTime utcNow, CancellationToken ct)
    {
        // ⛔ Поріг рахується ОДИН раз, до вибірки. Обчислення його всередині
        // циклу зробило б межу рухомою: задача, що почалася поки прибирання
        // йде, могла б потрапити під пізніший, зсунутий поріг.
        var threshold = utcNow - IJobProgressStore.StaleAfter;

        // ⛔ Раніше тут не було предиката взагалі — валився КОЖЕН рядок
        // `Running`/`Queued`. Інстанс не один, і перезапуск сусіда вбивав
        // чужу живу роботу. Покинута задача — це та, чиє биття застигло:
        // процес, який упав, не пише нічого.
        //
        // ⚠ `HeartbeatAt == null` — рядок старший за міграцію, що додала
        // колонку. Процес, який його створив, зупинявся заради розгортання
        // цієї ж міграції, тож він гарантовано мертвий.
        //
        // ⛔ `Lane == null` (P3, контракт черги §1): рядок черги в базі
        // (`Lane IS NOT NULL`) закриває ЛИШЕ прострочена оренда (`DbJobQueue`) —
        // його биття пише власник оренди, і «застигле» биття тут не означає
        // «покинута»: оренду ще можуть перехопити й довиконати.
        var candidates = await Stale(db, utcNow)
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var failed = 0;

        foreach (var entry in candidates)
        {
            // ⛔ `Finish` — доменний метод, і правила завершення (запис
            // `Error`, поведінка `Percent`) лишаються ЛИШЕ в ньому: тут він
            // викликається на відчепленій сутності саме щоб обчислити значення,
            // а не щоб продублювати логіку в SQL.
            entry.Finish("Failed", reason, utcNow);

            // ⛔ Умова застарілості ПОВТОРЮЄТЬСЯ в WHERE запису, і це не
            // надмірність. Між вибіркою вище й записом сюди задачу могли
            // перезапустити вручну (`RestartAsync`) або її власник міг
            // прокинутися й ударити — тоді рядок уже не застарілий, і
            // беззастережний UPDATE відтворив би той самий дефект у
            // мікроскопічному вікні. SQL Server перевіряє цю умову й пише
            // атомарно, тож вікна не лишається зовсім.
            var affected = await db.JobProgresses
                .Where(p => p.JobId == entry.JobId
                            && (p.State == "Running" || p.State == "Queued")
                            && p.Lane == null
                            && (p.HeartbeatAt == null || p.HeartbeatAt < threshold))
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(p => p.State, entry.State)
                        .SetProperty(p => p.Error, entry.Error)
                        .SetProperty(p => p.Percent, entry.Percent)
                        .SetProperty(p => p.UpdatedAt, entry.UpdatedAt),
                    ct)
                .ConfigureAwait(false);

            failed += affected;
        }

        // ⚠ Повертається кількість РЕАЛЬНО записаних рядків, а не розмір
        // вибірки: число йде в лог старту, і завищене означало б розслідування
        // задач, яких ніхто не валив.
        return failed;
    }

    /// <summary>What <see cref="FailStaleAsync"/> closes: live jobs of the queue in memory without a heartbeat.</summary>
    /// <param name="db">Context.</param>
    /// <param name="utcNow">Now, UTC.</param>
    internal static IQueryable<JobProgress> Stale(EcrDbContext db, DateTime utcNow)
    {
        var threshold = utcNow - IJobProgressStore.StaleAfter;
        return db.JobProgresses
            .Where(p => (p.State == "Running" || p.State == "Queued")
                        && p.Lane == null
                        && (p.HeartbeatAt == null || p.HeartbeatAt < threshold));
    }

    /// <inheritdoc />
    public async Task<int> FailPreviousInstanceAsync(
        string machineName, string role, string currentInstanceId, string reason, DateTime utcNow,
        CancellationToken ct)
        // ⚠ Поля — ті самі, що пише `JobProgress.Finish("Failed", reason)`
        // (Percent не чіпає), і умова «досі активний» — у самому UPDATE: задачу
        // могли перезапустити в цьому процесі між рядком і записом.
        => await OfPreviousProcesses(db, machineName, role, currentInstanceId)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(p => p.State, "Failed")
                    .SetProperty(p => p.Error, reason)
                    .SetProperty(p => p.ErrorCode, (string?)null)
                    .SetProperty(p => p.UpdatedAt, utcNow),
                ct)
            .ConfigureAwait(false);

    /// <summary>What <see cref="FailPreviousInstanceAsync"/> closes: live jobs of earlier processes of this machine and role.</summary>
    /// <param name="db">Context.</param>
    /// <param name="machineName">Full name of the host.</param>
    /// <param name="role">Role of the process.</param>
    /// <param name="currentInstanceId">The process that starts.</param>
    internal static IQueryable<JobProgress> OfPreviousProcesses(
        EcrDbContext db, string machineName, string role, string currentInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentInstanceId);
        EnsureKnownRole(role);

        // ⚠ `machineName` — ПОВНЕ ім'я хоста (`CurrentHostName`); нормалізація
        // (`MachineNameOf`) ідемпотентна, тож уже нормалізоване ім'я теж годиться —
        // тоді лише рядки старого формату довгого імені не впізнаються (їх
        // закриє `FailStaleAsync` за віком биття — безпечний бік).
        var normalized = MachineNameOf(machineName);

        // ⛔ Префікс — машина І роль (P3). Без ролі старт Api на хості воркера
        // закривав би живі задачі воркер-процесів (вони теж «цієї машини»).
        var prefix = $"{normalized}/{role}/";
        if (!currentInstanceId.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Identifier '{currentInstanceId}' does not belong to machine '{normalized}' and role '{role}'.",
                nameof(currentInstanceId));
        }

        // ⛔ Биття тут НЕ перевіряється, і саме в цьому сенс: попередній процес
        // цієї машини й ролі мертвий (його чергу в пам'яті Quartz втрачено),
        // навіть якщо встиг ударити секунду тому. Рядки інших машин і інших
        // ролей — не тут: їхню живість видно лише з биття (`FailStaleAsync`).
        //
        // ⛔ `Lane == null`: рядок черги в базі закриває лише прострочена оренда
        // (контракт черги §1) — перехоплена оренда довиконає його.
        var query = db.JobProgresses
            .Where(p => (p.State == "Running" || p.State == "Queued")
                        && p.Lane == null
                        && p.InstanceId != null
                        && p.InstanceId != currentInstanceId);

        if (string.Equals(role, RoleApi, StringComparison.Ordinal))
        {
            // ⚠ Зворотна сумісність: рядки СТАРОГО формату `{машина}/{GUID}` (до
            // P3) писав лише Api — воркера тоді не існувало. Старий формат —
            // рівно `{перші 31 символ повного імені}/{GUID N}`: точний префікс і
            // точна довжина, один «/» (`NOT LIKE '%/%/%'`).
            //
            // ⚠ Колізія старого формату ЛИШАЄТЬСЯ: два хости зі спільними першими
            // 31 символом мають однаковий старий префікс, і перший старт нової Api
            // на одному закриє рядки старого формату іншого. Вона одноразова —
            // рядки старого формату пишуть лише процеси ДО оновлення, після
            // першого перезапуску нових таких рядків не виникає.
            var legacyPrefix = LegacyMachineNameOf(machineName) + "/";
            var legacyLength = legacyPrefix.Length + GuidLength;

            query = query.Where(p => p.InstanceId!.StartsWith(prefix)
                                     || (p.InstanceId!.StartsWith(legacyPrefix)
                                         && !EF.Functions.Like(p.InstanceId!, "%/%/%")
                                         && p.InstanceId!.Length == legacyLength));
        }
        else
        {
            query = query.Where(p => p.InstanceId!.StartsWith(prefix));
        }

        return query;
    }
}
