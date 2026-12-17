// src/Ecr.Application/Health/JobWindows/JobWindowHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Health.JobWindows;

/// <summary>Останній прогін задачі.</summary>
/// <param name="StartedAt">Початок (UTC).</param>
/// <param name="FinishedAt">Кінець (UTC); <c>null</c> — ще йде.</param>
/// <param name="Status">Стан (<c>Succeeded</c>, <c>Degraded</c>, <c>Failed</c>, <c>Running</c>).</param>
/// <param name="DurationSeconds">Тривалість, с; <c>null</c> — ще йде.</param>
public sealed record JobWindowRunView(DateTime StartedAt, DateTime? FinishedAt, string Status, int? DurationSeconds);

/// <summary>Задача на екрані «Фонові задачі».</summary>
/// <param name="Code">Код задачі.</param>
/// <param name="LabelKey">Ключ назви в каталозі рядків.</param>
/// <param name="Kind"><c>Window</c> (<c>HH:mm-HH:mm</c>) або <c>DailyAt</c> (<c>HH:mm</c>).</param>
/// <param name="Value">Чинне значення.</param>
/// <param name="Source"><c>System</c> (екран), <c>Configuration</c> (початкове з конфігурації) або <c>Default</c>.</param>
/// <param name="ConfigKey">Ключ конфігурації початкового значення.</param>
/// <param name="ConfiguredValue">Значення ключа конфігурації Api; <c>null</c> — ключа немає.</param>
/// <param name="DefaultValue">Вбудоване значення.</param>
/// <param name="NextRunUtc">Найближчий запуск (UTC).</param>
/// <param name="LastRun">Останній прогін; <c>null</c> — ще не було.</param>
/// <param name="ModifiedAt">Коли змінено на екрані (UTC); <c>null</c> — не змінювалось.</param>
/// <param name="ModifiedBy">Хто змінив.</param>
/// <param name="DeploymentOverlaps">Вікна викладки, які перетинає чинне значення.</param>
public sealed record JobWindowView(
    string Code,
    string LabelKey,
    string Kind,
    string Value,
    string Source,
    string ConfigKey,
    string? ConfiguredValue,
    string DefaultValue,
    DateTime NextRunUtc,
    JobWindowRunView? LastRun,
    DateTime? ModifiedAt,
    string? ModifiedBy,
    IReadOnlyList<string> DeploymentOverlaps);

/// <summary>Екран «Фонові задачі».</summary>
/// <param name="ServerTimeZone">Пояс сервера (час задач — місцевий час сервера).</param>
/// <param name="DeploymentWindows">Вікна викладки.</param>
/// <param name="Items">Задачі — перелік віддає сервер (<see cref="JobWindowCatalog"/>).</param>
public sealed record JobWindowsView(string ServerTimeZone, IReadOnlyList<string> DeploymentWindows, IReadOnlyList<JobWindowView> Items);

/// <summary>Попередній перегляд нового значення.</summary>
/// <param name="Value">Нове значення.</param>
public sealed record JobWindowPreviewRequest(string Value);

/// <summary>Запит збереження.</summary>
/// <param name="Value">Нове значення.</param>
/// <param name="Reason">Причина; обов'язкова.</param>
public sealed record SaveJobWindowRequest(string Value, string Reason);

/// <summary>Наслідки нового значення.</summary>
/// <param name="Code">Задача.</param>
/// <param name="Valid">Чи значення розібрано.</param>
/// <param name="Value">Нормалізоване значення; <c>null</c> — недійсне.</param>
/// <param name="CurrentValue">Чинне значення.</param>
/// <param name="CurrentNextRunUtc">Найближчий запуск за чинним значенням.</param>
/// <param name="NextRunUtc">Найближчий запуск за новим; <c>null</c> — недійсне.</param>
/// <param name="LengthMinutes">Тривалість вікна, хв (щоденний запуск — 0).</param>
/// <param name="DeploymentOverlaps">Вікна викладки, які перетинає нове значення (попередження, не відмова).</param>
public sealed record JobWindowPreview(
    string Code,
    bool Valid,
    string? Value,
    string CurrentValue,
    DateTime CurrentNextRunUtc,
    DateTime? NextRunUtc,
    int LengthMinutes,
    IReadOnlyList<string> DeploymentOverlaps);

/// <summary>
/// ✎ integ-job-windows-screen (рішення людини 17.12): час фонових задач — на екрані адміністратора, з причиною і журналом,
/// діє без перезапуску служб; конфігурація — лише початкове значення. Читання — <c>System.ViewHealth</c>, зміна —
/// <c>System.RunJob</c> (небезпечне право керування задачами).
/// </summary>
public sealed class JobWindowHandlers(
    IJobWindowStore store,
    IJobWindowSettings settings,
    IJobWindowRescheduler rescheduler,
    IBackgroundJobScheduler scheduler,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право читання.</summary>
    public const string ViewPermission = "System.ViewHealth";

    /// <summary>Право зміни.</summary>
    public const string ManagePermission = "System.RunJob";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string UpdatedEventType = "JobWindowUpdated";

    /// <summary>Найбільша довжина причини.</summary>
    public const int MaxReasonLength = 300;

    /// <summary>Пояс розкладів — пояс сервера (тригери Quartz без поясу).</summary>
    public static TimeZoneInfo ServerZone => TimeZoneInfo.Local;

    /// <summary>Перелік задач із чинним часом, наступним запуском і останнім прогоном.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<JobWindowsView> ListAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);

        var saved = (await store.ListSettingsAsync(ct).ConfigureAwait(false))
            .ToDictionary(r => r.Code, StringComparer.Ordinal);
        var runs = (await store.LastRunsAsync(JobWindowCatalog.All.Select(d => d.Code).ToList(), ct).ConfigureAwait(false))
            .ToDictionary(r => r.Code, StringComparer.Ordinal);
        var now = clock.UtcNow;

        var items = JobWindowCatalog.All.Select(definition =>
        {
            saved.TryGetValue(definition.Code, out var row);
            var effective = JobWindowCatalog.Resolve(definition, row?.Value, settings.ConfiguredValue(definition));
            runs.TryGetValue(definition.Code, out var run);
            return new JobWindowView(
                definition.Code,
                definition.LabelKey,
                definition.Kind.ToString(),
                effective.Window.ToString(),
                effective.Source.ToString(),
                definition.ConfigKey,
                effective.ConfiguredValue,
                definition.DefaultValue,
                effective.Window.NextRunUtc(now, ServerZone),
                run is null
                    ? null
                    : new JobWindowRunView(
                        run.StartedAt, run.FinishedAt, run.Status,
                        run.FinishedAt is { } end ? (int)Math.Max(0, (end - run.StartedAt).TotalSeconds) : null),
                row is { Value: not null } ? row.ModifiedAt : null,
                row?.ModifiedBy,
                Overlaps(effective.Window));
        }).ToList();

        return new JobWindowsView(
            ServerZone.Id,
            JobWindowCatalog.DeploymentWindows.Select(w => w.ToString()).ToList(),
            items);
    }

    /// <summary>Наслідки нового значення: наступний запуск, тривалість, перетин із вікнами викладки.</summary>
    /// <param name="code">Задача.</param>
    /// <param name="request">Нове значення.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<JobWindowPreview> PreviewAsync(string code, JobWindowPreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);
        var definition = Definition(code);

        var current = await CurrentAsync(definition, ct).ConfigureAwait(false);
        return Preview(definition, current, JobWindow.Parse(definition.Kind, request.Value?.Trim()));
    }

    /// <summary>
    /// Зберігає з причиною й записом у журнал безпеки; після коміту скидає кеш і переставляє розклад на цьому вузлі (інші
    /// вузли й <c>EcrWorker</c> — за строком кешу, без перезапуску).
    /// </summary>
    /// <param name="code">Задача.</param>
    /// <param name="request">Нове значення й причина.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<JobWindowPreview> SaveAsync(string code, SaveJobWindowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ManagePermission, ct).ConfigureAwait(false);
        var definition = Definition(code);

        if (JobWindow.Parse(definition.Kind, request.Value?.Trim()) is not { } window)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                definition.Kind == JobWindowKind.Window
                    ? "Вікно задачі — у формі HH:mm-HH:mm (початок і кінець різні)."
                    : "Час запуску задачі — у формі HH:mm.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = definition.Kind == JobWindowKind.Window
                        ? "err.ECR-REQ-0422.jobWindowInvalid"
                        : "err.ECR-REQ-0422.jobStartInvalid",
                    ["value"] = request.Value,
                });
        }

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > MaxReasonLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина зміни вікна обов'язкова, до {MaxReasonLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.windowReasonRequired",
                    ["max"] = MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        var current = await CurrentAsync(definition, ct).ConfigureAwait(false);
        await uow.ExecuteInTransactionAsync(async token =>
        {
            var now = clock.UtcNow;
            await store.WriteSettingAsync(definition, window.ToString(), profile.UserId, now, token).ConfigureAwait(false);
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, UpdatedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        job = definition.Code,
                        value = window.ToString(),
                        previousValue = current.Window.ToString(),
                        previousSource = current.Source.ToString(),
                        deploymentOverlaps = Overlaps(window),
                        reason,
                    }),
                    profile.UserId, currentUser.CorrelationId),
                token).ConfigureAwait(false);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⚠ Після коміту: кеш цього вузла — одразу, розклад цього вузла — одразу; інші вузли — за строком кешу.
        settings.Invalidate();
        await rescheduler.ApplyAsync(scheduler, force: false, ct).ConfigureAwait(false);

        var saved = JobWindowCatalog.Resolve(definition, window.ToString(), current.ConfiguredValue);
        return Preview(definition, saved, window);
    }

    private async Task<EffectiveJobWindow> CurrentAsync(JobWindowDefinition definition, CancellationToken ct)
    {
        // ⚠ Свіже читання, не кеш: екран показує те, що збережено щойно (і на іншому вузлі).
        var row = (await store.ListSettingsAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(r => string.Equals(r.Code, definition.Code, StringComparison.Ordinal));
        return JobWindowCatalog.Resolve(definition, row?.Value, settings.ConfiguredValue(definition));
    }

    private JobWindowPreview Preview(JobWindowDefinition definition, EffectiveJobWindow current, JobWindow? next)
    {
        var now = clock.UtcNow;
        return new JobWindowPreview(
            definition.Code,
            next is not null,
            next?.ToString(),
            current.Window.ToString(),
            current.Window.NextRunUtc(now, ServerZone),
            next?.NextRunUtc(now, ServerZone),
            next is { } value ? (int)value.Length.TotalMinutes : 0,
            next is { } overlapped ? Overlaps(overlapped) : []);
    }

    private static List<string> Overlaps(JobWindow window)
        => JobWindowCatalog.DeploymentOverlaps(window).Select(w => w.ToString()).ToList();

    private static JobWindowDefinition Definition(string code)
        => JobWindowCatalog.Find(code)
           ?? throw new NotFoundException(
               ErrorCodes.JobNotFound,
               $"Фонової задачі «{code}» з налаштовуваним часом немає.",
               new Dictionary<string, object?> { ["messageKey"] = "err.ECR-JOB-0404.jobWindowUnknown", ["code"] = code });
}
