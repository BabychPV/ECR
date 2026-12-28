// src/Ecr.Application/Projects/Rollover/ProjectRolloverRecipientResolver.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Звідки взято отримувачів сповіщення переходу року.</summary>
public enum ProjectRolloverRecipientSource
{
    /// <summary>Власний перелік проєкту.</summary>
    Project = 1,

    /// <summary>Системні типові (у проєкту власного переліку немає).</summary>
    System = 2,

    /// <summary>Власник проєкту (переліку немає або він нікого не дав).</summary>
    Owner = 3,

    /// <summary>Носії ролей із керуванням проєктом (немає ні переліку, ні активного власника).</summary>
    ManageRole = 4,
}

/// <summary>Отримувач сповіщення: користувач і його канали.</summary>
/// <param name="UserId">Користувач.</param>
/// <param name="Email">Пошта.</param>
/// <param name="MyTasks">«Мої завдання».</param>
public sealed record ProjectRolloverRecipient(int UserId, bool Email, bool MyTasks);

/// <summary>Розв'язані отримувачі.</summary>
/// <param name="Source">Звідки взято.</param>
/// <param name="Users">Активні користувачі за Id, без повторів.</param>
public sealed record ProjectRolloverRecipients(ProjectRolloverRecipientSource Source, IReadOnlyList<ProjectRolloverRecipient> Users);

/// <summary>
/// ✎ project-window (етап 6, §9 п.2): хто отримує сповіщення переходу року проєкту.
/// </summary>
/// <remarks>
/// <para>
/// Порядок: власний перелік проєкту → (порожній) системні типові → користувачі переліку + власники його ролей (активні;
/// призначення ролі діє в цьому проєкті). Одна людина кількома рядками — один отримувач, канали об'єднуються («або»).
/// </para>
/// <para>
/// Переліку немає або він не дав жодного активного користувача → власник проєкту (<c>OwnerUserId</c>, обидва канали).
/// Власника немає чи він неактивний → носії ролей із правом <see cref="ManagePermission"/>, чиє призначення діє в проєкті
/// (рішення людини 7-B: «сповіщення — ролі з керуванням», щоб воно не пішло в нікуди).
/// </para>
/// <para>
/// ⚠ Ролі — лише ПРЯМІ призначення користувачу (як адресати-ролі каналу й листи аркуша): членство в групах AD поза
/// сесією людини системі невідоме.
/// </para>
/// <para>
/// ⛔ S-4 (аудит 17.12): кожен ланцюжок віддає лише тих, хто проєкт БАЧИТЬ (<see cref="ProjectVisibility.IsKnownByRole"/> за
/// профілем доступу адресата: грант чи роль режиму власника, без заборони) — лист несе код, посилання й лічильники проєкту.
/// Виняток — явно призначений власник проєкту (<c>OwnerUserId</c>): його призначає адміністратор саме як відповідального
/// (зокрема за активацію чернетки наступного року, «Мої завдання»), тож він адресат і без гранту на сам проєкт.
/// </para>
/// </remarks>
/// <param name="store">Сховище переліків і адресатів.</param>
/// <param name="access">Профілі доступу адресатів; <c>null</c> — лише в ручних конструкціях тестів (без фільтра).</param>
public sealed class ProjectRolloverRecipientResolver(IProjectRolloverRecipientStore store, IAccessDecisionService? access = null)
{
    private readonly Dictionary<int, AccessProfile> _profiles = [];

    /// <summary>Право ролей запасного отримувача.</summary>
    public const string ManagePermission = "Project.Manage";

    /// <summary>Хто отримує сповіщення переходу року проєкту.</summary>
    /// <param name="projectId">Проєкт (попередник).</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRecipients> ResolveAsync(int projectId, CancellationToken ct)
    {
        var entries = await store.ListAsync(projectId, ct).ConfigureAwait(false);
        var source = ProjectRolloverRecipientSource.Project;
        if (entries.Count == 0)
        {
            entries = await store.ListAsync(null, ct).ConfigureAwait(false);
            source = ProjectRolloverRecipientSource.System;
        }

        if (entries.Count > 0)
        {
            var listed = await VisibleAsync(await ExpandAsync(entries, projectId, ct).ConfigureAwait(false), projectId, ct)
                .ConfigureAwait(false);
            if (listed.Count > 0)
            {
                return new ProjectRolloverRecipients(source, listed);
            }
        }

        return await ResolveOwnerOrManagersAsync(projectId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Лише запасна частина ланцюжка: активний власник проєкту, а без нього — носії ролей із правом
    /// <see cref="ManagePermission"/> (прямі призначення, що діють у проєкті). Перелік отримувачів переходу року не
    /// читається — ✎ етап 7, порція 2: листи архіву (<see cref="Archive.ArchiveReadinessMailNotifier"/>).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRecipients> ResolveOwnerOrManagersAsync(int projectId, CancellationToken ct)
    {
        if (await store.OwnerAsync(projectId, ct).ConfigureAwait(false) is { } owner
            && (await store.UsersAsync([owner], ct).ConfigureAwait(false)).Any(u => u.Id == owner && u.IsActive))
        {
            return new ProjectRolloverRecipients(
                ProjectRolloverRecipientSource.Owner, [new ProjectRolloverRecipient(owner, Email: true, MyTasks: true)]);
        }

        var manageRoles = await store.RolesWithPermissionAsync(ManagePermission, ct).ConfigureAwait(false);
        var holders = manageRoles.Count == 0
            ? []
            : await store.RoleHoldersAsync(manageRoles, projectId, ct).ConfigureAwait(false);
        return new ProjectRolloverRecipients(
            ProjectRolloverRecipientSource.ManageRole,
            await VisibleAsync(
                [.. holders.Distinct().Order().Select(id => new ProjectRolloverRecipient(id, Email: true, MyTasks: true))],
                projectId, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ⛔ S-4: чи бачить користувач проєкт (<see cref="ProjectVisibility.IsKnownByRole"/>). Без служби доступу (ручні
    /// конструкції тестів) — так.
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<bool> SeesProjectAsync(int userId, int projectId, CancellationToken ct)
    {
        if (access is null)
        {
            return true;
        }

        // Явно призначений власник (`OwnerUserId`) — адресат свого проєкту і без гранту (див. опис класу).
        if (await store.OwnerAsync(projectId, ct).ConfigureAwait(false) == userId)
        {
            return true;
        }

        return ProjectVisibility.IsKnownByRole(await ProfileAsync(access, userId, ct).ConfigureAwait(false), projectId);
    }

    /// <summary>
    /// The sheets of a list that the person sees, in the same order: the document, and in it the sheet in that period, as on the page and in the
    /// mails about a sheet. Without the access service (hand-made constructions of tests) - all.
    /// </summary>
    /// <param name="userId">Person the list is sent to.</param>
    /// <param name="sheets">Sheets.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<SheetPeriodStatus>> SheetsSeenAsync(
        int userId, IReadOnlyList<SheetPeriodStatus> sheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        if (access is null || sheets.Count == 0)
        {
            return sheets;
        }

        var profile = await ProfileAsync(access, userId, ct).ConfigureAwait(false);
        var documents = sheets.Select(s => s.DocumentId).Distinct().ToList();
        var decisions = await access.CanReadDocumentsAsync(profile, documents, ct).ConfigureAwait(false);
        var seen = documents.Where(d => decisions.TryGetValue(d, out var decision) && decision.IsAllowed).ToList();
        if (seen.Count == 0)
        {
            return [];
        }

        var scopes = await access.ReadScopesAsync(profile, seen, ct).ConfigureAwait(false);
        return [.. sheets.Where(s => scopes.TryGetValue(s.DocumentId, out var scope)
                                     && scope.InPeriod(new PeriodKey(s.PeriodKey)).CanReadSheetCode(s.SheetCode))];
    }

    private async Task<AccessProfile> ProfileAsync(IAccessDecisionService service, int userId, CancellationToken ct)
    {
        if (!_profiles.TryGetValue(userId, out var profile))
        {
            profile = await service.BuildProfileAsync(userId, ct).ConfigureAwait(false);
            _profiles[userId] = profile;
        }

        return profile;
    }

    private async Task<IReadOnlyList<ProjectRolloverRecipient>> VisibleAsync(
        IReadOnlyList<ProjectRolloverRecipient> users, int projectId, CancellationToken ct)
    {
        if (access is null)
        {
            return users;
        }

        var visible = new List<ProjectRolloverRecipient>(users.Count);
        foreach (var user in users)
        {
            if (await SeesProjectAsync(user.UserId, projectId, ct).ConfigureAwait(false))
            {
                visible.Add(user);
            }
        }

        return visible;
    }

    /// <summary>Рядки переліку → активні користувачі з об'єднаними каналами.</summary>
    private async Task<IReadOnlyList<ProjectRolloverRecipient>> ExpandAsync(
        IReadOnlyList<ProjectRolloverRecipientEntry> entries, int projectId, CancellationToken ct)
    {
        var channels = new Dictionary<int, (bool Email, bool MyTasks)>();

        void Add(int userId, ProjectRolloverRecipientEntry entry)
        {
            var current = channels.GetValueOrDefault(userId);
            channels[userId] = (current.Email || entry.Email, current.MyTasks || entry.MyTasks);
        }

        var userIds = entries.Where(e => e.UserId is not null).Select(e => e.UserId!.Value).Distinct().ToList();
        if (userIds.Count > 0)
        {
            var active = (await store.UsersAsync(userIds, ct).ConfigureAwait(false))
                .Where(u => u.IsActive).Select(u => u.Id).ToHashSet();
            foreach (var entry in entries.Where(e => e.UserId is { } id && active.Contains(id)))
            {
                Add(entry.UserId!.Value, entry);
            }
        }

        // ⚠ Кожна роль окремо: канали рядка ролі належать саме її носіям.
        foreach (var entry in entries.Where(e => e.RoleId is not null))
        {
            foreach (var holder in await store.RoleHoldersAsync([entry.RoleId!.Value], projectId, ct).ConfigureAwait(false))
            {
                Add(holder, entry);
            }
        }

        return [.. channels
            .Where(c => c.Value.Email || c.Value.MyTasks)
            .OrderBy(c => c.Key)
            .Select(c => new ProjectRolloverRecipient(c.Key, c.Value.Email, c.Value.MyTasks))];
    }
}
