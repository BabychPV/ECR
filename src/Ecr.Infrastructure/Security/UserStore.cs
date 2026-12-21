using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Security;

/// <summary>Реалізація <see cref="IUserStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class UserStore(EcrDbContext db, SelfStampRotation? selfRotation = null) : IUserStore
{
    /// <summary>Код типової політики паролів із seed.</summary>
    private const string DefaultPolicyCode = "Default";

    /// <summary>Стеля кількості ролей в одному зрізі.</summary>
    /// <remarks>
    /// Ролі — дані, а не enum (ФВ-6.6), тож їх кількість не обмежена схемою.
    /// П'ятсот — та сама межа, що й <c>CursorRequest.MaxLimit</c>: більше
    /// ролей на екрані все одно не читають.
    /// </remarks>
    private const int MaxRoles = 500;

    /// <summary>Стеля кількості прав; каталог закритий і не зростає сам.</summary>
    private const int MaxPermissions = 128;

    /// <inheritdoc />
    public Task<User?> FindBootstrapAdminAsync(CancellationToken ct)
        => db.Users.FirstOrDefaultAsync(u => u.IsBootstrapAdmin, ct);

    /// <inheritdoc />
    public Task<User?> FindByUserNameAsync(string userName, CancellationToken ct)
        => db.Users.FirstOrDefaultAsync(u => u.UserName == userName, ct);

    /// <inheritdoc />
    public Task<User?> FindByIdAsync(int userId, CancellationToken ct)
        => db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);

    /// <inheritdoc />
    public async Task<bool> HasActiveDomainAdminAsync(string permissionCode, DateTime utcNow, CancellationToken ct)
    {
        var candidates = await (
                from user in db.Users.AsNoTracking()
                join assignment in db.RoleAssignments.AsNoTracking() on user.Id equals assignment.UserId
                join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                join permission in db.RolePermissions.AsNoTracking() on role.Id equals permission.RoleId
                where user.IsActive
                      && user.Provider == AuthProvider.Windows

                      // ⚠ Bootstrap виключений явно: інакше він рахував би сам себе
                      // адміністратором і вимикав би себе на першому ж старті.
                      && !user.IsBootstrapAdmin

                      // ⛔ S1-01 (аудит 5): SID доменного запису адміністратор вводить
                      // ВРУЧНУ, і помилку в ньому нічим не видно. Доказ, що за записом
                      // стоїть справжня людина з каталогу, — лише її вхід Negotiate.
                      // Без цієї умови друкарська помилка в SID вимикала bootstrap
                      // і лишала систему без жодного адміністратора — назавжди
                      // (`BootstrapAdmin.Decide` уже не створює запис заново).
                      && user.LastSignInAt != null
                      && (user.LockedUntil == null || user.LockedUntil <= utcNow)

                      // ⛔ Ті самі умови, що й у `CountActivePermissionHoldersAsync`:
                      // вимкнена роль і роль з областю (`Security.*` діє лише
                      // глобально) адміністратора не дають — і bootstrap не вимикають.
                      // Область — нижче (`ActsGloballyAsync`): у адміністратора всього її немає.
                      && role.IsActive
                      && permission.PermissionCode == permissionCode
                select assignment)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Чинність строкового призначення рахує домен (`IsEffectiveOn`, `H-23a`):
        // підміна «з понеділка» чи вже прострочена bootstrap не вимикає.
        var calendar = await RoleValidityZones.LoadAsync(db, utcNow, ct).ConfigureAwait(false);
        var global = await ActsGloballyAsync(candidates, ct).ConfigureAwait(false);
        return candidates.Any(a => global(a) && calendar.IsEffective(a));
    }

    /// <inheritdoc />
    public Task<Ecr.Application.Security.RoleValidityCalendar> RoleValidityCalendarAsync(DateTime utcNow, CancellationToken ct)
        => RoleValidityZones.LoadAsync(db, utcNow, ct);

    /// <inheritdoc />
    public async Task<int> CountActivePermissionHoldersAsync(
        string permissionCode, int? exceptUserId, DateTime utcNow, CancellationToken ct)
    {
        var candidates = await (
                from user in db.Users.AsNoTracking()
                join assignment in db.RoleAssignments.AsNoTracking() on user.Id equals assignment.UserId
                join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                join permission in db.RolePermissions.AsNoTracking() on role.Id equals permission.RoleId
                where user.IsActive
                      && role.IsActive
                      && permission.PermissionCode == permissionCode

                      // ⛔ Лише призначення БЕЗ області (`ActsGloballyAsync` нижче): функціональне
                      // право ролі з областю діє лише в її проєктах, а `Security.*` — глобальне
                      // (AccessDecisionService), тож такий носій адміністратором не є: інакше єдиного
                      // глобального можна зняти.
                      && (exceptUserId == null || user.Id != exceptUserId)
                      && (user.LockedUntil == null || user.LockedUntil <= utcNow)
                select new { user.Id, Assignment = assignment })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Чинність підміни рахує домен (`IsEffectiveOn`), а не друга копія умови в SQL (`H-23a`).
        var calendar = await RoleValidityZones.LoadAsync(db, utcNow, ct).ConfigureAwait(false);
        var global = await ActsGloballyAsync(candidates.Select(c => c.Assignment), ct).ConfigureAwait(false);
        return candidates
            .Where(c => global(c.Assignment) && calendar.IsEffective(c.Assignment))
            .Select(c => c.Id)
            .Distinct()
            .Count();
    }

    /// <summary>
    /// Чи діє призначення глобально — так само, як його бачить профіль (<c>AccessDecisionService.AssembleProfileAsync</c>):
    /// без області, або область є, але роль — адміністратор усього (<see cref="Ecr.Application.Security.AccessProfile.RoleIgnoresScope"/>,
    /// ✎ b48): її збережена область ігнорується, і такий носій — адміністратор (лічиться, вимикає bootstrap).
    /// </summary>
    private async Task<Func<RoleAssignment, bool>> ActsGloballyAsync(IEnumerable<RoleAssignment> assignments, CancellationToken ct)
    {
        var scopedRoleIds = assignments.Where(a => a.ScopeJson != null).Select(a => a.RoleId).Distinct().ToList();
        if (scopedRoleIds.Count == 0)
        {
            return a => a.ScopeJson == null;
        }

        var rows = await db.RolePermissions
            .AsNoTracking()
            .Where(p => scopedRoleIds.Contains(p.RoleId))
            .Select(p => new { p.RoleId, p.PermissionCode })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var unscopedRoles = rows
            .GroupBy(r => r.RoleId)
            .Where(g => Ecr.Application.Security.AccessProfile.RoleIgnoresScope(g.Select(r => r.PermissionCode)))
            .Select(g => g.Key)
            .ToHashSet();

        return a => a.ScopeJson == null || unscopedRoles.Contains(a.RoleId);
    }

    /// <inheritdoc />
    public async Task AcquireAdministratorGuardAsync(CancellationToken ct)
    {
        // Транзакційний application-lock: два одночасні зняття ролі в «двох останніх»
        // не бачать один одного під RCSI, тож без замка обидва пройшли б перевірку.
        var result = new Microsoft.Data.SqlClient.SqlParameter("@rc", System.Data.SqlDbType.Int)
        {
            Direction = System.Data.ParameterDirection.Output,
        };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC @rc = sp_getapplock @Resource = N'ecr.last-administrator', @LockMode = N'Exclusive', "
            + "@LockOwner = N'Transaction', @LockTimeout = @timeout;",
            [result, new Microsoft.Data.SqlClient.SqlParameter("@timeout", AdministratorLockTimeoutMs)],
            ct).ConfigureAwait(false);

        if (result.Value is int code && code < 0)
        {
            // Таймаут (-1) і взаємоблокування (-2/-3) — конфлікт, а не збій: клієнт повторює запит.
            throw new Application.Errors.BusinessRuleException(
                "ECR-SEC-0409", "Another request is changing administrators right now; retry.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-SEC-0409" });
        }
    }

    /// <summary>Скільки мс чекати замок адміністратора (за замовчуванням 15 с).</summary>
    public int AdministratorLockTimeoutMs { get; init; } = 15000;

    /// <inheritdoc />
    public Task<User?> FindByWindowsSidAsync(string sid, CancellationToken ct)
        => db.Users.FirstOrDefaultAsync(u => u.WindowsSid == sid, ct);

    /// <inheritdoc />
    public void Add(User user) => db.Users.Add(user);

    /// <inheritdoc />
    public void ForgetAdded(User user) => db.Entry(user).State = Microsoft.EntityFrameworkCore.EntityState.Detached;

    /// <inheritdoc />
    public void RecordAttempt(LoginAttempt attempt) => db.LoginAttempts.Add(attempt);

    /// <inheritdoc />
    public async Task GrantRoleAsync(User user, string roleCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);

        var roleId = await db.Roles
            .Where(r => r.Code == roleCode && r.IsActive)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (roleId == 0)
        {
            // Роль приходить із seed. Її відсутність означає, що базу підняли
            // без seed, — і мовчазне «не призначили» дало б адміністратора без
            // жодного права, а це гірше, ніж явна зупинка.
            throw new InvalidOperationException(
                $"Role '{roleCode}' is missing. Run the seed before the first start.");
        }

        // Навігація, а не UserId: користувача могли ще не зберегти, і тоді
        // ключ дорівнює нулю. EF підставить його сам при SaveChanges.
        db.RoleAssignments.Add(new RoleAssignment(roleId, user));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListUserRolesAsync(int userId, CancellationToken ct)
        => await db.RoleAssignments
            .AsNoTracking()

            // ⚠ Лише БЕЗСТРОКОВІ призначення — рівно той набір, яким керує
            // `ReplaceRolesAsync`. Показати тут ще й строкову підміну на час
            // відпустки означало б, що збереження форми перетворює її на
            // постійну: людина бачить роль у списку, лишає її — і тимчасове
            // стає вічним.
            .Where(a => a.UserId == userId && a.ValidFrom == null && a.ValidTo == null)
            .Join(db.Roles, a => a.RoleId, r => r.Id, (_, r) => r.Code)
            .OrderBy(code => code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ecr.Application.Security.UserRoleAssignmentView>> ListUserRoleAssignmentsAsync(
        int userId, CancellationToken ct)
    {
        // ⚠ Тут потрібні лише ПОЯСИ; «сьогодні» календаря не читається.
        var calendar = await RoleValidityZones.LoadAsync(db, DateTime.UnixEpoch, ct).ConfigureAwait(false);
        var rows = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .Join(db.Roles, a => a.RoleId, r => r.Id, (a, r) => new { r.Code, Assignment = a })
            .OrderBy(x => x.Code)
            .Take(MaxRoles)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⚠ Область розбирає ДОМЕН (`RoleScopeDto.FromStored` → `RoleAssignmentScope.TryParse`,
        // з аркушами й періодами D-214): зіпсований JSON дає
        // порожній перелік — «не діє ніде», — а не `null`, що читалося б як
        // «діє скрізь».
        return rows
            .Select(x => new Ecr.Application.Security.UserRoleAssignmentView(
                x.Code,
                x.Assignment.ValidFrom,
                x.Assignment.ValidTo,
                Ecr.Application.Security.RoleScopeDto.FromStored(x.Assignment.ScopeJson))
            {
                ValidityZones = calendar.ZonesOf(x.Assignment.ScopeJson),
            })
            .ToList();
    }

    /// <inheritdoc />
    public async Task<int> ReplaceRolesAsync(
        int userId,
        IReadOnlyList<string> roleCodes,
        IReadOnlyDictionary<string, Ecr.Application.Security.RoleValidityWindow>? validity,
        IReadOnlyDictionary<string, RoleAssignmentScope>? scopes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleCodes);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct).ConfigureAwait(false)
                   ?? throw new Application.Errors.NotFoundException(
                       "ECR-SEC-0404", $"User {userId} not found.",
                       new Dictionary<string, object?>
                       {
                           ["messageKey"] = "err.ECR-SEC-0404.userNotFound",
                           ["userId"] = userId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                       });

        // ⛔ Коди розв'язуються ДО будь-якої зміни: невідома роль у наборі
        // означає помилку в переліку, і призначити «те, що знайшлося» гірше
        // за відмову — людина отримала б частину повноважень і вважала б, що
        // отримала всі.
        var roles = await db.Roles
            .AsNoTracking()
            .Where(r => r.IsActive && roleCodes.Contains(r.Code))
            .Select(r => new { r.Id, r.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var unknown = roleCodes
            .Except(roles.Select(r => r.Code), StringComparer.Ordinal)
            .ToList();

        if (unknown.Count > 0)
        {
            throw new Application.Errors.NotFoundException(
                "ECR-SEC-0404", $"Roles do not exist or are disabled: {string.Join(", ", unknown)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-SEC-0404.rolesUnknown",
                    ["roles"] = string.Join(", ", unknown),
                });
        }

        // ⚠ Межі кожної ролі набору визначає САМ ВИКЛИК (`#48`, ФВ-6.16): є
        // запис у `validity` з датою — роль СТРОКОВА (підміна на час
        // відпустки), інакше — БЕЗСТРОКОВА. Та сама роль в іншому виклику може
        // прийти без меж і стати постійною.
        var assignments = await db.RoleAssignments
            .Where(a => a.UserId == userId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var requestedIds = roles.Select(r => r.Id).ToHashSet();

        // Безстрокові ролі поза набором — знімаються (заміна НАБОРОМ, як і
        // раніше). Строкові призначення ІНШИХ ролей не чіпаються: «заміна
        // набору не має скасовувати те, що поставили окремим рішенням».
        db.RoleAssignments.RemoveRange(assignments.Where(
            a => !requestedIds.Contains(a.RoleId) && a.ValidFrom == null && a.ValidTo == null));

        foreach (var role in roles)
        {
            DateOnly? from = null;
            DateOnly? to = null;
            if (validity is not null && validity.TryGetValue(role.Code, out var window))
            {
                (from, to) = (window.ValidFrom, window.ValidTo);
            }

            // ⛔ P1 (людина 08.11, кореляція e16184de): призначення цієї ролі
            // цьому користувачу вже може існувати — і БУДЬ-ЯКЕ: безстрокове,
            // строкове чинне або строкове, що вже СПЛИЛО (форма його не
            // показувала, бо `ListUserRolesAsync` віддає лише безстрокові).
            // Раніше тут ішов INSERT поруч із наявним рядком, і
            // `UQ_RoleAssignment_User` (одна роль — один рядок на
            // користувача) давав голий 500 «Internal error». Тепер наявний
            // рядок ОНОВЛЮЄТЬСЯ новими межами з запиту (порожній кінець —
            // безстроково); область без словника `scopes` зберігається
            // (ФВ-6.14: «зберегти форму» не розширює роль до всіх проєктів).
            var existing = assignments.Where(a => a.RoleId == role.Id).ToList();
            var assignment = existing.FirstOrDefault();
            if (assignment is null)
            {
                assignment = new RoleAssignment(role.Id, user);
                db.RoleAssignments.Add(assignment);
            }

            // Дублікатів унікальний індекс не допускає; якщо база старіша за
            // Q-222 — зайві рядки тієї самої ролі прибираються, а не множаться.
            db.RoleAssignments.RemoveRange(existing.Skip(1));

            assignment.SetValidity(from, to);
            ApplyScope(assignment, role.Code, scopes, existing.Find(a => a.ScopeJson is not null));
        }

        // ⛔ Штамп безпеки крутиться: інакше вже побудований профіль доступу
        // живе в кеші до кінця сесії, і людина або лишається без щойно
        // виданих прав, або зберігає щойно відібрані (`ФВ-6.7`). Той самий
        // штамп покриває і строкові призначення: редагування меж підміни
        // теж має вимкнути стару копію профілю негайно, а не чекати сплину
        // 30-хвилинного кешу (`AccessProfileCache`).
        var previousStamp = user.SecurityStamp;
        user.RefreshSecurityStamp();
        selfRotation?.Observe(user, previousStamp);

        return roles.Count;
    }

    /// <summary>Область дії нового призначення (ФВ-6.14).</summary>
    /// <param name="assignment">Нове призначення.</param>
    /// <param name="roleCode">Код його ролі.</param>
    /// <param name="scopes">Області з виклику; <c>null</c> — зберегти попередню.</param>
    /// <param name="kept">Попереднє призначення тієї ж ролі з областю; <c>null</c> — не було.</param>
    private static void ApplyScope(
        RoleAssignment assignment, string roleCode,
        IReadOnlyDictionary<string, RoleAssignmentScope>? scopes, RoleAssignment? kept)
    {
        if (scopes is not null)
        {
            assignment.SetScope(scopes.GetValueOrDefault(roleCode));
        }
        else if (kept is not null)
        {
            assignment.CarryScopeFrom(kept);
        }
    }

    /// <inheritdoc />
    public async Task<PagedResult<UserView>> ListAsync(
        CursorRequest page, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        var after = Cursor.Decode(page.Cursor);

        // Беремо на один більше за сторінку: так видно, чи є наступна, без
        // окремого COUNT по всій таблиці.
        var rows = await db.Users
            .AsNoTracking()
            .Where(u => u.Id > after)
            .OrderBy(u => u.Id)
            .Take(page.Limit + 1)
            .Select(u => new
            {
                u.Id, u.UserName, u.DisplayName, u.Provider,
                u.IsActive, u.IsBootstrapAdmin, u.MustChangePassword, u.LockedUntil,
                u.Email, u.ReceivesAlerts, u.LastSignInAt, u.EmailFromDirectory,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasMore = rows.Count > page.Limit;
        var items = rows.Take(page.Limit)
            .Select(u => new UserView(
                u.Id, u.UserName, u.DisplayName, u.Provider,
                u.IsActive, u.IsBootstrapAdmin, u.MustChangePassword,
                u.LockedUntil is { } until && until > utcNow,
                u.Email, u.ReceivesAlerts,

                // datetime2 читається з Kind=Unspecified і йшов би в JSON без «Z» —
                // клієнт прочитав би його як місцевий час.
                u.LastSignInAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                u.EmailFromDirectory))
            .ToList();

        // ⛔ У проєкції немає ні PasswordHash, ні SecurityStamp — і не тому, що
        // «забули додати»: перелік користувачів бачить адміністратор, а хеш не
        // має покидати сховище взагалі (ФВ-6.11).
        return new PagedResult<UserView>(
            items, hasMore ? Cursor.Encode(items[^1].Id) : null, TotalCount: null);
    }

    /// <inheritdoc />
    public async Task<RoleView?> FindRoleAsync(int roleId, CancellationToken ct)
    {
        // ⛔ Прямий запит за Id, а не пошук у ListRolesAsync: той обрізаний
        // Take(MaxRoles) за кодом, і роль за межею 500 «не існувала».
        var r = await db.Roles.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == roleId, ct)
            .ConfigureAwait(false);
        if (r is null)
        {
            return null;
        }

        var mine = await db.RolePermissions.AsNoTracking()
            .Where(rp => rp.RoleId == roleId)
            .Join(db.Permissions, rp => rp.PermissionCode, p => p.Id,
                  (rp, p) => new { Code = p.Id, p.IsDangerous })
            .OrderBy(x => x.Code)
            .Take(MaxPermissions)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new RoleView(
            r.Id, r.Code, r.IsBuiltIn, r.IsActive,
            [.. mine.Select(p => p.Code).Order(StringComparer.Ordinal)],
            [.. mine.Where(p => p.IsDangerous).Select(p => p.Code).Order(StringComparer.Ordinal)],
            r.NameL10n);
    }

    /// <inheritdoc />
    public Task<bool> RoleCodeExistsAsync(string code, int exceptRoleId, CancellationToken ct)
        => db.Roles.AsNoTracking().AnyAsync(r => r.Code == code && r.Id != exceptRoleId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleView>> ListRolesAsync(CancellationToken ct)
    {
        // ⚠ Take стоїть навіть тут, де набір свідомо малий: ролей десятки,
        // прав 38. Але «свідомо малий» — це властивість сьогоднішніх даних, а
        // не запиту; запит без межі рано чи пізно зустріне таблицю, яка виросла.
        var roles = await db.Roles
            .AsNoTracking()
            .OrderBy(r => r.Code)
            .Take(MaxRoles)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var permissions = await db.RolePermissions
            .AsNoTracking()
            .Join(db.Permissions, rp => rp.PermissionCode, p => p.Id,
                  (rp, p) => new { rp.RoleId, Code = p.Id, p.IsDangerous })
            .OrderBy(x => x.RoleId)
            .ThenBy(x => x.Code)
            .Take(MaxRoles * MaxPermissions)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return roles
            .Select(r =>
            {
                var mine = permissions.Where(p => p.RoleId == r.Id).ToList();

                // Небезпечні показуються ОКРЕМО, а не тонуть у спільному
                // списку: їх видають поіменно, і адміністратор має бачити, що
                // саме він видає (ФВ-6.12, D-40).
                return new RoleView(
                    r.Id, r.Code, r.IsBuiltIn, r.IsActive,
                    [.. mine.Select(p => p.Code).Order(StringComparer.Ordinal)],
                    [.. mine.Where(p => p.IsDangerous).Select(p => p.Code).Order(StringComparer.Ordinal)],
                    r.NameL10n);
            })
            .ToList();
    }

    /// <inheritdoc />
    public async Task<int> AddRoleAsync(Role role, IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(permissionCodes);

        db.Roles.Add(role);

        // Ідентифікатор ролі потрібен для зв'язків, а IDENTITY заповнюється
        // лише при збереженні.
        //
        // ⛔ Через це роль і її права зберігаються ДВОМА записами, і без
        // спільної транзакції невдача на другому лишає роль без жодного права
        // (`A7-19`). Порожня роль виглядає як робоча конфігурація, займає свою
        // назву — і повторити створення вже не можна.
        //
        // ⛔ Транзакцію відкриває СТРАТЕГІЯ ВИКОНАННЯ, а не `BeginTransaction`
        // напряму: з'єднання налаштоване на повтори транзієнтних збоїв, і
        // `SqlServerRetryingExecutionStrategy` відмовляється працювати з
        // транзакцією, відкритою повз неї. Ручна транзакція тут падала з
        // `InvalidOperationException` на кожному створенні ролі.
        //
        // ⚠ Стратегія повторює ВЕСЬ блок, тому обидва збереження і коміт
        // мусять бути всередині: інакше повтор дописав би права до ролі,
        // створеної попередньою спробою.
        if (db.Database.CurrentTransaction is not null)
        {
            // Обробник уже відкрив ширшу транзакцію — вкладена зламала б її
            // межі, а атомарність і так забезпечена зовнішньою.
            await SaveRoleAsync(role, permissionCodes, ct).ConfigureAwait(false);

            return role.Id;
        }

        var strategy = db.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database
                .BeginTransactionAsync(ct)
                .ConfigureAwait(false);

            await SaveRoleAsync(role, permissionCodes, ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return role.Id;
    }

    /// <summary>Зберігає роль і її права двома записами.</summary>
    /// <param name="role">Роль; після першого збереження має ідентифікатор.</param>
    /// <param name="permissionCodes">Коди прав.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// Код ролі вже зайнятий — <c>ECR-SEC-0409</c> (integration-pending
    /// фікс, finding 1). <c>CreateRoleHandler</c> не має перевірки коду
    /// заздалегідь: другий запит тим самим кодом доходив до ЦЬОГО
    /// <c>SaveChangesAsync</c> і падав на <c>UQ_Role</c> необробленим
    /// <c>DbUpdateException</c> — модалка створення ролі не показувала ні
    /// тосту, ні помилки поля, просто лишалася як є.
    /// </exception>
    private async Task SaveRoleAsync(Role role, IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.IsUniqueConstraintViolation(ex))
        {
            throw new BusinessRuleException(
                ErrorCodes.SecurityConflict, $"A role with code '{role.Code}' already exists.",
                // ⛔ Q-30x: без цього словника подробиця доїжджала клієнту
                // as a raw Ukrainian sentence regardless of the UI language -
                // the generalized ExceptionHandlingMiddleware path, not a point
                // arm for this one code.
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-SEC-0409.roleCodeTaken", ["code"] = role.Code });
        }

        foreach (var code in permissionCodes.Distinct(StringComparer.Ordinal))
        {
            db.RolePermissions.Add(new RolePermission(role.Id, code));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Ecr.Application.Security.RoleUsage> CountRoleUsageAsync(int roleId, CancellationToken ct)
        => new(
            await db.RoleAssignments.CountAsync(a => a.RoleId == roleId, ct).ConfigureAwait(false),
            await db.ResourceGrants.CountAsync(g => g.RoleId == roleId, ct).ConfigureAwait(false),
            await db.ApprovalSteps.CountAsync(s => s.RoleId == roleId, ct).ConfigureAwait(false),
            await db.PeriodAccessRules.CountAsync(r => r.RoleId == roleId, ct).ConfigureAwait(false));

    /// <inheritdoc />
    public Task<int> CountScopedAssignmentsAsync(int roleId, CancellationToken ct)
        => db.RoleAssignments.CountAsync(a => a.RoleId == roleId && a.ScopeJson != null, ct);

    /// <inheritdoc />
    public async Task RenameRoleAsync(
        int roleId, string code, IReadOnlyDictionary<string, string>? name, CancellationToken ct)
    {
        var role = await db.Roles.FirstAsync(r => r.Id == roleId, ct).ConfigureAwait(false);

        role.Rename(
            EcrCode.Create(code),
            name is null ? null : new LocalizedText(name.ToDictionary(StringComparer.Ordinal)));
    }

    /// <inheritdoc />
    public async Task<bool> RemoveRoleAsync(int roleId, CancellationToken ct)
    {
        // ⛔ B150: роль, яку щойно видалив паралельний запит (подвійний клік), — `false`, а не виняток
        // `FirstAsync` («Sequence contains no elements» → голий 500). Обробник відповідає тим самим 404, що й
        // послідовний повтор.
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct).ConfigureAwait(false);
        if (role is null)
        {
            return false;
        }

        // ⚠ Права прибираються явно, а не каскадом бази: чи стоїть на
        // `FK_RolePerm_Role` каскад — властивість схеми, а не цього коду.
        var permissions = await db.RolePermissions
            .Where(p => p.RoleId == roleId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        db.RolePermissions.RemoveRange(permissions);

        // D-263: роль як адресат каналу сповіщень — зв'язок зникає разом із роллю.
        db.NotificationChannelRoles.RemoveRange(
            await db.NotificationChannelRoles.Where(r => r.RoleId == roleId).ToListAsync(ct).ConfigureAwait(false));
        db.Roles.Remove(role);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ecr.Application.Security.ResourceGrantDto>> ListGrantsAsync(
        int roleId, CancellationToken ct)
        => await db.ResourceGrants
            .AsNoTracking()
            .Where(g => g.RoleId == roleId)
            .OrderBy(g => g.ResourceKind)
            .ThenBy(g => g.ResourceId)
            .Select(g => new Ecr.Application.Security.ResourceGrantDto(
                g.ResourceKind, g.ResourceId, g.Level, g.IsDeny))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task ReplaceGrantsAsync(
        int roleId, IReadOnlyList<Ecr.Application.Security.ResourceGrantDto> grants, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grants);

        // ⚠ Видалення і вставка йдуть ОДНИМ комітом обробника: між ними роль
        // лишається без грантів, і чужий запит у цю мить побачив би порожній
        // доступ. Тут немає власного SaveChanges саме тому.
        var existing = await db.ResourceGrants
            .Where(g => g.RoleId == roleId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        db.ResourceGrants.RemoveRange(existing);

        foreach (var grant in grants)
        {
            db.ResourceGrants.Add(new ResourceGrant(
                roleId, grant.ResourceKind, grant.ResourceId, grant.Level, grant.IsDeny));
        }
    }

    /// <inheritdoc />
    public Task<bool> LockRoleForUpdateAsync(int roleId, CancellationToken ct)
        // ⚠ ROWLOCK — щоб блокування не розповзалося на сторінку і не
        // зупиняло правку грантів сусідніх ролей. EF обгортає запит у EXISTS
        // над похідною таблицею — підказки діють на доступ до sec.Role і там.
        => db.Database
            .SqlQuery<int>($"SELECT Id AS [Value] FROM sec.Role WITH (UPDLOCK, ROWLOCK) WHERE Id = {roleId}")
            .AnyAsync(ct);

    /// <inheritdoc />
    public async Task<int> RotateStampsForRoleAsync(int roleId, CancellationToken ct)
    {
        // ⚠ Носії беруться і за прямим призначенням, і за призначенням на
        // групу AD: у другому випадку конкретних користувачів у таблиці немає,
        // і їхні сеанси доводиться лишати на звичайну перевірку штампа.
        // Прокрутити можна лише тих, кого система знає поіменно. Членів групи
        // покриває ревізія грантів у відбитку груп ключа профілю
        // (`AccessDecisionService.GroupsFingerprintAsync`), а не цей метод.
        var userIds = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.RoleId == roleId && a.UserId != null)
            .Select(a => a.UserId!.Value)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (userIds.Count == 0)
        {
            return 0;
        }

        var users = await db.Users
            .Where(u => userIds.Contains(u.Id))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var user in users)
        {
            var previousStamp = user.SecurityStamp;
            user.RefreshSecurityStamp();
            selfRotation?.Observe(user, previousStamp);
        }

        return users.Count;
    }

    /// <inheritdoc />
    public async Task ReplaceRolePermissionsAsync(int roleId, IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);

        // ⚠ Різницею, а не «видалити все й вставити»: ключ рядка — (RoleId, PermissionCode), і повторна вставка
        // того самого права в одному коміті з його видаленням покладалася б на порядок команд EF.
        var existing = await db.RolePermissions
            .Where(rp => rp.RoleId == roleId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wanted = new HashSet<string>(permissionCodes, StringComparer.Ordinal);

        db.RolePermissions.RemoveRange(existing.Where(rp => !wanted.Contains(rp.PermissionCode)));

        foreach (var code in wanted.Where(code => !existing.Exists(rp => string.Equals(rp.PermissionCode, code, StringComparison.Ordinal))))
        {
            db.RolePermissions.Add(new RolePermission(roleId, code));
        }
    }

    /// <inheritdoc />
    public async Task<Ecr.Application.Security.RoleCarriers> ListRoleCarriersAsync(
        int roleId, DateTime utcNow, CancellationToken ct)
    {
        var calendar = await RoleValidityZones.LoadAsync(db, utcNow, ct).ConfigureAwait(false);
        var rows = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.RoleId == roleId)
            .OrderBy(a => a.Id)
            .Take(MaxAssignments)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Чинність рахує домен (`IsEffectiveOn`, `H-23a`), а не копія умови в запиті.
        var effective = rows.Where(calendar.IsEffective).ToList();
        var userIds = effective.Where(a => a.UserId != null).Select(a => a.UserId!.Value).Distinct().ToList();
        var groupSids = effective.Where(a => a.PrincipalSid != null).Select(a => a.PrincipalSid!).Distinct().ToList();

        if (userIds.Count == 0)
        {
            return new Ecr.Application.Security.RoleCarriers([], groupSids);
        }

        var users = await db.Users
            .AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName, u.DisplayName })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Інші особисті призначення цих людей — на АКТИВНІ ролі; чинність — доменом.
        var others = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.UserId != null && userIds.Contains(a.UserId.Value) && a.RoleId != roleId)
            .Join(db.Roles.Where(r => r.IsActive), a => a.RoleId, r => r.Id, (a, _) => a)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var otherRoleIds = others.Where(calendar.IsEffective).Select(a => a.RoleId).Distinct().ToList();
        var permissionsByRole = (await db.RolePermissions
                .AsNoTracking()
                .Where(rp => otherRoleIds.Contains(rp.RoleId))
                .Select(rp => new { rp.RoleId, rp.PermissionCode })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(x => x.RoleId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.PermissionCode).ToList());

        return new Ecr.Application.Security.RoleCarriers(
            [.. users.Select(u => new Ecr.Application.Security.RoleCarrierUser(
                u.Id,
                u.UserName,
                u.DisplayName,
                [.. others
                    .Where(a => a.UserId == u.Id && calendar.IsEffective(a))
                    .SelectMany(a => permissionsByRole.GetValueOrDefault(a.RoleId) ?? [])
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)]))],
            groupSids);
    }

    /// <summary>
    /// Стеля вибірки призначень у діагностиці.
    /// </summary>
    /// <remarks>
    /// Та сама межа, що й у побудові профілю (<c>AccessDecisionService</c>):
    /// двісті призначень на одну людину — це вже наслідок помилки в
    /// адмініструванні, і показувати їх усі на екрані все одно немає сенсу.
    /// </remarks>
    private const int MaxAssignments = 200;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ecr.Application.Security.RoleAssignmentTrace>> ListAssignmentsAsync(
        int userId, IReadOnlyList<string> groupSids, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(groupSids);
        var calendar = await RoleValidityZones.LoadAsync(db, utcNow, ct).ConfigureAwait(false);

        // ⛔ Умова відбору ДОСЛІВНО та сама, що будує профіль
        // (`AccessDecisionService.LoadAsync`): особисті призначення плюс ті,
        // що адресовані SID із квитка. Інакший відбір тут був би найгіршим
        // із можливих дефектів цього екрана — діагностика показувала б не те,
        // за чим система насправді вирішує доступ.
        var rows = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.UserId == userId || (a.PrincipalSid != null && groupSids.Contains(a.PrincipalSid)))
            .Join(db.Roles, a => a.RoleId, r => r.Id, (a, r) => new { Assignment = a, r.Code })
            .OrderByDescending(x => x.Assignment.Id)
            .Take(MaxAssignments)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(x => Trace(x.Assignment, x.Code, calendar))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ecr.Application.Security.RoleAssignmentTrace>> ListGroupAssignmentsAsync(
        DateTime utcNow, CancellationToken ct)
    {
        var calendar = await RoleValidityZones.LoadAsync(db, utcNow, ct).ConfigureAwait(false);
        var rows = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.PrincipalSid != null)
            .Join(db.Roles, a => a.RoleId, r => r.Id, (a, r) => new { Assignment = a, r.Code })
            .OrderBy(x => x.Assignment.PrincipalSid)
            .ThenBy(x => x.Code)
            .Take(MaxAssignments)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(x => Trace(x.Assignment, x.Code, calendar))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupRoleAssignmentView>> ListGroupRoleAssignmentsAsync(CancellationToken ct)
    {
        var rows = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.PrincipalSid != null)
            .Join(db.Roles, a => a.RoleId, r => r.Id, (a, r) => new { a, r.Code })
            .OrderBy(x => x.a.PrincipalSid)
            .ThenBy(x => x.Code)
            .Take(MaxRoles)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var calendar = await RoleValidityZones.LoadAsync(db, DateTime.UnixEpoch, ct).ConfigureAwait(false);

        // ⚠ Область (ФВ-6.14) розбирає ДОМЕН — той самий розбір, що й у
        // профілі: зіпсована область показується порожньою, як і діє.
        return [.. rows.Select(x => new GroupRoleAssignmentView(
            x.a.Id, x.a.RoleId, x.Code, x.a.PrincipalSid!, null, x.a.ValidFrom, x.a.ValidTo,
            Ecr.Application.Security.RoleScopeDto.FromStored(x.a.ScopeJson))
        {
            ValidityZones = calendar.ZonesOf(x.a.ScopeJson),
        })];
    }

    /// <inheritdoc />
    public void AddGroupAssignment(RoleAssignment assignment) => db.RoleAssignments.Add(assignment);

    /// <inheritdoc />
    public Task<RoleAssignment?> FindGroupAssignmentAsync(int assignmentId, CancellationToken ct)
        => db.RoleAssignments.FirstOrDefaultAsync(a => a.Id == assignmentId && a.PrincipalSid != null, ct);

    /// <inheritdoc />
    public void RemoveGroupAssignment(RoleAssignment assignment) => db.RoleAssignments.Remove(assignment);

    /// <summary>Переводить призначення у зріз для діагностики доступу.</summary>
    /// <param name="assignment">Призначення, вичитане з бази.</param>
    /// <param name="roleCode">Код ролі — його називають в аудиті й у грантах.</param>
    /// <param name="calendar">Календар, за яким рахується чинність.</param>
    /// <remarks>
    /// ⛔ Чинність рахує ДОМЕН (<c>RoleAssignment.IsEffectiveOn</c>), а не
    /// копія його умови в запиті (`H-23a`). Помічник існує, щоб цей виклик
    /// стояв у ОДНОМУ місці: два обходи, кожен зі своїм переліком полів,
    /// розійшлися б на першій же правці — і розійшлися б тихо.
    /// </remarks>
    private static Ecr.Application.Security.RoleAssignmentTrace Trace(
        RoleAssignment assignment, string roleCode, Ecr.Application.Security.RoleValidityCalendar calendar)
        => new(
            assignment.RoleId,
            roleCode,
            assignment.PrincipalSid,
            assignment.ValidFrom,
            assignment.ValidTo,
            calendar.IsEffective(assignment));

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FilterUnknownAsync(
        IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);

        var known = await db.Permissions
            .AsNoTracking()
            .Where(p => permissionCodes.Contains(p.Id))
            .Select(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. permissionCodes
            .Distinct(StringComparer.Ordinal)
            .Where(code => !known.Contains(code, StringComparer.Ordinal))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FilterDangerousAsync(
        IReadOnlyList<string> permissionCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);

        return await db.Permissions
            .AsNoTracking()
            .Where(p => p.IsDangerous && permissionCodes.Contains(p.Id))
            .Select(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermissionCatalogItem>> ListPermissionsAsync(CancellationToken ct)
    {
        // ⚠ Межа стоїть навіть тут, де каталог свідомо малий (38 прав
        // сьогодні): «свідомо малий» — властивість поточних даних, а не
        // запиту (правило 6, той самий принцип, що й `MaxRoles` вище).
        var permissions = await db.Permissions
            .AsNoTracking()
            .OrderBy(p => p.Group)
            .ThenBy(p => p.Id)
            .Take(MaxPermissions)
            .Select(p => new { Code = p.Id, p.Group, p.IsDangerous })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. permissions.Select(p => new PermissionCatalogItem(p.Code, p.Group, p.IsDangerous))];
    }

    /// <inheritdoc />
    public async Task<SimulationTargetPrivileges> GetSimulationTargetPrivilegesAsync(
        int userId, DateTime utcNow, CancellationToken ct)
    {
        // ⚠ Роль не фільтрується за IsActive: профіль доступу (`AccessDecisionService.LoadAsync`)
        // бере права й вимкненої ролі, тож і стеля симуляції мусить їх бачити.
        var rows = await (
                from assignment in db.RoleAssignments.AsNoTracking()
                join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                where assignment.UserId == userId
                from permission in db.RolePermissions.AsNoTracking()
                    .Where(rp => rp.RoleId == role.Id
                                 && db.Permissions.Any(p => p.Id == rp.PermissionCode && p.IsDangerous))
                    .Select(rp => rp.PermissionCode)
                    .DefaultIfEmpty()
                select new { Assignment = assignment, role.Code, Permission = permission })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Прострочене не дає нічого; чинне і ще не чинне — рахуються. Чинність — доменним
        // методом (`IsEffectiveOn`), а не копією умови в SQL (`H-23a`).
        var calendar = await RoleValidityZones.LoadAsync(db, utcNow, ct).ConfigureAwait(false);
        var live = rows
            .Where(r => !calendar.IsExpired(r.Assignment))
            .ToList();

        var isBootstrap = live.Exists(r => string.Equals(r.Code, BootstrapAdmin.RoleCode, StringComparison.Ordinal))
                          || await db.Users.AsNoTracking()
                              .AnyAsync(u => u.Id == userId && u.IsBootstrapAdmin, ct)
                              .ConfigureAwait(false);

        return new SimulationTargetPrivileges(
            isBootstrap,
            [.. live
                .Where(r => r.Permission is not null)
                .Select(r => r.Permission!)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)]);
    }

    /// <inheritdoc />
    public async Task<PasswordPolicy> GetPolicyAsync(User user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);

        var policy = user.PasswordPolicyId is { } id
            ? await db.PasswordPolicies.FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false)
            : null;

        policy ??= await db.PasswordPolicies
            .FirstOrDefaultAsync(p => p.Code == DefaultPolicyCode, ct).ConfigureAwait(false);

        // ⛔ Відсутня політика — це НЕ «без обмежень». Порожнє поле не має бути
        // тихим способом вимкнути перевірку довжини пароля.
        return policy ?? new PasswordPolicy(DefaultPolicyCode, minLength: 12, maxFailedAttempts: 5);
    }

    /// <summary>Типова тривалість блокування, коли політика її не задає.</summary>
    /// <remarks>Те саме число, що й у <c>User.RegisterFailedAttempt</c>.</remarks>
    private const int DefaultLockoutMinutes = 15;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Один <c>UPDATE</c>: SQL Server тримає на рядку блокування оновлення,
    /// тож паралельні спроби серіалізуються на ньому і кожна бачить лічильник
    /// попередньої. Маркер паралельності (<c>rowversion</c>) дав би те саме
    /// лише разом із міграцією й повтором на конфлікті.
    ///
    /// ⚠ Праві частини <c>SET</c> читають значення ДО оновлення — тому «новий
    /// лічильник» записано двічі, а не посиланням на щойно присвоєний.
    ///
    /// ⚠ <c>OUTPUT … INTO</c> табличну змінну, а не голий <c>OUTPUT</c>: другий
    /// SQL Server відхиляє на таблиці з тригером, і поява тригера аудиту на
    /// <c>sec.User</c> тихо зламала б вхід.
    /// </remarks>
    public async Task<FailedAttemptOutcome> RegisterFailedAttemptAsync(
        int userId, int maxFailedAttempts, int lockoutMinutes, DateTime utcNow, CancellationToken ct)
    {
        var lockUntil = utcNow.AddMinutes(lockoutMinutes <= 0 ? DefaultLockoutMinutes : lockoutMinutes);

        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = """
                DECLARE @out TABLE (FailedAttempts int NOT NULL, LockedUntil datetime2(3) NULL, LockedNow bit NOT NULL);

                UPDATE sec.[User]
                SET FailedAttempts =
                        CASE WHEN LockedUntil IS NOT NULL AND LockedUntil <= @now THEN 1
                             ELSE FailedAttempts + 1 END,
                    LockedUntil =
                        CASE WHEN LockedUntil IS NOT NULL AND LockedUntil > @now THEN LockedUntil
                             WHEN @max > 0
                                  AND CASE WHEN LockedUntil IS NOT NULL AND LockedUntil <= @now THEN 1
                                           ELSE FailedAttempts + 1 END >= @max
                                  THEN @until
                             ELSE NULL END
                OUTPUT inserted.FailedAttempts,
                       inserted.LockedUntil,
                       CASE WHEN inserted.LockedUntil IS NOT NULL AND inserted.LockedUntil > @now
                                 AND (deleted.LockedUntil IS NULL OR deleted.LockedUntil <= @now)
                            THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
                INTO @out
                WHERE Id = @id;

                SELECT FailedAttempts, LockedUntil, LockedNow FROM @out;
                """;

            Add(command, "@id", System.Data.DbType.Int32, userId);
            Add(command, "@max", System.Data.DbType.Int32, maxFailedAttempts);
            Add(command, "@now", System.Data.DbType.DateTime2, utcNow);
            Add(command, "@until", System.Data.DbType.DateTime2, lockUntil);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // Запису немає (видалили між читанням і спробою) — рахувати нема чого.
                return default;
            }

            return new FailedAttemptOutcome(
                reader.GetInt32(0),
                reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                reader.GetBoolean(2));
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Один <c>UPDATE</c> з умовою у <c>WHERE</c>: рядок тримає блокування оновлення, тож пачка паралельних
    /// резервувань серіалізується, і рівно <paramref name="maxFailedAttempts"/> з них отримують 1 рядок.
    /// ⚠ Праві частини <c>SET</c> читають значення ДО оновлення; минуле блокування скидає лічильник
    /// (так само, як <see cref="RegisterFailedAttemptAsync"/>). Рівність із доменним
    /// <c>User.TryReserveAttempt</c> тримає <c>FailedAttemptAtomicTests</c>.
    /// </remarks>
    public async Task<bool> TryReserveAttemptAsync(int userId, int maxFailedAttempts, DateTime utcNow, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = """
                UPDATE sec.[User]
                SET FailedAttempts =
                        CASE WHEN LockedUntil IS NOT NULL AND LockedUntil <= @now THEN 1
                             ELSE FailedAttempts + 1 END,
                    LockedUntil =
                        CASE WHEN LockedUntil IS NOT NULL AND LockedUntil <= @now THEN NULL
                             ELSE LockedUntil END
                WHERE Id = @id
                  AND (LockedUntil IS NULL OR LockedUntil <= @now)
                  AND (@max <= 0
                       OR CASE WHEN LockedUntil IS NOT NULL AND LockedUntil <= @now THEN 0
                               ELSE FailedAttempts END < @max);
                """;
            Add(command, "@id", System.Data.DbType.Int32, userId);
            Add(command, "@max", System.Data.DbType.Int32, maxFailedAttempts);
            Add(command, "@now", System.Data.DbType.DateTime2, utcNow);

            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Один <c>UPDATE</c> з умовою у <c>WHERE</c> — як <see cref="TryReserveAttemptAsync"/>: пачка паралельних
    /// запитів серіалізується на рядку, і «так» отримують не більше <c>ceiling − FailedAttempts</c> з них.
    /// Рівність із доменним <c>User.TryReserveLockedAttempt</c> тримає <c>FailedAttemptAtomicTests</c>.
    /// </remarks>
    public async Task<bool> TryReserveLockedAttemptAsync(int userId, int ceiling, DateTime utcNow, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = """
                UPDATE sec.[User]
                SET FailedAttempts = FailedAttempts + 1
                WHERE Id = @id
                  AND LockedUntil > @now
                  AND FailedAttempts < @ceiling;
                """;
            Add(command, "@id", System.Data.DbType.Int32, userId);
            Add(command, "@ceiling", System.Data.DbType.Int32, ceiling);
            Add(command, "@now", System.Data.DbType.DateTime2, utcNow);

            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Лічильник НЕ чіпається — його вже збільшило <see cref="TryReserveAttemptAsync"/>; тут лише блокування,
    /// коли бюджет вичерпано. <c>OUTPUT … INTO</c> — з тієї самої причини, що в
    /// <see cref="RegisterFailedAttemptAsync"/> (тригер на <c>sec.User</c>).
    /// </remarks>
    public async Task<FailedAttemptOutcome> RegisterReservedFailureAsync(
        int userId, int maxFailedAttempts, int lockoutMinutes, DateTime utcNow, CancellationToken ct)
    {
        var lockUntil = utcNow.AddMinutes(lockoutMinutes <= 0 ? DefaultLockoutMinutes : lockoutMinutes);

        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = """
                DECLARE @out TABLE (FailedAttempts int NOT NULL, LockedUntil datetime2(3) NULL, LockedNow bit NOT NULL);

                UPDATE sec.[User]
                SET LockedUntil =
                        CASE WHEN @max > 0 AND FailedAttempts >= @max
                                  AND (LockedUntil IS NULL OR LockedUntil <= @now)
                             THEN @until
                             ELSE LockedUntil END
                OUTPUT inserted.FailedAttempts,
                       inserted.LockedUntil,
                       CASE WHEN inserted.LockedUntil IS NOT NULL AND inserted.LockedUntil > @now
                                 AND (deleted.LockedUntil IS NULL OR deleted.LockedUntil <= @now)
                            THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
                INTO @out
                WHERE Id = @id;

                SELECT FailedAttempts, LockedUntil, LockedNow FROM @out;
                """;

            Add(command, "@id", System.Data.DbType.Int32, userId);
            Add(command, "@max", System.Data.DbType.Int32, maxFailedAttempts);
            Add(command, "@now", System.Data.DbType.DateTime2, utcNow);
            Add(command, "@until", System.Data.DbType.DateTime2, lockUntil);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return default;
            }

            return new FailedAttemptOutcome(
                reader.GetInt32(0),
                reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                reader.GetBoolean(2));
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryCorrectUnconfirmedWindowsSidAsync(
        int userId, string windowsSid, string securityStamp, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = """
                UPDATE sec.[User]
                SET WindowsSid = @sid, SecurityStamp = @stamp
                WHERE Id = @id AND Provider = @windows AND LastSignInAt IS NULL;
                """;
            Add(command, "@id", System.Data.DbType.Int32, userId);
            Add(command, "@sid", System.Data.DbType.String, windowsSid);
            Add(command, "@stamp", System.Data.DbType.String, securityStamp);
            Add(command, "@windows", System.Data.DbType.Byte, (byte)AuthProvider.Windows);

            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryApplyDirectoryEmailAsync(int userId, string email, CancellationToken ct)
    {
        // Умова — те саме правило, що User.AcceptsDirectoryEmail, але на рядку в БД у момент запису (огляд #1289):
        // правка адміністратора, що встигла між читанням і відповіддю AD, лишається. Порівняння — за колацією бази
        // (без регістру), як і OrdinalIgnoreCase у сутності.
        var changed = await db.Users
            .Where(u => u.Id == userId
                        && (u.EmailFromDirectory == true
                            || ((u.Email == null || u.Email.Trim() == "") && u.EmailFromDirectory == null))
                        && (u.Email == null || u.Email != email))
            .ExecuteUpdateAsync(
                set => set.SetProperty(u => u.Email, email).SetProperty(u => u.EmailFromDirectory, true), ct)
            .ConfigureAwait(false);

        return changed == 1;
    }
    /// <inheritdoc />
    public async Task<bool> TryRegisterSuccessfulLoginAsync(int userId, DateTime utcNow, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = """
                UPDATE sec.[User]
                SET FailedAttempts = 0, LockedUntil = NULL, LastSignInAt = @now
                WHERE Id = @id AND (LockedUntil IS NULL OR LockedUntil <= @now);
                """;
            Add(command, "@id", System.Data.DbType.Int32, userId);
            Add(command, "@now", System.Data.DbType.DateTime2, utcNow);

            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Типізований параметр команди.</summary>
    private static void Add(System.Data.Common.DbCommand command, string name, System.Data.DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
