// src/Ecr.Application/Projects/Archive/ProjectArchiveSettingsHandlers.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Projects.Archive;

/// <summary>Системні налаштування архіву проєктів.</summary>
/// <param name="AutoMark">Автоматична позначка «заархівовано» після закриття вікна (<c>Projects.Archive.AutoMark</c>).</param>
/// <param name="TransferEnabled">Нічне перенесення повністю готового року в архів (<c>Projects.Archive.Transfer.Enabled</c>).</param>
public sealed record ProjectArchiveSettingsView(bool AutoMark, bool TransferEnabled);

/// <summary>Нові системні налаштування архіву; <c>null</c> — значення не змінювати.</summary>
/// <param name="AutoMark">Автоматична позначка.</param>
/// <param name="TransferEnabled">Нічне перенесення.</param>
public sealed record SaveProjectArchiveSettingsRequest(bool? AutoMark, bool? TransferEnabled);

/// <summary>
/// ✎ project-window (етап 7, порція 2, P1): ключі системних налаштувань архіву в <c>sys_ecr.SystemSetting</c> і їхні
/// типові значення, коли рядка немає.
/// </summary>
/// <remarks>
/// Обидва типово УВІМКНЕНІ — рядка немає або не «0»/«false» (рішення власника 15.12: «коли приходить час після зміщення,
/// механізм спрацьовує»; перемикачі лишаються, щоб вимкнути):
/// <list type="bullet">
/// <item><see cref="AutoMarkKey"/> — <see cref="ProjectAutoArchiveRunner.ParseEnabled"/> (у порції 1 типово було вимкнено);</item>
/// <item><see cref="TransferEnabledKey"/> — <see cref="ParseTransferEnabled"/> (П2).</item>
/// </list>
/// Диригент перенесення проєктів не позначає: позначку ставить автопозначка (чи кнопка), рік переноситься вночі після неї.
/// Цей клас лише зберігає й показує значення: перенесення (диригент) читає <see cref="TransferEnabledKey"/> сам (P7a).
/// </remarks>
public static class ProjectArchiveSettings
{
    /// <summary>Перемикач автопозначки — той самий ключ, що читає <see cref="ProjectAutoArchiveRunner"/>.</summary>
    public const string AutoMarkKey = ProjectAutoArchiveRunner.EnabledKey;

    /// <summary>Перемикач нічного перенесення; рядка немає — увімкнено.</summary>
    public const string TransferEnabledKey = "Projects.Archive.Transfer.Enabled";

    /// <summary>Сире значення перемикача перенесення → чинне: лише <c>0</c>/<c>false</c> вимикає; рядка немає чи інше — увімкнено.</summary>
    /// <param name="raw">Значення; <c>null</c> — рядка немає.</param>
    public static bool ParseTransferEnabled(string? raw) => ProjectWindowSettings.ParseFlag(raw);

    /// <summary>Читає чинні значення (без кешу: екран — рідко).</summary>
    /// <param name="store">Сховище системних налаштувань.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<ProjectArchiveSettingsView> ReadAsync(IProjectWindowStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new ProjectArchiveSettingsView(
            ProjectAutoArchiveRunner.ParseEnabled(await store.ReadSettingAsync(AutoMarkKey, ct).ConfigureAwait(false)),
            ParseTransferEnabled(await store.ReadSettingAsync(TransferEnabledKey, ct).ConfigureAwait(false)));
    }
}

/// <summary>
/// ✎ project-window (етап 7, порція 2, P1): системні налаштування архіву — перемикачі автопозначки й нічного перенесення.
/// Право — глобальне <c>Project.Manage</c>, як у системних налаштувань вікна й переходу року: значення діє на всі проєкти.
/// </summary>
/// <remarks>
/// ⛔ Дія лише пише рядки <c>sys_ecr.SystemSetting</c> і журнал безпеки: жодного завдання не ставить, <c>arc.*</c> і
/// <c>doc.*</c> не чіпає (доказ — відбиток архіву в <c>ProjectArchiveSettingsApiTests</c>). Пишеться лише ключ, значення
/// якого змінюється: рядок перенесення не з'являється, поки його не вимкнули (рядка немає = увімкнено).
/// </remarks>
public sealed class ProjectArchiveSettingsHandlers(
    IProjectWindowStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Подія журналу безпеки про зміну.</summary>
    public const string UpdatedEventType = "ProjectArchiveSettingsUpdated";

    /// <summary>Читає налаштування.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectArchiveSettingsView> GetAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return await ProjectArchiveSettings.ReadAsync(store, ct).ConfigureAwait(false);
    }

    /// <summary>Зберігає налаштування; незмінні й не передані значення не пишуться.</summary>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectArchiveSettingsView> SaveAsync(SaveProjectArchiveSettingsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        ProjectArchiveSettingsView? result = null;
        await uow.ExecuteInTransactionAsync(async token =>
        {
            var now = clock.UtcNow;
            var previous = await ProjectArchiveSettings.ReadAsync(store, token).ConfigureAwait(false);
            var next = new ProjectArchiveSettingsView(
                request.AutoMark ?? previous.AutoMark,
                request.TransferEnabled ?? previous.TransferEnabled);
            result = next;
            if (next == previous)
            {
                return;
            }

            if (next.AutoMark != previous.AutoMark)
            {
                await store.WriteSettingAsync(
                    ProjectArchiveSettings.AutoMarkKey, next.AutoMark ? "1" : "0",
                    "Mark projects archived automatically after the window closes (1/0)", profile.UserId, now, token)
                    .ConfigureAwait(false);
            }

            if (next.TransferEnabled != previous.TransferEnabled)
            {
                await store.WriteSettingAsync(
                    ProjectArchiveSettings.TransferEnabledKey, next.TransferEnabled ? "1" : "0",
                    "Move a fully archived year to the archive storage at night (1/0); no row = on", profile.UserId, now, token)
                    .ConfigureAwait(false);
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, UpdatedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        autoMark = next.AutoMark,
                        transferEnabled = next.TransferEnabled,
                        previousAutoMark = previous.AutoMark,
                        previousTransferEnabled = previous.TransferEnabled,
                    }),
                    profile.UserId, currentUser.CorrelationId),
                token).ConfigureAwait(false);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return result!;
    }
}
