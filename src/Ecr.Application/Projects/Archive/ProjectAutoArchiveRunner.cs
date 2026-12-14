using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Projects.Archive;

/// <summary>Проєкт прогону автоматичної позначки.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Blockers">Що заважає (для «не готовий»); порожньо — позначено.</param>
public sealed record ProjectAutoArchiveItem(int ProjectId, string Code, IReadOnlyList<ArchiveBlocker> Blockers);

/// <summary>Збій на проєкті.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Error">Виняток.</param>
public sealed record ProjectAutoArchiveError(int ProjectId, Exception Error);

/// <summary>Підсумок прогону.</summary>
/// <param name="Enabled">Перемикач увімкнено (інакше прогін нічого не робив).</param>
/// <param name="Archived">Позначені заархівованими.</param>
/// <param name="NotReady">Вікно закрите, рік не готовий.</param>
/// <param name="Errors">Збої.</param>
public sealed record ProjectAutoArchiveSummary(
    bool Enabled,
    IReadOnlyList<ProjectAutoArchiveItem> Archived,
    IReadOnlyList<ProjectAutoArchiveItem> NotReady,
    IReadOnlyList<ProjectAutoArchiveError> Errors);

/// <summary>
/// ✎ project-window (план 12.12, етап 7, §10.1): автоматична позначка «заархівовано» — проєкт, вікно якого закрите й рік
/// готовий (<see cref="ArchiveReadinessRule"/>), позначається від імені системи тим самим ядром, що й кнопка
/// (<see cref="ProjectArchiving"/>: та сама транзакція й блокування рядків періодів, запис у журнал).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ ТИПОВО ВИМКНЕНО: перемикач <see cref="EnabledKey"/> у <c>sys_ecr.SystemSetting</c>; рядка немає чи не «1» — прогін
/// нічого не робить. Увімкнення — рішення власника (примітки до випуску).
/// </para>
/// <para>
/// ⚠ Позначка не переносить даних: <c>arc.*</c> не читається й не пишеться (фізичне перенесення — окреме нічне завдання,
/// §10.3, не в цій порції).
/// </para>
/// <para>
/// Не готовий після закриття вікна — <see cref="IArchiveReadinessNotifier.NotReadyAsync"/> (точка розширення: листи й
/// «Мої завдання» додасть етап 6; доти реалізації немає). Виклик — на кожному прогоні; приборкання повторів — справа
/// реалізації сповіщень.
/// </para>
/// </remarks>
public sealed class ProjectAutoArchiveRunner(
    IPeriodStore periods,
    IArchiveReadinessStore readiness,
    IProjectWindowStore settings,
    IUnitOfWork uow,
    IClock clock,
    IDocumentPeriodReopenStore? documentReopens = null,
    IAuditWriter? audit = null,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    IArchiveReadinessNotifier? notifier = null)
{
    /// <summary>Ключ перемикача в <c>sys_ecr.SystemSetting</c>; типово — вимкнено.</summary>
    public const string EnabledKey = "Projects.Archive.AutoMark";

    /// <summary>Кореляція записів журналу завдання.</summary>
    public const string CorrelationId = "project-auto-archive";

    /// <summary>Умовний Id системи в журналі — та сама умовність, що в задачах (<c>PeriodStateJob.SystemUserId</c>).</summary>
    public const int SystemUserId = 0;

    /// <summary>Сире значення перемикача → чинне: лише <c>1</c>/<c>true</c> вмикає; рядка немає чи інше — вимкнено.</summary>
    /// <param name="raw">Значення; <c>null</c> — рядка немає.</param>
    public static bool ParseEnabled(string? raw) => raw?.Trim() is "1" or "true" or "True" or "TRUE";

    /// <summary>Прогін.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectAutoArchiveSummary> RunAsync(CancellationToken ct)
    {
        if (!ParseEnabled(await settings.ReadSettingAsync(EnabledKey, ct).ConfigureAwait(false)))
        {
            return new ProjectAutoArchiveSummary(false, [], [], []);
        }

        var archived = new List<ProjectAutoArchiveItem>();
        var notReady = new List<ProjectAutoArchiveItem>();
        var errors = new List<ProjectAutoArchiveError>();
        var now = clock.UtcNow;
        var ports = new ProjectArchivingPorts(periods, uow, documentReopens, readiness, audit, windowDefaults, windowResolver);

        // ⚠ Межа «рік закінчився» — з запасом на добу (пояс майданчика); точне «вікно закрите» — резолвер нижче.
        var candidates = await readiness
            .ListAutoArchiveCandidatesAsync(DateOnly.FromDateTime(now).AddDays(1), ct)
            .ConfigureAwait(false);
        foreach (var projectId in candidates)
        {
            try
            {
                var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false);
                if (project is null || project.Status != Domain.Enums.ProjectStatus.Active || project.IsArchiving)
                {
                    continue;
                }

                var window = await windowResolver
                    .ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct)
                    .ConfigureAwait(false);
                if (now < window.EndsAtUtc)
                {
                    continue;
                }

                var result = await ProjectArchiving
                    .ArchiveAsync(ports, project, ArchiveMode.Automatic, SystemUserId, CorrelationId, now, ct)
                    .ConfigureAwait(false);
                if (result.Archived)
                {
                    archived.Add(new ProjectAutoArchiveItem(project.Id, project.Code, []));
                    if (notifier is not null)
                    {
                        await notifier.ArchivedAsync(project.Id, project.Code, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    var blockers = result.Readiness?.Blockers(ArchiveMode.Automatic) ?? [ArchiveBlocker.OpenPeriods];
                    notReady.Add(new ProjectAutoArchiveItem(project.Id, project.Code, blockers));
                    if (notifier is not null && result.Readiness is not null)
                    {
                        await notifier.NotReadyAsync(project.Id, project.Code, result.Readiness, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add(new ProjectAutoArchiveError(projectId, ex));
            }
            finally
            {
                // Зсунуті в пам'яті стани періодів не готового проєкту не зберігаються (їх зафіксує задача станів).
                readiness.DiscardChanges();
            }
        }

        return new ProjectAutoArchiveSummary(true, archived, notReady, errors);
    }
}
