using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;

namespace Ecr.TestKit;

/// <summary>Призначення ролі на SID AD-групи — з межами дії або без них.</summary>
/// <param name="Sid">SID групи.</param>
/// <param name="RoleCode">Код ролі.</param>
/// <param name="ValidFrom">Початок дії; <c>null</c> — від завжди.</param>
/// <param name="ValidTo">Кінець дії; <c>null</c> — безстроково.</param>
/// <param name="Id">Ідентифікатор; нуль — засіяне тестом без нього.</param>
public sealed record GroupRoleAssignment(
    string Sid, string RoleCode, DateOnly? ValidFrom = null, DateOnly? ValidTo = null, int Id = 0);

/// <summary>Резолвер імен груп зі словника — без справжнього домену.</summary>
public sealed class FakePrincipalNameResolver : IPrincipalNameResolver
{
    /// <summary>Ім'я → SID; зворотний переклад іде цим самим словником.</summary>
    public Dictionary<string, string> Known { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public string? ResolveSid(string accountName) => Known.GetValueOrDefault(accountName);

    /// <inheritdoc />
    public string? ResolveName(string sid)
        => Known.FirstOrDefault(p => string.Equals(p.Value, sid, StringComparison.OrdinalIgnoreCase)).Key;
}

/// <summary>Сховище облікових записів у пам'яті.</summary>
public sealed class FakeUserStore : IUserStore
{
    private readonly List<User> _users = [];
    private int _nextId = 1;

    /// <summary>Ролі, призначені через <see cref="GrantRoleAsync"/>.</summary>
    public List<(string UserName, string RoleCode)> Grants { get; } = [];

    /// <summary>
    /// Особисті призначення з межами чинності, виставлені через
    /// <see cref="ReplaceRolesAsync"/> (`#48`, ФВ-6.16 — підміна на час
    /// відпустки).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремо від <see cref="Grants"/>, бо система теж тримає їх окремо:
    /// <see cref="Grants"/> — безстроковий набір, яким керує «заміна
    /// набором», а тут — строкові підміни, які та сама заміна не чіпає, поки
    /// виклик явно не задав меж саме для цієї ролі.
    /// </remarks>
    public List<(string UserName, string RoleCode, DateOnly? ValidFrom, DateOnly? ValidTo)> DatedGrants { get; } = [];

    /// <summary>
    /// Безстрокові призначення З ОБЛАСТЮ дії (проєкти 1): носій права адміністратора не є,
    /// бо `Security.*` — глобальне (як `sec.RoleAssignment.ScopeJson IS NOT NULL` у справжньому сховищі).
    /// </summary>
    public List<(string UserName, string RoleCode)> ScopedGrants { get; } = [];

    /// <summary>
    /// Ролі, призначені НА ГРУПУ — основний спосіб для доменних користувачів
    /// (<c>ФВ-6.15</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Фікстура тримає їх окремим переліком саме тому, що система тримає їх
    /// окремим адресатом: <c>CK_RoleAssign_Principal</c> вимагає РІВНО ОДНОГО
    /// — або особи, або групи. Звести їх тут в один список означало б, що
    /// тести не бачать різниці, заради якої існує весь `H-21`.
    /// </remarks>
    public List<GroupRoleAssignment> GroupAssignments { get; } = [];

    /// <summary>Ролі сховища.</summary>
    public List<RoleView> Roles { get; } = [];

    /// <summary>Коди прав, які вважаються небезпечними.</summary>
    public HashSet<string> Dangerous { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Каталог відомих прав.
    /// </summary>
    /// <remarks>
    /// ⚠ Порожній набір означає «тест не моделює каталог», і тоді невідомих
    /// прав немає за визначенням. Це свідома поблажливість: більшість тестів
    /// перевіряє не існування коду, а поведінку навколо нього.
    ///
    /// ⛔ Але саме такі поблажливості й приховали `A7-13`: фікстура вміла
    /// більше за справжню систему, тести були зелені, а розгортання падало.
    /// Тому тест, який перевіряє реакцію на невідоме право, зобов'язаний
    /// наповнити цей набір — інакше він нічого не перевіряє.
    /// </remarks>
    public HashSet<string> Permissions { get; } = new(StringComparer.Ordinal);

    /// <summary>Зафіксовані спроби входу.</summary>
    public List<LoginAttempt> Attempts { get; } = [];

    /// <summary>Чи є в системі активний доменний адміністратор.</summary>
    public bool HasDomainAdmin { get; set; }

    /// <summary>Політика паролів, яку віддає сховище.</summary>
    public PasswordPolicy Policy { get; set; } = new("Default", minLength: 12, maxFailedAttempts: 5);

    /// <summary>Усі записи.</summary>
    public IReadOnlyList<User> Users => _users;

    /// <summary>Кладе готовий запис і присвоює йому ідентифікатор.</summary>
    /// <param name="user">Запис.</param>
    public User Seed(User user)
    {
        ArgumentNullException.ThrowIfNull(user);

        AssignId(user);
        _users.Add(user);
        return user;
    }

    /// <inheritdoc />
    public Task<User?> FindBootstrapAdminAsync(CancellationToken ct)
        => Task.FromResult(_users.Find(u => u.IsBootstrapAdmin));

    /// <inheritdoc />
    public Task<User?> FindByUserNameAsync(string userName, CancellationToken ct)
        => Task.FromResult(_users.Find(u => string.Equals(u.UserName, userName, StringComparison.Ordinal)));

    /// <inheritdoc />
    public Task<User?> FindByIdAsync(int userId, CancellationToken ct)
        => Task.FromResult(_users.Find(u => u.Id == userId));

    /// <inheritdoc />
    public Task<bool> HasActiveDomainAdminAsync(string permissionCode, DateTime utcNow, CancellationToken ct)
        => Task.FromResult(HasDomainAdmin);

    /// <inheritdoc />
    /// <remarks>Лише особисті призначення — як і бойове сховище: групові членства чужих сесій невідомі.</remarks>
    public Task<int> CountActivePermissionHoldersAsync(
        string permissionCode, int? exceptUserId, DateTime utcNow, CancellationToken ct)
    {
        var rolesWithPermission = Roles
            .Where(r => r.IsActive && r.Permissions.Contains(permissionCode, StringComparer.Ordinal))
            .Select(r => r.Code)
            .ToHashSet(StringComparer.Ordinal);

        // Призначення з областю (`ScopedGrants`) не рахуються — як `ScopeJson IS NULL` у справжньому сховищі.
        var holders = Grants
            .Where(g => rolesWithPermission.Contains(g.RoleCode))
            .Select(g => g.UserName)
            .ToHashSet(StringComparer.Ordinal);

        // Строкові призначення — як бойове сховище: рахуються, лише поки чинні (`IsEffectiveOn`).
        var today = DateOnly.FromDateTime(utcNow);
        foreach (var dated in DatedGrants.Where(g => rolesWithPermission.Contains(g.RoleCode)))
        {
            var probe = new RoleAssignment(0, 0, principalSid: null);
            probe.SetValidity(dated.ValidFrom, dated.ValidTo);
            if (probe.IsEffectiveOn(today))
            {
                holders.Add(dated.UserName);
            }
        }

        return Task.FromResult(_users.Count(u =>
            holders.Contains(u.UserName) && u.IsActive && !u.IsLockedOut(utcNow) && u.Id != exceptUserId));
    }

    /// <inheritdoc />
    public Task AcquireAdministratorGuardAsync(CancellationToken ct) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<User?> FindByWindowsSidAsync(string sid, CancellationToken ct)
        => Task.FromResult(_users.Find(u => string.Equals(u.WindowsSid, sid, StringComparison.Ordinal)));

    /// <inheritdoc />
    public void Add(User user)
    {
        ArgumentNullException.ThrowIfNull(user);

        AssignId(user);
        _users.Add(user);
    }

    /// <inheritdoc />
    public void ForgetAdded(User user) => _users.Remove(user);

    /// <inheritdoc />
    public Task GrantRoleAsync(User user, string roleCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);

        Grants.Add((user.UserName, roleCode));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListUserRolesAsync(int userId, CancellationToken ct)
    {
        // Фікстура тримає лише безстрокові призначення — саме ті, якими
        // керує `ReplaceRolesAsync`.
        var user = _users.Find(u => u.Id == userId);

        return Task.FromResult<IReadOnlyList<string>>(user is null
            ? []
            : [.. Grants.Where(g => g.UserName == user.UserName).Select(g => g.RoleCode)]);
    }

    /// <inheritdoc />
    /// <remarks>Області дії підробка не моделює (див. <see cref="ReplaceRolesAsync"/>).</remarks>
    public Task<IReadOnlyList<UserRoleAssignmentView>> ListUserRoleAssignmentsAsync(int userId, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);

        return Task.FromResult<IReadOnlyList<UserRoleAssignmentView>>(user is null
            ? []
            : [.. Grants.Where(g => g.UserName == user.UserName)
                   .Select(g => new UserRoleAssignmentView(g.RoleCode, null, null, null)),
               .. ScopedGrants.Where(g => g.UserName == user.UserName)
                   .Select(g => new UserRoleAssignmentView(g.RoleCode, null, null, new RoleScopeDto([1]))),
               .. DatedGrants.Where(g => g.UserName == user.UserName)
                   .Select(g => new UserRoleAssignmentView(g.RoleCode, g.ValidFrom, g.ValidTo, null))]);
    }

    /// <inheritdoc />
    public Task<int> ReplaceRolesAsync(
        int userId,
        IReadOnlyList<string> roleCodes,
        IReadOnlyDictionary<string, RoleValidityWindow>? validity,
        IReadOnlyDictionary<string, Domain.Entities.Security.RoleAssignmentScope>? scopes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleCodes);

        // ⚠ Області дії (ФВ-6.14) підробка не моделює: вони діють у
        // AccessDecisionService, а його підробки не будують профіль із них.
        _ = scopes;

        var user = _users.Find(u => u.Id == userId)
                   ?? throw new Application.Errors.NotFoundException(
                       "ECR-SEC-0404", $"Користувача {userId} не знайдено.");

        var unknown = roleCodes
            .Where(code => !Roles.Exists(r => r.Code == code))
            .ToList();

        if (unknown.Count > 0)
        {
            throw new Application.Errors.NotFoundException(
                "ECR-SEC-0404", $"Ролей не існує: {string.Join(", ", unknown)}.");
        }

        // Той самий поділ, що й у бойовому `UserStore.ReplaceRolesAsync`
        // (`#48`): межі задає ВИКЛИК, а не роль.
        var permanentCodes = new List<string>();
        var datedCodes = new List<(string Code, DateOnly? From, DateOnly? To)>();
        foreach (var code in roleCodes)
        {
            if (validity is not null
                && validity.TryGetValue(code, out var window)
                && (window.ValidFrom is not null || window.ValidTo is not null))
            {
                datedCodes.Add((code, window.ValidFrom, window.ValidTo));
            }
            else
            {
                permanentCodes.Add(code);
            }
        }

        Grants.RemoveAll(g => g.UserName == user.UserName);
        foreach (var code in permanentCodes)
        {
            Grants.Add((user.UserName, code));
        }

        foreach (var (code, from, to) in datedCodes)
        {
            DatedGrants.RemoveAll(g => g.UserName == user.UserName && g.RoleCode == code);
            DatedGrants.Add((user.UserName, code, from, to));
        }

        // Штамп безпеки крутиться і у фікстурі: тест, який цього не бачить,
        // не побачив би і його відсутності в бойовому коді.
        user.RefreshSecurityStamp();

        return Task.FromResult(roleCodes.Count);
    }

    /// <inheritdoc />
    public void RecordAttempt(LoginAttempt attempt) => Attempts.Add(attempt);

    /// <inheritdoc />
    public Task<PagedResult<UserView>> ListAsync(CursorRequest page, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        var items = _users
            .OrderBy(u => u.Id)
            .Take(page.Limit)
            .Select(u => new UserView(
                u.Id, u.UserName, u.DisplayName, u.Provider,
                u.IsActive, u.IsBootstrapAdmin, u.MustChangePassword, u.IsLockedOut(utcNow),
                u.Email, u.ReceivesAlerts, u.LastSignInAt, u.EmailFromDirectory))
            .ToList();

        return Task.FromResult(new PagedResult<UserView>(items, NextCursor: null, TotalCount: items.Count));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RoleView>> ListRolesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RoleView>>(Roles);

    /// <inheritdoc />
    public Task<RoleView?> FindRoleAsync(int roleId, CancellationToken ct)
        => Task.FromResult(Roles.FirstOrDefault(r => r.Id == roleId));

    /// <inheritdoc />
    public Task<bool> RoleCodeExistsAsync(string code, int exceptRoleId, CancellationToken ct)
        => Task.FromResult(Roles.Any(r => r.Id != exceptRoleId
            && string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase)));

    /// <inheritdoc />
    public Task<int> AddRoleAsync(Role role, IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(permissionCodes);

        var id = Roles.Count + 1;
        Roles.Add(new RoleView(id, role.Code, role.IsBuiltIn, role.IsActive, [.. permissionCodes], [], role.NameL10n));
        return Task.FromResult(id);
    }

    /// <inheritdoc />
    public Task<int> CountScopedAssignmentsAsync(int roleId, CancellationToken ct)
    {
        var code = RoleCodeById(roleId);
        return Task.FromResult(ScopedGrants.Count(g => g.RoleCode == code));
    }

    /// <inheritdoc />
    public Task<RoleUsage> CountRoleUsageAsync(int roleId, CancellationToken ct)
    {
        var code = RoleCodeById(roleId);

        return Task.FromResult(new RoleUsage(
            Grants.Count(g => g.RoleCode == code)
            + DatedGrants.Count(g => g.RoleCode == code)
            + GroupAssignments.Count(a => a.RoleCode == code),
            GrantsByRole.TryGetValue(roleId, out var grants) ? grants.Count : 0));
    }

    /// <inheritdoc />
    public Task RenameRoleAsync(
        int roleId, string code, IReadOnlyDictionary<string, string>? name, CancellationToken ct)
    {
        var index = Roles.FindIndex(r => r.Id == roleId);
        Roles[index] = Roles[index] with
        {
            Code = code,
            NameL10n = name is null ? Roles[index].NameL10n : new Domain.ValueObjects.LocalizedText(name.ToDictionary(StringComparer.Ordinal)),
        };
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> RemoveRoleAsync(int roleId, CancellationToken ct)
        => Task.FromResult(Roles.RemoveAll(r => r.Id == roleId) > 0);

    /// <summary>Ресурсні гранти за роллю.</summary>
    /// <remarks>
    /// ⚠ Фікстура тримає гранти так само, як їх тримає система: набором на
    /// роль. Спокуса зробити «список на користувача» тут велика і хибна —
    /// саме на роль вони й лягають (`UQ_ResourceGrant`).
    /// </remarks>
    public Dictionary<int, List<Ecr.Application.Security.ResourceGrantDto>> GrantsByRole { get; } = [];

    /// <inheritdoc />
    public Task<IReadOnlyList<Ecr.Application.Security.ResourceGrantDto>> ListGrantsAsync(
        int roleId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Ecr.Application.Security.ResourceGrantDto>>(
            GrantsByRole.TryGetValue(roleId, out var list) ? list : []);

    /// <inheritdoc />
    public Task ReplaceGrantsAsync(
        int roleId, IReadOnlyList<Ecr.Application.Security.ResourceGrantDto> grants, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grants);

        GrantsByRole[roleId] = [.. grants];

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> LockRoleForUpdateAsync(int roleId, CancellationToken ct)
        => Task.FromResult(Roles.Any(r => r.Id == roleId));

    /// <inheritdoc />
    public Task ReplaceRolePermissionsAsync(int roleId, IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);

        var index = Roles.FindIndex(r => r.Id == roleId);
        if (index >= 0)
        {
            var codes = permissionCodes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            Roles[index] = Roles[index] with
            {
                Permissions = codes,
                DangerousPermissions = [.. codes.Where(Dangerous.Contains)],
            };
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<Ecr.Application.Security.RoleValidityCalendar> RoleValidityCalendarAsync(DateTime utcNow, CancellationToken ct)
        => Task.FromResult(Ecr.Application.Security.RoleValidityCalendar.Utc(utcNow));

    /// <inheritdoc />
    public Task<Ecr.Application.Security.RoleCarriers> ListRoleCarriersAsync(int roleId, DateTime utcNow, CancellationToken ct)
    {
        var code = RoleCodeById(roleId);
        var carriers = _users
            .Where(u => Grants.Exists(g => g.UserName == u.UserName && g.RoleCode == code))
            .Select(u => new Ecr.Application.Security.RoleCarrierUser(
                u.Id,
                u.UserName,
                u.DisplayName,
                [.. Grants
                    .Where(g => g.UserName == u.UserName && g.RoleCode != code)
                    .SelectMany(g => Roles.FirstOrDefault(r => r.Code == g.RoleCode)?.Permissions ?? [])
                    .Distinct(StringComparer.Ordinal)]))
            .ToList();

        return Task.FromResult(new Ecr.Application.Security.RoleCarriers(
            carriers,
            [.. GroupAssignments.Where(g => g.RoleCode == code).Select(g => g.Sid).Distinct(StringComparer.Ordinal)]));
    }

    /// <inheritdoc />
    public Task<int> RotateStampsForRoleAsync(int roleId, CancellationToken ct)
    {
        var affected = Grants
            .Where(g => string.Equals(g.RoleCode, RoleCodeById(roleId), StringComparison.Ordinal))
            .Select(g => g.UserName)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var user in _users.Where(u => affected.Contains(u.UserName, StringComparer.Ordinal)))
        {
            user.RefreshSecurityStamp();
        }

        return Task.FromResult(affected.Count);
    }

    /// <summary>Код ролі за ідентифікатором; порожньо, якщо ролі немає.</summary>
    private string RoleCodeById(int roleId)
        => Roles.FirstOrDefault(r => r.Id == roleId)?.Code ?? string.Empty;

    /// <summary>Ідентифікатор ролі за кодом; нуль, якщо ролі немає.</summary>
    private int RoleIdByCode(string roleCode)
        => Roles.FirstOrDefault(r => string.Equals(r.Code, roleCode, StringComparison.Ordinal))?.Id ?? 0;

    /// <inheritdoc />
    public Task<IReadOnlyList<RoleAssignmentTrace>> ListAssignmentsAsync(
        int userId, IReadOnlyList<string> groupSids, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(groupSids);

        var user = _users.Find(u => u.Id == userId);

        // Безстрокові особисті призначення — керує ними `ReplaceRolesAsync`.
        var personal = user is null
            ? new List<RoleAssignmentTrace>()
            : [.. Grants
                .Where(g => string.Equals(g.UserName, user.UserName, StringComparison.Ordinal))
                .Select(g => new RoleAssignmentTrace(
                    RoleIdByCode(g.RoleCode), g.RoleCode, null, null, null, IsEffective: true))];

        // Строкові особисті призначення (`#48`, ФВ-6.16) — та сама заміна
        // ПОРОЛЬНО, що й у бойовому сховищі; чинність рахує ДОМЕН, а не
        // друга копія умови тут.
        var personalDated = user is null
            ? new List<RoleAssignmentTrace>()
            : [.. DatedGrants
                .Where(g => string.Equals(g.UserName, user.UserName, StringComparison.Ordinal))
                .Select(g => TracePersonal(g, DateOnly.FromDateTime(utcNow)))];

        // ⚠ Без урахування регістру — так само, як зіставляє SQL Server із
        // типовим порівнянням. Фікстура, суворіша за систему, показувала б
        // «не збіглося» там, де доступ насправді виданий.
        var byGroup = GroupAssignments
            .Where(a => groupSids.Contains(a.Sid, StringComparer.OrdinalIgnoreCase))
            .Select(a => Trace(a, DateOnly.FromDateTime(utcNow)));

        return Task.FromResult<IReadOnlyList<RoleAssignmentTrace>>(
            [.. personal, .. personalDated, .. byGroup]);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RoleAssignmentTrace>> ListGroupAssignmentsAsync(
        DateTime utcNow, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RoleAssignmentTrace>>(
            [.. GroupAssignments.Select(a => Trace(a, DateOnly.FromDateTime(utcNow)))]);

    /// <inheritdoc />
    public Task<IReadOnlyList<GroupRoleAssignmentView>> ListGroupRoleAssignmentsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<GroupRoleAssignmentView>>(
            [.. GroupAssignments.Select(a => new GroupRoleAssignmentView(
                a.Id, RoleIdByCode(a.RoleCode), a.RoleCode, a.Sid, null, a.ValidFrom, a.ValidTo))]);

    /// <inheritdoc />
    public void AddGroupAssignment(RoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        var id = GroupAssignments.Select(a => a.Id).DefaultIfEmpty().Max() + 1;
        typeof(RoleAssignment).GetProperty(nameof(RoleAssignment.Id))!.SetValue(assignment, id);
        GroupAssignments.Add(new GroupRoleAssignment(
            assignment.PrincipalSid!, RoleCodeById(assignment.RoleId), assignment.ValidFrom, assignment.ValidTo, id));
    }

    /// <inheritdoc />
    public Task<RoleAssignment?> FindGroupAssignmentAsync(int assignmentId, CancellationToken ct)
    {
        var found = GroupAssignments.Find(a => a.Id == assignmentId && assignmentId != 0);
        if (found is null)
        {
            return Task.FromResult<RoleAssignment?>(null);
        }

        var entity = new RoleAssignment(RoleIdByCode(found.RoleCode), userId: null, principalSid: found.Sid);
        typeof(RoleAssignment).GetProperty(nameof(RoleAssignment.Id))!.SetValue(entity, found.Id);
        return Task.FromResult<RoleAssignment?>(entity);
    }

    /// <inheritdoc />
    public void RemoveGroupAssignment(RoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        GroupAssignments.RemoveAll(a => a.Id == assignment.Id);
    }

    /// <summary>Переводить призначення на групу у зріз для діагностики.</summary>
    /// <param name="assignment">Призначення.</param>
    /// <param name="asOf">Дата, на яку рахується чинність.</param>
    /// <remarks>
    /// ⛔ Чинність рахує ДОМЕН (<c>RoleAssignment.IsEffectiveOn</c>), а не
    /// друга копія умови у фікстурі. Копія збігалася б із доменом рівно до
    /// першої правки одного з них — і саме тому `H-23a` існує як знахідка.
    ///
    /// ⚠ Межі дії виставляються через <see cref="RoleAssignment.SetValidity"/>
    /// (`#48`) — до нього тут стояла рефлексія, бо жоден прикладний шлях
    /// сетера не мав (`D2-61`); тепер шлях є, і фікстура використовує той
    /// самий метод, що й бойове сховище.
    /// </remarks>
    private RoleAssignmentTrace Trace(GroupRoleAssignment assignment, DateOnly asOf)
    {
        var entity = new RoleAssignment(
            RoleIdByCode(assignment.RoleCode), userId: null, principalSid: assignment.Sid);

        entity.SetValidity(assignment.ValidFrom, assignment.ValidTo);

        return new RoleAssignmentTrace(
            entity.RoleId,
            assignment.RoleCode,
            assignment.Sid,
            assignment.ValidFrom,
            assignment.ValidTo,
            entity.IsEffectiveOn(asOf));
    }

    /// <summary>Переводить строкове ОСОБИСТЕ призначення у зріз для діагностики.</summary>
    /// <param name="assignment">Ім'я користувача, код ролі й межі дії.</param>
    /// <param name="asOf">Дата, на яку рахується чинність.</param>
    /// <remarks>
    /// ⚠ Дзеркало <see cref="Trace(GroupRoleAssignment,DateOnly)"/> для
    /// адресата «особа», а не «група» (`#48`): чинність так само рахує
    /// <see cref="RoleAssignment.IsEffectiveOn"/>, а не копія умови тут.
    /// </remarks>
    private RoleAssignmentTrace TracePersonal(
        (string UserName, string RoleCode, DateOnly? ValidFrom, DateOnly? ValidTo) assignment, DateOnly asOf)
    {
        var entity = new RoleAssignment(RoleIdByCode(assignment.RoleCode), userId: null, principalSid: null);
        entity.SetValidity(assignment.ValidFrom, assignment.ValidTo);

        return new RoleAssignmentTrace(
            entity.RoleId,
            assignment.RoleCode,
            PrincipalSid: null,
            assignment.ValidFrom,
            assignment.ValidTo,
            entity.IsEffectiveOn(asOf));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> FilterUnknownAsync(
        IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);

        return Task.FromResult<IReadOnlyList<string>>(
            Permissions.Count == 0
                ? []
                : [.. permissionCodes.Distinct(StringComparer.Ordinal).Where(c => !Permissions.Contains(c))]);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> FilterDangerousAsync(
        IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);

        return Task.FromResult<IReadOnlyList<string>>(
            [.. permissionCodes.Where(Dangerous.Contains)]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Група виводиться з префікса коду (<c>"Calculation.Publish"</c> →
    /// <c>"Calculation"</c>) — так само, як насправді наповнена таблиця
    /// `sec.Permission` у `09-seed.sql`: там кожен рядок групи дослівно
    /// збігається з текстом до першої крапки коду. Фікстура не тримає
    /// окремого поля групи, бо жоден тест сьогодні не перевіряє групування —
    /// додати поле буде однорядковою правкою, коли перевірка з'явиться.
    /// </remarks>
    public Task<IReadOnlyList<PermissionCatalogItem>> ListPermissionsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PermissionCatalogItem>>(
            [.. Permissions
                .OrderBy(code => code, StringComparer.Ordinal)
                .Select(code => new PermissionCatalogItem(
                    code, code.Split('.')[0], Dangerous.Contains(code)))]);

    /// <inheritdoc />
    /// <remarks>
    /// Лише особисті призначення (<see cref="Grants"/> і <see cref="DatedGrants"/>, крім
    /// прострочених) — як і бойове сховище; області підробка не моделює.
    /// </remarks>
    public Task<SimulationTargetPrivileges> GetSimulationTargetPrivilegesAsync(
        int userId, DateTime utcNow, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        if (user is null)
        {
            return Task.FromResult(new SimulationTargetPrivileges(false, []));
        }

        var today = DateOnly.FromDateTime(utcNow);
        var codes = Grants.Where(g => g.UserName == user.UserName).Select(g => g.RoleCode)
            .Concat(DatedGrants
                .Where(g => g.UserName == user.UserName && (g.ValidTo is null || g.ValidTo >= today))
                .Select(g => g.RoleCode))
            .ToHashSet(StringComparer.Ordinal);

        var dangerous = Roles
            .Where(r => codes.Contains(r.Code))
            .SelectMany(r => r.Permissions)
            .Where(Dangerous.Contains)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        return Task.FromResult(new SimulationTargetPrivileges(
            user.IsBootstrapAdmin || codes.Contains(BootstrapAdmin.RoleCode), dangerous));
    }

    /// <inheritdoc />
    public Task<PasswordPolicy> GetPolicyAsync(User user, CancellationToken ct) => Task.FromResult(Policy);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Фікстура рахує ДОМЕННИМ методом (<c>User.RegisterFailedAttempt</c>):
    /// у пам'яті гонки немає, а правило має бути рівно те, що й у домені.
    /// Рівність SQL бойового сховища з доменом тримає
    /// <c>FailedAttemptAtomicTests</c> (Infrastructure).
    /// </remarks>
    public Task<FailedAttemptOutcome> RegisterFailedAttemptAsync(
        int userId, int maxFailedAttempts, int lockoutMinutes, DateTime utcNow, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        if (user is null)
        {
            return Task.FromResult(default(FailedAttemptOutcome));
        }

        var locked = user.RegisterFailedAttempt(maxFailedAttempts, lockoutMinutes, utcNow);
        return Task.FromResult(new FailedAttemptOutcome(user.FailedAttempts, user.LockedUntil, locked));
    }

    /// <inheritdoc />
    /// <remarks>Домен: <c>User.TryReserveAttempt</c> — те саме правило, що в SQL бойового сховища (AN-90).</remarks>
    public Task<bool> TryReserveAttemptAsync(int userId, int maxFailedAttempts, DateTime utcNow, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        return Task.FromResult(user is not null && user.TryReserveAttempt(maxFailedAttempts, utcNow));
    }

    /// <inheritdoc />
    public Task<bool> TryReserveLockedAttemptAsync(int userId, int ceiling, DateTime utcNow, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        return Task.FromResult(user is not null && user.TryReserveLockedAttempt(ceiling, utcNow));
    }

    /// <inheritdoc />
    public Task<FailedAttemptOutcome> RegisterReservedFailureAsync(
        int userId, int maxFailedAttempts, int lockoutMinutes, DateTime utcNow, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        if (user is null)
        {
            return Task.FromResult(default(FailedAttemptOutcome));
        }

        var locked = user.LockIfAttemptBudgetSpent(maxFailedAttempts, lockoutMinutes, utcNow);
        return Task.FromResult(new FailedAttemptOutcome(user.FailedAttempts, user.LockedUntil, locked));
    }

    /// <inheritdoc />
    public Task<bool> TryCorrectUnconfirmedWindowsSidAsync(
        int userId, string windowsSid, string securityStamp, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        if (user is null || user.Provider != AuthProvider.Windows || user.LastSignInAt is not null)
        {
            return Task.FromResult(false);
        }

        user.CorrectUnconfirmedWindowsSid(windowsSid);
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task<bool> TryApplyDirectoryEmailAsync(int userId, string email, CancellationToken ct)
        => Task.FromResult(_users.Find(u => u.Id == userId)?.ApplyDirectoryEmail(email) == true);

    /// <inheritdoc />
    public Task<bool> TryRegisterSuccessfulLoginAsync(int userId, DateTime utcNow, CancellationToken ct)
    {
        var user = _users.Find(u => u.Id == userId);
        if (user is null || user.IsLockedOut(utcNow))
        {
            return Task.FromResult(false);
        }

        user.RegisterSuccessfulLogin(utcNow);
        return Task.FromResult(true);
    }

    /// <summary>Активний доменний користувач для сценаріїв входу.</summary>
    /// <param name="userName">Ім'я входу.</param>
    /// <param name="sid">SID у каталозі.</param>
    public static User DomainUser(string userName, string sid = "S-1-5-21-1")
        => User.CreateDomain(userName, userName, sid, DateTime.UnixEpoch);

    /// <summary>Ідентифікатор присвоюється сховищем — так само, як IDENTITY у базі.</summary>
    private void AssignId(User user)
    {
        if (user.Id == 0)
        {
            typeof(User).GetProperty(nameof(User.Id))!.SetValue(user, _nextId++);
        }
    }
}
