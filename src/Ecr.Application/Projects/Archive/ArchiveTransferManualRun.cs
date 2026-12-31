using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Archive;

/// <summary>
/// ✎ integ-archive-test-trigger (рішення власника 16.12): ЛИШЕ ДЛЯ ТЕСТОВИХ СТЕНДІВ — ручний запуск нічного диригента
/// перенесення (<c>ArchiveTransferJob</c>) зі стиснутим розкладом, щоб перевірка L9 не чекала 03:45.
/// </summary>
/// <remarks>
/// ⛔ Типово ВИМКНЕНО. Вмикає лише явний ключ конфігурації <see cref="EnabledKey"/> = <c>true</c> в appsettings стенда (чи
/// змінна оточення) — ні UI, ні рядок бази. У <c>src/Ecr.Api/appsettings.json</c> ключа свідомо немає: на проді ручки не
/// існує навіть як «вимкненої». Вимкнено — ендпоінт відповідає 404, а поставлена в обхід задача (payload з
/// <see cref="ArchiveTransferRunRequest.Manual"/>) нічого не робить.
/// </remarks>
/// <param name="Enabled">Чи ручний запуск дозволено.</param>
/// <param name="AnnounceLead">Від оголошення до паузи (нічний — 15 хв).</param>
/// <param name="DrainTimeout">Скільки чекати запущених задач після паузи (нічний — 30 хв).</param>
/// <param name="PollInterval">Як часто перевіряти запущені задачі.</param>
public sealed record ArchiveTransferManualRunOptions(
    bool Enabled, TimeSpan AnnounceLead, TimeSpan DrainTimeout, TimeSpan PollInterval)
{
    /// <summary>Перемикач (bool); типово <c>false</c>.</summary>
    public const string EnabledKey = "Testing:ArchiveTransferManualRun";

    /// <summary>Від оголошення до паузи, секунди; типово <see cref="DefaultAnnounceSeconds"/>.</summary>
    public const string AnnounceSecondsKey = "Testing:ArchiveTransferManualRunAnnounceSeconds";

    /// <summary>Очікування запущених задач після паузи, секунди; типово <see cref="DefaultDrainSeconds"/>.</summary>
    public const string DrainSecondsKey = "Testing:ArchiveTransferManualRunDrainSeconds";

    /// <summary>Типове «оголошення → пауза» ручного запуску.</summary>
    public const int DefaultAnnounceSeconds = 30;

    /// <summary>Типове очікування запущених задач ручного запуску (2 хв).</summary>
    public const int DefaultDrainSeconds = 120;

    /// <summary>Опитування запущених задач ручного запуску.</summary>
    public static readonly TimeSpan ManualPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Вимкнено (немає конфігурації — так і є).</summary>
    public static ArchiveTransferManualRunOptions Disabled { get; } = new(
        false, TimeSpan.FromSeconds(DefaultAnnounceSeconds), TimeSpan.FromSeconds(DefaultDrainSeconds), ManualPollInterval);

    /// <summary>Читає ключі <c>Testing:*</c>; нечитабельне число — типове значення, від'ємне — нуль.</summary>
    /// <param name="read">Читач конфігурації (<c>key =&gt; configuration[key]</c>).</param>
    public static ArchiveTransferManualRunOptions Read(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        return new ArchiveTransferManualRunOptions(
            bool.TryParse(read(EnabledKey), out var enabled) && enabled,
            Seconds(read(AnnounceSecondsKey), DefaultAnnounceSeconds),
            Seconds(read(DrainSecondsKey), DefaultDrainSeconds),
            ManualPollInterval);
    }

    private static TimeSpan Seconds(string? value, int fallback)
        => TimeSpan.FromSeconds(Math.Max(
            0, int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? seconds : fallback));
}

/// <summary>
/// Payload диригента перенесення. Нічний розклад ставить задачу без payload (<c>null</c>); ручний запуск —
/// <c>{ manual: true, requestedBy }</c>.
/// </summary>
/// <param name="Manual">Ручний запуск зі стиснутим розкладом (<see cref="ArchiveTransferManualRunOptions"/>).</param>
/// <param name="RequestedBy">Хто запустив.</param>
public sealed record ArchiveTransferRunRequest(bool Manual, int? RequestedBy)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Нічний запуск за розкладом.</summary>
    public static ArchiveTransferRunRequest Nightly { get; } = new(false, null);

    /// <summary>Розбирає payload: типізований, JSON-рядок чи будь-що серіалізоване; <c>null</c> — нічний.</summary>
    /// <param name="payload">Payload задачі.</param>
    public static ArchiveTransferRunRequest Parse(object? payload)
    {
        switch (payload)
        {
            case null:
                return Nightly;
            case ArchiveTransferRunRequest typed:
                return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload, Options);
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return Nightly;
        }

        return JsonSerializer.Deserialize<ArchiveTransferRunRequest>(json, Options) ?? Nightly;
    }
}

/// <summary>
/// ✎ integ-archive-test-trigger: <c>POST /api/v1/maintenance/archive-transfer/run-now</c> — ставить диригент перенесення в
/// чергу з <c>manual: true</c>. ЛИШЕ ДЛЯ ТЕСТОВИХ СТЕНДІВ (<see cref="ArchiveTransferManualRunOptions"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Право — <c>System.RunJob</c>: небезпечне право системного адміністратора (у складені ролі не входить, сід видає його
/// лише <c>SystemAdministrator</c>), те саме, під яким стоїть ручний прогін перевірки узгодженості. Окремого права під
/// тестову ручку не заводиться: на проді ручки немає взагалі.
/// </para>
/// <para>
/// ⚠ 409, якщо диригент уже йде: є вікно обслуговування (оголошено чи пауза — і нічний, і ручний) або задача диригента в
/// черзі чи виконується. Дві паузи одночасно ділили б один рядок стану, і <c>finally</c> першої зняв би паузу другої.
/// </para>
/// </remarks>
public sealed class ArchiveTransferManualRunHandler(
    ArchiveTransferManualRunOptions options,
    IBackgroundJobScheduler jobs,
    IMaintenanceWindow window,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право (<c>02-contracts.md</c> §9).</summary>
    public const string Permission = "System.RunJob";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string EventType = "ArchiveTransferManualRunRequested";

    /// <summary>Код відмови «уже йде» — та сама природа, що в <c>RunConsistencyCheckHandler</c> (409).</summary>
    public const string AlreadyRunningErrorCode = ErrorCodes.JobStateConflict;

    /// <summary>
    /// Спільний суфікс кодів задачі в <c>itg.JobProgress</c>: нічний розклад ставить конкретний клас
    /// (<c>Ecr.Infrastructure.Jobs.ArchiveTransferJob</c>), ручний запуск — маркер (<see cref="IArchiveTransferJob"/>).
    /// </summary>
    private const string JobCodeSuffix = "ArchiveTransferJob";

    /// <summary>One target for every request: two people who ask at the same moment get the same job, not two of them.</summary>
    private const string Target = "archive-transfer:manual";

    private static readonly string[] InFlightStates = ["Queued", "Running"];

    /// <summary>Чи ручний запуск увімкнено конфігурацією; ні — контролер відповідає 404.</summary>
    public bool Enabled => options.Enabled;

    /// <summary>Чи <c>JobCode</c> належить диригенту перенесення (маркер чи конкретний клас).</summary>
    /// <param name="jobCode">Код задачі.</param>
    public static bool IsArchiveTransferCode(string? jobCode)
        => jobCode is not null && jobCode.EndsWith(JobCodeSuffix, StringComparison.Ordinal);

    /// <summary>Ставить ручний запуск диригента.</summary>
    /// <param name="ct">Скасування запиту.</param>
    /// <returns>Ідентифікатор задачі (<c>GET /api/v1/jobs/{jobId}</c>).</returns>
    /// <exception cref="InvalidOperationException">Вимкнено конфігурацією (контролер сюди не пускає).</exception>
    /// <exception cref="AccessDeniedException">Немає <c>System.RunJob</c>.</exception>
    /// <exception cref="BusinessRuleException">Диригент уже йде (409).</exception>
    public async Task<string> HandleAsync(CancellationToken ct)
    {
        if (!options.Enabled)
        {
            throw new InvalidOperationException($"Ручний запуск перенесення вимкнено ({ArchiveTransferManualRunOptions.EnabledKey}).");
        }

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var busy = await BusyAsync(ct).ConfigureAwait(false);
        if (busy is not null)
        {
            throw new BusinessRuleException(
                AlreadyRunningErrorCode,
                $"Перенесення в архів уже йде: {busy}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.archiveTransferRunning",
                    ["reason"] = busy,
                });
        }

        var jobId = await jobs
            .EnqueueCoalescedAsync<IArchiveTransferJob>(Target, new ArchiveTransferRunRequest(Manual: true, RequestedBy: userId), ct, userId)
            .AskedByAsync(jobs, userId, ct)
            .ConfigureAwait(false);

        // ⛔ Журнал — ПІСЛЯ постановки (аудит комітить власним підключенням): той самий вибір, що в RunConsistencyCheckHandler.
        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                EventType,
                TargetUserId: null,
                TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    jobId,
                    manual = true,
                    announceSeconds = (int)options.AnnounceLead.TotalSeconds,
                    drainSeconds = (int)options.DrainTimeout.TotalSeconds,
                }),
                userId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return jobId;
    }

    /// <summary>Чому зараз не можна: вікно обслуговування чи задача диригента в черзі; <c>null</c> — можна.</summary>
    private async Task<string?> BusyAsync(CancellationToken ct)
    {
        if (await window.ReadAsync(ct).ConfigureAwait(false) is { } status && !status.IsExpiredAt(clock.UtcNow))
        {
            return string.Create(CultureInfo.InvariantCulture, $"maintenance window {status.State} (year {status.Year})");
        }

        foreach (var state in InFlightStates)
        {
            var page = await jobs
                .ListRecentAsync(new JobListFilter(State: state, JobCodeSuffix: JobCodeSuffix), ListJobsHandler.MaxLimit, ct)
                .ConfigureAwait(false);
            if (page.FirstOrDefault(job => IsArchiveTransferCode(job.JobCode)) is { } found)
            {
                return $"job {found.JobId} ({found.State})";
            }
        }

        return null;
    }
}
