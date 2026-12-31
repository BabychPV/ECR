using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// Реалізація <see cref="IAccessDecisionService"/>: поєднує RBAC, стан періоду,
/// правила періодів шаблону, статус документа і структурні обмеження.
/// </summary>
/// <remarks>
/// Повертає **причину**, а не <c>bool</c>: користувач має розуміти, чому
/// комірка сіра, інакше він піде до адміністратора, а той — до розробника.
/// </remarks>
public sealed class AccessDecisionService(
    EcrDbContext db,
    IMetadataCache metadata,
    Caching.AccessProfileCache profileCache,
    IClock clock,
    Application.Common.ICurrentUser currentUser,
    Application.Ports.IWorkflowStore workflow,
    Application.Ports.IMonthColumnRouter? monthRouter = null,
    AdminBypassJournal? bypassJournal = null,
    Application.Ports.IProjectWindowDefaults? windowDefaults = null,
    Application.Ports.IProjectWindowResolver? windowResolver = null,
    Application.Ports.ICellSourceCatalog? cellSources = null) : IAccessDecisionService
{
    // ✎ D-603: прив'язки комірок до PI (`CellIsSourced`) — з кешу похідних версії; `null` (тести будують службу напряму)
    // — прив'язок немає, поведінка до D-603.
    // ✎ project-window (етап 2): вікно проєкту — лише через резолвер; системне типове читається лише для проєкту, що
    // його успадковує, і з кешу вузла (0 нових звернень на шляху правки — храповик PatchCellsQueryCountTests).
    // `null` (тести будують службу напряму) — вбудований резолвер і типове 45.
    // ⚠ Q-17: `monthRouter` необов'язковий (тести будують службу напряму); `null` або вимкнений прапор
    // `Collection:MonthColumnRouting` = річних рішень немає, поведінка до Q-17.
    /// <summary>
    /// Розрахунок стану періоду для рішень (F-08). Без стану, тому один на
    /// тип: параметр конструктора зачепив би кожне місце, що створює службу.
    /// </summary>
    private static readonly Domain.Services.PeriodStateCalculator PeriodStates = new();

    /// <summary>✎ project-window: системне типове — лише коли проєкт його успадковує (власне число — без звернень).</summary>
    private ValueTask<int> SystemDefaultForAsync(int? ownOffsetDays, CancellationToken ct)
        => ownOffsetDays is null
            ? Application.Projects.ProjectWindowResolution.SystemOffsetDaysAsync(windowDefaults, ct)
            : ValueTask.FromResult(Application.Ports.ProjectWindowSettings.DefaultOffsetDays);

    /// <summary>✎ project-window: річне вікно проєкту через резолвер (єдине місце арифметики вікна).</summary>
    private async ValueTask<Domain.Services.YearGraceWindow?> GraceAsync(
        DateOnly periodStart, DateOnly periodEnd, int? ownOffsetDays, string timeZoneId, CancellationToken ct)
        => (await Application.Projects.ProjectWindowResolution.ResolveAsync(
                windowResolver,
                windowDefaults,
                new Application.Ports.ProjectWindowFacts(periodStart, periodEnd, ownOffsetDays, timeZoneId),
                ct).ConfigureAwait(false)).PeriodGrace;

    /// <inheritdoc />
    public async Task<AccessProfile> BuildProfileAsync(int userId, CancellationToken ct)
    {
        // ⛔ D-443 debt (кеш на кількох вузлах): ознака «учасник документа» читається ТУТ, на кожен запит, у тому
        // самому зверненні, що й штамп (підзапит EXISTS по IX_EditAssignmentRecipient_User, 0 нових звернень), і
        // входить у ключ кешу — як ревізія групових призначень (`GroupsFingerprintAsync`). Доти вона рахувалась лише
        // при побудові профілю: надання, видане на ІНШОМУ вузлі, скидало кеш лише там (`InvalidateUser` — пам'ять
        // процесу), і тут новий учасник не бачив документа до сплину профілю (до 60 хв). Тепер перший же запит після
        // коміту надання (чи зняття останнього) адресує інший запис кешу — на кожному вузлі, без спільного лічильника.
        // ⛔ AN-138: рядки призначень (для відбитка вмісту) читаються В ТОМУ САМОМУ зверненні — жодного додаткового запиту.
        var groupSids = GroupSidsFor(userId);
        var (dayBefore, dayAfter) = DaysAroundNow();
        var account = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.SecurityStamp,
                u.IsActive,
                Participates = db.EditAssignmentRecipients.Any(r => r.UserId == u.Id),

                // F384: only who has an entry about now pays for reading it (WithStandInsAsync).
                StandsIn = db.OwnerStandIns.Any(
                    s => s.StandInUserId == u.Id && s.EndedAt == null && s.FirstDay <= dayAfter && s.LastDay >= dayBefore),
                Rows = db.RoleAssignments
                    .Where(a => a.UserId == userId || (a.PrincipalSid != null && groupSids.Contains(a.PrincipalSid)))
                    .OrderByDescending(a => a.Id)
                    .Select(x => new AssignmentRow(x.Id, x.RoleId, x.UserId, x.PrincipalSid, x.ScopeJson, x.ValidFrom, x.ValidTo))
                    .ToList(),

                // ✎ P-1129-ACCESS: проєкти режиму власника — у тому самому зверненні, що й штамп (одиниці рядків); набір іде
                // в ключ кешу, тож перемикання режиму діє з наступного запиту на будь-якому вузлі без скидання сесій.
                OwnerScoped = db.Projects
                    .Where(p => p.DocumentAccessMode == DocumentAccessMode.OwnerScoped)
                    .OrderBy(p => p.Id)
                    .Select(p => p.Id)
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (account is null || !account.IsActive)
        {
            // Вимкнений запис не має «профілю без прав»: порожній профіль
            // виглядав би як звичайний користувач без грантів, а це різні речі
            // і в UI, і в журналі.
            throw new AccessDeniedException(
                "ECR-AUTH-0401", "The account does not exist or is disabled.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.accountDisabled" });
        }

        // Ключ кешу — користувач + штамп + відбиток груп: зміна ролей крутить
        // штамп, тому старий запис просто перестає адресуватися (ФВ-6.7); а
        // відбиток груп рахується ТУТ, ОДИН раз, і йде ОДНОЧАСНО в реальний
        // ключ `IMemoryCache` (`GetOrCreateAsync`) і в `LoadAsync` — щоб ключ,
        // за яким запис кладеться, і ключ, під яким `AccessProfile` сам себе
        // описує (`CacheKey`), не могли розійтися (`Q-187`).
        var groupsFingerprint = await GroupsFingerprintAsync(groupSids, ct).ConfigureAwait(false);

        // ⚠ Ознака учасника — у ТОЙ САМИЙ третій компонент ключа, що й відбиток груп: і ключ `IMemoryCache`, і
        // `AccessProfile.CacheKey` будуються з одного рядка (`Q-187`), а профіль — саме з цього значення ознаки.
        var participates = account.Participates;

        // ⛔ AN-138: відбиток вмісту рядків призначень (ScopeJson, межі дії) — у той самий третій компонент ключа.
        // Лічильники/Id вище не бачать прямої SQL-правки наявного рядка; без цього застарілі межі жили до TTL.
        var calendar = await CalendarAsync(account.Rows.Any(r => r.ValidFrom is not null || r.ValidTo is not null), ct).ConfigureAwait(false);
        var assignmentsFingerprint = AssignmentRowsFingerprint(account.Rows, calendar);
        var ownerScoped = account.OwnerScoped.ToHashSet();
        var cacheVariant = OwnerScopedKeyed(
            ParticipationKeyed(groupsFingerprint + assignmentsFingerprint, participates), ownerScoped);

        var profile = await profileCache
            .GetOrCreateAsync(
                userId, account.SecurityStamp, cacheVariant,
                token => LoadAsync(userId, account.SecurityStamp, groupSids, cacheVariant, participates, ownerScoped, known: null, token), ct)
            .ConfigureAwait(false);

        // ⛔ Право запису інтеграції — ПОВЕРХ кешованого профілю, на кожен
        // виклик, і лише коли профіль будується для самого автора задачі
        // інтеграції. У кеш (`LoadAsync`) воно не потрапляє ніколи: ключ кешу —
        // `userId`, і прапорець усередині нього означав би, що той, хто першим
        // зігрів кеш (HTTP-запит чи задача), визначає права іншого.
        if (currentUser.IsIntegrationJob && currentUser.UserId == userId)
        {
            return IntegrationWriter(profile);
        }

        var full = await AdministratorAsync(profile, ct).ConfigureAwait(false);
        return account.StandsIn ? (await WithStandInsAsync([full], ct).ConfigureAwait(false))[0] : full;
    }

    /// <summary>
    /// The days it may be now in any time zone. An entry of a person in place of an owner runs by the days of its project, so the
    /// statement about the person asks for these and <see cref="WithStandInsAsync"/> for the exact day.
    /// </summary>
    private (DateOnly Before, DateOnly After) DaysAroundNow()
    {
        var day = DateOnly.FromDateTime(clock.UtcNow);
        return (day.AddDays(-1), day.AddDays(1));
    }

    /// <summary>
    /// F384: the same people with the entries by which they work today in place of owners. ⛔ Over the cached profiles and for every
    /// request: an entry that was ended, and a right that the owner lost, stop at the next request on every node.
    /// </summary>
    /// <param name="people">Profiles of people who have an entry about now.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Profiles in the same order.</returns>
    /// <remarks>
    /// Two statements for any number of people, entries and documents, and one more for the time zones when an owner has a role with dates. The profile of
    /// an owner is the one the owner gets, from the same cache (its first building reads the roles of that owner), except for roles by Windows groups: the
    /// server knows the groups only of the person who is signed in.
    /// </remarks>
    private async Task<IReadOnlyList<AccessProfile>> WithStandInsAsync(List<AccessProfile> people, CancellationToken ct)
    {
        var ids = people.Select(p => p.UserId).ToList();
        var (dayBefore, dayAfter) = DaysAroundNow();
        var found = await (from s in db.OwnerStandIns.AsNoTracking()
                           join p in db.Projects on s.ProjectId equals p.Id
                           join o in db.Users on s.OwnerUserId equals o.Id
                           where ids.Contains(s.StandInUserId) && s.EndedAt == null && s.FirstDay <= dayAfter && s.LastDay >= dayBefore
                                 && p.DocumentAccessMode == DocumentAccessMode.OwnerScoped && o.IsActive
                           orderby s.Id
                           select new
                           {
                               s.Id, s.ProjectId, s.OwnerUserId, s.StandInUserId, s.FirstDay, s.LastDay, s.AllDocuments, s.MayApprove, s.RowVersion,
                               p.TimeZoneId, p.Status, o.SecurityStamp,
                               Participates = db.EditAssignmentRecipients.Any(r => r.UserId == o.Id),
                               Rows = db.RoleAssignments
                                   .Where(a => a.UserId == o.Id)
                                   .OrderByDescending(a => a.Id)
                                   .Select(x => new AssignmentRow(x.Id, x.RoleId, x.UserId, x.PrincipalSid, x.ScopeJson, x.ValidFrom, x.ValidTo))
                                   .ToList(),
                           })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var days = new RoleValidityCalendar(
            clock.UtcNow, [.. found.DistinctBy(e => e.ProjectId).Select(e => new RoleValidityProject(e.ProjectId, e.TimeZoneId, e.Status))]);
        var inForce = found.FindAll(e => days.TodayIn(e.ProjectId) is var today && e.FirstDay <= today && today <= e.LastDay);
        if (inForce.Count == 0)
        {
            return people;
        }

        var chosen = inForce.FindAll(e => !e.AllDocuments).ConvertAll(e => e.Id);
        var documents = chosen.Count == 0
            ? []
            : (await db.OwnerStandInDocuments.AsNoTracking()
                .Where(d => chosen.Contains(d.StandInId))
                .Select(d => new { d.StandInId, d.DocumentId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(d => d.StandInId)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<long>)g.Select(d => d.DocumentId).ToHashSet());

        var ownerScoped = people[0].OwnerScopedProjectIds;
        var owners = new Dictionary<int, AccessProfile>();
        var dated = inForce.Exists(e => e.Rows.Exists(r => r.ValidFrom is not null || r.ValidTo is not null));
        var calendar = await CalendarAsync(dated, ct).ConfigureAwait(false);
        foreach (var e in inForce)
        {
            if (owners.ContainsKey(e.OwnerUserId))
            {
                continue;
            }

            // The key the owner's own profile has without groups (BuildProfilesAsync).
            var variant = OwnerScopedKeyed(ParticipationKeyed(AssignmentRowsFingerprint(e.Rows, calendar), e.Participates), ownerScoped);
            var owner = await profileCache
                .GetOrCreateAsync(
                    e.OwnerUserId, e.SecurityStamp, variant,
                    token => LoadAsync(e.OwnerUserId, e.SecurityStamp, [], variant, e.Participates, ownerScoped, dated ? calendar : null, token), ct)
                .ConfigureAwait(false);
            owners[e.OwnerUserId] = await AdministratorAsync(owner, ct).ConfigureAwait(false);
        }

        var entries = inForce.ToLookup(
            e => e.StandInUserId,
            e => new StandInRight(
                e.Id, Convert.ToHexString(e.RowVersion), e.ProjectId, e.OwnerUserId,
                e.AllDocuments ? null : documents.GetValueOrDefault(e.Id) ?? new HashSet<long>(), e.MayApprove, e.LastDay, owners[e.OwnerUserId]));
        return [.. people.Select(p => p.WithStandIns([.. entries[p.UserId]]))];
    }

    /// <summary>
    /// ✎ AC-45: профіль адміністратора всього на цей запит — з усіма проєктами й журналом обходів (лише власний профіль
    /// автора дії). Решті — той самий об'єкт, без жодного звернення до бази.
    /// </summary>
    private async Task<AccessProfile> AdministratorAsync(AccessProfile profile, CancellationToken ct)
    {
        if (!profile.AdministersAll)
        {
            return profile;
        }

        var projects = await db.Projects
            .AsNoTracking()
            .OrderByDescending(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return profile.ForAdministrator(
            projects.ToHashSet(), currentUser.UserId == profile.UserId && !currentUser.IsIntegrationJob ? bypassJournal : null);
    }

    /// <summary>Профіль автора задачі інтеграції поверх його звичайного профілю.</summary>
    /// <param name="own">Звичайний (кешований) профіль технічного запису.</param>
    /// <remarks>
    /// ⚠ Новий об'єкт, а не зміна кешованого: кешований спільний для всіх
    /// викликів цього <c>userId</c>.
    ///
    /// ⚠ Від звичайного профілю лишаються лише ЗАБОРОНИ (<c>IsDeny</c>) — ними
    /// адміністратор вимикає запис збору в конкретний проєкт. Гранти, ролі й
    /// функціональні права — порожні: у задачі інтеграції права визначає
    /// контекст, а не те, що комусь спало на думку призначити технічному
    /// запису (саме так тест «Аналізу» тимчасово давав йому `Write`).
    ///
    /// ⚠ Окремий <c>CacheKey</c> — щоб жоден споживач, що колись закешує щось
    /// за ключем профілю, не змішав два профілі того самого запису.
    /// </remarks>
    private static AccessProfile IntegrationWriter(AccessProfile own)
        => new()
        {
            CacheKey = own.CacheKey + "|integration-job",
            UserId = own.UserId,
            SecurityStamp = own.SecurityStamp,
            Permissions = new HashSet<string>(StringComparer.Ordinal),
            Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
            // ⛔ AC-45: саме ОГОЛОШЕНІ: у технічного запису з правом адміністратора `Denies` порожні, а запис збору вони тримають.
            Denies = own.DeclaredDenies,
            RoleIds = new HashSet<int>(),
            UnscopedRoleIds = new HashSet<int>(),

            // ⚠ Заборони ролей з областю дії (ФВ-6.14) лишаються в своїх
            // проєктах; гранти й ролі — порожні з тієї ж причини, що вище.
            Scoped = own.DeclaredScoped.ToDictionary(
                s => s.Key,
                s => s.Value with
                {
                    Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
                    RoleIds = new HashSet<int>(),
                    Permissions = new HashSet<string>(StringComparer.Ordinal),

                    // ⚠ D-214: заборони звужених ролей — у своїх аркушах і періодах.
                    Narrowed = [.. s.Value.Narrowed.Select(l => l with
                    {
                        Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
                        RoleIds = new HashSet<int>(),
                        Permissions = new HashSet<string>(StringComparer.Ordinal),
                        ApprovesAny = false,
                        ActsAsDeputy = false,
                    })],
                }),
            IsIntegrationWriter = true,

            // ⚠ Режим власника інтеграції не стосується (`EditRules.Effective`: запис збору — до правила власника), але
            // множина лишається від профілю: «забув» = Legacy = дозвіл, тож порожньою вона не підміняється.
            OwnerScopedProjectIds = own.OwnerScopedProjectIds,
        };

    /// <summary>Відбиток груп сесії РАЗОМ із ревізією призначень на них.</summary>
    /// <remarks>
    /// ⛔ Відкликання ролі в групи мусить діяти негайно, а штамп крутити нема
    /// кому: членів групи система поіменно не знає. Тому в ключ кешу входить
    /// ще й ревізія — кількість і найбільший Id призначень на SID цієї сесії.
    /// Id — IDENTITY, тож будь-яке додавання чи відкликання міняє пару, і
    /// запис зі старими правами перестає адресуватися на НАСТУПНОМУ запиті —
    /// на кожному інстансі, без спільного лічильника в пам'яті.
    ///
    /// ⛔ Те саме — для ГРАНТІВ ролей, отриманих через групу. Заміна грантів
    /// ролі крутить штамп лише прямим носіям (<c>RotateStampsForRoleAsync</c>):
    /// член групи зберігав би знятий грант до сплину профілю (30 хв). Тому в
    /// ревізію входять ще кількість і найбільший Id рядків
    /// <c>sec.ResourceGrant</c> цих ролей. <c>ReplaceGrantsAsync</c> видаляє й
    /// вставляє, а Id — IDENTITY: вставка піднімає максимум, видалення без
    /// вставки зменшує кількість — пара міняється за будь-якої зміни.
    ///
    /// ⚠ Ціна — ОДИН запит на запит сесії з групами (призначення й гранти
    /// разом, підзапитом); сесія без груп не платить нічого.
    /// </remarks>
    private async Task<string> GroupsFingerprintAsync(IReadOnlyList<string> groupSids, CancellationToken ct)
    {
        if (groupSids.Count == 0)
        {
            return string.Empty;
        }

        // The same assignments as in `LoadAsync`, all of them: the revision describes exactly what the profile is built of.
        var assignments = db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.PrincipalSid != null && groupSids.Contains(a.PrincipalSid));

        var grants = db.ResourceGrants
            .AsNoTracking()
            .Where(g => assignments.Any(a => a.RoleId == g.RoleId));

        var revision = await assignments
            .GroupBy(_ => 1)
            .Select(set => new
            {
                Assignments = set.Count(),
                LastAssignment = set.Max(a => a.Id),
                Grants = grants.Count(),
                LastGrant = grants.Max(g => (int?)g.Id) ?? 0,
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (revision is null)
        {
            return $"{Fingerprint(groupSids)}.0.0.0.0";
        }

        // ⛔ (v) 08.11: права ВЛАСНОЇ ролі тепер правляться (`ReplaceRolePermissionsHandler`). Штамп крутиться лише
        // прямим носіям; член групи зберігав би зняте право до сплину профілю. Тому в ревізію входить і відбиток
        // НАБОРУ прав ролей цих груп: ключ `sec.RolePermission` — (RoleId, PermissionCode), IDENTITY немає, тож
        // хешується сам вміст (рядків — одиниці-десятки на роль).
        var permissionRows = await db.RolePermissions
            .AsNoTracking()
            .Where(rp => assignments.Any(a => a.RoleId == rp.RoleId))
            .Select(rp => new { rp.RoleId, rp.PermissionCode })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⚠ Коди прав — службові ідентифікатори каталогу (не колонки й не значення комірок), у текст відмови не йдуть.
        var permissionText = new System.Text.StringBuilder();
        foreach (var rp in permissionRows.OrderBy(x => x.RoleId).ThenBy(x => x.PermissionCode, StringComparer.Ordinal))
        {
            permissionText.Append(rp.RoleId.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(rp.PermissionCode).Append('\n');
        }

        var permissionHash = System.Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(permissionText.ToString())))[..16];

        return $"{Fingerprint(groupSids)}.{revision.Assignments}.{revision.LastAssignment}.{revision.Grants}.{revision.LastGrant}.{permissionHash}";
    }

    /// <summary>
    /// P-1201-LIMITS: календар строків ролей (північ проєкту області / майданчика). Пояси читаються ЛИШЕ коли є бодай одне
    /// строкове призначення — решта профілів не платить жодним запитом.
    /// </summary>
    private Task<RoleValidityCalendar> CalendarAsync(bool dated, CancellationToken ct)
        => dated
            ? RoleValidityZones.LoadAsync(db, clock.UtcNow, ct)
            : Task.FromResult(RoleValidityCalendar.Utc(clock.UtcNow));

    private static bool HasDates(RoleAssignment assignment) => assignment.ValidFrom is not null || assignment.ValidTo is not null;

    /// <summary>Рядок призначення для відбитка вмісту (AN-138).</summary>
    private sealed record AssignmentRow(
        int Id, int RoleId, int? UserId, string? PrincipalSid, string? ScopeJson, DateOnly? ValidFrom, DateOnly? ValidTo);

    /// <summary>Відбиток ВМІСТУ рядків призначень, з яких будується профіль (AN-138).</summary>
    /// <remarks>
    /// ⛔ Чому не <c>CHECKSUM_AGG</c>: той слабкий (XOR 32-бітних хешів, колізії тривіальні, а колізія тут =
    /// застарілі права — небезпека, не незручність). Рядків — одиниці (вузькі, ті самі, що читає <see cref="LoadAsync"/>), тому SHA-256 рахується в застосунку: сталий між
    /// вузлами, без схеми/міграції/SQL-функцій, 128 біт у ключі. Хешуються Id, роль, субʼєкт, ScopeJson,
    /// ValidFrom/ValidTo; вставка/видалення рядка змінює набір. Один індексований запит (без груп — по UserId).
    /// ✎ P-1201-OWNER-REOPEN (AC-5): ПЕРЕХІД часу теж покрито — доба (місцева, та сама, що в <see cref="AssembleProfileAsync"/>) входить
    /// у ключ, щойно є бодай одне строкове призначення: підміна починає й перестає діяти з першого запиту нової доби,
    /// без повторного входу й без чекання TTL (доти — до 60 хв). Профіль без строкових призначень не перебудовується.
    /// </remarks>
    private static string AssignmentRowsFingerprint(IReadOnlyList<AssignmentRow> rows, RoleValidityCalendar calendar)
    {
        var text = new System.Text.StringBuilder();
        foreach (var r in rows.Where(r => r.ValidFrom is not null || r.ValidTo is not null))
        {
            // P-1201-LIMITS: доба кожного проєкту області строкового призначення; без області (чи зіпсована) — майданчика.
            foreach (var day in RoleAssignmentScopeProjects(r.ScopeJson) is { Count: > 0 } projects
                         ? projects.Select(calendar.TodayIn)
                         : [calendar.SiteToday])
            {
                text.Append(day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).Append('\u001d');
            }
        }

        foreach (var r in rows)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"{r.Id}\u001f{r.RoleId}\u001f{r.UserId}\u001f")
                .Append(r.PrincipalSid is null ? "N" : "V" + r.PrincipalSid).Append('\u001f')
                .Append(r.ScopeJson is null ? "N" : "V" + r.ScopeJson).Append('\u001f')
                .Append(r.ValidFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "N").Append('\u001f')
                .Append(r.ValidTo?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "N")
                .Append('\u001e');
        }

        return "|a" + System.Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    /// <summary>Проєкти збереженої області; <c>null</c> — області немає або вона зіпсована.</summary>
    private static IReadOnlyList<int>? RoleAssignmentScopeProjects(string? scopeJson)
        => scopeJson is null ? null : RoleAssignmentScope.TryParse(scopeJson)?.ProjectIds;

    /// <summary>
    /// Третій компонент ключа кешу профілю: відбиток груп плюс ознака учасника документа (D-443 debt).
    /// </summary>
    /// <param name="groupsFingerprint">Відбиток груп із ревізією (<see cref="GroupsFingerprintAsync"/>).</param>
    /// <param name="participates">Чи має користувач бодай один рядок виконавця передачі/надання.</param>
    /// <remarks>
    /// ⚠ Без учасника — рядок відбитку БЕЗ змін: ключі наявних профілів не зсуваються, а «так» і «ні» не можуть
    /// дати однаковий ключ (суфікс містить `|`, якого в шістнадцятковому відбитку груп немає).
    /// </remarks>
    private static string ParticipationKeyed(string groupsFingerprint, bool participates)
        => participates ? groupsFingerprint + "|participant" : groupsFingerprint;

    /// <summary>
    /// ✎ P-1129-ACCESS: набір проєктів режиму власника — у той самий третій компонент ключа кешу (порожній — ключ без
    /// змін, тож наявні записи не зсуваються).
    /// </summary>
    private static string OwnerScopedKeyed(string variant, IReadOnlySet<int> ownerScoped)
        => ownerScoped.Count == 0
            ? variant
            : variant + "|o" + string.Join(',', ownerScoped.Order().Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>✎ P-1129-ACCESS: проєкти режиму власника одним запитом (пакетний шлях профілів).</summary>
    private async Task<IReadOnlySet<int>> OwnerScopedProjectsAsync(CancellationToken ct)
        => (await db.Projects
                .AsNoTracking()
                .Where(p => p.DocumentAccessMode == DocumentAccessMode.OwnerScoped)
                .Select(p => p.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();

    /// <inheritdoc />
    public Task InvalidateProfileAsync(int userId, CancellationToken ct)
    {
        // ⚠ Скидаються ВСІ записи користувача за будь-якого штампа й відбитку
        // груп. Раніше ціль обчислювалась як ключ із відбитком ПОТОЧНОЇ сесії
        // (`GroupSidsFor`): для чужого користувача це порожній відбиток, і
        // реальний запис (з групами) лишався б у кеші до TTL (60 хв,
        // `Cache:AccessProfileSlidingMinutes`).
        profileCache.InvalidateUser(userId);
        return Task.CompletedTask;
    }

    /// <summary>Групи, з якими будується профіль користувача <paramref name="userId"/>.</summary>
    /// <remarks>
    /// ⚠ Групи беруться З ТОКЕНА поточної сесії (ФВ-6.15a), і лише тоді, коли
    /// профіль будується для НЕЇ САМОЇ. Для чужого користувача — перегляд
    /// адміністратором, симуляція — токена в нас немає, і взяти чужі групи зі
    /// своєї сесії означало б показати не ті права (`P-02`).
    /// </remarks>
    private IReadOnlyList<string> GroupSidsFor(int userId)
        => userId == currentUser.UserId ? currentUser.GroupSids : [];

    /// <summary>
    /// Сталий відбиток набору груп.
    /// </summary>
    /// <remarks>
    /// ⛔ SHA-256, а не <c>GetHashCode</c>: той рандомізований на кожен запуск
    /// процесу, і ключ кешу мінявся б після кожного перезапуску — профіль
    /// перебудовувався б щоразу, а два інстанси не бачили б кешу один одного.
    /// </remarks>
    private static string Fingerprint(IReadOnlyList<string> groupSids)
    {
        if (groupSids.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join('|', groupSids.OrderBy(s => s, StringComparer.Ordinal));

        return System.Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(joined)))[..16];
    }

    /// <summary>Збирає профіль із бази. Викликається лише при промаху кешу.</summary>
    /// <param name="userId">Користувач, для якого будується профіль.</param>
    /// <param name="securityStamp">Його поточний штамп безпеки.</param>
    /// <param name="groupSids">
    /// Групи, з якими рахувати профіль — вважай <see cref="GroupSidsFor"/>
    /// єдиним місцем, що вирішує, чи вони тут є (`Q-187`): рахувати їх ще раз
    /// тут означало б друге формулювання того самого правила поруч із
    /// ключем кешу, який на ньому й тримається.
    /// </param>
    /// <param name="groupsFingerprint">Той самий третій компонент ключа, під яким запис ляже в кеш.</param>
    /// <param name="participates">
    /// Ознака учасника, прочитана разом зі штампом (<see cref="BuildProfileAsync"/>) — та сама, що в ключі кешу.
    /// </param>
    /// <param name="ownerScoped">✎ P-1129-ACCESS: проєкти режиму власника — той самий набір, що в ключі кешу.</param>
    /// <param name="known">The days of the projects, when the caller has read them; <c>null</c> - read here if a role has dates.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<AccessProfile> LoadAsync(
        int userId, string securityStamp, IReadOnlyList<string> groupSids, string groupsFingerprint,
        bool participates, IReadOnlySet<int> ownerScoped, RoleValidityCalendar? known, CancellationToken ct)
    {
        // ✎ P-1201-LIMITS (людина 01.12; замінює `D2-78` «доба — UTC»): дати діють за місцевою північчю — поясу проєкту області,
        // для ролі на всі проєкти — поясу майданчика (`RoleValidityCalendar`). Профіль один на всі проєкти, тож область з
        // кількох поясів звужується до проєктів, де доба ще триває, а доби входять у ключ кешу.
        //
        // ⚠ Строкові призначення враховуються тут, а не «десь у перевірці»:
        // підміна на час відпустки має закінчитися сама, інакше її доводиться
        // знімати руками — а того, хто мав би зняти, саме й немає на місці.
        // ⛔ Межі дії перевіряє ДОМЕН (`RoleAssignment.IsEffectiveOn` через календар), а не
        // копія його умови в запиті (`H-23a`). Умова тут стояла дослівно та
        // сама, і саме тому це було небезпечно: два формулювання одного
        // правила збігаються рівно до першої правки одного з них, а
        // розійшовшись, не ламають нічого — просто хтось зберігає права після
        // закінчення підміни. Доменний метод був при цьому без викликача:
        // покритий тестом і недосяжний.
        //
        // ⚠ Ціна — вибірка призначень замість самих ролей. Призначень на
        // людину одиниці (свої плюс групові), тож у бюджет профілю це не
        // втручається; стеля нижче захищає від зіпсованих даних, а не від
        // нормального навантаження.
        var assignments = await db.RoleAssignments
            .AsNoTracking()
            .Where(a => a.UserId == userId || (a.PrincipalSid != null && groupSids.Contains(a.PrincipalSid)))
            // ⛔ No limit: a role left out may be the one that denies, and the resource it closes would open.
            .OrderByDescending(a => a.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var calendar = known ?? await CalendarAsync(assignments.Exists(HasDates), ct).ConfigureAwait(false);

        return await AssembleProfileAsync(
                userId, securityStamp, groupsFingerprint, participates, ownerScoped, assignments, calendar, null, null, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Рядок функціонального права ролі (проєкція `sec.RolePermission`).</summary>
    private sealed record PermissionRow(int RoleId, string PermissionCode);

    /// <summary>Рядок гранта ролі (проєкція `sec.ResourceGrant`).</summary>
    private sealed record GrantRow(int RoleId, ResourceKind ResourceKind, int ResourceId, GrantLevel Level, bool IsDeny);

    /// <summary>
    /// Збирає профіль із призначень користувача. ОДНЕ місце побудови і для поштучного (<see cref="LoadAsync"/>), і для
    /// пакетного (<see cref="BuildProfilesAsync"/>) шляхів: пакетний лише наперед читає права й гранти ВСІХ ролей одним запитом.
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="securityStamp">Штамп безпеки.</param>
    /// <param name="groupsFingerprint">Третій компонент ключа кешу.</param>
    /// <param name="participates">Ознака учасника документа.</param>
    /// <param name="ownerScoped">✎ P-1129-ACCESS: проєкти режиму власника.</param>
    /// <param name="assignments">Призначення (усі, найновіші першими).</param>
    /// <param name="calendar">P-1201-LIMITS: календар строків (північ проєкту області / майданчика).</param>
    /// <param name="preloadedPermissions">Права ролей (надмножина; відбирається за ролями користувача) або <c>null</c> — з бази.</param>
    /// <param name="preloadedGrants">Гранти ролей (надмножина) або <c>null</c> — з бази.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<AccessProfile> AssembleProfileAsync(
        int userId, string securityStamp, string groupsFingerprint, bool participates, IReadOnlySet<int> ownerScoped,
        List<RoleAssignment> assignments, RoleValidityCalendar calendar, IReadOnlyList<PermissionRow>? preloadedPermissions,
        IReadOnlyList<GrantRow>? preloadedGrants, CancellationToken ct)
    {
        // P-1201-LIMITS: чинність — за північчю проєкту; область з кількох проєктів звужується до тих, де доба ще триває.
        var effective = new List<(RoleAssignment Assignment, RoleAssignmentScope? Scope)>();
        foreach (var assignment in assignments.Where(calendar.IsEffective))
        {
            var scope = assignment.ScopeJson is null ? null : RoleAssignmentScope.TryParse(assignment.ScopeJson);
            effective.Add((assignment, scope is null ? null : calendar.EffectiveScope(assignment, scope)));
        }

        // ⛔ ФВ-6.14: призначення з областю дії дає свої права ЛИШЕ в
        // перелічених проєктах. Роль → проєкти її областей (об'єднання, якщо
        // роль прийшла кількома призначеннями — особистим і груповим).
        var unscopedRoleIds = effective
            .Where(a => a.Assignment.ScopeJson is null)
            .Select(a => a.Assignment.RoleId)
            .ToHashSet();
        var scopedProjects = new Dictionary<int, HashSet<int>>();

        // ⛔ D-214: призначення, чия область звужена ще й аркушами чи періодами,
        // — окремо, кожне своїм шаром: злиття з іншими дало б їхнім грантам
        // увесь проєкт.
        var narrowedScopes = new List<(int RoleId, RoleAssignmentScope Scope)>();
        foreach (var (assignment, scope) in effective.Where(a => a.Assignment.ScopeJson is not null))
        {
            if (scope is { IsNarrowed: true })
            {
                narrowedScopes.Add((assignment.RoleId, scope));
                continue;
            }

            if (!scopedProjects.TryGetValue(assignment.RoleId, out var projects))
            {
                scopedProjects[assignment.RoleId] = projects = [];
            }

            // Зіпсована область (`null`) — порожньо: роль не діє ніде.
            projects.UnionWith(scope?.ProjectIds ?? []);
        }

        var roleIds = unscopedRoleIds
            .Concat(scopedProjects.Keys)
            .Concat(narrowedScopes.Select(n => n.RoleId))
            .Distinct()
            .ToList();

        List<PermissionRow> rolePermissions = roleIds.Count == 0
            ? []
            : preloadedPermissions is not null
                ? [.. preloadedPermissions.Where(rp => roleIds.Contains(rp.RoleId))]
                : await db.RolePermissions
                    .AsNoTracking()
                    .Where(rp => roleIds.Contains(rp.RoleId))
                    .Select(rp => new PermissionRow(rp.RoleId, rp.PermissionCode))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

        // ✎ b48 (слово людини 06.12: «Адміністратор може все в системі без обмежень»): роль адміністратора всього —
        // та, що несе право `Document.AdministerAll` (те саме правило, що й `AccessProfile.AdministersAll`), — областю
        // не звужується: уже збережена область (до відмови AC-0 у `RoleAssignmentScopeRules`) ігнорується, роль діє як
        // безобласна. Інакше звужений адміністратор втрачав саме право (воно глобальне) і бачив документ лише через
        // шар області, а видача передач його не бачила (live 06.12: GET 200, POST edit-assignments 404).
        var administratorRoleIds = rolePermissions
            .GroupBy(rp => rp.RoleId)
            .Where(g => AccessProfile.RoleIgnoresScope(g.Select(rp => rp.PermissionCode)))
            .Select(g => g.Key)
            .ToHashSet();
        if (administratorRoleIds.Count > 0)
        {
            unscopedRoleIds.UnionWith(administratorRoleIds);
            foreach (var id in administratorRoleIds)
            {
                scopedProjects.Remove(id);
            }

            narrowedScopes.RemoveAll(n => administratorRoleIds.Contains(n.RoleId));
        }

        // ⛔ Функціональні права ролей без області — глобальні (`Has(code)`).
        // Ролей з областю — лише в її проєктах (`Has(code, projectId)`) і лише
        // ПРОЄКТНІ: право без проєкту (`PermissionScopes.Global` —
        // `Security.*`, `System.*`, шаблони, довідники…) роль «лише в проєкті
        // A» не дає ніде — інакше вона дала б його всій системі.
        var permissions = rolePermissions
            .Where(rp => unscopedRoleIds.Contains(rp.RoleId))
            .Select(rp => rp.PermissionCode)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var scopedPermissions = rolePermissions
            .Where(rp => scopedProjects.ContainsKey(rp.RoleId) && !PermissionScopes.IsGlobal(rp.PermissionCode))
            .ToLookup(rp => rp.RoleId, rp => rp.PermissionCode);

        var registryViewRoles = rolePermissions
            .Where(rp => rp.PermissionCode == "Registry.View"
                         && (scopedProjects.ContainsKey(rp.RoleId) || narrowedScopes.Exists(n => n.RoleId == rp.RoleId)))
            .Select(rp => rp.RoleId)
            .ToHashSet();

        List<GrantRow> rows = roleIds.Count == 0
            ? []
            : preloadedGrants is not null
                ? [.. preloadedGrants.Where(g => roleIds.Contains(g.RoleId))]
                : await db.ResourceGrants
                    .AsNoTracking()
                    .Where(g => roleIds.Contains(g.RoleId))
                    .Select(g => new GrantRow(g.RoleId, g.ResourceKind, g.ResourceId, g.Level, g.IsDeny))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

        var grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal);
        var denies = new HashSet<string>(StringComparer.Ordinal);
        var layers = new Dictionary<int, (Dictionary<string, GrantLevel> Grants, HashSet<string> Denies)>();
        var registryLayers = new Dictionary<int, (HashSet<int> Denies, Dictionary<int, GrantLevel> Grants)>();

        foreach (var row in rows)
        {
            var key = $"{row.ResourceKind}:{row.ResourceId}";

            if (unscopedRoleIds.Contains(row.RoleId))
            {
                Merge(grants, denies, key, row.Level, row.IsDeny);
            }

            if (!scopedProjects.TryGetValue(row.RoleId, out var projects))
            {
                continue;
            }

            if (row.ResourceKind == ResourceKind.Project)
            {
                // Грант на проєкт області — у спільну мапу (ключ і так
                // називає проєкт); на проєкт поза областю — нікуди.
                if (projects.Contains(row.ResourceId))
                {
                    Merge(grants, denies, key, row.Level, row.IsDeny);
                }

                continue;
            }

            // P50: довідник проєкту не має, але Deny/Read-грант ролі з областю діє в документах ЇЇ проєктів (вибір запису Lookup):
            // інакше scoped View перебивав би власний Deny ролі (оракул існування запису). Дані вже прочитані - запитів немає.
            if (row.ResourceKind == ResourceKind.Registry)
            {
                foreach (var projectId in projects)
                {
                    if (!registryLayers.TryGetValue(projectId, out var registry))
                    {
                        registryLayers[projectId] = registry = (new HashSet<int>(), new Dictionary<int, GrantLevel>());
                    }

                    if (row.IsDeny)
                    {
                        registry.Denies.Add(row.ResourceId);
                    }
                    else if (!registry.Grants.TryGetValue(row.ResourceId, out var known) || known < row.Level)
                    {
                        registry.Grants[row.ResourceId] = row.Level;
                    }
                }

                continue;
            }

            // ⚠ Аркуш/таблиця/колонка — окремо на КОЖЕН проєкт області: їхні
            // ідентифікатори спільні для всіх проєктів шаблону. Решта видів
            // (довідник тощо) проєкту не має — роль з областю їх не дає.
            if (row.ResourceKind is not (ResourceKind.Sheet or ResourceKind.Table or ResourceKind.Column))
            {
                continue;
            }

            foreach (var projectId in projects)
            {
                if (!layers.TryGetValue(projectId, out var layer))
                {
                    layers[projectId] = layer = (
                        new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
                        new HashSet<string>(StringComparer.Ordinal));
                }

                Merge(layer.Grants, layer.Denies, key, row.Level, row.IsDeny);
            }
        }

        // P50b (Аудит P3-1): Registry-DENY ролі зі ЗВУЖЕНОЮ областю (D-214) діє в усіх проєктах її призначення - Deny завжди
        // сильніший, інакше він мовчки ігнорувався б за наявності іншої ролі з View (fail-open). View/Read-ГРАНТ такої ролі
        // лишається ІГНОРОВАНИМ (fail-closed): звужена роль доступу до довідників не дає.
        foreach (var (narrowedRoleId, narrowedScope) in narrowedScopes)
        {
            foreach (var denied in rows.Where(r => r.RoleId == narrowedRoleId && r.ResourceKind == ResourceKind.Registry && r.IsDeny))
            {
                foreach (var projectId in narrowedScope.ProjectIds)
                {
                    if (!registryLayers.TryGetValue(projectId, out var registry))
                    {
                        registryLayers[projectId] = registry = (new HashSet<int>(), new Dictionary<int, GrantLevel>());
                    }

                    registry.Denies.Add(denied.ResourceId);
                }
            }
        }

        var narrowed = await NarrowedLayersAsync(
                narrowedScopes,
                rows.Select(r => (r.RoleId, r.ResourceKind, r.ResourceId, r.Level, r.IsDeny)).ToList(),
                rolePermissions.Select(rp => (rp.RoleId, rp.PermissionCode)).ToList(),
                ct)
            .ConfigureAwait(false);

        var scoped = new Dictionary<int, ScopedProjectAccess>();
        foreach (var projectId in scopedProjects.Values.SelectMany(p => p).Concat(narrowed.Keys).Distinct())
        {
            var scopedHere = scopedProjects.Where(p => p.Value.Contains(projectId)).Select(p => p.Key).ToList();
            var rolesHere = unscopedRoleIds.ToHashSet();
            rolesHere.UnionWith(scopedHere);
            var permissionsHere = scopedHere.SelectMany(r => scopedPermissions[r]).ToHashSet(StringComparer.Ordinal);

            scoped[projectId] = (layers.TryGetValue(projectId, out var layer)
                ? new ScopedProjectAccess(layer.Grants, layer.Denies, rolesHere, permissionsHere)
                : new ScopedProjectAccess(
                    new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
                    new HashSet<string>(StringComparer.Ordinal),
                    rolesHere,
                    permissionsHere)) with
            {
                Narrowed = narrowed.TryGetValue(projectId, out var here) ? here : [],
                RegistryDenies = registryLayers.TryGetValue(projectId, out var regHere) ? regHere.Denies : new HashSet<int>(),
                RegistryGrants = registryLayers.TryGetValue(projectId, out var regGrants)
                    ? regGrants.Grants
                    : new Dictionary<int, GrantLevel>(),

                // P48: Registry.View ролі, призначеної на цей проєкт, - лише для вибору запису Lookup.
                // ✎ P-1201-LIMITS: і звужена роль заступника чи супервізора — без вибору запису вона не заповнила б комірку.
                // Дозволи-гранти на довідник від звуженої ролі й далі не діють, заборони — діють (P50b).
                RegistryView = scopedHere.Any(registryViewRoles.Contains)
                               || (ownerScoped.Contains(projectId)
                                   && narrowed.TryGetValue(projectId, out var documentRoles)
                                   && documentRoles.Exists(l => l.IsDocumentRole && l.RoleIds.Any(registryViewRoles.Contains))),
            };
        }

        // ✎ D-443: ознака «учасник якогось документа» — з `BuildProfileAsync` (EXISTS у запиті штампа, на кожен
        // запит) і в ключі кешу: профіль ніколи не лежить у кеші з ознакою, що розійшлася з базою (D-443 debt).
        // Самі надання читаються з бази на кожне рішення.
        // ⛔ Успадкування Project → Sheet → Table → Column тут НЕ розгортається
        // в мапу: його робить EditRules.Effective на кожному рішенні. Причина
        // не в економії — розгорнута мапа зафіксувала б структуру шаблону на
        // момент побудови профілю, і новий аркуш успадкував би права лише
        // після перевходу користувача.
        return new AccessProfile
        {
            CacheKey = Caching.AccessProfileCache.Key(userId, securityStamp, groupsFingerprint),
            UserId = userId,
            SecurityStamp = securityStamp,
            Permissions = permissions.ToHashSet(StringComparer.Ordinal),
            Grants = grants,
            Denies = denies,
            RoleIds = roleIds.ToHashSet(),
            // ⛔ Не `null`, щойно є бодай одна область: інакше `RoleIdsIn`
            // упав би на `RoleIds`, а там ролі з областю — в усіх проєктах.
            UnscopedRoleIds = scopedProjects.Count == 0 && narrowedScopes.Count == 0 ? null : unscopedRoleIds,
            Scoped = scoped,
            HasDocumentParticipations = participates,
            OwnerScopedProjectIds = ownerScoped,
        };
    }

    /// <summary>
    /// Шари ролей, звужених аркушами чи періодами (D-214): проєкт → шари.
    /// </summary>
    /// <param name="narrowedScopes">Роль і розібрана область кожного такого призначення.</param>
    /// <param name="grantRows">Гранти всіх ролей профілю.</param>
    /// <param name="rolePermissions">Права всіх ролей профілю.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Шар — на кожну пару «призначення × проєкт області». Гранти: на сам
    /// проєкт (лише цей) і на аркуш, таблицю, колонку — решта видів проєкту не
    /// має. Права: лише рівня документа (<see cref="PermissionScopes.Narrowable"/>).
    ///
    /// ⛔ Документ «поза проміжком періодів» — це документ проєкту, жоден
    /// період якого не потрапляє в проміжок області: шару для такого проєкту
    /// немає зовсім, тож роль там не відкриває навіть документа. Проєкт без
    /// жодного періоду — так само (закрито за замовчуванням). Ціна — один
    /// запит, і лише коли є звуження за періодами.
    /// </remarks>
    private async Task<Dictionary<int, List<NarrowedAccess>>> NarrowedLayersAsync(
        List<(int RoleId, RoleAssignmentScope Scope)> narrowedScopes,
        List<(int RoleId, ResourceKind Kind, int ResourceId, GrantLevel Level, bool IsDeny)> grantRows,
        List<(int RoleId, string PermissionCode)> rolePermissions,
        CancellationToken ct)
    {
        var result = new Dictionary<int, List<NarrowedAccess>>();
        if (narrowedScopes.Count == 0)
        {
            return result;
        }

        var periodProjects = narrowedScopes
            .Where(n => n.Scope.HasPeriods)
            .SelectMany(n => n.Scope.ProjectIds)
            .Distinct()
            .ToList();

        var spans = periodProjects.Count == 0
            ? []
            : (await db.Periods
                    .AsNoTracking()
                    .Where(p => periodProjects.Contains(p.ProjectId))
                    .GroupBy(p => p.ProjectId)
                    .Select(g => new
                    {
                        ProjectId = g.Key,
                        First = g.Min(p => p.PeriodKeyValue),
                        Last = g.Max(p => p.PeriodKeyValue),

                        // P-1201-LIMITS: місячний календар — колонка місяця належить періоду цього місяця.
                        Kind = db.Projects.Where(p => p.Id == g.Key).Select(p => p.PeriodKind).FirstOrDefault(),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToDictionary(s => s.ProjectId, s => (First: new PeriodKey(s.First), Last: new PeriodKey(s.Last), s.Kind));

        var grantsByRole = grantRows.ToLookup(r => r.RoleId);
        var permissionsByRole = rolePermissions
            .Where(p => PermissionScopes.IsNarrowable(p.PermissionCode))
            .ToLookup(p => p.RoleId, p => p.PermissionCode);

        // ✎ P-1201-LIMITS: роль заступника чи супервізора — за правами САМОЇ ролі (не суми ролей): ViewAll ∧ (ApproveAny ∨ ActAsDeputy).
        // ⛔ Ці права лишаються НЕ звужуваними (`PermissionScopes.Narrowable`): `Has(code, проєкт)` їх від звуженої ролі не бачить, тож
        // усе, що питає проєкт цілком, для неї закрите; область діє лише через ознаки шару.
        var documentRights = rolePermissions.Select(p => (p.RoleId, p.PermissionCode)).ToHashSet();

        foreach (var (roleId, scope) in narrowedScopes)
        {
            var viewsAll = documentRights.Contains((roleId, AccessProfile.ViewAllPermission));
            IReadOnlySet<string>? sheets = scope.SheetCodes.Count == 0
                ? null
                : scope.SheetCodes.ToHashSet(StringComparer.Ordinal);
            var permissions = permissionsByRole[roleId].ToHashSet(StringComparer.Ordinal);

            foreach (var projectId in scope.ProjectIds)
            {
                // ⛔ project-window (варіант B переходу року): межі періодів — САМЕ цього проєкту (власні з
                // `projectPeriods`, без них — спільні). Спільні межі попередника наступникові не дістаються, і навпаки.
                var bounds = scope.PeriodsFor(projectId);
                if (bounds.HasBounds
                    && (!spans.TryGetValue(projectId, out var span) || !bounds.Overlaps(span.First, span.Last)))
                {
                    continue;
                }

                var grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal);
                var denies = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in grantsByRole[roleId])
                {
                    var own = row.Kind == ResourceKind.Project
                        ? row.ResourceId == projectId
                        : row.Kind is ResourceKind.Sheet or ResourceKind.Table or ResourceKind.Column;
                    if (own)
                    {
                        Merge(grants, denies, $"{row.Kind}:{row.ResourceId}", row.Level, row.IsDeny);
                    }
                }

                if (!result.TryGetValue(projectId, out var list))
                {
                    result[projectId] = list = [];
                }

                list.Add(new NarrowedAccess(
                    sheets, bounds.From, bounds.To, grants, denies, new HashSet<int> { roleId }, permissions)
                {
                    ApprovesAny = viewsAll && documentRights.Contains((roleId, AccessProfile.ApproveAnyPermission)),
                    ActsAsDeputy = viewsAll && documentRights.Contains((roleId, AccessProfile.ActAsDeputyPermission)),
                    MonthsArePeriods = bounds.HasBounds && spans[projectId].Kind == PeriodKind.Monthly,
                });
            }
        }

        return result;
    }

    /// <summary>Додає рядок гранта до мапи: заборона — у набір, дозвіл — ширший рівень.</summary>
    /// <remarks>
    /// Дві ролі на той самий ресурс — виграє ширший рівень: людина отримує
    /// суму своїх ролей, а не випадкову з них.
    /// </remarks>
    private static void Merge(
        Dictionary<string, GrantLevel> grants, HashSet<string> denies, string key, GrantLevel level, bool isDeny)
    {
        if (isDeny)
        {
            denies.Add(key);
            return;
        }

        grants[key] = grants.TryGetValue(key, out var existing) && existing > level ? existing : level;
    }

    /// <inheritdoc />
    public Task<EditDecision> CanReadDocumentAsync(
        AccessProfile profile, long documentId, CancellationToken ct)
        => CanReadDocumentAsync(profile, documentId, periodKey: null, ct);

    /// <inheritdoc />
    public async Task<EditDecision> CanReadDocumentAsync(
        AccessProfile profile, long documentId, int? periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ✎ P-1129-ACCESS: власник документа — у тому самому запиті, що й проєкт (+1 колонка, 0 нових звернень).
        var (projectId, ownerUserId) = await ProjectAndOwnerAsync(documentId, ct).ConfigureAwait(false);

        standInGate.Note(profile, documentId, projectId, ownerUserId);

        var byRoles = ReadDecision(profile, projectId, ownerUserId, documentId, participates: false);
        if (byRoles.IsAllowed)
        {
            return byRoles;
        }

        // ✎ P-1201-LIMITS (R3): звужена роль заступника чи супервізора — лише документ з аркушем області в складі.
        // ✎ b30: з періодом даних — лише в місяці області (без періоду — у будь-якому її місяці).
        if (profile.HasDocumentRoleScopeIn(projectId)
            && (await DocumentsWithinRoleScopeAsync(profile, [documentId], periodKey, ct).ConfigureAwait(false))
                .Contains(documentId))
        {
            return EditDecision.Allow();
        }

        if (!profile.HasDocumentParticipations || profile.DeniesProject(projectId))
        {
            return byRoles;
        }

        // ✎ D-443: надання учасника дає видимість документа без ролі на проєкт. Запит — лише тоді, коли ролі
        // документ не відкривають і профіль узагалі є учасником: решта читачів не платить нічого.
        return await ParticipatesAsync(profile, documentId, ct).ConfigureAwait(false)
            ? EditDecision.Allow()
            : byRoles;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-603/D-118: проєкт і власник усіх документів — одним запитом; рішення ролей — те саме
    /// <see cref="ReadDecision"/>. The documents the roles don't open are asked together too, in the order of
    /// <see cref="CanReadDocumentAsync(AccessProfile, long, int?, CancellationToken)"/>: the scope of a narrowed role, then the
    /// assignments. The number of commands doesn't grow with the number of documents (<c>CanReadDocumentsBatchTests</c>), except
    /// for assignments of a single period: each of them still asks for the template version of its period (<c>RouteScopeAsync</c>).
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, EditDecision>> CanReadDocumentsAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(documentIds);

        var ids = documentIds.Distinct().ToList();
        var result = new Dictionary<long, EditDecision>(ids.Count);
        if (ids.Count == 0)
        {
            return result;
        }

        var owners = await db.Documents
            .AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Select(d => new { d.Id, d.ProjectId, d.CreatedByUserId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var owner in owners)
        {
            standInGate.Note(profile, owner.Id, owner.ProjectId, owner.CreatedByUserId);
            result[owner.Id] = ReadDecision(profile, owner.ProjectId, owner.CreatedByUserId, owner.Id, participates: false);
        }

        var closed = owners.Where(o => !result[o.Id].IsAllowed).ToList();
        var narrowed = closed.Where(o => profile.HasDocumentRoleScopeIn(o.ProjectId)).Select(o => o.Id).ToList();
        if (narrowed.Count > 0)
        {
            foreach (var id in await DocumentsWithinRoleScopeAsync(profile, narrowed, periodKey: null, ct).ConfigureAwait(false))
            {
                result[id] = EditDecision.Allow();
            }
        }

        if (profile.HasDocumentParticipations)
        {
            var rest = closed.Where(o => !result[o.Id].IsAllowed && !profile.DeniesProject(o.ProjectId)).Select(o => o.Id).ToList();
            foreach (var id in await ParticipatingAsync(profile, rest, ct).ConfigureAwait(false))
            {
                result[id] = EditDecision.Allow();
            }
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The order of <see cref="CanReadDocumentAsync(AccessProfile, long, int?, CancellationToken)"/>: roles, the scope of a narrowed role,
    /// assignments. Each of them is read once for all the people.
    /// </remarks>
    public async Task<IReadOnlyList<EditDecision>> CanReadDocumentOfManyAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        if (profiles.Count == 0)
        {
            return [];
        }

        var (projectId, ownerUserId) = await ProjectAndOwnerAsync(documentId, ct).ConfigureAwait(false);
        var result = new EditDecision[profiles.Count];
        for (var i = 0; i < profiles.Count; i++)
        {
            result[i] = ReadDecision(profiles[i], projectId, ownerUserId, documentId, participates: false);
        }

        if (Closed(p => p.HasDocumentRoleScopeIn(projectId)) is { Count: > 0 } narrowed)
        {
            var codes = await db.DocumentSheets
                .AsNoTracking()
                .Where(s => s.DocumentId == documentId && s.IsIncluded)
                .Join(db.SheetDefs.Where(sd => !sd.IsDeleted), s => s.SheetDefId, sd => sd.Id, (s, sd) => sd.Code)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var i in narrowed.Where(i => profiles[i].SeesWithinRoleScope(projectId, codes, period: null)))
            {
                result[i] = EditDecision.Allow();
            }
        }

        if (Closed(p => p.HasDocumentParticipations && !p.IsIntegrationWriter && !p.DeniesProject(projectId)) is { Count: > 0 } assigned)
        {
            var now = clock.UtcNow;
            var many = await EditAssignmentFactsReader
                .LoadManyAsync(db, documentId, [.. assigned.Select(i => profiles[i].UserId)], now, ct)
                .ConfigureAwait(false);
            if (many is not null)
            {
                var active = await ActiveOfManyAsync(documentId, many, now, ct).ConfigureAwait(false);
                foreach (var i in assigned.Where(i => active[profiles[i].UserId].Count > 0))
                {
                    result[i] = EditDecision.Allow();
                }
            }
        }

        return result;

        List<int> Closed(Func<AccessProfile, bool> asked)
            => [.. Enumerable.Range(0, profiles.Count).Where(i => !result[i].IsAllowed && asked(profiles[i]))];
    }

    /// <summary>
    /// The assignments of each person that are in force. The rights of who gave them don't depend on who has them, so they are checked once,
    /// for all assignments of the document.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<ParticipationGrant>>> ActiveOfManyAsync(
        long documentId, EditAssignmentFactsReader.ManyFacts many, DateTime now, CancellationToken ct)
    {
        var checkedShared = await WithDelegatorRightsAsync(
                documentId, many.OwnerUserId,
                [.. many.Shared.Select(f => f with { MyProgress = AssigneeProgress.Assigned })], now, ct)
            .ConfigureAwait(false);

        return many.ByUser.ToDictionary(
            u => u.Key,
            u => DocumentParticipation.Active(
                u.Value.Select((f, index) => f.MyProgress is null ? f : f with { DelegatorActive = checkedShared[index].DelegatorActive }), now));
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<long>> DocumentsWithinRoleScopeAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, int? periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(documentIds);

        var projects = profile.Scoped.Keys.Where(profile.HasDocumentRoleScopeIn).ToArray();
        if (documentIds.Count == 0 || projects.Length == 0)
        {
            return new HashSet<long>();
        }

        var ids = documentIds.Distinct().ToArray();
        var rows = await db.Documents
            .AsNoTracking()
            .Where(d => ids.Contains(d.Id) && projects.Contains(d.ProjectId))
            .Select(d => new
            {
                d.Id,
                d.ProjectId,
                Codes = db.DocumentSheets
                    .Where(s => s.DocumentId == d.Id && s.IsIncluded)
                    .Join(db.SheetDefs.Where(sd => !sd.IsDeleted), s => s.SheetDefId, sd => sd.Id, (s, sd) => sd.Code)
                    .ToList(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        PeriodKey? period = periodKey is { } key ? new PeriodKey(key) : null;
        return rows
            .Where(r => profile.SeesWithinRoleScope(r.ProjectId, r.Codes, period))
            .Select(r => r.Id)
            .ToHashSet();
    }

    /// <inheritdoc />
    public async Task<bool> ParticipatesAsync(AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (await StandsInAsync(profile, documentId, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (!profile.HasDocumentParticipations || profile.IsIntegrationWriter)
        {
            return false;
        }

        var documents = EditAssignmentFactsReader.ParticipatedDocuments(db, profile.UserId, clock.UtcNow);
        if (!await documents.AnyAsync(id => id == documentId, ct).ConfigureAwait(false))
        {
            return false;
        }

        // ⛔ P2-2: надання, чий делегатор втратив право його видавати, видимості не дає (рядок лишається, але не діє).
        var grants = await ParticipationGrantsAsync(profile, [documentId], ct).ConfigureAwait(false);
        return grants.TryGetValue(documentId, out var active) && active.Count > 0;
    }

    /// <inheritdoc />
    public async Task<bool> StandsInAsync(AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.StandIns.Count == 0)
        {
            return false;
        }

        var (projectId, ownerUserId) = await ProjectAndOwnerAsync(documentId, ct).ConfigureAwait(false);
        return profile.StandInFor(projectId, ownerUserId, documentId) is not null;
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, StandInRight>> StandInDocumentsAsync(AccessProfile profile, CancellationToken ct)
        => StandInDocumentsAsync(profile, among: null, ct);

    private static readonly IReadOnlyDictionary<long, StandInRight> NoStandInDocuments = new Dictionary<long, StandInRight>();

    /// <summary>The documents of the entries in force, at most those of <paramref name="among"/>; each is asked by the one question of the profile.</summary>
    private async Task<IReadOnlyDictionary<long, StandInRight>> StandInDocumentsAsync(AccessProfile profile, long[]? among, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var entries = profile.StandIns.Where(s => profile.StandsInWithin(s.ProjectId)).ToList();
        if (entries.Count == 0 || among is { Length: 0 })
        {
            return NoStandInDocuments;
        }

        var chosen = entries.SelectMany(s => s.DocumentIds ?? Enumerable.Empty<long>()).Distinct().ToArray();
        var whole = entries.FindAll(s => s.DocumentIds is null);
        var projects = whole.Select(s => s.ProjectId).Distinct().ToArray();
        var owners = whole.Select(s => s.OwnerUserId).Distinct().ToArray();
        var asked = db.Documents.AsNoTracking();
        if (among is not null)
        {
            asked = asked.Where(d => among.Contains(d.Id));
        }

        var rows = await asked
            .Where(d => chosen.Contains(d.Id) || (projects.Contains(d.ProjectId) && owners.Contains(d.CreatedByUserId)))
            .Select(d => new { d.Id, d.ProjectId, d.CreatedByUserId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Select(d => (d.Id, Right: profile.StandInFor(d.ProjectId, d.CreatedByUserId, d.Id)))
            .Where(d => d.Right is not null)
            .ToDictionary(d => d.Id, d => d.Right!);
    }

    private readonly StandInGate standInGate = new(db);

    /// <inheritdoc />
    public Task HoldStandInsAsync(AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(documentIds);

        return standInGate.HoldAsync(profile, documentIds, ct);
    }

    /// <inheritdoc />
    public void NoteDocumentOwner(AccessProfile profile, long documentId, int projectId, int? ownerUserId)
    {
        ArgumentNullException.ThrowIfNull(profile);

        standInGate.Note(profile, documentId, projectId, ownerUserId);
    }

    /// <inheritdoc />
    public StandInRight? StandInIn(AccessProfile profile, long documentId)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return standInGate.RightIn(profile, documentId);
    }

    /// <inheritdoc />
    /// <remarks>The rule of <see cref="ParticipatesAsync"/>, which keeps its own statement: one document is asked on every read.</remarks>
    public async Task<IReadOnlyList<long>> ParticipatingAsync(AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var ids = documentIds.Distinct().ToArray();
        var inPlace = await StandInDocumentsAsync(profile, ids, ct).ConfigureAwait(false);
        var found = await ExecutorDocumentsAsync(profile, ids, ct).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return [.. inPlace.Keys];
        }

        var grants = await ParticipationGrantsAsync(profile, found, ct).ConfigureAwait(false);
        return [.. found.Where(id => grants.TryGetValue(id, out var active) && active.Count > 0).Union(inPlace.Keys)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<long>> ParticipatedDocumentsAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(documentIds);

        var ids = documentIds.Distinct().ToArray();
        var inPlace = await StandInDocumentsAsync(profile, ids, ct).ConfigureAwait(false);
        var found = await ExecutorDocumentsAsync(profile, ids, ct).ConfigureAwait(false);
        found.UnionWith(inPlace.Keys);
        return found;
    }

    /// <summary>Of the documents, those handed over to the person who enters or approves data in them.</summary>
    private async Task<HashSet<long>> ExecutorDocumentsAsync(AccessProfile profile, long[] ids, CancellationToken ct)
    {
        if (!profile.HasDocumentParticipations || profile.IsIntegrationWriter || ids.Length == 0)
        {
            return [];
        }

        var found = await EditAssignmentFactsReader.ParticipatedDocuments(db, profile.UserId, clock.UtcNow)
            .Where(id => ids.Contains(id))
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return found.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<bool> ParticipatesInProjectAsync(AccessProfile profile, int projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.StandsInWithin(projectId))
        {
            return true;
        }

        if (!profile.HasDocumentParticipations || profile.IsIntegrationWriter || profile.DeniesProject(projectId))
        {
            return false;
        }

        // ⛔ P3 (календар періодів): надання, чий делегатор утратив право його видавати, проєкту не відкриває - те саме
        // динамічне правило, що й для документа (ParticipationGrantsAsync -> WithDelegatorRightsAsync).
        // ✎ PM-EDITASSIGN-P3 (c): кандидати - сторінками за Id, а не одним зрізом: перші 50 документів із «мертвими»
        // наданнями не ховають діюче надання в 51-му (хибна 404). Звичайний випадок - одна сторінка, як і раніше.
        var documents = EditAssignmentFactsReader.ParticipatedDocuments(db, profile.UserId, clock.UtcNow);
        var after = 0L;
        while (true)
        {
            var from = after;
            var candidates = await db.Documents
                .AsNoTracking()
                .Where(d => d.ProjectId == projectId && d.Id > from && documents.Contains(d.Id))
                .Select(d => d.Id)
                .OrderBy(id => id)
                .Take(ParticipationPageSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return false;
            }

            var grants = await ParticipationGrantsAsync(profile, [.. candidates], ct).ConfigureAwait(false);
            if (grants.Values.Any(g => g.Count > 0))
            {
                return true;
            }

            if (candidates.Count < ParticipationPageSize)
            {
                return false;
            }

            after = candidates[^1];
        }
    }

    /// <summary>Сторінка кандидатів-документів у <see cref="ParticipatesInProjectAsync"/>.</summary>
    private const int ParticipationPageSize = 50;

    /// <summary>
    /// D-443: діючі надання учасника в документах — з тих самих фактів, що й рішення про запис
    /// (<see cref="EditAssignmentFactsReader"/>). Без ознаки профілю чи для інтеграції — порожньо без бази.
    /// </summary>
    /// <param name="profile">Профіль учасника.</param>
    /// <param name="documentIds">Документи; для <paramref name="locked"/> — рівно один.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="locked">
    /// <c>true</c> — факти під <c>REPEATABLEREAD, ROWLOCK</c> (<see cref="EditAssignmentFactsReader"/>, той самий шлях,
    /// що гейт запису <c>DelegatedWrite</c>): лише всередині транзакції дії, див. <see cref="WithParticipationAsync"/>.
    /// </param>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<ParticipationGrant>>> ParticipationGrantsAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct, bool locked = false)
    {
        if (!profile.HasDocumentParticipations || profile.IsIntegrationWriter || documentIds.Count == 0)
        {
            return NoGrants;
        }

        var facts = await EditAssignmentFactsReader
            .LoadAsync(db, documentIds, profile.UserId, forUpdate: locked, ct, clock.UtcNow)
            .ConfigureAwait(false);

        var now = clock.UtcNow;
        var result = new Dictionary<long, IReadOnlyList<ParticipationGrant>>(facts.Count);

        // ⚠ b25: проєкти документів — одним запитом, профіль делегатора — раз на виклик, а не на документ (перелік
        // виконавця з N документами платив N запитів і N збірок профілю). Під блокуванням документ рівно один.
        var lookup = new DelegatorLookup(
            [.. facts.Where(f => f.Value.Facts.Any(x => DelegatorCandidate(x, now))).Select(f => f.Key)]);
        foreach (var (documentId, found) in facts)
        {
            var checkedFacts = await WithDelegatorRightsAsync(
                    documentId, found.OwnerUserId, found.Facts, now, ct, lookup)
                .ConfigureAwait(false);
            result[documentId] = DocumentParticipation.Active(checkedFacts, now);
        }

        return result;
    }

    /// <summary>
    /// ⛔ P2-2 (аудит 25.10): надання діє, лише поки делегатор СПРАВДІ може його видавати — активний, має право
    /// керувати передачами документа (<c>Manage</c> проєкту або автор з <c>Write</c>) і власний рівень на області не
    /// нижчий за виданий. Знижений чи звільнений менеджер більше не лишає «нащадків» з Submit/Approve.
    /// </summary>
    /// <remarks>
    /// ⚠ Без каскадних видалень: рядок передачі лишається й оживає, щойно делегатор відновить права. Для рівня
    /// <c>Write</c> (передача місяця) власний рівень на області не звіряється — видача Write меряється «видимими
    /// аркушами» (<c>SheetsBeyondOwnRights</c>), а не мінімумом по області; лишається вимога керувати передачами.
    /// Запит проєкту/шаблону й профілів делегаторів — лише коли є хоча б одне надання, що ще діє за іншими умовами.
    /// </remarks>
    private async Task<IReadOnlyList<EditAssignmentFact>> WithDelegatorRightsAsync(
        long documentId, int ownerUserId, IReadOnlyList<EditAssignmentFact> facts, DateTime now, CancellationToken ct,
        DelegatorLookup? lookup = null)
    {
        if (!facts.Any(f => DelegatorCandidate(f, now)))
        {
            return facts;
        }

        lookup ??= new DelegatorLookup([documentId]);
        lookup.Scopes ??= await DelegatorScopesAsync(lookup.DocumentIds, ct).ConfigureAwait(false);
        var scope = lookup.Scopes.TryGetValue(documentId, out var known) ? known : null;

        var profiles = lookup.Profiles;
        TemplateVersionSnapshot? snapshot = null;
        var result = new List<EditAssignmentFact>(facts.Count);

        foreach (var fact in facts)
        {
            if (!DelegatorCandidate(fact, now))
            {
                result.Add(fact);
                continue;
            }

            var valid = false;
            if (scope is not null)
            {
                if (!profiles.TryGetValue(fact.DelegatedByUserId, out var delegator))
                {
                    try
                    {
                        delegator = await BuildProfileAsync(fact.DelegatedByUserId, ct).ConfigureAwait(false);
                    }
                    catch (AccessDeniedException)
                    {
                        delegator = null;
                    }

                    profiles[fact.DelegatedByUserId] = delegator;
                }

                if (delegator is not null
                    && Application.Documents.EditAssignments.DelegatorAuthority.MayManage(
                        delegator, scope.ProjectId, ownerUserId))
                {
                    snapshot ??= await metadata.GetAsync(scope.TemplateVersionId, ct).ConfigureAwait(false);
                    var slice = EditAssignmentSlice.Create(
                        fact.SheetCode, fact.TableCode, fact.MonthNumber, fact.Period?.Value);

                    // ⛔ PM-EDITASSIGN-P3 (a): Write-передача діє, лише поки делегатор сам може редагувати кожен аркуш
                    // області (як під час видачі); інші рівні — поки власний рівень делегатора їх сягає.
                    AccessProfile delegatorProfile = delegator;
                    var projectId = scope.ProjectId;
                    var level = fact.Level;
                    bool Reaches(TemplateVersionSnapshot checkedSnapshot) => level == GrantLevel.Write
                        ? Application.Documents.EditAssignments.DelegatorAuthority.WriteWithinOwnRights(
                            delegatorProfile, projectId, checkedSnapshot, slice, ownerUserId)
                        : Application.Documents.EditAssignments.DelegatorAuthority.OwnLevelReaches(
                            delegatorProfile, projectId, checkedSnapshot, slice, level, ownerUserId);

                    // ✎ B2 L4 (знахідка 10): «області, якої немає у знімку, — ні» мало сенс при ОДНІЙ версії документа. Після
                    // переносу «з місяця X» період до X лишається на старій версії: передача на його аркуш/таблицю, яких у
                    // чинній версії вже немає (чи вони перейменовані), хибно вважалась би недійсною — виконавець губив
                    // доступ. Зріз з періодом перевіряється за версією ЦЬОГО періоду; зріз без періоду, чий аркуш
                    // зник із чинної версії, — за знімками інших версій шкали. Права делегатора не слабшають: той самий
                    // `Reaches`, лише над знімком, у якому область існує.
                    var factSnapshot = snapshot;
                    if (fact.Period is { } factPeriod
                        && await RouteScopeAsync(documentId, factPeriod, ct).ConfigureAwait(false) is { } periodScope
                        && periodScope.TemplateVersionId != scope.TemplateVersionId)
                    {
                        factSnapshot = await metadata.GetAsync(periodScope.TemplateVersionId, ct).ConfigureAwait(false);
                    }

                    valid = Reaches(factSnapshot);
                    if (!valid && fact.Period is null && fact.SheetCode is { } missingCode
                        && !snapshot.Sheets.Any(x => !x.IsDeleted && string.Equals(x.Code, missingCode, StringComparison.Ordinal)))
                    {
                        foreach (var otherVersionId in await OtherVersionIdsAsync(scope.ProjectId, scope.TemplateVersionId, ct).ConfigureAwait(false))
                        {
                            if (Reaches(await metadata.GetAsync(otherVersionId, ct).ConfigureAwait(false)))
                            {
                                valid = true;
                                break;
                            }
                        }
                    }
                }
            }

            result.Add(valid ? fact : fact with { DelegatorActive = false });
        }

        return result;
    }

    /// <summary>
    /// ✎ B2 L4 (знахідка 10): версії шкали шаблону документа, крім чинної (за зростанням) — та сама вибірка, що в
    /// <see cref="ProjectReadSnapshotAsync"/>.
    /// </summary>
    private async Task<IReadOnlyList<int>> OtherVersionIdsAsync(int projectId, int currentVersionId, CancellationToken ct)
        => await db.ProjectTemplateVersions
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId && t.TemplateVersionId != currentVersionId)
            .Where(t => t.TemplateId == db.TemplateVersions.Where(v => v.Id == currentVersionId).Select(v => v.TemplateId).FirstOrDefault())
            .Select(t => t.TemplateVersionId)
            .Distinct()
            .OrderBy(v => v)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    private static bool DelegatorCandidate(EditAssignmentFact f, DateTime utcNow)
        => f.MyProgress is not null && f.DelegatorActive && f.Level != GrantLevel.None
           && !(f.ExpiresAt is { } until && until <= utcNow);

    /// <summary>Проєкт і типова версія документа передачі.</summary>
    private sealed record DelegatorScope(int ProjectId, int TemplateVersionId);

    /// <summary>Спільне для документів одного виклику: проєкти (один запит) і профілі делегаторів (раз на людину).</summary>
    /// <param name="documentIds">Документи з передачею, що ще діє за іншими умовами.</param>
    private sealed class DelegatorLookup(IReadOnlyList<long> documentIds)
    {
        public IReadOnlyList<long> DocumentIds { get; } = documentIds;

        public Dictionary<long, DelegatorScope>? Scopes { get; set; }

        public Dictionary<int, AccessProfile?> Profiles { get; } = [];
    }

    private async Task<Dictionary<long, DelegatorScope>> DelegatorScopesAsync(
        IReadOnlyList<long> documentIds, CancellationToken ct)
    {
        var ids = documentIds.ToArray();
        return await db.Documents
            .AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа; без пари — версія проєкту, як доти.
            .Join(db.Projects, d => d.ProjectId, p => p.Id, (d, p) => new { d.Id, d.ProjectId, TemplateVersionId = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId })
            .ToDictionaryAsync(d => d.Id, d => new DelegatorScope(d.ProjectId, d.TemplateVersionId), ct)
            .ConfigureAwait(false);
    }
    private static readonly IReadOnlyDictionary<long, IReadOnlyList<ParticipationGrant>> NoGrants =
        new Dictionary<long, IReadOnlyList<ParticipationGrant>>();

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<ParticipationGrant>>> ActiveParticipationsAsync(
        AccessProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.HasDocumentParticipations || profile.IsIntegrationWriter)
        {
            return NoGrants;
        }

        var ids = await EditAssignmentFactsReader.ParticipatedDocuments(db, profile.UserId, clock.UtcNow)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var grants = await ParticipationGrantsAsync(profile, [.. ids], ct).ConfigureAwait(false);
        return grants.Where(g => g.Value.Count > 0).ToDictionary(g => g.Key, g => g.Value);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Один запит (проєкт і версія шаблону разом) плюс знімок із кешу
    /// метаданих; самі рішення — чиста функція <see cref="EditRules.CanRead"/>
    /// без жодного звернення до бази.
    /// </remarks>
    public async Task<DocumentReadScope> ReadScopeAsync(
        AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var (projectId, ownerUserId, snapshot) = await ReadBasisAsync(documentId, ct).ConfigureAwait(false);

        // ✎ D-443: межі документа з наданнями учасника саме в ньому (лише для профілю-учасника; заборона проєкту
        // перемагає — тоді межі як за ролями, тобто закриті).
        var grants = profile.DeniesProject(projectId)
            ? NoGrants
            : await ParticipationGrantsAsync(profile, [documentId], ct).ConfigureAwait(false);

        // A request asks this for every table or month it goes over. The basis is read each time; limits made from the very same
        // one are given again with what they have worked out. An administrator's leave a trace of each decision: always new.
        IReadOnlyList<ParticipationGrant> own = grants.TryGetValue(documentId, out var mine) ? mine : [];
        if (!profile.AdministersAll && _lastScope is { } last && ReferenceEquals(last.Profile, profile) && ReferenceEquals(last.Snapshot, snapshot)
            && last.ProjectId == projectId && last.DocumentId == documentId && last.OwnerUserId == ownerUserId && last.Grants.SequenceEqual(own))
        {
            return last.Scope;
        }

        var scope = DocumentReadScope.ForParticipant(profile, projectId, snapshot, own, ownerUserId, documentId);
        _lastScope = new(profile, snapshot, projectId, documentId, ownerUserId, own, scope);
        return scope;
    }

    /// <summary>The last limits given by this service, which lives for one request (one job), and all they were made from.</summary>
    /// <remarks>⚠ Not for parallel use within one request: what the limits have worked out is kept in plain dictionaries.</remarks>
    private LastScope? _lastScope;

    private sealed record LastScope(
        AccessProfile Profile, TemplateVersionSnapshot Snapshot, int ProjectId, long DocumentId, int OwnerUserId, IReadOnlyList<ParticipationGrant> Grants,
        DocumentReadScope Scope);

    /// <inheritdoc />
    /// <remarks>The document, its structure and the assignments are read once for all the people.</remarks>
    public async Task<IReadOnlyList<DocumentReadScope>> ReadScopeOfManyAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        if (profiles.Count == 0)
        {
            return [];
        }

        var (projectId, ownerUserId, snapshot) = await ReadBasisAsync(documentId, ct).ConfigureAwait(false);
        var assigned = profiles
            .Where(p => p.HasDocumentParticipations && !p.IsIntegrationWriter && !p.DeniesProject(projectId)).Select(p => p.UserId).ToHashSet();
        var now = clock.UtcNow;
        var many = assigned.Count == 0
            ? null
            : await EditAssignmentFactsReader.LoadManyAsync(db, documentId, assigned, now, ct).ConfigureAwait(false);
        var active = many is null ? null : await ActiveOfManyAsync(documentId, many, now, ct).ConfigureAwait(false);

        return [.. profiles.Select(p => DocumentReadScope.ForParticipant(
            p, projectId, snapshot, assigned.Contains(p.UserId) ? active?.GetValueOrDefault(p.UserId) : null, ownerUserId, documentId))];
    }

    /// <summary>What the scope of any reader of the document is made from: its project, its owner and the structure of its versions.</summary>
    private async Task<(int ProjectId, int OwnerUserId, TemplateVersionSnapshot Snapshot)> ReadBasisAsync(long documentId, CancellationToken ct)
    {
        var scope = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа і шкала лише цього шаблону; без пари — як доти.
            .Join(db.Projects, d => d.ProjectId, p => p.Id, (d, p) => new
            {
                d.ProjectId,
                d.CreatedByUserId,
                TemplateVersionId = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId,
                Multi = db.ProjectTemplateVersions.Any(t => t.ProjectId == p.Id
                    && (d.TemplateId == null || t.TemplateId == d.TemplateId)
                    && t.TemplateVersionId != (db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId)),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-DOC-0404",
                $"Документ {documentId} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        var snapshot = await ProjectReadSnapshotAsync(scope.ProjectId, scope.TemplateVersionId, scope.Multi, ct).ConfigureAwait(false);

        return (scope.ProjectId, scope.CreatedByUserId, snapshot);
    }

    /// <summary>
    /// RPT-STABLE Part B: знімок для ЧИТАННЯ документа проєкту. У проєкті з кількома версіями за періодами (шкала) це
    /// обʼєднання аркушів/колонок усіх версій шкали: таблиці періоду на старій версії мають свої Id, і знімок лише чинної
    /// версії не впізнав би їх (читання повертало б порожнє). Проєкт з однією версією - звичайний знімок (+1 малий запит).
    /// </summary>
    private async Task<TemplateVersionSnapshot> ProjectReadSnapshotAsync(
        int projectId, int currentVersionId, bool multiVersion, CancellationToken ct)
    {
        var current = await metadata.GetAsync(currentVersionId, ct).ConfigureAwait(false);
        if (!multiVersion)
        {
            return current;   // ознака приїхала у вже наявному запиті документа: зайвого звернення на звичайному шляху немає
        }

        // ⛔ No limit: the export and the search hide what this snapshot KNOWS to be denied, so a version left out would show it.
        // The months go along: a sheet or a table asked by its code for a month is that of the version of the month.
        var timeline = await db.ProjectTemplateVersions
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            // ✎ B74 P3 (D-576): лише шкала шаблону цієї версії — версії інших шаблонів проєкту до знімка документа не належать.
            .Where(t => t.TemplateId == db.TemplateVersions.Where(v => v.Id == currentVersionId).Select(v => v.TemplateId).FirstOrDefault())
            .OrderBy(t => t.FromPeriodKey)
            .Select(t => new TimelineEntry(t.FromPeriodKey, t.TemplateVersionId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var others = timeline.Select(t => t.TemplateVersionId).Where(v => v != currentVersionId).Distinct().Order().ToList();
        if (others.Count == 0)
        {
            return current;
        }

        // ⛔ P-6 (аудит 2026-11-10): знімок-обʼєднання — один на набір ЕКЗЕМПЛЯРІВ знімків, а не новий (з копіями словників
        // колонок і рядків усіх версій) на кожне звернення. Запит `others` лишається: склад версій проєкту — дані.
        var parts = new List<TemplateVersionSnapshot>(others.Count);
        foreach (var versionId in others)
        {
            parts.Add(await metadata.GetAsync(versionId, ct).ConfigureAwait(false));
        }

        // What a move renamed is found by the renames. A project without any, the usual one, is not asked for them, and with them only once: the mark says
        // whether they are the same ones as before.
        var mapper = new ColumnPathMapper(db);
        if (await mapper.MarkOfRenamesAsync(projectId, ct).ConfigureAwait(false) is not { } key)
        {
            return ProjectReadSnapshots.Merge(projectId, current, parts, timeline);
        }

        if (ProjectReadSnapshots.Find(projectId, current, parts, timeline, key) is { } known)
        {
            return known;
        }

        return ProjectReadSnapshots.Merge(
            projectId, current, parts, timeline,
            new ProjectReadSnapshots.Renames(
                key, await mapper.RenamesOfTablesAsync(projectId, ct).ConfigureAwait(false), await mapper.RenamesOfColumnsAsync(projectId, ct).ConfigureAwait(false)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Один запит на документи (проєкт і версія), один — на надання (лише для профілю-учасника), знімки — з кешу
    /// метаданих раз на версію: стала кількість звернень на будь-яку сторінку переліку.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, DocumentReadScope>> ReadScopesAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(documentIds);

        var result = new Dictionary<long, DocumentReadScope>();
        if (documentIds.Count == 0)
        {
            return result;
        }

        var ids = documentIds.Distinct().ToArray();
        var rows = await db.Documents
            .AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа і шкала лише цього шаблону; без пари — як доти.
            .Join(db.Projects, d => d.ProjectId, p => p.Id, (d, p) => new
            {
                d.Id,
                d.ProjectId,
                d.CreatedByUserId,
                TemplateVersionId = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId,
                Multi = db.ProjectTemplateVersions.Any(t => t.ProjectId == p.Id
                    && (d.TemplateId == null || t.TemplateId == d.TemplateId)
                    && t.TemplateVersionId != (db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId)),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var grants = await ParticipationGrantsAsync(
                profile, [.. rows.Where(r => !profile.DeniesProject(r.ProjectId)).Select(r => r.Id)], ct)
            .ConfigureAwait(false);

        var snapshots = new Dictionary<(int ProjectId, int VersionId), TemplateVersionSnapshot>();
        var shared = new List<(TemplateVersionSnapshot Snapshot, int ProjectId, int OwnerUserId, int? StandInId, IReadOnlyList<ParticipationGrant> Grants, DocumentReadScope Scope)>();
        foreach (var row in rows)
        {
            if (!snapshots.TryGetValue((row.ProjectId, row.TemplateVersionId), out var snapshot))
            {
                snapshot = await ProjectReadSnapshotAsync(row.ProjectId, row.TemplateVersionId, row.Multi, ct).ConfigureAwait(false);
                snapshots[(row.ProjectId, row.TemplateVersionId)] = snapshot;
            }

            // ⚠ b25: документи з тими самими межами (проєкт, версії, власник, надання) ділять ОДИН екземпляр — структура
            // обходиться раз, а не на кожен документ переліку виконавця.
            var mine = grants.TryGetValue(row.Id, out var own) ? own : [];
            // The entry by which the person works in the document in place of the owner is a part of the limits: a document it is not about
            // never shares them, those it is about do.
            var standInId = profile.StandInFor(row.ProjectId, row.CreatedByUserId, row.Id)?.Id;
            var same = shared.Find(s => ReferenceEquals(s.Snapshot, snapshot) && s.ProjectId == row.ProjectId
                                        && s.OwnerUserId == row.CreatedByUserId && s.StandInId == standInId && s.Grants.SequenceEqual(mine)).Scope;
            if (same is null)
            {
                same = DocumentReadScope.ForParticipant(
                    profile, row.ProjectId, snapshot, mine, row.CreatedByUserId, documentId: standInId is null ? null : row.Id);
                shared.Add((snapshot, row.ProjectId, row.CreatedByUserId, standInId, mine, same));
            }

            result[row.Id] = same;
        }

        return result;
    }

    /// <summary>Чи бачить профіль документи проєкту — без походу в базу.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <remarks>
    /// ⛔ Одне формулювання на два шляхи: <see cref="CanReadDocumentAsync(AccessProfile, long, CancellationToken)"/> і
    /// дії робочого процесу (<see cref="CanSubmitAsync"/>,
    /// <see cref="CanApproveAsync"/>, <see cref="CanReopenAsync"/>), які
    /// проєкт уже мають із <see cref="BuildContextAsync"/> і другого запиту не
    /// платять.
    /// </remarks>
    /// <param name="participates">
    /// D-443: у користувача є діюче надання учасника в документі (<see cref="CellAccessContext.ParticipatesInDocument"/>).
    /// Відкриває документ лише профілю-учаснику й лише без заборони проєкту.
    /// </param>
    /// <param name="ownerUserId">
    /// ✎ P-1129-ACCESS: власник документа; у проєкті режиму власника ролі відкривають лише власний документ (або
    /// <c>Document.ViewAll</c>), невідомий власник — закрито (<see cref="AccessProfile.SeesDocument"/>).
    /// </param>
    /// <param name="documentId">The document; <c>null</c> - not known.</param>
    private static EditDecision ReadDecision(AccessProfile profile, int projectId, int? ownerUserId, long? documentId, bool participates)
    {
        // Читання не залежить ні від стану періоду, ні від статусу аркуша:
        // закритий період і подана форма лишаються видимими — інакше звіт
        // неможливо було б навіть переглянути після подання.
        //
        // ⚠ Інтеграція читає документ будь-якого проєкту, куди пише (грантів у
        // неї немає за задумом), — крім проєкту з явною забороною.
        var integrationReads = profile.IsIntegrationWriter
                               && !profile.Denies.Contains($"{ResourceKind.Project}:{projectId}");

        //
        // ⚠ D-214: роль, звужена аркушами чи періодами, документ відкриває
        // (`SeesDocumentsOf`), але рівня проєкту не піднімає.
        var byParticipation = participates
                              && profile.HasDocumentParticipations
                              && !profile.IsIntegrationWriter
                              && !profile.DeniesProject(projectId);

        return integrationReads || profile.SeesDocument(projectId, ownerUserId, documentId) || byParticipation
            ? EditDecision.Allow()
            : EditDecision.Deny(EditDenyReason.NoGrant);
    }

    /// <summary>
    /// Дія робочого процесу над документом, якого користувач не бачить, —
    /// відмова ДО будь-якої іншої причини (S2).
    /// </summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша, уже зібрані.</param>
    /// <returns>Відмова <see cref="EditDenyReason.NoGrant"/> або <c>null</c> — видимість є.</returns>
    /// <remarks>
    /// ⛔ S2 (enterprise-аудит безпеки, 2026-09-28). Подання, затвердження й
    /// повернення в роботу не питали права ЧИТАТИ документ: вистачало гранта
    /// на аркуш, а той не прив'язаний до проєкту (див.
    /// <see cref="EditRules.Effective"/>). Невидимий документ змінював стан
    /// (порушення B-08).
    ///
    /// ⚠ Саме ПЕРШОЮ, а не лише через <see cref="EditRules.Effective"/>: там
    /// рівень рахується ОСТАННІМ, і відмова на невидимому документі казала б
    /// «аркуш у стані Draft» чи «період закритий» — тобто розповідала б про
    /// стан документа, якого для цієї людини не існує.
    /// </remarks>
    private static EditDecision? DenyIfInvisible(AccessProfile profile, CellAccessContext context)
    {
        var read = ReadDecision(profile, context.ProjectId, context.DocumentOwnerUserId, context.DocumentId, context.ParticipatesInDocument);

        // ✎ P-1201-LIMITS (R3): звужена роль відкриває документ для рішення лише про аркуш і період своєї області.
        return read.IsAllowed
               || profile.SeesDocumentAt(context.ProjectId, context.DocumentOwnerUserId, context.DocumentId, context.SheetCode, context.Period)
            ? null
            : read;
    }

    /// <inheritdoc />
    public async Task<EditDecision> CanEditCellAsync(
        AccessProfile profile, long documentId, CellAddress address, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ⛔ EA-B (F-A): поштучний шлях — це ПАКЕТНИЙ шлях з однією адресою, а не
        // окрема копія `BuildContextAsync + EditRules.CanEdit`. Друга копія
        // не знала б про передачі зрізу (підйом і заборони) і мовчки обходила б
        // їх: саме так колись загубилося створення рядків.
        //
        // Рядок шукається в зрізі документа за парою «період × Id»; рядок
        // іншого документа чи видалений — відмова без розрізнення (як і
        // відсутність рішення в пакетного шляху).
        var instanceId = await (
                from r in db.TableRows.AsNoTracking()
                join t in db.TableInstances.AsNoTracking() on r.TableInstanceId equals t.Id
                where r.PeriodKeyValue == address.PeriodKey.Value
                      && r.Id == address.TableRowId
                      && !r.IsDeleted
                      && t.DocumentId == documentId
                select (long?)t.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (instanceId is not { } id)
        {
            return EditDecision.Deny(EditDenyReason.NoGrant);
        }

        var all = await CanEditCellsBatchAsync(
                profile, [new CellsAccessRequest(id, address.PeriodKey, [address])], ct)
            .ConfigureAwait(false);

        return all[id].TryGetValue(address, out var decision)
            ? decision
            : EditDecision.Deny(EditDenyReason.NoGrant);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ P8 (перф-аудит): поштучний метод — це пакетний
    /// <see cref="CanEditSlicesAsync"/> з одним екземпляром. Одна логіка на
    /// обидва шляхи: друга копія розійшлася б із першою мовчки, а різниця тут
    /// означала б, що перегляд імпорту й відкриття таблиці по-різному
    /// вирішують, що можна писати.
    /// </remarks>
    public async Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanEditSliceAsync(
        AccessProfile profile, long tableInstanceId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var all = await CanEditSlicesAsync(profile, [tableInstanceId], ct).ConfigureAwait(false);

        return all[tableInstanceId];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ P8 (перф-аудит). Доти перегляд імпорту кликав
    /// <see cref="CanEditSliceAsync"/> на КОЖНУ таблицю книги — у типовому
    /// шаблоні ~91 × (5–7) звернень. Тут спільне для документа й періоду
    /// (знімок шаблону, умови доступу, правила періоду) читається ОДИН раз на
    /// групу «документ × період», стан аркушів — одним запитом на всі аркуші
    /// групи, а рядки — одним запитом на всі екземпляри періоду. Рішення
    /// рахує той самий <see cref="Decide"/>.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> CanEditSlicesAsync(
        AccessProfile profile, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct)
        => SliceDecisionsAsync(profile, tableInstanceIds, ignoreColumnFlags: false, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ CELL-STYLE P1A: ТА САМА підготовка зрізу й ТОЙ САМИЙ <see cref="Decide"/>, що в
    /// <see cref="CanClearCellsAsync"/> (рішення <c>PATCH …/cell-styles</c>), — відрізняється від
    /// <see cref="CanEditSliceAsync"/> єдиним: ознаки колонки «обчислювана»/«лише читання» не враховуються.
    /// Друга копія правил розійшлася б із записом, і клієнт увімкнув би кнопку, яку сервер відхилить.
    /// </remarks>
    public async Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanStyleSliceAsync(
        AccessProfile profile, long tableInstanceId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var all = await SliceDecisionsAsync(profile, [tableInstanceId], ignoreColumnFlags: true, ct)
            .ConfigureAwait(false);

        return all[tableInstanceId];
    }

    /// <summary>
    /// What a decision takes from the row: rows of one class share the decisions of the table view. <c>ApprovedBefore</c> —
    /// the approvals older than the row, compared by reference: equal sets are one object (<see cref="SliceContextsAsync"/>).
    /// </summary>
    private readonly record struct RowClass(
        bool ReadOnly, RowKind Kind, bool Computed, bool Overridable, bool Sourced,
        HashSet<(int SheetDefId, int Period)>? ApprovedBefore, byte? Month);

    /// <summary>Рішення класу рядка за колонками (мемо зрізу): масив створюється при першому зверненні до класу.</summary>
    private static EditDecision?[] ByColumn(
        Dictionary<RowClass, EditDecision?[]> memo,
        RowClass rowClass,
        int columnCount)
    {
        if (!memo.TryGetValue(rowClass, out var byColumn))
        {
            memo[rowClass] = byColumn = new EditDecision?[columnCount];
        }

        return byColumn;
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> SliceDecisionsAsync(
        AccessProfile profile, IReadOnlyCollection<long> tableInstanceIds, bool ignoreColumnFlags,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        var result = new Dictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>(tableInstanceIds.Count);

        if (tableInstanceIds.Count == 0)
        {
            return result;
        }

        var slices = await SliceContextsAsync(profile, tableInstanceIds, ct).ConfigureAwait(false);

        foreach (var byPeriod in slices.GroupBy(s => s.Value.PeriodKey))
        {
            var read = _reusedRows ?? [];
            var ids = byPeriod.Select(s => s.Key).Where(id => !read.ContainsKey(id)).ToList();
            if (ids.Count > 0)
            {
                var rows = (await SlicesRowsQuery(db, ids, byPeriod.Key)
                        .Select(r => new { r.TableInstanceId, r.Id, r.RowKey })
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .ToLookup(r => r.TableInstanceId, r => (r.Id, r.RowKey));
                foreach (var id in ids)
                {
                    read[id] = [.. rows[id]];
                }
            }

            foreach (var (tableInstanceId, slice) in byPeriod)
            {
                result[tableInstanceId] = DecideSlice(profile, slice, read[tableInstanceId], ignoreColumnFlags);
            }
        }

        return result;
    }

    /// <summary>
    /// Рішення зрізу на рядки <paramref name="own"/>: мемо «клас рядка × колонка», вікна й заблоковані рядки — поштучно.
    /// ✎ perf-open (all1217): винесено, щоб запис і фарбування сторінки рахувались з ОДНОГО контексту зрізу.
    /// </summary>
    private Dictionary<CellAddress, EditDecision> DecideSlice(
        AccessProfile profile, SliceContext slice, List<(long Id, RowKey RowKey)> own, bool ignoreColumnFlags)
    {
                var columns = slice.Columns;
                var decisions = new Dictionary<CellAddress, EditDecision>(own.Count * columns.Count);

                // ⚡ Перф зрізу (6 428 рядків × 31 колонка = ~200k комірок, ~2 с CPU на запит): `Decide` — чиста функція,
                // і від РЯДКА вона залежить рівно через чотири входи — ознаки опису рядка (`IsReadOnly`, `RowKind`), вікна
                // чинності довідника цього рядка, комірочна формула й ручне значення формули на (рядок, колонку). Рядки з
                // однаковими ознаками опису, без вікон і без комірочних фактів дають ТЕ САМЕ рішення на ту саму колонку —
                // воно рахується один раз на «клас рядка × колонку». Решта комірок (вікна, комірочна формула, ручне
                // значення) рахуються поштучно, як і доти. Тотожність із поштучним шляхом (`CanEditCellsAsync` /
                // `CanClearCellsAsync`, без мемо) стереже `AccessDecisionBatchEquivalenceTests.Мемо_зрізу_тотожне_…`.
                // ✎ perf-open (all1217): комірочні факти (комірочна формула, ручне значення формули) — теж частина КЛАСУ, а не
                // привід рахувати поштучно: від рядка `Decide` залежить лише через `CellIsComputed`/`FormulaOverridable`
                // (решта — опис рядка вище; вікна й заблоковані рядки йдуть окремо). HSE401: 31 колонка формул із ручним
                // значенням × 6 430 рядків = ~200k поштучних `Decide` (~0,9–1 с на зріз) → по одному на клас × колонку.
                // ✎ D-603: прив'язка комірки до PI — ще один комірочний факт класу (`CellIsSourced`), не привід рахувати поштучно.
                var memo = new Dictionary<RowClass, EditDecision?[]>();
                var cellFacts = !ignoreColumnFlags && (slice.ComputedCells.Count > 0 || slice.Overrides.HasCellFacts);

                foreach (var row in own)
                {
                    // Вікна чинності записів довідника, на які посилається саме
                    // цей рядок: колонка → вікно. Порожньо — рядок нічого не обрав.
                    if (slice.Rules.SourceWindows.TryGetValue(row.Id, out var windows))
                    {
                        foreach (var column in columns)
                        {
                            decisions[new CellAddress(slice.PeriodKey, row.Id, column.Id)] =
                                Decide(profile, slice, row.RowKey, column, windows, ignoreColumnFlags);
                        }

                        continue;
                    }

                    // ✎ B75: заблокований рядок — поштучно, поза мемо класу рядка (інакше рішення «заблоковано»
                    // перейшло б на сусідні незаблоковані рядки того самого класу або навпаки).
                    if (slice.LockedRows.Contains(row.RowKey))
                    {
                        foreach (var column in columns)
                        {
                            decisions[new CellAddress(slice.PeriodKey, row.Id, column.Id)] =
                                Decide(profile, slice, row.RowKey, column, EmptyWindows, ignoreColumnFlags);
                        }

                        continue;
                    }

                    var def = RowDefOf(slice, row.RowKey);
                    var readOnly = def?.IsReadOnly ?? false;
                    var kind = def?.RowKind ?? RowKind.Item;
                    var approvedBefore = slice.ApprovedBeforeRow(row.RowKey);
                    var month = slice.MonthOfRow(row.RowKey);
                    var plain = ByColumn(memo, new RowClass(readOnly, kind, false, false, false, approvedBefore, month), columns.Count);

                    for (var i = 0; i < columns.Count; i++)
                    {
                        var column = columns[i];
                        var byColumn = plain;

                        if (cellFacts)
                        {
                            var computed = slice.ComputedCells.Contains((row.RowKey, column.Id));
                            var overridable = slice.Overrides.Overridable(row.RowKey, column);
                            var sourced = slice.Overrides.IsSourced(row.RowKey, column.Id);
                            if (computed || overridable || sourced)
                            {
                                byColumn = ByColumn(
                                    memo, new RowClass(readOnly, kind, computed, overridable, sourced, approvedBefore, month), columns.Count);
                            }
                        }

                        decisions[new CellAddress(slice.PeriodKey, row.Id, column.Id)] =
                            byColumn[i] ??= Decide(profile, slice, row.RowKey, column, EmptyWindows, ignoreColumnFlags);
                    }
                }


                return decisions;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ perf-open (all1217): сторінка зрізу — рішення запису Й фарбування з одного контексту зрізу
    /// (<see cref="SliceContextsAsync"/>) і одного читання рядків: доти кожна сторінка платила за контекст двічі.
    /// Кожна мапа — та сама, що дали б <see cref="CanEditSliceAsync"/> / <see cref="CanStyleSliceAsync"/> на цих рядках.
    /// </remarks>
    public async Task<SliceRowsDecisions> SliceRowsDecisionsAsync(
        AccessProfile profile, long tableInstanceId, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(rowIds);

        var slices = await SliceContextsAsync(profile, [tableInstanceId], ct).ConfigureAwait(false);
        if (!slices.TryGetValue(tableInstanceId, out var slice))
        {
            return new SliceRowsDecisions(new Dictionary<CellAddress, EditDecision>(), new Dictionary<CellAddress, EditDecision>());
        }

        var own = rowIds.Count == 0
            ? []
            : (await SlicesRowsQuery(db, [tableInstanceId], slice.PeriodKey, [.. rowIds])
                    .Select(r => new { r.Id, r.RowKey })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .Select(r => (r.Id, r.RowKey))
                .ToList();

        return new SliceRowsDecisions(
            DecideSlice(profile, slice, own, ignoreColumnFlags: false),
            DecideSlice(profile, slice, own, ignoreColumnFlags: true));
    }

    /// <inheritdoc />
    public async Task<SliceRowsDecisions> PageDecisionsAsync(
        AccessProfile profile, TableInstanceRef instance, DocumentReadScope scope, IReadOnlyDictionary<long, string> rowKeys,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(rowKeys);

        // Inside a ReuseSliceContexts scope the shared conditions win: they are already read.
        var slices = _reusedSlices is null
            ? await BuildSliceContextsAsync(profile, [instance.TableInstanceId], ct, new KnownSlice(instance, scope.Snapshot)).ConfigureAwait(false)
            : await SliceContextsAsync(profile, [instance.TableInstanceId], ct).ConfigureAwait(false);
        var slice = slices[instance.TableInstanceId];
        var own = rowKeys.OrderBy(r => r.Key).Select(r => (r.Key, RowKey.Create(r.Value))).ToList();
        return new SliceRowsDecisions(
            DecideSlice(profile, slice, own, ignoreColumnFlags: false),
            DecideSlice(profile, slice, own, ignoreColumnFlags: true));
    }

    /// <summary>What the caller of a page has already read about its only instance.</summary>
    private sealed record KnownSlice(TableInstanceRef Instance, TemplateVersionSnapshot Snapshot);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ <c>DIRECTIVE-14-ARCH.md</c>, <c>WR-03</c>. На відміну від
    /// <see cref="CanEditSliceAsync"/> рядки читаються ЛИШЕ ті, що входять у
    /// <paramref name="addresses"/> (<c>SliceRowsQuery</c> з <c>rowIds</c>), і
    /// <see cref="Decide"/> викликається лише на запитані адреси — не на
    /// <c>rows × columns</c> усього екземпляра. Спільна підготовка зрізу
    /// (<see cref="SliceContextsAsync"/>) лишається тією самою: вона й так
    /// коштує кілька запитів на весь зріз, а не на рядок.
    ///
    /// ⚠ P8: поштучний метод — це <see cref="CanEditCellsBatchAsync"/> з одним
    /// екземпляром; одна логіка на обидва шляхи.
    /// </remarks>
    public async Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanEditCellsAsync(
        AccessProfile profile, long tableInstanceId, PeriodKey periodKey,
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(addresses);

        var all = await CanEditCellsBatchAsync(
                profile, [new CellsAccessRequest(tableInstanceId, periodKey, addresses)], ct)
            .ConfigureAwait(false);

        return all[tableInstanceId];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ P8 (застосування імпорту книги). Спільне для документа й періоду —
    /// ОДИН раз на групу (<see cref="SliceContextsAsync"/>), рядки — ОДНИМ
    /// запитом на всі екземпляри одного запитаного періоду
    /// (<see cref="SlicesRowsQuery"/> з <c>rowIds</c>), рішення — той самий
    /// <see cref="Decide"/>.
    ///
    /// ⛔ Рядок шукається за парою «екземпляр × <c>TableRow.Id</c>», а не за
    /// самим <c>Id</c>: запит спільний для всіх екземплярів, і адреса з рядком
    /// СУСІДНЬОЇ таблиці інакше отримала б рішення під чужим зрізом — тоді як
    /// поштучний шлях її просто не знаходить.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> CanEditCellsBatchAsync(
        AccessProfile profile, IReadOnlyCollection<CellsAccessRequest> requests, CancellationToken ct)
        => CanEditCellsCoreAsync(profile, requests, ignoreColumnFlags: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanClearCellsAsync(
        AccessProfile profile, long tableInstanceId, PeriodKey periodKey,
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(addresses);

        var all = await CanEditCellsCoreAsync(
                profile, [new CellsAccessRequest(tableInstanceId, periodKey, addresses)], ignoreColumnFlags: true,
                ct)
            .ConfigureAwait(false);

        return all[tableInstanceId];
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> CanEditCellsCoreAsync(
        AccessProfile profile, IReadOnlyCollection<CellsAccessRequest> requests, bool ignoreColumnFlags,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(requests);

        var result = new Dictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>(requests.Count);
        foreach (var request in requests)
        {
            if (!result.TryAdd(request.TableInstanceId, new Dictionary<CellAddress, EditDecision>()))
            {
                throw new ArgumentException(
                    $"Екземпляр {request.TableInstanceId} запитано двічі.", nameof(requests));
            }
        }

        // ⚠ Екземпляр без адрес — порожнє рішення без жодного звернення до
        // бази, як і в поштучного шляху (і без перевірки його існування).
        var asked = requests.Where(r => r.Addresses.Count > 0).ToList();
        if (asked.Count == 0)
        {
            return result;
        }

        var slices = await SliceContextsAsync(profile, [.. asked.Select(r => r.TableInstanceId)], ct)
            .ConfigureAwait(false);

        foreach (var byPeriod in asked.GroupBy(r => r.PeriodKey))
        {
            var rowIds = byPeriod.SelectMany(r => r.Addresses.Select(a => a.TableRowId)).Distinct().ToList();

            // ⛔ WR-03: рядки батчу, не всі рядки екземплярів — `Id IN (…)`
            // поверх предиката партиції.
            var rows = (await SlicesRowsQuery(db, [.. byPeriod.Select(r => r.TableInstanceId)], byPeriod.Key, rowIds)
                    .Select(r => new { r.TableInstanceId, r.Id, r.RowKey })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToDictionary(r => (r.TableInstanceId, r.Id));

            foreach (var request in byPeriod)
            {
                var slice = slices[request.TableInstanceId];
                var columnsById = slice.Columns.ToDictionary(c => c.Id);
                var decisions = new Dictionary<CellAddress, EditDecision>(request.Addresses.Count);

                foreach (var address in request.Addresses)
                {
                    // ⚠ Немає рядка чи колонки в зрізі (рядок видалено, належить
                    // іншому екземпляру, або ColumnDefId з іншої таблиці) —
                    // адреса просто відсутня в результаті, так само як і в
                    // CanEditSliceAsync. Викликач (`PatchCellsHandler.EnsureAccessAsync`)
                    // уже трактує відсутність рішення як відмову сам.
                    if (!rows.TryGetValue((request.TableInstanceId, address.TableRowId), out var row)
                        || !columnsById.TryGetValue(address.ColumnDefId, out var column))
                    {
                        // ✎ P6b (§7a #5): рік перенесено — рядків у гарячій схемі немає, а екземпляр знайдено в архіві.
                        // Відповідь — та сама перша причина, що дав би `EditRules.CanEdit` (проєкт архівовано), а не
                        // «рішення не отримано» (NoGrant).
                        if (slice.Shared.ProjectStatus == ProjectStatus.Archived && !profile.IsSimulation)
                        {
                            decisions[address] = EditDecision.Deny(EditDenyReason.ProjectArchived);
                        }

                        continue;
                    }

                    var sourceValues = slice.Rules.SourceWindows.TryGetValue(row.Id, out var windows)
                        ? windows
                        : EmptyWindows;

                    decisions[address] = Decide(profile, slice, row.RowKey, column, sourceValues, ignoreColumnFlags);
                }

                result[request.TableInstanceId] = decisions;
            }
        }

        return result;
    }

    /// <summary>Рядки зрізу — запит, який іде і в бойовий шлях, і в сторожа <c>WR-05</c>.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період екземпляра — він же ключ партиції.</param>
    /// <param name="rowIds">
    /// <c>null</c> — усі рядки зрізу (<see cref="CanEditSliceAsync"/>); інакше —
    /// лише перелічені (<c>WR-03</c>, <see cref="CanEditCellsAsync"/>): <c>Id IN (…)</c>
    /// поверх того самого предиката партиції, без зайвого читання решти рядків.
    /// </param>
    /// <returns>Незавершений запит; проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⛔ <paramref name="periodKey"/> тут не «на всяк випадок». Кластерний ключ
    /// <c>doc.TableRow</c> — <c>(PeriodKey, Id)</c>, унікальний індекс —
    /// <c>(PeriodKey, TableInstanceId, RowKey)</c>, і обидва вирівняні по
    /// <c>ps_ByPeriodKey</c>. Фільтр самим лише <c>TableInstanceId</c> не дає
    /// засічки партиції: СУБД читає ВСІ партиції, щоб знайти рядки одного
    /// екземпляра. Цей самий клас дефекту вже ловили в
    /// <c>RowStore.TouchRowsAsync</c> — 34 308 логічних читань проти 60.
    ///
    /// ⚠ Запит винесений у <b>public static</b> навмисно, і це не витік
    /// внутрішньої будови: сторож <c>WR-05</c>
    /// (<c>Ecr.Architecture.Tests/PartitionKeyQueryTests</c>) бере
    /// <c>ToQueryString()</c> саме з цього методу. Сторож по ТЕКСТУ джерела в
    /// цьому репозиторії вже двічі коштував червоного гейта (червонів на
    /// власному коментарі й на переносі рядка), тому перевіряється згенерований
    /// SQL — а щоб перевірявся саме бойовий запит, а не його копія в тесті,
    /// бойовий шлях мусить ходити сюди ж.
    /// </remarks>
    public static IQueryable<TableRow> SliceRowsQuery(
        EcrDbContext db, long tableInstanceId, PeriodKey periodKey,
        IReadOnlyCollection<long>? rowIds = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        var query = db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value
                        && r.TableInstanceId == tableInstanceId
                        && !r.IsDeleted);

        return rowIds is null ? query : query.Where(r => rowIds.Contains(r.Id));
    }

    /// <summary>
    /// Рядки кількох зрізів одного періоду — одним запитом
    /// (<see cref="CanEditSlicesAsync"/>, P8).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceIds">Екземпляри таблиць, усі — за <paramref name="periodKey"/>.</param>
    /// <param name="periodKey">Період — він же ключ партиції.</param>
    /// <param name="rowIds">
    /// <c>null</c> — усі рядки зрізів (<see cref="CanEditSlicesAsync"/>); інакше —
    /// лише перелічені (<c>WR-03</c>, <see cref="CanEditCellsBatchAsync"/>).
    /// </param>
    /// <returns>Незавершений запит; проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⛔ Предикат партиції — той самий, що й у <see cref="SliceRowsQuery"/>
    /// (<c>WR-05</c>): <c>PeriodKey</c> першим, екземпляри — <c>IN (…)</c>
    /// поверх нього. <b>public static</b> — з тієї ж причини: сторож може
    /// взяти <c>ToQueryString()</c> саме бойового запиту.
    /// </remarks>
    public static IQueryable<TableRow> SlicesRowsQuery(
        EcrDbContext db, IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey,
        IReadOnlyCollection<long>? rowIds = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        var query = db.TableRows
            .AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value
                        && tableInstanceIds.Contains(r.TableInstanceId)
                        && !r.IsDeleted);

        return rowIds is null ? query : query.Where(r => rowIds.Contains(r.Id));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ P8: поштучний метод — це <see cref="CanCreateRowsBatchAsync"/> з одним екземпляром.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, NewRowAccess>> CanCreateRowsAsync(
        AccessProfile profile, long tableInstanceId, IReadOnlyCollection<string> rowKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(rowKeys);

        var all = await CanCreateRowsBatchAsync(
                profile, new Dictionary<long, IReadOnlyCollection<string>> { [tableInstanceId] = rowKeys }, ct)
            .ConfigureAwait(false);

        return all[tableInstanceId];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ P8: спільне для зрізів — ОДИН раз на групу «документ × період»
    /// (<see cref="SliceContextsAsync"/>); рядків ще немає, тож рядки й не
    /// читаються. Екземпляр без ключів — порожньо, без звернення до бази.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, NewRowAccess>>> CanCreateRowsBatchAsync(
        AccessProfile profile,
        IReadOnlyDictionary<long, IReadOnlyCollection<string>> rowKeysByInstance,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(rowKeysByInstance);

        var result = new Dictionary<long, IReadOnlyDictionary<string, NewRowAccess>>(rowKeysByInstance.Count);
        foreach (var tableInstanceId in rowKeysByInstance.Keys)
        {
            result[tableInstanceId] = new Dictionary<string, NewRowAccess>(StringComparer.Ordinal);
        }

        var asked = rowKeysByInstance.Where(p => p.Value.Count > 0).Select(p => p.Key).ToList();
        if (asked.Count == 0)
        {
            return result;
        }

        var slices = await SliceContextsAsync(profile, asked, ct).ConfigureAwait(false);

        foreach (var tableInstanceId in asked)
        {
            result[tableInstanceId] = NewRowDecisions(profile, slices[tableInstanceId],rowKeysByInstance[tableInstanceId]);
        }

        return result;
    }

    /// <summary>Рішення на рядки, яких ще немає, в одному зрізі.</summary>
    private Dictionary<string, NewRowAccess> NewRowDecisions(
        AccessProfile profile, SliceContext slice, IReadOnlyCollection<string> rowKeys)
    {
        var result = new Dictionary<string, NewRowAccess>(rowKeys.Count, StringComparer.Ordinal);

        foreach (var rowKey in rowKeys)
        {
            // ⛔ Рішення на рядок рахується з колонкою 0 і без ознак
            // «обчислювана» / «лише для читання»: питання тут інше — чи можна
            // писати в цей зріз узагалі. Підставити сюди якусь колонку
            // означало б, що заборона на ОДНУ колонку забороняє створення
            // рядка цілком, а обчислювана перша колонка — завжди.
            // Q-17: склад рядків таблиці «місяці в колонках» — спільний на рік, тож і створення рядка рахується за річним агрегатом.
            var rowContext = (slice.Annual?.Context ?? slice.Shared) with
            {
                TableDefId = slice.TableDefId,
                ColumnDefId = 0,
                ColumnIsComputed = false,
                ColumnIsReadOnly = false,
                RowIsReadOnly = RowDefOf(slice, rowKey)?.IsReadOnly ?? false,

                // ✎ B75: створення/видалення заблокованого рядка — та сама відмова, що й правка його комірок.
                RowLockedByOther = slice.LockedRows.Contains(rowKey),
            };

            // Q-17 (умови вмикання): рядок належить ЯКОРЮ року - область ролі за періодами (D-214) для створення/видалення
            // рядка перевіряється за періодом якоря (найменший період календаря), а не за періодом екземпляра запиту.
            if (slice.RoutesOwnership && slice.Annual is { Periods.Count: > 0 } annualRow0)
            {
                rowContext = rowContext with { Period = new PeriodKey(annualRow0.Periods[0]) };
            }

            // ⛔ EA-B (D5): виконавець рядків НЕ створює — підйому на рівні рядка
            // немає; діють лише заборони передачі (рівень рядка, без місяця).
            if (slice.Delegation is { } delegation)
            {
                var facts = EditAssignmentGuard.Evaluate(
                    delegation.UserId,
                    delegation.OwnerUserId,
                    isIntegrationWriter: false,
                    delegation.Facts,
                    new EditSliceFacts(
                        slice.Shared.SheetCode, delegation.TableCode, slice.PeriodKey,
                        ColumnIsMonth: false, ColumnMonthNumber: null, IsRowLevel: true),
                    delegation.UtcNow, profile.PassesExclusiveAt((slice.Shared.ProjectId, slice.Shared.DocumentId, delegation.OwnerUserId), slice.Shared.SheetCode, rowContext.Period));

                rowContext = rowContext with { AssignmentLock = facts.Lock, IsAssignmentExecutor = facts.IsExecutor };
            }

            var columns = new Dictionary<int, EditDecision>(slice.Columns.Count);
            foreach (var column in slice.Columns)
            {
                // ⚠ Вікон чинності в нового рядка немає за визначенням: вони
                // прив'язані до RowId, а його ще не існує. Порожній словник
                // тут — факт, а не заглушка.
                // ✎ B79: комірки нового рядка — без правила залежних місяців (створення рядка керує річний агрегат).
                columns[column.Id] = Decide(profile, slice, rowKey, column, EmptyWindows, newRow: true);
            }

            var rowDecision = EditRules.CanEdit(profile, rowContext);
            if (slice.Annual is { } annualRow)
            {
                rowDecision = rowDecision with
                {
                    AnnualPeriods = annualRow.Periods,
                    ApprovedBeforeRow = slice.ApprovedBeforeRow(rowKey),
                };
            }

            if (slice.DocumentHasAssignments)
            {
                rowDecision = rowDecision with { AssignmentsPresent = true };
            }

            result[rowKey] = new NewRowAccess(rowDecision, columns);
        }

        return result;
    }

    /// <summary>Рішення по одній комірці зрізу.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="slice">Спільна для зрізу частина умов.</param>
    /// <param name="rowKey">Ключ рядка — наявного або того, що створюється.</param>
    /// <param name="column">Колонка.</param>
    /// <param name="sourceValues">Вікна чинності записів довідника цього рядка.</param>
    /// <param name="ignoreColumnFlags">
    /// <c>true</c> — «стерти значення» (D3-A): ознаки колонки «обчислювана»/«лише читання» не враховуються.
    /// </param>
    /// <param name="newRow">
    /// ✎ B79: рішення про комірку НОВОГО рядка — правило залежних місяців (<c>DependentMonthsLocked</c>) до нього не
    /// застосовується, діє річний агрегат (D-540).
    /// </param>
    /// <remarks>
    /// ⚠ Спільне для наявних і для нових рядків. Різниця між ними — рівно два
    /// входи: <c>RowId</c> (у нового немає) і вікна чинності довідника (у
    /// нового порожні). Усе інше — та сама функція, і саме тому вона одна:
    /// друга копія розійшлася б із першою на першій же зміні правил.
    /// </remarks>
    private EditDecision Decide(
        AccessProfile profile,
        SliceContext slice,
        string rowKey,
        ColumnDef column,
        IReadOnlyDictionary<int, SourceValidity> sourceValues,
        bool ignoreColumnFlags = false,
        bool newRow = false)
    {
        var def = RowDefOf(slice, rowKey);

        // ⛔ P2-A (слово людини 26.10: «заборона лише для поданих/погоджених/закритих»): колонка місяця k таблиці
        // MonthsInColumns підлягає стану СВОГО періоду k, а не періоду екземпляра. Підміняються лише ознаки періоду
        // (стан, стан аркуша); ґрант, роль, код аркуша, передачі й правила вікна — ті самі. Scheduled-період колонки
        // не блокує (внесення наперед), тож `MonthShared` уже несе для нього Open.
        // fx-month-rows-two-numbers: a year table may hold its months in rows; the cell then belongs to the month of its ROW just the same.
        var shared = slice.Shared;
        int? columnPeriod = null;
        var rowMonth = column.IsMonthColumn ? null : slice.MonthOfRow(rowKey);
        var cellMonth = column.IsMonthColumn ? column.MonthNumber : rowMonth;
        if (cellMonth is { } ofMonth && slice.MonthShared.TryGetValue(ofMonth, out var monthContext))
        {
            shared = monthContext.Context;
            columnPeriod = monthContext.PeriodKey;
        }

        // Q-17: введений не-місячний стовпець таблиці «місяці в колонках» керується річним агрегатом, а не періодом
        // екземпляра (подання одного місяця його не блокує). Обчислювані стовпці лишаються за періодом перегляду.
        IReadOnlyList<int>? annualPeriods = null;
        var annualText = false;
        var annualRelaxed = false;
        var dependentInput = false;

        // fx-shared-value-edit-in-approved-month: a manual value over the formula of a shared column. Where the computed values
        // of a year have one owner too, it is one value for all months, so the year governs it as an entered one.
        var sharedManual = column.IsComputed && !ignoreColumnFlags && !newRow && slice.RoutesComputed
                           && slice.Overrides.Overridable(rowKey, column);
        if (slice.Annual is { } annual && cellMonth is null && !column.IsMonthColumn && (!column.IsComputed || sharedManual))
        {
            shared = annual.Context;
            annualPeriods = annual.Periods;

            // ✎ B79 (рішення людини 13.11): стовпець, який читають розрахунки місяців, річний агрегат стану аркуша НЕ
            // замикає — подані місяці не блокують, а затверджені відхиляють окремим правилом нижче
            // (`DependentMonthsRule`), ПІСЛЯ решти причин. Стан періоду (агрегат Open/Grace/Closed) — як був.
            // ⚠ Не для кольору/«стерти» (`ignoreColumnFlags`: колір числа не змінює, видалення рядка — за агрегатом)
            // і не для комірок НОВОГО рядка (створення рядка лишається на річному агрегаті).
            if (!ignoreColumnFlags && !newRow && !sharedManual && slice.Dependents.Reads(slice.TableDefId, column.Id))
            {
                dependentInput = true;

                // ✎ F13 AU: затверджений рік зводиться до Draft лише тоді, коли стовпець читає формула САМОГО аркуша — тоді
                // його затверджені місяці відхиляє `DependentMonthsRule` нижче. Читає лише інший аркуш — власний
                // затверджений рік лишається `DocumentApproved` (затверджені значення не змінюються); поданий — зводиться.
                if (shared.SheetStatus == DocumentStatus.Submitted
                    || (shared.SheetStatus == DocumentStatus.Approved && slice.OwnSheetReads(column.Id)))
                {
                    shared = shared with { SheetStatus = DocumentStatus.Draft };
                }
            }

            // AN-142: текст якоря (не ключ, не обчислюваний) править і поданий аркуш; Approved лишається замкненим.
            else if (column.DataType == CellDataType.String && !column.IsBusinessKey)
            {
                annualText = true;
                if (shared.SheetStatus == DocumentStatus.Submitted)
                {
                    shared = shared with { SheetStatus = DocumentStatus.Draft };
                    annualRelaxed = true;
                }
            }
        }

        // Q-17 (аудит P2-B): область ролі за періодами - за періодом ВЛАСНИКА колонки (місячний m -> період m; введений
        // не-місячний -> якір = найменший період календаря). Прапор вимкнено - період екземпляра, як раніше.
        if (slice.RoutesOwnership)
        {
            if (columnPeriod is { } ownerPeriod)
            {
                shared = shared with { Period = new PeriodKey(ownerPeriod) };
            }
            else if (annualPeriods is { Count: > 0 })
            {
                shared = shared with { Period = new PeriodKey(annualPeriods[0]) };
            }
        }

        var context = shared with
        {
            TableDefId = slice.TableDefId,
            ColumnDefId = column.Id,
            // S-2 (D3-A): для «стерти значення» ознаки колонки не заважають — грант перевіряється завжди.
            ColumnIsComputed = !ignoreColumnFlags && column.IsComputed,
            ColumnIsReadOnly = !ignoreColumnFlags && column.IsReadOnly,
            RowIsReadOnly = def?.IsReadOnly ?? false,
            // WW-02: комірку рахує комірочна формула — ознака рівня КОМІРКИ, не колонки й не рядка.
            CellIsComputed = !ignoreColumnFlags && slice.ComputedCells.Contains((rowKey, column.Id)),

            // ✎ D-461: формула комірки дозволяє ручне значення, або комірка вже ручна (її можна повернути до формули й
            // після вимкнення прапорця). Право `Document.OverrideFormula` перевіряє `EditRules.CanEdit`.
            FormulaOverridable = !ignoreColumnFlags && slice.Overrides.Overridable(rowKey, column),

            // ✎ D-603: комірку живить діюча прив'язка до PI — для людини та сама гілка, що й формула (`EditRules`).
            CellIsSourced = !ignoreColumnFlags && slice.Overrides.IsSourced(rowKey, column.Id),

            // ✎ B75: рядок заблокувала інша людина — і для «стерти значення», і для кольору: рядок замкнено цілком (Q3).
            RowLockedByOther = slice.LockedRows.Contains(rowKey),

            // ✎ P-1201-LIMITS: місяць колонки — для області звуженої ролі заступника (маршрутизація власників чи ні).
            ColumnMonth = cellMonth,
        };

        // ⛔ EA-B: «передача місяця». Факти правила — на КОЖНУ комірку (місяць
        // колонки різний), але список передач уже звужено до зрізу, тож це
        // кілька порівнянь, не запит. Підйом Read → Write і заборони
        // (LockedByOwner/Filled/Validated/Expired) діють у `EditRules.CanEdit`
        // і ДО правил періоду шаблону нижче: ті перекривають передачу так само,
        // як звичайний дозвіл.
        if (slice.Delegation is { } delegation)
        {
            var facts = EditAssignmentGuard.Evaluate(
                delegation.UserId,
                delegation.OwnerUserId,
                isIntegrationWriter: false,
                delegation.Facts,
                new EditSliceFacts(
                    slice.Shared.SheetCode, delegation.TableCode, slice.PeriodKey,
                    cellMonth is not null, cellMonth),
                delegation.UtcNow,
                profile.PassesExclusiveAt((slice.Shared.ProjectId, slice.Shared.DocumentId, delegation.OwnerUserId), shared.SheetCode, shared.Period, context.ColumnMonth));

            context = context with
            {
                DelegatedWrite = facts.DelegatedWrite,
                AssignmentLock = facts.Lock,
                IsAssignmentExecutor = facts.IsExecutor,
            };
        }

        var decision = EditRules.CanEdit(profile, context);

        // A column of another month that is closed to the person has one answer in every state of that month: the grant comes before the
        // state here, while CanEdit asks the state first.
        if (!decision.IsAllowed && slice.RoutesOwnership
            && columnPeriod is { } closedMonth && closedMonth != slice.PeriodKey.Value
            && decision.Reason is not (EditDenyReason.NoGrant or EditDenyReason.SimulationReadOnly
                or EditDenyReason.ProjectArchived or EditDenyReason.ArchivingInProgress)
            && EditRules.Effective(profile, context) == GrantLevel.None)
        {
            decision = EditDecision.Deny(EditDenyReason.NoGrant);
        }

        var viaAssignment = decision.ViaAssignment;

        // ⚠ Правила періоду перевіряються ЛИШЕ там, де решта дозволила.
        // Інакше комірка в закритому періоді доповідала б про вікно дозволу
        // замість про сам період — причина має бути та, яку користувач здатен
        // усунути першою.
        if (decision.IsAllowed && slice.Rules.Rules.Count > 0)
        {
            var facts = new PeriodRuleFacts(
                slice.SheetDefId,
                slice.TableDefId,
                def?.RowKind ?? RowKind.Item,
                (byte)slice.PeriodKey.Sequence,
                slice.PeriodKey.Year,
                slice.Rules.CurrentSequence,
                column.MonthNumber ?? rowMonth,
                sourceValues,
                EmptyExpressions);

            // ⚠ Ролі, чинні в проєкті зрізу (ФВ-6.14): правило, обмежене роллю
            // з областю «проєкт A», не стосується цієї людини в проєкті B.
            // D-214: і звужені аркушем чи періодом — лише на своєму аркуші в своєму періоді.
            var outcome = PeriodAccessRules.Evaluate(
                slice.Rules.Rules,
                facts,
                profile.RoleIdsAt(shared.ProjectId, shared.SheetCode, shared.Period));

            // ✎ AC-45: вікно доступу адміністратора всього не зупиняє (зі слідом); решта причин правил періоду (напр.
            // чинність дозволу) — як для всіх.
            if (outcome.Blocks
                && !(outcome.Reason == EditDenyReason.OutOfAccessWindow
                     && profile.Bypasses(AdminBypassKind.AccessWindow, shared.ProjectId, shared.SheetDefId, shared.Period)))
            {
                decision = EditDecision.Deny(outcome.Reason, outcome.Detail);
            }
            else if (outcome.Reason != EditDenyReason.None
                     && outcome.Behavior == OutOfWindowBehavior.AllowWithConfirmation)
            {
                // ⛔ До цього гілка не існувала: `outcome`, який не блокує
                // (`Warn` і `AllowWithConfirmation` обидва такі — `ФВ-2.16`),
                // просто відкидався, і рішення лишалося звичайним `Allow()`.
                // `AllowWithConfirmation` від щойного дозволу нічим не
                // відрізнявся НІДЕ — жоден виклик далі по ланцюгу не бачив
                // навіть того, що правило спрацювало (`#43`).
                //
                // ⚠ `Warn` тут навмисно НЕ чіпається: третя, «позначкова»
                // поведінка `ФВ-2.16` — окрема, ще не підключена ланка
                // (клієнт не показує позначку взагалі), і розширювати цю
                // гілку на неї означало б закрити одну прогалину, вдаючи, що
                // закрив дві.
                // ✎ 25.11: пояснення йде в діалог підтвердження сітки — мовою читача, а не українським літералом.
                decision = EditDecision.AllowWithConfirmation(outcome.DetailIn(currentUser.Language));
            }
            else if (outcome.Reason != EditDenyReason.None
                     && outcome.Behavior == OutOfWindowBehavior.Warn)
            {
                // ФВ-2.16 / D-239: Warn — правка проходить, але журнал
                // позначає її IsOutOfWindow. Підтвердження не потрібне.
                decision = EditDecision.AllowMarked(outcome.Detail);
            }
        }

        // The owner's rule: a row added after a month was approved is not a part of what was approved, so that approval does
        // not protect its shared values. The same for a column the template got later. It covers B79 and the rule below alike.
        var approvedBeforeRow = annualPeriods is null && slice.IntegrationYear is null ? null : slice.ApprovedBeforeCell(rowKey, column.Id);

        // ✎ B79: ОСТАННЄ правило — лише там, де все інше дозволило (архів, період, RowLocked, NoGrant, вікно доступу
        // перемагають): затверджений місяць року відхиляє правку стовпця, від якого залежать розрахунки місяців.
        if (dependentInput)
        {
            // ✎ Квіз 16.11: затверджений місяць БУДЬ-ЯКОГО аркуша, чия формула читає стовпець, — з назвою аркуша.
            decision = DependentMonthsRule.Apply(decision, Protecting(slice.BlockingSheets(column.Id), approvedBeforeRow));
        }

        // fx-shared-value-edit-in-approved-month (owner's rule): one approved month of the sheet refuses a change of ANY
        // shared value of the year sheet, also of a column no calculation reads. Same reason and month list as B79, and
        // like it the LAST rule. Not for colour or row deletion and not for the cells of a new row (they stay on the
        // aggregate of the year, as before).
        var sharedYearInput = annualPeriods is not null && !ignoreColumnFlags && !newRow;
        var sharedByIntegration = profile.IsIntegrationWriter
                                  && cellMonth is null && !column.IsMonthColumn && !column.IsComputed && !ignoreColumnFlags && !newRow;
        if ((sharedYearInput || sharedByIntegration) && slice.ApprovedMonths.Count > 0)
        {
            decision = DependentMonthsRule.Apply(
                decision,
                Protecting(
                    [new DependentMonthsBlock(slice.SheetDefId, slice.Shared.SheetCode ?? string.Empty, slice.ApprovedMonths)],
                    approvedBeforeRow));
        }

        // fx-integration-approved-month: also an approved month of another sheet whose formula reads the shared value; and
        // the months the write reads again under their locks.
        if (slice.IntegrationYear is { } integrationYear && !column.IsComputed && !ignoreColumnFlags)
        {
            if (sharedByIntegration)
            {
                decision = DependentMonthsRule.Apply(
                    decision,
                    Protecting([.. slice.BlockingSheets(column.Id).Where(b => b.SheetDefId != slice.SheetDefId)], approvedBeforeRow));
                decision = decision with
                {
                    IntegrationMonths = new IntegrationMonths(slice.IntegrationLockMonths, Shared: true),
                    ApprovedBeforeRow = approvedBeforeRow,
                    DependentReaderSheets = slice.OtherReaderSheets(column.Id),
                };
            }
            else if (rowMonth is { } ofRow)
            {
                // Kept with the shared values, protected by its own month only.
                var month = (integrationYear * 100) + ofRow;
                if (slice.ApprovedMonths.Contains(month))
                {
                    decision = DependentMonthsRule.Apply(
                        decision, [new DependentMonthsBlock(slice.SheetDefId, slice.Shared.SheetCode ?? string.Empty, [month])]);
                }

                decision = decision with { IntegrationMonths = new IntegrationMonths([month], Shared: false) };
            }
            else if (column is { IsMonthColumn: true, MonthNumber: { } ownerMonth } && ownerMonth != slice.PeriodKey.Sequence)
            {
                decision = decision with { IntegrationMonths = new IntegrationMonths([(integrationYear * 100) + ownerMonth], Shared: false) };
            }

            // fx-permit-rows-year-locks: every month shows the new row, also one being approved now.
            if (newRow)
            {
                decision = decision with
                {
                    NewRowMonths = slice.IntegrationLockMonths,
                    DependentReaderSheets = slice.OtherReaderSheets(column.Id),
                };
            }
        }

        // Прапорець «через передачу» переживає правила періоду, що замінили
        // рішення на AllowWithConfirmation/AllowMarked.
        if (viaAssignment && decision.IsAllowed)
        {
            decision = decision with { ViaAssignment = true };
        }

        if (columnPeriod is not null)
        {
            decision = decision with { ColumnPeriod = columnPeriod };
        }

        if (annualPeriods is not null)
        {
            decision = decision with
            {
                AnnualPeriods = annualPeriods,
                AnnualTextOnly = annualText,
                AnnualTextRelaxed = annualRelaxed,
                DependentInput = dependentInput,
                SharedYearInput = sharedYearInput,
                ApprovedBeforeRow = approvedBeforeRow,
                DependentOnlyOtherSheets = dependentInput && !slice.OwnSheetReads(column.Id),

                // A new row has no rule of dependent months, but a refresh from a permit asks with it about rows that exist
                // too and needs the sheets that read the column.
                DependentReaderSheets = dependentInput
                                        || (newRow && !column.IsComputed && slice.Dependents.Reads(slice.TableDefId, column.Id))
                    ? slice.OtherReaderSheets(column.Id)
                    : null,
            };
        }

        return slice.DocumentHasAssignments ? decision with { AssignmentsPresent = true } : decision;
    }

    /// <summary>The blocks without the approvals older than the row.</summary>
    private static List<DependentMonthsBlock> Protecting(
        IReadOnlyList<DependentMonthsBlock> blocks, HashSet<(int SheetDefId, int Period)>? approvedBeforeRow)
        => approvedBeforeRow is null
            ? [.. blocks]
            : [.. blocks.Select(b => b with { Months = [.. b.Months.Where(m => !approvedBeforeRow.Contains((b.SheetDefId, m)))] })];

    /// <summary>Опис рядка з шаблону за його ключем; <c>null</c> — рядок вільний.</summary>
    private static RowDef? RowDefOf(SliceContext slice, string rowKey)
        => slice.Snapshot.RowsByKey.TryGetValue((slice.TableDefId, rowKey), out var found) ? found : null;

    /// <summary>Спільна для зрізу частина умов доступу.</summary>
    /// <param name="PeriodKey">Період екземпляра таблиці.</param>
    /// <param name="TableDefId">Таблиця версії шаблону.</param>
    /// <param name="SheetDefId">Аркуш, якому належить таблиця.</param>
    /// <param name="Shared">Умови, однакові для всіх комірок зрізу.</param>
    /// <param name="Columns">Колонки саме цієї таблиці.</param>
    /// <param name="Snapshot">Знімок версії шаблону.</param>
    /// <param name="Rules">Правила доступу до періоду і те, що їм потрібно.</param>
    private sealed record SliceContext(
        PeriodKey PeriodKey,
        int TableDefId,
        int SheetDefId,
        CellAccessContext Shared,
        IReadOnlyList<ColumnDef> Columns,
        TemplateVersionSnapshot Snapshot,
        PeriodRuleContext Rules)
    {
        /// <summary>
        /// Передачі зрізу документа для ЦЬОГО користувача (EA-B); <c>null</c> — передач
        /// немає чи вони його не стосуються (документ без передач, симуляція, системний шлях).
        /// </summary>
        public DelegationFacts? Delegation { get; init; }

        /// <summary>У документа зрізу є передачі (ознака для повторної перевірки під гейтом).</summary>
        public bool DocumentHasAssignments { get; init; }

        /// <summary>
        /// Комірки таблиці, які рахує комірочна формула (<c>FormulaScope.Cell</c>): <c>(RowKey, ColumnDefId)</c>.
        /// Порожньо — таких формул у таблиці немає (більшість таблиць).
        /// </summary>
        public IReadOnlySet<(string RowKey, int ColumnDefId)> ComputedCells { get; init; } = NoComputedCells;

        /// <summary>
        /// P2-A (слово людини 26.10): умови місячних колонок ІНШИХ місяців, ніж період екземпляра, у таблиці
        /// <c>MonthsInColumns</c> місячного проєкту — номер місяця → (умови з ПЕРІОДОМ колонки, ключ періоду колонки).
        /// Порожньо — таблиця не місячна, місяць той самий, шлях інтеграції/симуляції.
        /// </summary>
        public IReadOnlyDictionary<byte, (CellAccessContext Context, int PeriodKey)> MonthShared { get; init; } = NoMonthShared;

        /// <summary>
        /// Q-17: «річний контекст» (агрегат стану періоду й аркуша за місяцями календаря, <see cref="AnnualPeriodRule"/>)
        /// для введених не-місячних стовпців і складу рядків таблиці «місяці в колонках» та ключі періодів
        /// календаря; <c>null</c> — прапор вимкнено, таблиця інша, перегляд поза календарем.
        /// </summary>
        public (CellAccessContext Context, IReadOnlyList<int> Periods)? Annual { get; init; }

        /// <summary>
        /// Q-17: маршрутизація власників діє (прапор + MonthsInColumns) - область ролі за ПЕРІОДАМИ для комірки колонки з
        /// іншим власником перевіряється за періодом ВЛАСНИКА, а не періодом екземпляра запиту.
        /// </summary>
        public bool RoutesOwnership { get; init; }

        /// <summary>A computed shared value of the year has one owner too (the year layout; not a sheet copy).</summary>
        public bool RoutesComputed { get; init; }

        /// <summary>
        /// Months of the year whose rows are protected by their own month (<see cref="RowMonths"/>); empty - the table has no such rows, or it
        /// is a copy of the sheet, which keeps each month for itself.
        /// </summary>
        public IReadOnlySet<int> RowMonthPeriods { get; init; } = NoRowMonths;

        /// <summary>
        /// The month that locks the cells of the row; <c>null</c> - every month (the row has none, or the year of the project does not hold it).
        /// </summary>
        public byte? MonthOfRow(string rowKey)
            => RowMonthPeriods.Count > 0
               && RowMonths.Of(Snapshot, TableDefId, rowKey) is { } month
               && RowMonthPeriods.Contains((PeriodKey.Year * 100) + month)
                ? month
                : null;

        /// <summary>✎ D-461: які комірки зрізу можна замінити ручним значенням (за формулою чи наявною позначкою).</summary>
        public FormulaOverrideFacts Overrides { get; init; } = FormulaOverrideFacts.None;

        /// <summary>
        /// ✎ B75: ключі рядків зрізу з діючим блокуванням ІНШОЇ людини (<c>doc.RowLock</c>); порожньо — блокувань немає,
        /// користувач сам їх власник, або шлях інтеграції/симуляції (Q2).
        /// </summary>
        public IReadOnlySet<string> LockedRows { get; init; } = NoLockedRows;

        /// <summary>
        /// ✎ B79: які стовпці версії читає хоч одна формула; порожньо поза річним контекстом (<see cref="Annual"/>).
        /// </summary>
        public GeneralInputDependents Dependents { get; init; } = GeneralInputDependents.None;

        /// <summary>
        /// ✎ B79: ключі періодів ЗАТВЕРДЖЕНИХ місяців календаря року (за зростанням) — вони відхиляють правку стовпця
        /// з залежними розрахунками; порожньо — таких місяців немає, версія без погодження або річного контексту немає.
        /// </summary>
        public List<int> ApprovedMonths { get; init; } = [];

        /// <summary>
        /// Row key → approvals (sheet, month) older than the row; only rows added after at least one approval of the year.
        /// </summary>
        public IReadOnlyDictionary<string, HashSet<(int SheetDefId, int Period)>> RowsAfterApproval { get; init; } = NoRowsAfterApproval;

        /// <summary>Approvals that do not protect the row; <c>null</c> — all of them do.</summary>
        public HashSet<(int SheetDefId, int Period)>? ApprovedBeforeRow(string rowKey)
            => RowsAfterApproval.GetValueOrDefault(rowKey);

        /// <summary>
        /// Column → approvals (sheet, month) that do not cover it (<see cref="LateColumnRule"/>); only columns that have such approvals.
        /// </summary>
        public IReadOnlyDictionary<int, HashSet<(int SheetDefId, int Period)>> LateColumns { get; init; } = NoLateColumns;

        private readonly Dictionary<(HashSet<(int SheetDefId, int Period)> Row, int ColumnDefId), HashSet<(int SheetDefId, int Period)>> _before = [];

        /// <summary>Approvals older than the row or than the column: they do not protect the cell; <c>null</c> — all of them do.</summary>
        /// <remarks>Equal answers are ONE set: the write groups the cells by it (<c>PatchCellsHandler</c>, integrations).</remarks>
        public HashSet<(int SheetDefId, int Period)>? ApprovedBeforeCell(string rowKey, int columnDefId)
        {
            var row = ApprovedBeforeRow(rowKey);
            if (!LateColumns.TryGetValue(columnDefId, out var column) || row is null)
            {
                return row ?? column;
            }

            return _before.TryGetValue((row, columnDefId), out var both) ? both : _before[(row, columnDefId)] = [.. row, .. column];
        }

        /// <summary>
        /// ✎ B79 (квіз 16.11): ІНШІ аркуші документа (читачі стовпців версії) → їхні затверджені місяці року, з кодом
        /// аркуша; порожньо — таких немає. Аркуш самого зрізу — у <see cref="ApprovedMonths"/>.
        /// </summary>
        public IReadOnlyDictionary<int, (string Code, IReadOnlyList<int> Months)> OtherSheetsApproved { get; init; } =
            NoOtherSheetsApproved;

        /// <summary>
        /// ✎ B79 (квіз 16.11): чи читає стовпець формула САМОГО аркуша зрізу (або аркуш читача невідомий) — лише тоді
        /// його власні затверджені місяці блокують, і запис повторює це під замками аркушів року.
        /// </summary>
        /// <param name="columnDefId">Стовпець правки.</param>
        public bool OwnSheetReads(int columnDefId)
        {
            var readers = Dependents.ReaderSheets(TableDefId, columnDefId);
            return readers.Contains(GeneralInputDependents.UnknownReaderSheet) || readers.Contains(SheetDefId);
        }

        /// <summary>✎ B79 (квіз 16.11): ІНШІ аркуші, чиї формули читають стовпець, з кодами — для замків запису.</summary>
        /// <param name="columnDefId">Стовпець правки.</param>
        public List<DependentReaderSheet> OtherReaderSheets(int columnDefId)
            => [.. Dependents.ReaderSheets(TableDefId, columnDefId)
                .Where(r => r != GeneralInputDependents.UnknownReaderSheet && r != SheetDefId)
                .Order()
                .Select(r => new DependentReaderSheet(
                    r, SheetCodeOf(Snapshot, r) ?? string.Empty, ReaderCopies.GetValueOrDefault(r)))];

        /// <summary>✎ B79 (квіз 16.11): копії аркушів документа (аркуш → Id копій) — для замків аркушів-читачів.</summary>
        public IReadOnlyDictionary<int, IReadOnlyList<long>> ReaderCopies { get; init; } = NoReaderCopies;

        /// <summary>The year of a year sheet an integration writes to; <c>null</c> — another writer or another layout.</summary>
        public int? IntegrationYear { get; init; }

        /// <summary>
        /// Months of <see cref="IntegrationYear"/> that could get an approval while the write runs: the only ones it has to lock.
        /// </summary>
        public IReadOnlyList<int> IntegrationLockMonths { get; init; } = [];

        /// <summary>
        /// ✎ B79 (квіз 16.11): аркуші-читачі стовпця з їхніми затвердженими місяцями — те, що відхиляє правку й називає
        /// відмова. Невідомий читач (<see cref="GeneralInputDependents.UnknownReaderSheet"/>) — аркуш самого зрізу.
        /// </summary>
        /// <param name="columnDefId">Стовпець правки.</param>
        public List<DependentMonthsBlock> BlockingSheets(int columnDefId)
        {
            List<DependentMonthsBlock>? blocks = null;
            foreach (var reader in Dependents.ReaderSheets(TableDefId, columnDefId).Order())
            {
                if (reader == GeneralInputDependents.UnknownReaderSheet || reader == SheetDefId)
                {
                    if (ApprovedMonths.Count > 0 && blocks?.Exists(b => b.SheetDefId == SheetDefId) != true)
                    {
                        (blocks ??= []).Add(new DependentMonthsBlock(SheetDefId, Shared.SheetCode ?? string.Empty, ApprovedMonths));
                    }
                }
                else if (OtherSheetsApproved.TryGetValue(reader, out var other) && other.Months.Count > 0)
                {
                    (blocks ??= []).Add(new DependentMonthsBlock(reader, other.Code, other.Months));
                }
            }

            return blocks ?? [];
        }
    }

    private static readonly IReadOnlyDictionary<int, (string Code, IReadOnlyList<int> Months)> NoOtherSheetsApproved =
        new Dictionary<int, (string, IReadOnlyList<int>)>();

    private static readonly IReadOnlyDictionary<int, IReadOnlyList<long>> NoReaderCopies =
        new Dictionary<int, IReadOnlyList<long>>();

    private static readonly IReadOnlyDictionary<int, HashSet<(int SheetDefId, int Period)>> NoLateColumns =
        new Dictionary<int, HashSet<(int SheetDefId, int Period)>>();

    private static readonly IReadOnlyDictionary<string, HashSet<(int SheetDefId, int Period)>> NoRowsAfterApproval =
        new Dictionary<string, HashSet<(int, int)>>();

    private static readonly IReadOnlySet<int> NoRowMonths = new HashSet<int>();

    private static readonly IReadOnlySet<string> NoLockedRows = new HashSet<string>(StringComparer.Ordinal);

    private static readonly IReadOnlySet<(string RowKey, int ColumnDefId)> NoComputedCells =
        new HashSet<(string, int)>();

    private static readonly IReadOnlyDictionary<byte, (CellAccessContext Context, int PeriodKey)> NoMonthShared =
        new Dictionary<byte, (CellAccessContext, int)>();

    /// <summary>
    /// <c>(RowKey, ColumnDefId)</c> комірок таблиці, які рахує комірочна формула шаблону (WW-02): користувач
    /// такі комірки не редагує (<see cref="EditDenyReason.CalculatedCell"/>), решта комірок їхнього рядка й
    /// колонки лишається вводом.
    /// </summary>
    /// <remarks>
    /// Формули беруться з уже прогрітого знімка версії (<c>MetadataCache</c> їх вантажить), тож нового звернення
    /// до бази це не коштує. Рядок формули → ключ рядка через <c>TableDef.Rows</c>.
    /// </remarks>
    private static IReadOnlySet<(string RowKey, int ColumnDefId)> ComputedCellsOf(
        TemplateVersionSnapshot snapshot, int tableDefId)
    {
        var table = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .FirstOrDefault(t => t.Id == tableDefId);

        if (table is null || !table.Formulas.Any(f => !f.IsDeleted && f.Scope == FormulaScope.Cell))
        {
            return NoComputedCells;
        }

        var keysById = table.Rows.Where(r => !r.IsDeleted).ToDictionary(r => r.Id, r => r.RowKeyValue);
        var result = new HashSet<(string, int)>();

        foreach (var formula in table.Formulas)
        {
            if (!formula.IsDeleted
                && formula.Scope == FormulaScope.Cell
                && formula.RowDefId is { } rowId
                && formula.ColumnDefId is { } columnId
                && keysById.TryGetValue(rowId, out var rowKey))
            {
                result.Add((rowKey, columnId));
            }
        }

        return result;
    }

    /// <summary>Передачі документа, звужені до зрізу, і те, що потрібно правилу <see cref="EditAssignmentGuard"/>.</summary>
    /// <param name="UserId">Хто пише.</param>
    /// <param name="OwnerUserId">Автор документа.</param>
    /// <param name="TableCode">Код таблиці зрізу; <c>null</c> — невідомий.</param>
    /// <param name="Facts">Передачі документа (вже звужені за аркушем/таблицею/періодом).</param>
    /// <param name="UtcNow">Годинник служби — для строку дії.</param>
    private sealed record DelegationFacts(
        int UserId,
        int OwnerUserId,
        string? TableCode,
        IReadOnlyList<EditAssignmentFact> Facts,
        DateTime UtcNow);

    /// <summary>Екземпляр таблиці для рішень зрізу: гарячий (<c>doc.TableInstance</c>) або перенесений (<c>arc.TableInstance</c>).</summary>
    internal sealed record SliceInstance(long Id, long DocumentId, int TableDefId, int PeriodKeyValue, long? SheetCopyId);

    /// <summary>
    /// Збирає все, що спільне для зрізів, ОДИН раз на групу «документ × період».
    /// </summary>
    /// <param name="profile">Профіль прав: чиї передачі зрізу (EA-B) читати.</param>
    /// <param name="tableInstanceIds">Екземпляри таблиць.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Екземпляр → умови його зрізу; кожен запитаний екземпляр присутній.</returns>
    /// <remarks>
    /// ⚠ Спільне для <see cref="CanEditSlicesAsync"/>, <see cref="CanEditCellsBatchAsync"/>
    /// і <see cref="CanCreateRowsBatchAsync"/> (а через них — для поштучних):
    /// усі три питання — про той самий зріз, і друга копія цієї підготовки
    /// розійшлася б із першою мовчки. Саме так колись і стався дефект, який
    /// закрив <see cref="CanCreateRowsAsync"/>: створення пішло іншим шляхом, на
    /// якому перевірки просто не було.
    ///
    /// ⛔ P8: єдина реалізація і для одного зрізу, і для книги імпорту. Кількість звернень — на ГРУПУ, а не на таблицю:
    /// екземпляри (1), знімок (1), умови доступу (1), стан решти аркушів
    /// групи (1, лише коли аркушів більше одного), правила періоду (1–3).
    /// </remarks>
    private async Task<IReadOnlyDictionary<long, SliceContext>> SliceContextsAsync(
        AccessProfile profile, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct)
    {
        if (_reusedSlices is not { } reused)
        {
            return await BuildSliceContextsAsync(profile, tableInstanceIds, ct).ConfigureAwait(false);
        }

        // ✎ D-603/D-118: у межах ReuseSliceContexts — умови, вже зібрані для ЦЬОГО користувача, не читаються вдруге.
        var ids = tableInstanceIds.Distinct().ToList();
        var missing = ids
            .Where(id => !(reused.TryGetValue(id, out var known) && SameReuser(known.Profile, profile)))
            .ToList();
        if (missing.Count > 0)
        {
            foreach (var (id, slice) in await BuildSliceContextsAsync(profile, missing, ct).ConfigureAwait(false))
            {
                reused[id] = (profile, slice);
            }
        }

        return ids.ToDictionary(id => id, id => reused[id].Slice);
    }

    /// <summary>Профіль, для якого умови зрізу зібрано, — той самий користувач у тій самій ролі.</summary>
    private static bool SameReuser(AccessProfile known, AccessProfile asked)
        => ReferenceEquals(known, asked)
           || (known.UserId == asked.UserId
               && known.IsIntegrationWriter == asked.IsIntegrationWriter
               && known.IsSimulation == asked.IsSimulation);

    /// <summary>
    /// ✎ D-603/D-118: умови зрізів, зібрані в межах <see cref="ReuseSliceContexts"/>; <c>null</c> — межі немає (звичайний
    /// шлях: кожне рішення читає свої).
    /// </summary>
    private Dictionary<long, (AccessProfile Profile, SliceContext Slice)>? _reusedSlices;

    private int _reuseDepth;

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Лише рішення ПОЗА транзакцією запису: те, що перевіряється під блокуванням (стан аркуша, передачі, блокування
    /// рядків), обробник читає під ним заново, а цей словник туди не дістає.
    /// </remarks>
    public IDisposable ReuseSliceContexts(bool rowsStayAsTheyAre = false)
    {
        if (_reuseDepth++ == 0)
        {
            _reusedSlices = [];
        }

        var keepsRows = rowsStayAsTheyAre && _reusedRows is null;
        if (keepsRows)
        {
            _reusedRows = [];
        }

        return new ReuseScope(this, keepsRows);
    }

    /// <summary>Rows (id and key) of whole slices already read inside a scope whose caller only reads; <c>null</c> - no such scope.</summary>
    private Dictionary<long, List<(long Id, RowKey Key)>>? _reusedRows;

    /// <summary>Межа <see cref="ReuseSliceContexts"/>: остання закрита — словник геть.</summary>
    private sealed class ReuseScope(AccessDecisionService owner, bool keepsRows) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (keepsRows)
            {
                owner._reusedRows = null;
            }

            if (--owner._reuseDepth == 0)
            {
                owner._reusedSlices = null;
            }
        }
    }

    /// <summary>Збирає умови зрізів (<see cref="SliceContextsAsync"/> без повторного використання).</summary>
    private async Task<IReadOnlyDictionary<long, SliceContext>> BuildSliceContextsAsync(
        AccessProfile profile, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct, KnownSlice? known = null)
    {
        var ids = tableInstanceIds.Distinct().ToList();

        // `WR-05`/O3: саме цей запит і ВИЗНАЧАЄ період, тож ключ партиції
        // береться з множини періодів — seek на партицію замість скану всіх
        // (`RowStore.TableInstancesByIdQuery`). Набір рядків той самий, що й
        // без ключа: незнайдене шукається ще раз колишнім запитом, тож
        // відмова нижче спрацьовує рівно тоді, коли й раніше.
        var instances = known?.Instance is { } one
            ? [new SliceInstance(one.TableInstanceId, one.DocumentId, one.TableDefId, one.PeriodKey, one.SheetCopyId)]
            : await RowStore.FindTableInstancesAsync(
                db,
                ids,
                q => q.Select(t => new SliceInstance(t.Id, t.DocumentId, t.TableDefId, t.PeriodKeyValue, t.SheetCopyId)),
                i => i.Id,
                ct)
            .ConfigureAwait(false);

        // ✎ P6b (project-window §7a #5): рік перенесено — екземпляр лише в arc.TableInstance. Рішення (видимість таблиці,
        // правка, стиль) будуються так само; запис далі відмовляє ProjectArchived (EditRules). Запит — лише на відсутні.
        if (instances.Count < ids.Count)
        {
            var missingJson = System.Text.Json.JsonSerializer.Serialize(ids.Except(instances.Select(i => i.Id)));
            instances.AddRange(await db.Database
                .SqlQuery<SliceInstance>($"""
                    SELECT t.Id, t.DocumentId, t.TableDefId, MIN(t.PeriodKey) AS PeriodKeyValue, t.SheetCopyId
                    FROM arc.TableInstance t
                    -- межа вибірки — відсутні ідентифікатори (`where` малими: так його бачить сторож правила 6)
                    where t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON({missingJson}) AS j)
                    GROUP BY t.Id, t.DocumentId, t.TableDefId, t.SheetCopyId
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        // ⛔ Відсутній екземпляр — та сама відмова, що й у поштучного шляху,
        // а не мовчазний пропуск: словник без запису викликач міг би прочитати
        // як «заборон немає».
        var found = instances.Select(i => i.Id).ToHashSet();
        foreach (var id in ids.Where(id => !found.Contains(id)))
        {
            throw new NotFoundException(
                "ECR-DOC-0404",
                $"Екземпляр таблиці {id} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.tableInstance",
                    ["tableInstanceId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var result = new Dictionary<long, SliceContext>(instances.Count);
        var dependentsByVersion = new Dictionary<int, GeneralInputDependents>();

        // fx-integration-approved-month: approved months of the documents, one read per call, only for an integration write
        // into a year sheet.
        Dictionary<(long DocumentId, int Year, SheetKey Sheet), List<int>>? integrationApproved = null;
        Dictionary<(long DocumentId, int Year), Persistence.ApprovableMonths>? integrationCalendars = null;

        var groups = instances.GroupBy(i => (i.DocumentId, i.PeriodKeyValue)).ToList();

        // ✎ D-603/D-118 (пакет синку PI): кілька груп — знімки, умови доступу, стани аркушів, передачі, правила періоду й
        // позначки ручних значень читаються ПАКЕТОМ на виклик (сталі звернення на будь-яку кількість документів), а не на
        // групу. Одна група — рівно ті самі поштучні запити, що й доти. Результат той самий: ті самі запити, лише з
        // множиною документів замість одного; чого пакет не знайшов — поштучний шлях із тією самою відмовою.
        var batch = groups.Count > 1 ? await SliceBatchAsync(profile, groups, ct).ConfigureAwait(false) : null;

        foreach (var group in groups)
        {
            var documentId = group.Key.DocumentId;
            var periodKey = new PeriodKey(group.Key.PeriodKeyValue);

            var snapshot = batch is not null && batch.Snapshots.TryGetValue(documentId, out var batchSnapshot)
                ? batchSnapshot
                : known?.Snapshot ?? await SnapshotAsync(documentId, ct).ConfigureAwait(false);

            // ⛔ Аркуш визначається ДО побудови умов, а не лишається нульовим.
            // З <c>sheetDefId: null</c> стан робочого процесу не читався взагалі й
            // підставлявся як <c>Draft</c> — тобто ПОДАНИЙ аркуш залишався
            // редаговним на єдиному шляху, яким запис і йде (<c>PatchCellsHandler</c>).
            // Перевірка в <see cref="EditRules"/> була, тести на неї були — а
            // викликати її ніхто не міг (`A7-51`).
            // RS: одиниця стану — (аркуш, копія): екземпляр копії бачить стан своєї копії, а не оригіналу.
            var sheetOf = group.ToDictionary(i => i.Id, i => new SheetKey(SheetOf(snapshot, i.TableDefId), i.SheetCopyId));

            // ⚠ Спільні для зрізу умови рахуються ОДИН раз. Поштучний виклик
            // CanEditCellAsync у циклі — антипатерн: на таблиці 500×60 це 30 000
            // запитів, а на права відведено 50 мс на весь запит (ФВ-6.10).
            var batchState = batch?.StateOf(documentId, periodKey.Value);
            var sharedBySheet = batchState is not null
                ? await SheetContextsOfStateAsync(batchState, batch!.Statuses[periodKey.Value], periodKey, [.. sheetOf.Values.Distinct()], batch.DecisionNow, ct)
                    .ConfigureAwait(false)
                : await SheetContextsAsync(
                        documentId, periodKey, [.. sheetOf.Values.Distinct()], ct)
                    .ConfigureAwait(false);

            var projectId = sharedBySheet.Values.First().ProjectId;

            // ⛔ EA-B: передачі читаються З БАЗИ на кожне рішення (не з кешу профілю — профіль не
            // знає документа) і ЛИШЕ для документа, у якого вони є (ознака — з запиту умов доступу).
            // ✎ D-603 (пакет): документи пакета з передачами — одним читанням (словник шукається лише за цим документом).
            var documentHasAssignments = sharedBySheet.Values.First().HasEditAssignments;
            var assignments = !documentHasAssignments
                ? EmptyAssignments
                : batchState is not null
                    ? batch!.Assignments
                    : await EditAssignmentsAsync(profile, [documentId], ct).ConfigureAwait(false);

            // ✎ D-443: надання учасника — з тих самих фактів, 0 нових звернень; лише для профілю-учасника і без
            // заборони проєкту (заборона перемагає й тут, і в `EditRules.Effective`).
            var grants = profile.HasDocumentParticipations
                         && !profile.DeniesProject(projectId)
                         && assignments.TryGetValue(documentId, out var forGrants)
                ? DocumentParticipation.Active(forGrants.Facts, clock.UtcNow)
                : [];

            // ⛔ Правила доступу до періоду (`ФВ-2.15`) і все, що їм потрібно,
            // читається ОДИН раз на групу — див. `PeriodRuleContextAsync`.
            // Вікна чинності ключовані `TableRow.Id`, а він унікальний, тож
            // один словник на всі екземпляри групи дає кожному рівно його рядки.
            // ✎ D-603 (пакет): одна на (версія, проєкт, період) пакета — вікна чинності всіх його екземплярів того періоду.
            var ruleContext = batch is not null
                              && batch.Rules.TryGetValue((snapshot.TemplateVersionId, projectId, periodKey.Value), out var batchRules)
                              && batch.RuleInstances.Contains(group.First().Id)
                ? batchRules
                : await PeriodRuleContextAsync(
                        snapshot.TemplateVersionId, projectId, [.. group.Select(i => i.Id)], periodKey, ct)
                    .ConfigureAwait(false);

            // ✎ B75: діючі блокування рядків ІНШИХ людей — ОДИН запит на групу і лише тоді, коли ознака з запиту умов
            // каже, що вони є. Інтеграція й симуляція їх не читають (Q2; симуляцію відхиляє `EditRules` раніше).
            IReadOnlyList<RowLockKey> lockedRows =
                !profile.IsIntegrationWriter && !profile.IsSimulation && sharedBySheet.Values.First().HasRowLocks
                    ? await ActiveRowLocksAsync(documentId, periodKey, profile.UserId, ct).ConfigureAwait(false)
                    : [];

            // ⛔ P2-A: стани періодів місячних колонок — ОДИН раз на групу (проєкт + періоди року) і на аркуш (стани
            // аркуша), а не на таблицю чи комірку; лише для таблиць `MonthsInColumns` (решта не платить нічого).
            var monthEnvironmentRead = false;
            MonthEnvironment? monthEnvironment = null;
            var monthStatesBySheet = new Dictionary<SheetKey, IReadOnlyDictionary<byte, MonthState>>();

            // ✎ B79 (квіз 16.11): затверджені місяці аркушів-читачів документа за рік — один запит на групу.
            Dictionary<int, (string Code, IReadOnlyList<int> Months)>? otherApprovedAll = null;

            // Rows of the document added after an approval of the year: one read per group, only when a month is approved.
            List<RowAfterApproval>? rowsAfterApproval = null;
            List<LateColumnApproval>? lateColumnApprovals = null;
            Dictionary<int, IReadOnlyList<long>>? readerCopiesAll = null;

            // ✎ D-461: що з комірок групи можна замінити ручним значенням — ОДИН запит позначок на групу, і лише для
            // таблиць, де взагалі є формули колонки/комірки (більшість таблиць не платить нічого).
            // ✎ D-603: і для таблиць з діючими прив'язками до PI — прив'язки версії з кешу похідних (0 звернень зазвичай).
            // ✎ D-603 (пакет): позначки всіх екземплярів пакета того самого знімка й періоду — одним запитом.
            IReadOnlyDictionary<long, FormulaOverrideFacts> overrideFacts;
            if (batch is not null && batch.OverrideInstances.Contains(group.First().Id))
            {
                overrideFacts = batch.Overrides;
            }
            else
            {
                var cellBindings = cellSources is null
                    ? null
                    : await cellSources.ForVersionAsync(snapshot.TemplateVersionId, ct).ConfigureAwait(false);
                overrideFacts = await FormulaOverrideFacts
                    .LoadAsync(
                        db, snapshot, [.. group.Select(i => (i.Id, i.TableDefId))], periodKey, ct, cellBindings,
                        await OverrideOwnersAsync([.. group.Select(i => (i, snapshot, projectId))], periodKey, ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }

            foreach (var instance in group)
            {
                var sheetKey = sheetOf[instance.Id];
                var sheetDefId = sheetKey.SheetDefId;

                var columns = snapshot.ColumnsById.Values
                    .Where(c => c.TableDefId == instance.TableDefId)
                    .ToList();

                // ⚠ D-214: код аркуша — зі знімка, що вже в руках; без нього
                // роль, звужена аркушами, у рішеннях зрізу не діяла б.
                var sheetCode = SheetCodeOf(snapshot, sheetDefId);
                var instanceTableCode = snapshot.Sheets
                    .SelectMany(s => s.Tables)
                    .FirstOrDefault(t => t.Id == instance.TableDefId)?.Code;

                // ✎ D-443: рівень надання — на таблицю зрізу (рішення комірок).
                var shared = sharedBySheet[sheetKey] with
                {
                    SheetCode = sheetCode,
                    ParticipatesInDocument = grants.Count > 0,
                    ParticipationLevel = DocumentParticipation.LevelAt(grants, sheetCode, instanceTableCode, periodKey),
                };

                // ✎ B75 (Q4): версія без погодження — старий стан аркуша (Submitted/Approved) правку не замикає.
                if (snapshot.WorkflowNone)
                {
                    shared = shared with { SheetStatus = DocumentStatus.Draft };
                }

                DelegationFacts? delegation = null;
                if (assignments.TryGetValue(documentId, out var owned))
                {
                    var tableCode = instanceTableCode;

                    var narrowed = EditAssignmentGuard.Narrow(
                        owned.Facts,
                        new EditSliceFacts(shared.SheetCode, tableCode, periodKey, false, null));

                    if (narrowed.Count > 0)
                    {
                        delegation = new DelegationFacts(
                            profile.UserId, owned.OwnerUserId, tableCode, narrowed, clock.UtcNow);
                    }
                }

                var monthShared = NoMonthShared;
                (CellAccessContext Context, IReadOnlyList<int> Periods)? annual = null;
                var dependents = GeneralInputDependents.None;
                List<int> approvedMonths = [];
                int? integrationYear = null;
                var integrationCalendar = Persistence.ApprovableMonths.None;
                IReadOnlyDictionary<int, (string Code, IReadOnlyList<int> Months)> otherApproved = NoOtherSheetsApproved;
                IReadOnlyDictionary<int, IReadOnlyList<long>> readerCopies = NoReaderCopies;
                var instanceTable = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId);
                // ✎ b14 P2 (H4): «річна» таблиця — за предикатом роутера (MonthsInColumns АБО «екземпляр на період» версії
                // «рік + місячні колонки», D-474: одна копія на рік у якорі), а не лише за LayoutKind.
                var isYearTable = instanceTable is not null && monthRouter?.AppliesToTable(instanceTable) == true;

                // A copy of the sheet keeps its months apart: its rows have no month of their own.
                var hasRowMonths = isYearTable && sheetKey.SheetCopyId is null && RowMonths.Has(instanceTable!);
                // ✎ D-474 (6): місячна колонка належить СВОЄМУ періоду в будь-якій таблиці, не лише MonthsInColumns —
                // січнева колонка таблиці PerPeriodInstance так само замкнена, коли січень закрито.
                var hasOtherMonthColumn = !profile.IsIntegrationWriter
                    && !profile.IsSimulation
                    && instanceTable is not null
                    && columns.Any(c => c.IsMonthColumn && c.MonthNumber is { } m && m != periodKey.Sequence);

                // fx-integration-approved-month: an integration write stays on the state of its own period, with one exception:
                // the shared values of a year sheet belong to every month, so an approved month refuses them.
                if (profile.IsIntegrationWriter
                    && !snapshot.WorkflowNone
                    && isYearTable)
                {
                    integrationApproved ??= await ApprovedMonthsAsync(
                        [.. instances.Select(i => i.DocumentId).Distinct()], ct).ConfigureAwait(false);
                    approvedMonths = integrationApproved.GetValueOrDefault((documentId, periodKey.Year, sheetKey)) ?? [];
                    integrationYear = periodKey.Year;
                    integrationCalendars ??= await Persistence.ApprovableMonths.LoadAsync(
                        db, clock.UtcNow, [.. instances.Select(i => i.DocumentId).Distinct()], ct).ConfigureAwait(false);
                    integrationCalendar = integrationCalendars.GetValueOrDefault((documentId, periodKey.Year)) ?? Persistence.ApprovableMonths.None;

                    // Other sheets that read a shared value: their approved months show numbers made from it.
                    dependents = await DependentsAsync(dependentsByVersion, VersionOfSheet(snapshot, sheetDefId), ct)
                        .ConfigureAwait(false);
                    if (dependents.AllReaderSheets().Any(r => r != sheetDefId))
                    {
                        otherApproved = integrationApproved
                            .Where(a => a.Key.DocumentId == documentId && a.Key.Year == periodKey.Year && a.Key.Sheet.SheetDefId != sheetDefId)
                            .GroupBy(a => a.Key.Sheet.SheetDefId)
                            .ToDictionary(
                                g => g.Key,
                                g => (SheetCodeOf(snapshot, g.Key) ?? string.Empty,
                                    (IReadOnlyList<int>)[.. g.SelectMany(a => a.Value).Distinct().Order()]));
                        readerCopiesAll ??= await SheetCopiesAsync(documentId, ct).ConfigureAwait(false);
                        readerCopies = readerCopiesAll;
                    }
                }

                // ✎ D-474: маршрутизація — властивість версії шаблону, тож питаємо про ТАБЛИЦЮ, а не про прапор.
                var annualRouting = isYearTable && !profile.IsIntegrationWriter && !profile.IsSimulation;
                if (hasOtherMonthColumn || annualRouting)
                {
                    if (!monthStatesBySheet.TryGetValue(sheetKey, out var monthStates))
                    {
                        if (!monthEnvironmentRead)
                        {
                            monthEnvironment = await MonthEnvironmentAsync(documentId, periodKey, ct).ConfigureAwait(false);
                            monthEnvironmentRead = true;
                        }

                        monthStates = monthEnvironment is null
                            ? new Dictionary<byte, MonthState>()
                            : await MonthStatesAsync(monthEnvironment, documentId, sheetKey, periodKey, ct)
                                .ConfigureAwait(false);

                        // ✎ B75 (Q4): і стани аркуша інших місяців — так само ігноруються для версії без погодження.
                        if (snapshot.WorkflowNone)
                        {
                            monthStates = monthStates.ToDictionary(
                                m => m.Key, m => m.Value with { Status = DocumentStatus.Draft });
                        }

                        monthStatesBySheet[sheetKey] = monthStates;
                    }

                    // Q-17: річний агрегат — за місяцями, що мають рядок періоду в календарі (разом із місяцем екземпляра).
                    if (annualRouting
                        && monthEnvironment is { } calendar
                        && calendar.States.ContainsKey((byte)periodKey.Sequence))
                    {
                        var periodStates = new List<PeriodState>(12);
                        var sheetStatuses = new List<DocumentStatus>(12);
                        var keys = new List<int>(12);
                        for (byte month = 1; month <= 12; month++)
                        {
                            if (!calendar.States.ContainsKey(month))
                            {
                                continue;
                            }

                            if (month == periodKey.Sequence)
                            {
                                periodStates.Add(shared.PeriodState);
                                sheetStatuses.Add(shared.SheetStatus);
                                keys.Add(periodKey.Value);
                            }
                            else if (monthStates.TryGetValue(month, out var other))
                            {
                                periodStates.Add(other.State);
                                sheetStatuses.Add(other.Status);
                                keys.Add(other.PeriodKey);
                            }
                        }

                        annual = (shared with
                        {
                            // ✎ b14 (D-579): шаблон з «вікном року» — стан річних даних від меж року проєкту + зміщення,
                            // а не агрегат місяців (людина 25.11: HSE401 правиться до архівації року).
                            PeriodState = calendar.YearWindowState ?? AnnualPeriodRule.AggregateState(periodStates),
                            SheetStatus = AnnualPeriodRule.AggregateStatus(sheetStatuses),
                        }, keys);

                        // ✎ B79: затверджені місяці року й індекс «стовпець → є залежні формули» — для правила залежних
                        // місяців. Індекс — похідне версії в кеші метаданих (один запит на ревізію версії), і лише для
                        // таблиць із річним контекстом. Версія без погодження: стани вже зведено до Draft вище.
                        var approved = new List<int>();
                        for (var i = 0; i < keys.Count; i++)
                        {
                            if (DependentMonthsRule.Blocks(sheetStatuses[i]))
                            {
                                approved.Add(keys[i]);
                            }
                        }

                        approvedMonths = approved;
                        dependents = await DependentsAsync(
                                dependentsByVersion, VersionOfSheet(snapshot, sheetDefId), ct)
                            .ConfigureAwait(false);

                        // ✎ Квіз 16.11 (людина: «і користувач має побачити чому»): затверджені місяці ІНШИХ аркушів-читачів
                        // — один запит на групу (документ × рік), лише коли в індексі є читачі з інших аркушів.
                        var readers = dependents.AllReaderSheets();
                        if (readers.Count > 0 && (readers.Count > 1 || !readers.Contains(sheetDefId)))
                        {
                            otherApprovedAll ??= await OtherSheetsApprovedAsync(documentId, keys, snapshot, ct)
                                .ConfigureAwait(false);
                            readerCopiesAll ??= await SheetCopiesAsync(documentId, ct).ConfigureAwait(false);
                            otherApproved = otherApprovedAll
                                .Where(p => p.Key != sheetDefId)
                                .ToDictionary(p => p.Key, p => p.Value);
                            readerCopies = readerCopiesAll;
                        }
                    }

                    if ((hasOtherMonthColumn || hasRowMonths) && monthStates.Count > 0)
                    {
                        monthShared = monthStates.ToDictionary(
                            s => s.Key,
                            s => (shared with
                            {
                                PeriodState = s.Value.State,
                                SheetStatus = s.Value.Status,
                            }, s.Value.PeriodKey));
                    }
                }

                var addedRows = NoRowsAfterApproval;
                var lateColumns = NoLateColumns;
                if ((annual?.Periods ?? integrationCalendar.Months) is { Count: > 0 } year
                    && (approvedMonths.Count > 0 || otherApproved.Values.Any(o => o.Months.Count > 0)))
                {
                    rowsAfterApproval ??= await RowsAfterApprovalAsync(documentId, year, periodKey.Value, ct).ConfigureAwait(false);

                    // The shared values of the original sheet are kept in the first month of the year, of a sheet copy in its own.
                    var home = sheetKey.SheetCopyId is null ? year[0] : periodKey.Value;
                    // Rows added after the same approvals share ONE set: the table view keys its decisions by it (`RowClass`).
                    var sets = new Dictionary<string, HashSet<(int SheetDefId, int Period)>>(StringComparer.Ordinal);
                    addedRows = rowsAfterApproval
                        .Where(r => r.TableDefId == instance.TableDefId && r.RowCopyId == sheetKey.SheetCopyId && r.RowPeriod == home)
                        .GroupBy(r => r.RowKey, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(
                            g => g.Key,
                            g =>
                            {
                                var older = ApprovalsOlderThanRow(g, sheetKey);
                                var name = string.Join(';', older.Order());
                                return sets.TryGetValue(name, out var same) ? same : sets[name] = older;
                            },
                            StringComparer.OrdinalIgnoreCase);

                    // With every month approved there is no open one the value could belong to: the approvals protect the column then.
                    if (approvedMonths.Count < year.Count)
                    {
                        lateColumnApprovals ??= await LateColumnApprovalsAsync(documentId, year, ct).ConfigureAwait(false);
                        lateColumns = ApprovalsOlderThanColumns(lateColumnApprovals, sheetKey);
                    }
                }

                result[instance.Id] = new SliceContext(
                    periodKey, instance.TableDefId, sheetDefId, shared, columns, snapshot, ruleContext)
                {
                    Delegation = delegation,
                    DocumentHasAssignments = documentHasAssignments,
                    ComputedCells = ComputedCellsOf(snapshot, instance.TableDefId),
                    Overrides = overrideFacts.GetValueOrDefault(instance.Id) ?? FormulaOverrideFacts.None,
                    MonthShared = monthShared,
                    Annual = annual,
                    RoutesOwnership = annualRouting,
                    RowMonthPeriods = !hasRowMonths ? NoRowMonths : (annual?.Periods ?? integrationCalendar.Months).ToHashSet(),
                    RoutesComputed = annualRouting && sheetKey.SheetCopyId is null
                                     && monthRouter!.RoutesComputedVersion(snapshot.TemplateVersionId),
                    LockedRows = LockedRowsOf(lockedRows, sheetKey.SheetCopyId, sheetCode, instanceTableCode),
                    Dependents = dependents,
                    ApprovedMonths = approvedMonths,
                    RowsAfterApproval = addedRows,
                    LateColumns = lateColumns,
                    IntegrationYear = integrationYear,
                    IntegrationLockMonths = integrationCalendar.CouldBeApproved,
                    OtherSheetsApproved = otherApproved,
                    ReaderCopies = readerCopies,
                };
            }
        }

        return result;
    }

    /// <summary>
    /// ✎ D-603/D-118: те, що <see cref="SliceContextsAsync"/> читає на групу «документ × період», — для всіх груп виклику
    /// пакетом (<see cref="SliceBatchAsync"/>).
    /// </summary>
    private sealed class SliceBatch(DateTime decisionNow)
    {
        /// <summary>Годинник рішень пакета (поштучно — свій на кожне читання умов).</summary>
        public DateTime DecisionNow { get; } = decisionNow;

        /// <summary>Знімок шаблону документа.</summary>
        public Dictionary<long, TemplateVersionSnapshot> Snapshots { get; } = [];

        /// <summary>Період → рядки умов документів (<see cref="ContextStatesAsync"/>).</summary>
        public Dictionary<int, Dictionary<long, ContextStateRow>> States { get; } = [];

        /// <summary>Період → стани аркушів і копій документів.</summary>
        public Dictionary<int, Dictionary<(long DocumentId, int SheetDefId, long? SheetCopyId), DocumentStatus>> Statuses { get; } = [];

        /// <summary>Передачі документів пакета, що їх мають (шукаються лише за своїм документом).</summary>
        public IReadOnlyDictionary<long, (int OwnerUserId, IReadOnlyList<EditAssignmentFact> Facts)> Assignments { get; set; }
            = EmptyAssignments;

        /// <summary>(версія, проєкт, період) → правила доступу періоду.</summary>
        public Dictionary<(int Version, int ProjectId, int Period), PeriodRuleContext> Rules { get; } = [];

        /// <summary>Екземпляри, чиї вікна чинності є в <see cref="Rules"/>.</summary>
        public HashSet<long> RuleInstances { get; } = [];

        /// <summary>Позначки ручних значень екземплярів пакета.</summary>
        public Dictionary<long, FormulaOverrideFacts> Overrides { get; } = [];

        /// <summary>Екземпляри, для яких <see cref="Overrides"/> прочитано.</summary>
        public HashSet<long> OverrideInstances { get; } = [];

        public ContextStateRow? StateOf(long documentId, int period)
            => States.TryGetValue(period, out var rows) && rows.TryGetValue(documentId, out var row) ? row : null;
    }

    /// <summary>
    /// The tables whose manual marks lie partly in other months (year layout): only the ones with a formula a person could
    /// replace, and never a copy of a sheet: it keeps all its cells, and so its marks, in its own month.
    /// </summary>
    private async Task<Dictionary<long, OverrideOwners>> OverrideOwnersAsync(
        IReadOnlyList<(SliceInstance Instance, TemplateVersionSnapshot Snapshot, int ProjectId)> instances, PeriodKey periodKey,
        CancellationToken ct)
    {
        var result = new Dictionary<long, OverrideOwners>();
        if (monthRouter is not { Enabled: true })
        {
            return result;
        }

        foreach (var (instance, snapshot, projectId) in instances)
        {
            if (instance.SheetCopyId is not null
                || snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId) is not { } table
                || !Application.Documents.FormulaOverride.FormulaOverridePolicy.For(table).CanHoldTyped)
            {
                continue;
            }

            var columns = await Application.Documents.FormulaOverride.ComputedColumnOwners
                .ForAsync(monthRouter, projectId, table, periodKey, ct)
                .ConfigureAwait(false);
            if (columns.Count > 0)
            {
                result[instance.Id] = new OverrideOwners(instance.DocumentId, instance.TableDefId, columns);
            }
        }

        return result;
    }

    /// <summary>
    /// ✎ D-603/D-118 (пакет синку PI): читання <see cref="SliceContextsAsync"/> для багатьох груп — сталою кількістю
    /// звернень: знімки (1 + кеш метаданих), умови й стани аркушів (2 на період), передачі (1, лише коли є), правила
    /// періоду (на версію × проєкт × період), позначки (1 на знімок × період).
    /// </summary>
    /// <remarks>
    /// ⛔ Ті самі запити й правила, що й поштучно (умови — <see cref="ContextOfStateAsync"/>, стан першого аркуша —
    /// перший знайдений рядок, решти — «немає рядка — Draft»); вікна чинності й позначки ключовані <c>TableRow.Id</c> /
    /// екземпляром, тож спільний словник дає кожному рівно його. Документа, якого пакет не знайшов, у пакеті немає — він
    /// іде поштучним шляхом із тією самою відмовою.
    /// </remarks>
    private async Task<SliceBatch> SliceBatchAsync(
        AccessProfile profile, IReadOnlyList<IGrouping<(long DocumentId, int PeriodKeyValue), SliceInstance>> groups,
        CancellationToken ct)
    {
        var batch = new SliceBatch(clock.UtcNow);
        var documentIds = groups.Select(g => g.Key.DocumentId).Distinct().ToList();

        // Знімки: проєкт і версія документів — одним запитом (той самий вираз, що й SnapshotAsync), знімок — раз на версію.
        var scopes = await SnapshotScopes(db.Documents.AsNoTracking().Where(d => documentIds.Contains(d.Id)))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var snapshotOf = new Dictionary<(int ProjectId, int VersionId, bool Multi), TemplateVersionSnapshot>();
        foreach (var scope in scopes)
        {
            var key = (scope.ProjectId, scope.TemplateVersionId, scope.Multi);
            if (!snapshotOf.TryGetValue(key, out var snapshot))
            {
                snapshotOf[key] = snapshot = await ProjectReadSnapshotAsync(scope.ProjectId, scope.TemplateVersionId, scope.Multi, ct)
                    .ConfigureAwait(false);
            }

            batch.Snapshots[scope.DocumentId] = snapshot;
        }

        // Умови документів і стани аркушів — на період.
        foreach (var period in groups.Select(g => g.Key.PeriodKeyValue).Distinct())
        {
            var (rows, statuses) = await ContextStatesAsync(
                    [.. groups.Where(g => g.Key.PeriodKeyValue == period).Select(g => g.Key.DocumentId).Distinct()],
                    new PeriodKey(period), batch.DecisionNow, ct)
                .ConfigureAwait(false);
            batch.States[period] = rows;
            batch.Statuses[period] = statuses;
        }

        // Передачі — лише документи з ознакою, одним читанням.
        var withAssignments = batch.States.Values
            .SelectMany(rows => rows.Values)
            .Where(r => r.HasAssignments)
            .Select(r => r.DocumentId)
            .Distinct()
            .ToList();
        if (withAssignments.Count > 0)
        {
            batch.Assignments = await EditAssignmentsAsync(profile, withAssignments, ct).ConfigureAwait(false);
        }

        // Правила періоду й позначки — групи, у яких є і знімок, і умови (решта піде поштучно).
        var covered = groups
            .Where(g => batch.Snapshots.ContainsKey(g.Key.DocumentId) && batch.StateOf(g.Key.DocumentId, g.Key.PeriodKeyValue) is not null)
            .ToList();

        foreach (var byRules in covered.GroupBy(g => (
                     Version: batch.Snapshots[g.Key.DocumentId].TemplateVersionId,
                     ProjectId: batch.StateOf(g.Key.DocumentId, g.Key.PeriodKeyValue)!.ProjectId,
                     Period: g.Key.PeriodKeyValue)))
        {
            var ids = byRules.SelectMany(g => g.Select(i => i.Id)).ToList();
            batch.Rules[byRules.Key] = await PeriodRuleContextAsync(
                    byRules.Key.Version, byRules.Key.ProjectId, ids, new PeriodKey(byRules.Key.Period), ct)
                .ConfigureAwait(false);
            batch.RuleInstances.UnionWith(ids);
        }

        // Позначки — одним запитом на період (політики — зі знімка кожного документа, прив'язки — з кешу версії).
        var bindingsOf = new Dictionary<int, Ecr.Application.Documents.CellSources.CellSourceBindingSet?>();
        foreach (var byPeriod in covered.GroupBy(g => g.Key.PeriodKeyValue))
        {
            var routed = new List<(SliceInstance Instance, TemplateVersionSnapshot Snapshot, int ProjectId)>();
            var instances = new List<(long InstanceId, int TableDefId, TemplateVersionSnapshot Snapshot, Ecr.Application.Documents.CellSources.CellSourceBindingSet? Bindings)>();
            foreach (var group in byPeriod)
            {
                var snapshot = batch.Snapshots[group.Key.DocumentId];
                if (!bindingsOf.TryGetValue(snapshot.TemplateVersionId, out var cellBindings))
                {
                    bindingsOf[snapshot.TemplateVersionId] = cellBindings = cellSources is null
                        ? null
                        : await cellSources.ForVersionAsync(snapshot.TemplateVersionId, ct).ConfigureAwait(false);
                }

                instances.AddRange(group.Select(i => (i.Id, i.TableDefId, snapshot, cellBindings)));
                var projectId = batch.StateOf(group.Key.DocumentId, group.Key.PeriodKeyValue)!.ProjectId;
                routed.AddRange(group.Select(i => (i, snapshot, projectId)));
            }

            foreach (var (id, facts) in await FormulaOverrideFacts
                         .LoadManyAsync(
                             db, instances, new PeriodKey(byPeriod.Key), ct,
                             await OverrideOwnersAsync(routed, new PeriodKey(byPeriod.Key), ct).ConfigureAwait(false))
                         .ConfigureAwait(false))
            {
                batch.Overrides[id] = facts;
            }

            batch.OverrideInstances.UnionWith(instances.Select(i => i.InstanceId));
        }

        return batch;
    }

    /// <summary>
    /// <see cref="SheetContextsAsync"/> з пакетно прочитаних умов: перший аркуш — <see cref="ContextOfStateAsync"/> зі станом
    /// першого знайденого рядка, решта — той самий <c>with</c>, «немає рядка — Draft».
    /// </summary>
    private async Task<IReadOnlyDictionary<SheetKey, CellAccessContext>> SheetContextsOfStateAsync(
        ContextStateRow state,
        Dictionary<(long DocumentId, int SheetDefId, long? SheetCopyId), DocumentStatus> statuses,
        PeriodKey periodKey,
        IReadOnlyList<SheetKey> sheets,
        DateTime decisionNow,
        CancellationToken ct)
    {
        var documentId = state.DocumentId;
        var firstStatus = statuses.TryGetValue((documentId, sheets[0].SheetDefId, sheets[0].SheetCopyId), out var known)
            ? known
            : (DocumentStatus?)null;
        var first = await ContextOfStateAsync(
                state with { SheetStatus = firstStatus }, periodKey, sheets[0].SheetDefId, sheets[0].SheetCopyId, decisionNow, ct)
            .ConfigureAwait(false);

        var result = new Dictionary<SheetKey, CellAccessContext>(sheets.Count) { [sheets[0]] = first };
        foreach (var sheet in sheets.Skip(1))
        {
            result[sheet] = first with
            {
                SheetDefId = sheet.SheetDefId,
                SheetCopyId = sheet.SheetCopyId,
                SheetStatus = statuses.TryGetValue((documentId, sheet.SheetDefId, sheet.SheetCopyId), out var status)
                    ? status
                    : DocumentStatus.Draft,
            };
        }

        return result;
    }

    /// <summary>✎ B79: версія шаблону, якій належить аркуш (знімок проєкту з кількома версіями — об'єднання їхніх аркушів).</summary>
    private static int VersionOfSheet(TemplateVersionSnapshot snapshot, int sheetDefId)
        => snapshot.Sheets.FirstOrDefault(s => s.Id == sheetDefId)?.TemplateVersionId ?? snapshot.TemplateVersionId;

    /// <summary>✎ B79 (квіз 16.11): аркуш документа → Id його КОПІЙ (включених) — для замків аркушів-читачів. Один запит.</summary>
    /// <remarks>
    /// By the code of the sheet, in every version of its template: after a move from a later year on the copies name the sheets
    /// of the new version, and the earlier months stand on the old one. A sheet without the same code there is not found.
    /// </remarks>
    private async Task<Dictionary<int, IReadOnlyList<long>>> SheetCopiesAsync(long documentId, CancellationToken ct)
    {
        var rows = await (
                from copy in db.DocumentSheets.AsNoTracking()
                where copy.DocumentId == documentId && copy.CopyOfId != null && copy.IsIncluded
                join named in db.SheetDefs.AsNoTracking() on copy.SheetDefId equals named.Id
                join current in db.TemplateVersions.AsNoTracking() on named.TemplateVersionId equals current.Id
                join version in db.TemplateVersions.AsNoTracking() on current.TemplateId equals version.TemplateId
                join sheet in db.SheetDefs.AsNoTracking()
                    on new { TemplateVersionId = version.Id, named.Code } equals new { sheet.TemplateVersionId, sheet.Code }
                select new { SheetDefId = sheet.Id, copy.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.SheetDefId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<long>)[.. g.Select(r => r.Id).Order()]);
    }

    /// <summary>
    /// ✎ B79 (квіз 16.11): аркуш документа → його ЗАТВЕРДЖЕНІ місяці серед <paramref name="yearKeys"/> (будь-яка копія
    /// аркуша — формула копії теж читає стовпець), з кодом аркуша. Версія без погодження нічого не затверджує
    /// (<c>ExceptWorkflowNone</c>, як і для аркуша самого зрізу). Один запит.
    /// </summary>
    private async Task<Dictionary<int, (string Code, IReadOnlyList<int> Months)>> OtherSheetsApprovedAsync(
        long documentId, IReadOnlyList<int> yearKeys, TemplateVersionSnapshot snapshot, CancellationToken ct)
    {
        var keys = yearKeys.ToList();
        var rows = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => a.DocumentId == documentId
                        && keys.Contains(a.PeriodKey)
                        && a.Status == DocumentStatus.Approved)
            .ExceptWorkflowNone(db)
            .Select(a => new { a.SheetDefId, a.PeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.SheetDefId)
            .ToDictionary(
                g => g.Key,
                g => (SheetCodeOf(snapshot, g.Key) ?? string.Empty,
                    (IReadOnlyList<int>)[.. g.Select(r => r.PeriodKey).Distinct().Order()]));
    }

    /// <summary>
    /// ✎ B79: індекс стовпців версії, які читає хоч одна ЖИВА формула (<see cref="GeneralInputDependents"/>).
    /// </summary>
    /// <remarks>
    /// Живе в кеші метаданих поруч зі знімком (ключ — ревізія версії; <c>Publish</c> і структурні правки його скидають,
    /// як і граф <c>ListFormulaDependenciesAsync</c>): граф пише лише публікація. <paramref name="loaded"/> — щоб групи
    /// одного запиту не питали кеш двічі.
    /// </remarks>
    private async Task<GeneralInputDependents> DependentsAsync(
        Dictionary<int, GeneralInputDependents> loaded, int templateVersionId, CancellationToken ct)
    {
        if (loaded.TryGetValue(templateVersionId, out var found))
        {
            return found;
        }

        found = await metadata
            .GetDerivedAsync(
                templateVersionId,
                GeneralInputDependents.DerivedKind,
                async token => GeneralInputDependents.From((await (
                        from dependency in db.FormulaDependencies.AsNoTracking()
                        join formula in db.FormulaDefs.AsNoTracking() on dependency.FormulaDefId equals formula.Id
                        join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                        join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                        where sheet.TemplateVersionId == templateVersionId
                              && !formula.IsDeleted
                              && dependency.TableDefId != null
                              && (dependency.DependsOnKind == 0 || dependency.DependsOnKind == 3 || dependency.DependsOnKind == 5)
                        select new { dependency, ReaderSheet = sheet.Id })
                    .ToListAsync(token)
                    .ConfigureAwait(false)).Select(r => (r.dependency, r.ReaderSheet))),
                ct)
            .ConfigureAwait(false);

        loaded[templateVersionId] = found;
        return found;
    }

    /// <summary>
    /// ✎ B75: діючі на <c>clock.UtcNow</c> блокування рядків документа за період, власник яких — НЕ <paramref name="userId"/>
    /// (власник блокування править рядок і далі, Q1).
    /// </summary>
    private async Task<IReadOnlyList<RowLockKey>> ActiveRowLocksAsync(
        long documentId, PeriodKey periodKey, int userId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var periodValue = periodKey.Value;
        var rows = await db.RowLocks
            .AsNoTracking()
            .Where(x => x.DocumentId == documentId
                        && x.PeriodKeyValue == periodValue
                        && x.ReleasedAt == null
                        && x.LockFrom <= now
                        && x.LockUntil > now
                        && x.OwnerUserId != userId)
            .Select(x => new { x.SheetCopyId, x.SheetCode, x.TableCode, x.RowKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(x => new RowLockKey(x.SheetCopyId, x.SheetCode, x.TableCode, x.RowKey))];
    }

    /// <summary>
    /// ✎ B75: ключі заблокованих рядків одного зрізу — копія аркуша, код АРКУША й код таблиці мають збігатися (F13 D2: код
    /// таблиці унікальний лише в межах аркуша).
    /// </summary>
    private static IReadOnlySet<string> LockedRowsOf(
        IReadOnlyList<RowLockKey> locks, long? sheetCopyId, string? sheetCode, string? tableCode)
    {
        if (locks.Count == 0 || tableCode is null)
        {
            return NoLockedRows;
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in locks)
        {
            // ⚠ Невідомий код аркуша — збіг за таблицею (fail-closed: зайва відмова краща за пропущене блокування).
            if (item.SheetCopyId == sheetCopyId
                && (sheetCode is null || string.Equals(item.SheetCode, sheetCode, StringComparison.Ordinal))
                && string.Equals(item.TableCode, tableCode, StringComparison.Ordinal))
            {
                result.Add(item.RowKey);
            }
        }

        return result.Count == 0 ? NoLockedRows : result;
    }

    /// <summary>Стани періодів року документа (ефективні, на <c>clock.UtcNow</c>) за номером місяця.</summary>
    /// <param name="Year">Рік періоду екземпляра.</param>
    /// <param name="States">Місяць (<c>Period.Sequence</c>) → ефективний стан; місяця без рядка періоду немає.</param>
    /// <param name="YearWindowState">
    /// ✎ b14 (D-579): шаблон документа з «вікном року» — стан річних даних (<see cref="Domain.Services.YearEditWindowRule"/>);
    /// <c>null</c> — шаблон без вікна, діє агрегат місяців.
    /// </param>
    private sealed record MonthEnvironment(
        int Year, IReadOnlyDictionary<byte, PeriodState> States, PeriodState? YearWindowState = null);

    /// <summary>Умови місячної колонки: стан її періоду, стан аркуша за цей період і ключ періоду.</summary>
    private sealed record MonthState(PeriodState State, DocumentStatus Status, int PeriodKey);

    /// <summary>
    /// P2-A: стани періодів року — ОДНИМ читанням проєкту й ОДНИМ — періодів; <c>null</c> — проєкт не місячний
    /// (номер періоду не дорівнює місяцю, відповідності «місяць k → період k» немає: <c>SubmissionPeriodSelector</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Стан для РІШЕННЯ — той самий, що в <see cref="BuildContextAsync"/> (F-08, ФВ-1.8): для активного проєкту
    /// <c>Effective</c> на <c>clock.UtcNow</c> з тим самим вікном року, для чернетки — збережений.
    /// </remarks>
    private async Task<MonthEnvironment?> MonthEnvironmentAsync(long documentId, PeriodKey instancePeriod, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var yearFirst = instancePeriod.Year * 100;
        var anchorKey = yearFirst + 1;
        var project = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new
                {
                    p.Id,
                    p.Status,
                    p.PeriodKind,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.WindowOffsetDays,
                    p.TimeZoneId,

                    // ✎ b14 (D-579) → project-window (етап 2): правило шаблону документа в проєкті (doc.ProjectTemplate) —
                    // тим самим запитом (без зайвого звернення на шляху Land); рішення про річні дані — спільний
                    // YearEditWindowFacts.Decide (те саме бере перерахунок), про місяці — TemplateRuleFacts.
                    // ⚠ Той самий шаблон, що YearEditWindowFacts.StateAsync (без TemplateId — через версію якоря).
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == d.ProjectId
                                  && ((d.TemplateId != null && pt.TemplateId == d.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (d.TemplateId == null
                                              ? EcrDbContext.VersionOf(d.ProjectId, anchorKey)
                                              : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, anchorKey))))
                            from pp in db.PeriodPolicies.Where(x => (int?)x.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                    // ✎ project-window (етап 2, рішення координатора B): рядка doc.ProjectTemplate немає — прапорець шаблону, як на main
                    // (та сама умова шаблону, що доти); типове правило — ProjectTemplate.DefaultRuleKind (місячність перевіряє Decide).
                    YearWindowFlag = db.Templates.Any(t => t.YearEditWindow
                        && db.TemplateVersions.Any(v => v.TemplateId == t.Id
                            && v.Id == (d.TemplateId == null
                                ? EcrDbContext.VersionOf(d.ProjectId, anchorKey)
                                : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, anchorKey)))),

                    // Приймальна 08.11 (i): місяці року, відкриті лише для ЦЬОГО документа, — тим самим запитом.
                    Reopened = db.DocumentPeriodReopens
                        .Where(x => x.DocumentId == documentId
                                    && x.PeriodKeyValue > yearFirst
                                    && x.PeriodKeyValue <= yearFirst + 12
                                    && x.ClosedAt == null
                                    && x.OpenUntil > now)
                        .Select(x => x.PeriodKeyValue)
                        .ToList(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (project is null || project.PeriodKind != PeriodKind.Monthly)
        {
            return null;
        }

        // Q-17: той самий предикат календаря року, що й у маршрутизації місячних стовпців.
        var rows = await Persistence.PeriodCalendar.YearPeriods(db, project.Id, instancePeriod.Year)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var systemDefault = await SystemDefaultForAsync(project.WindowOffsetDays, ct).ConfigureAwait(false);

        // ✎ project-window (етап 2): перемикач автоповернення — той самий кеш налаштувань, що й зміщення.
        var window = (Application.Projects.ProjectWindowResolution.OrDefault(windowResolver).Resolve(
            new Application.Ports.ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId),
            systemDefault) with
        {
            YearEndAutoReopen = await Application.Projects.ProjectWindowResolution
                .YearEndAutoReopenAsync(windowDefaults, ct).ConfigureAwait(false),
        }).PeriodGrace;

        var facts = new Application.Ports.ProjectWindowFacts(
            project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId);
        var active = project.Status == ProjectStatus.Active;
        var states = new Dictionary<byte, PeriodState>(rows.Count);
        foreach (var row in rows)
        {
            var effective = active ? PeriodStates.Effective(row, now, window) : row.State;

            // ✎ project-window (етап 2): правило шаблону (помісячне чи «усе вікно — всі дані») — поверх стану проєкту.
            effective = await TemplateRuleFacts.PeriodStateAsync(
                    effective, project.Rule, row, active, facts, windowResolver, windowDefaults, now, ct)
                .ConfigureAwait(false);
            states[row.Sequence] = Domain.Services.DocumentPeriodReopenRule.Apply(
                effective, project.Reopened.Contains(row.PeriodKeyValue));
        }

        // ✎ b14 (D-579, огляд H-2): вікно року — тим самим помічником, що й перерахунок (RecalculationJob, кнопка).
        var yearWindow = YearEditWindowFacts.Decide(
            project.Rule?.Kind ?? Domain.Entities.Documents.ProjectTemplate.DefaultRuleKind(project.YearWindowFlag, project.PeriodKind),
            project.Status, project.PeriodKind,
            project.WindowOffsetDays, systemDefault, project.TimeZoneId, instancePeriod.Year, now, project.Rule?.WindowOffsetDays);

        return new MonthEnvironment(instancePeriod.Year, states, yearWindow);
    }

    /// <summary>Approved months (period keys, ascending) of the sheets and sheet copies of the documents, by year. One query.</summary>
    private async Task<Dictionary<(long DocumentId, int Year, SheetKey Sheet), List<int>>> ApprovedMonthsAsync(
        List<long> documentIds, CancellationToken ct)
    {
        var rows = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => documentIds.Contains(a.DocumentId) && a.Status == DocumentStatus.Approved)
            .Select(a => new { a.DocumentId, a.SheetDefId, a.SheetCopyId, a.PeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => (r.DocumentId, new PeriodKey(r.PeriodKey).Year, new SheetKey(r.SheetDefId, r.SheetCopyId)))
            .ToDictionary(g => g.Key, g => g.Select(r => r.PeriodKey).Order().ToList());
    }

    /// <summary>
    /// A live row of the document added after an approval of the year, with one approval: <c>Older</c> — the approval was
    /// made before the row was added.
    /// </summary>
    internal sealed record RowAfterApproval(
        int TableDefId, long? RowCopyId, int RowPeriod, string RowKey, int SheetDefId, long? SheetCopyId, int Period, bool Older);

    /// <summary>
    /// Rows added after at least one approval of the year, from the row journal (<c>aud.RowChange</c>), against every approval
    /// of the year. The journal is matched by the id of the row that is alive now, so a deleted and added again row counts by
    /// its last adding.
    /// </summary>
    /// <remarks>
    /// ⛔ No journal entry (a row of the template, a row older than the journal, an approval without a time) — the row counts
    /// as one that existed: the approval protects it. The table is the one of the row now: after a move to another template
    /// version the journal keeps the id of the old one.
    /// </remarks>
    private async Task<List<RowAfterApproval>> RowsAfterApprovalAsync(
        long documentId, IReadOnlyList<int> year, int instancePeriod, CancellationToken ct)
    {
        var (first, last) = (year[0], year[^1]);
        var approved = (byte)DocumentStatus.Approved;
        var added = (byte)RowChangeAction.Added;
        return await db.Database
            .SqlQuery<RowAfterApproval>($"""
                WITH approval AS
                (
                    SELECT a.SheetDefId, a.SheetCopyId, a.PeriodKey, a.ApprovedAt
                    FROM wf.ApprovalState a
                    WHERE a.DocumentId = {documentId} AND a.PeriodKey BETWEEN {first} AND {last}
                      AND a.Status = {approved} AND a.ApprovedAt IS NOT NULL
                ),
                added AS
                (
                    SELECT i.TableDefId, i.SheetCopyId AS RowCopyId, c.PeriodKey AS RowPeriod, r.RowKey, MAX(c.ChangedAt) AS AddedAt
                    FROM aud.RowChange c
                    JOIN doc.TableRow r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
                    JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                    WHERE c.DocumentId = {documentId} AND c.PeriodKey IN ({first}, {instancePeriod})
                      AND c.Action = {added} AND c.ChangedAt > (SELECT MIN(ApprovedAt) FROM approval)
                    GROUP BY i.TableDefId, i.SheetCopyId, c.PeriodKey, r.RowKey
                )
                SELECT d.TableDefId, d.RowCopyId, d.RowPeriod, d.RowKey, a.SheetDefId, a.SheetCopyId, a.PeriodKey AS Period,
                       CAST(CASE WHEN a.ApprovedAt < d.AddedAt THEN 1 ELSE 0 END AS bit) AS Older
                FROM added d CROSS JOIN approval a
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>An approval of the year with one column it does not cover, or once with <c>null</c> when it covers them all.</summary>
    internal sealed record LateColumnApproval(int SheetDefId, long? SheetCopyId, int Period, int? ColumnDefId);

    /// <summary>The approvals of the year with the columns that are late for them, for all sheets of the document. One query.</summary>
    private Task<List<LateColumnApproval>> LateColumnApprovalsAsync(long documentId, IReadOnlyList<int> year, CancellationToken ct)
    {
        var (first, last) = (year[0], year[^1]);
        return (
                from a in db.ApprovalStates.AsNoTracking()
                where a.DocumentId == documentId && a.PeriodKey >= first && a.PeriodKey <= last && a.Status == DocumentStatus.Approved
                join m in db.ApprovedLateColumns.AsNoTracking() on a.Id equals m.ApprovalStateId into marks
                from mark in marks.DefaultIfEmpty()
                select new LateColumnApproval(a.SheetDefId, a.SheetCopyId, a.PeriodKey, (int?)mark!.ColumnDefId))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Approvals each late column is newer than, by the same rule as for a row: the own sheet by its own copy, another sheet only when
    /// the column is newer than the approval of every copy of it.
    /// </summary>
    private static IReadOnlyDictionary<int, HashSet<(int SheetDefId, int Period)>> ApprovalsOlderThanColumns(
        List<LateColumnApproval> approvals, SheetKey own)
    {
        if (!approvals.Exists(a => a.ColumnDefId is not null))
        {
            return NoLateColumns;
        }

        var result = new Dictionary<int, HashSet<(int SheetDefId, int Period)>>();
        foreach (var month in approvals.Where(a => a.SheetDefId != own.SheetDefId || a.SheetCopyId == own.SheetCopyId)
                     .GroupBy(a => (a.SheetDefId, a.Period)))
        {
            var copies = month.Select(a => a.SheetCopyId).Distinct().Count();
            foreach (var column in month.Where(a => a.ColumnDefId is not null).GroupBy(a => a.ColumnDefId!.Value).Where(c => c.Count() == copies))
            {
                if (!result.TryGetValue(column.Key, out var older))
                {
                    result[column.Key] = older = [];
                }

                older.Add(month.Key);
            }
        }

        return result;
    }

    /// <summary>
    /// Approvals the row is newer than. The own sheet — by its own copy; another sheet — only when the row is newer than the
    /// approval of every copy of it.
    /// </summary>
    private static HashSet<(int SheetDefId, int Period)> ApprovalsOlderThanRow(IEnumerable<RowAfterApproval> rows, SheetKey own)
        =>
        [
            .. rows
                .Where(r => r.SheetDefId != own.SheetDefId || r.SheetCopyId == own.SheetCopyId)
                .GroupBy(r => (r.SheetDefId, r.Period))
                .Where(g => g.All(r => r.Older))
                .Select(g => g.Key),
        ];

    /// <summary>
    /// P2-A: для кожного місяця року, КРІМ місяця періоду екземпляра, — стан його періоду й стан аркуша за цей період
    /// (один запит до <c>wf.ApprovalState</c> на аркуш усього року).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>Scheduled</c> (і періоду без рядка) → <c>Open</c>: внесення наперед (Land T9a) не ламається. Правку
    /// <c>Submitted</c>/<c>Approved</c>/<c>Closed</c> місяця це не відкриває — вони лишаються самі собою.
    /// </remarks>
    private async Task<IReadOnlyDictionary<byte, MonthState>> MonthStatesAsync(
        MonthEnvironment environment, long documentId, SheetKey sheet, PeriodKey instancePeriod, CancellationToken ct)
    {
        var first = environment.Year * 100;
        var sheetDefId = sheet.SheetDefId;
        var sheetCopyId = sheet.SheetCopyId;
        var statuses = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => a.DocumentId == documentId
                        && a.SheetDefId == sheetDefId
                        && a.SheetCopyId == sheetCopyId // RS: стани місяців — тієї самої копії
                        && a.PeriodKey > first
                        && a.PeriodKey <= first + 12)
            .Select(a => new { a.PeriodKey, a.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var statusByKey = new Dictionary<int, DocumentStatus>();
        foreach (var status in statuses)
        {
            statusByKey.TryAdd(status.PeriodKey, status.Status);
        }

        var result = new Dictionary<byte, MonthState>(12);
        for (byte month = 1; month <= 12; month++)
        {
            if (month == instancePeriod.Sequence)
            {
                continue;
            }

            var key = first + month;
            var state = environment.States.TryGetValue(month, out var found) ? found : PeriodState.Scheduled;
            result[month] = new MonthState(
                state == PeriodState.Scheduled ? PeriodState.Open : state,
                statusByKey.TryGetValue(key, out var sheetStatus) ? sheetStatus : DocumentStatus.Draft,
                key);
        }

        return result;
    }

    /// <summary>Передачі документів для користувача профілю: документ → автор і факти.</summary>
    /// <remarks>
    /// ⚠ Порожньо без звернення до бази для симуляції (запис відхилено раніше) й
    /// системних шляхів (D3). Проєкція — `EditAssignmentFactsReader`, спільна з
    /// повторною перевіркою під блокуванням аркуша.
    /// </remarks>
    private static readonly IReadOnlyDictionary<long, (int OwnerUserId, IReadOnlyList<EditAssignmentFact> Facts)>
        EmptyAssignments = new Dictionary<long, (int, IReadOnlyList<EditAssignmentFact>)>();

    private async Task<IReadOnlyDictionary<long, (int OwnerUserId, IReadOnlyList<EditAssignmentFact> Facts)>>
        EditAssignmentsAsync(AccessProfile profile, List<long> documentIds, CancellationToken ct)
    {
        if (profile.IsSimulation || profile.IsIntegrationWriter || documentIds.Count == 0)
        {
            return new Dictionary<long, (int, IReadOnlyList<EditAssignmentFact>)>();
        }

        var loaded = await Persistence.EditAssignmentFactsReader
            .LoadAsync(db, documentIds, profile.UserId, forUpdate: false, ct, clock.UtcNow)
            .ConfigureAwait(false);

        // ⛔ P2-2: передача діє лише поки делегатор може її видавати (див. WithDelegatorRightsAsync).
        var now = clock.UtcNow;
        var result = new Dictionary<long, (int, IReadOnlyList<EditAssignmentFact>)>(loaded.Count);
        foreach (var (documentId, found) in loaded)
        {
            result[documentId] = (
                found.OwnerUserId,
                await WithDelegatorRightsAsync(documentId, found.OwnerUserId, found.Facts, now, ct).ConfigureAwait(false));
        }

        return result;
    }

    /// <summary>
    /// Спільні умови доступу для кількох аркушів одного документа за період.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheets">Аркуші з копіями (RS; копія <c>null</c> — оригінал); щонайменше один.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Аркуш → умови, рівні тим, що дав би <see cref="BuildContextAsync"/> з цим аркушем.</returns>
    /// <remarks>
    /// ⛔ Перший аркуш — рівно <see cref="BuildContextAsync"/>, як і доти. Для
    /// решти від нього відрізняються ЛИШЕ два поля — <c>SheetDefId</c> і
    /// <c>SheetStatus</c> (умови про аркуш, без колонки й вікна доступу:
    /// жодне інше поле від аркуша не залежить), тож вони беруться одним
    /// запитом до <c>wf.ApprovalState</c> з тим самим фільтром і тим самим
    /// правилом «немає рядка — <c>Draft</c>».
    /// </remarks>
    private async Task<IReadOnlyDictionary<SheetKey, CellAccessContext>> SheetContextsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyList<SheetKey> sheets, CancellationToken ct)
    {
        var first = await BuildContextAsync(
                documentId, periodKey, sheets[0].SheetDefId, ct, sheets[0].SheetCopyId)
            .ConfigureAwait(false);

        var result = new Dictionary<SheetKey, CellAccessContext>(sheets.Count) { [sheets[0]] = first };

        if (sheets.Count == 1)
        {
            return result;
        }

        var others = sheets.Skip(1).ToList();
        var otherSheetIds = others.Select(s => s.SheetDefId).Distinct().ToList();
        var periodValue = periodKey.Value;

        // RS: стани оригіналів і копій тих самих аркушів — одним запитом; ключ — (аркуш, копія).
        var states = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => a.DocumentId == documentId
                        && a.PeriodKey == periodValue
                        && otherSheetIds.Contains(a.SheetDefId))
            .Select(a => new { a.SheetDefId, a.SheetCopyId, a.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var statuses = new Dictionary<SheetKey, DocumentStatus>();
        foreach (var state in states)
        {
            statuses.TryAdd(new SheetKey(state.SheetDefId, state.SheetCopyId), state.Status);
        }

        foreach (var sheet in others)
        {
            result[sheet] = first with
            {
                SheetDefId = sheet.SheetDefId,
                SheetCopyId = sheet.SheetCopyId,
                SheetStatus = statuses.TryGetValue(sheet, out var status) ? status : DocumentStatus.Draft,
            };
        }

        return result;
    }

    /// <summary>Аркуш і його копія (RS; <c>null</c> — оригінал): одиниця стану й умов доступу.</summary>
    /// <param name="SheetDefId">Аркуш шаблону.</param>
    /// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    private readonly record struct SheetKey(int SheetDefId, long? SheetCopyId);

    private static readonly IReadOnlyDictionary<int, SourceValidity> EmptyWindows
        = new Dictionary<int, SourceValidity>();

    private static readonly IReadOnlyDictionary<long, IReadOnlyDictionary<int, SourceValidity>>
        EmptySourceWindows = new Dictionary<long, IReadOnlyDictionary<int, SourceValidity>>();

    /// <summary>Результати умов <c>Expression</c>.</summary>
    /// <remarks>
    /// ⛔ Порожньо, і це ВИДНО, а не сховано: обчислення виразу
    /// над рядком потребує рушія діалекту шаблонів на шляху перевірки
    /// прав, а цей шлях має бюджет 50 мс на весь зріз (<c>ФВ-6.10</c>).
    /// Правило виду <c>Expression</c> при цьому НЕ блокує нічого
    /// мовчки: <see cref="PeriodAccessRules"/> трактує необчислену умову
    /// як «не застосовується», а не як заборону.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, bool> EmptyExpressions
        = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>Спільні для зрізу дані правил доступу до періоду.</summary>
    /// <param name="Rules">Правила версії шаблону.</param>
    /// <param name="CurrentSequence">Поточний період проєкту; <c>null</c> — не визначений.</param>
    /// <param name="SourceWindows">Рядок → колонка → вікно чинності обраного запису.</param>
    private sealed record PeriodRuleContext(
        IReadOnlyList<PeriodAccessRuleDef> Rules,
        byte? CurrentSequence,
        IReadOnlyDictionary<long, IReadOnlyDictionary<int, SourceValidity>> SourceWindows);

    /// <summary>
    /// Збирає все, що потрібно правилам доступу, ЗА КІЛЬКА ЗАПИТІВ НА ЗРІЗ
    /// — не за запитом на комірку.
    /// </summary>
    /// <remarks>
    /// ⛔ Спокуса реалізувати <c>SourceWindow</c> походом у довідник на
    /// кожну комірку велика, і вона тиха: тести на трьох рядках
    /// пройдуть, а бюджет впаде лише на реальному зрізі 500×60.
    /// Саме тому кількість запитів стереже окремий тест.
    ///
    /// ⚠ Другий і третій запити виконуються ЛИШЕ тоді, коли є правило
    /// відповідного виду. Шаблон без них — а це більшість — не платить
    /// за механізм нічим.
    /// </remarks>
    private async Task<PeriodRuleContext> PeriodRuleContextAsync(
        int templateVersionId, int projectId, IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey,
        CancellationToken ct)
    {
        var rules = await db.PeriodAccessRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rules.Count == 0)
        {
            return new PeriodRuleContext(rules, null, EmptySourceWindows);
        }

        byte? currentSequence = null;
        if (rules.Exists(r => r.RuleKind == PeriodAccessRuleKind.RelativeWindow))
        {
            // Поточний період — з календаря проєкту, а не з годинника
            // сервера: проєкт із закріпленим періодом (`D-77`) інакше
            // поводився б не так, як показує.
            currentSequence = await db.Projects
                .AsNoTracking()
                .Where(p => p.Id == projectId && p.CurrentPeriodId != null)
                .Join(db.Periods, p => p.CurrentPeriodId!.Value, x => x.Id, (_, x) => (byte?)x.Sequence)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        var sourceColumns = rules
            .Where(r => r.RuleKind == PeriodAccessRuleKind.SourceWindow)
            .Select(r => r.SourceColumnDefId)
            .OfType<int>()
            .Distinct()
            .ToList();

        if (sourceColumns.Count == 0)
        {
            return new PeriodRuleContext(rules, currentSequence, EmptySourceWindows);
        }

        // ⛔ ОДИН запит на весь зріз: посилання рядків на записи довідника
        // разом із вікнами чинності цих записів.
        var references = await SourceWindowQuery(db, tableInstanceIds, periodKey, sourceColumns)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var windows = references
            .GroupBy(r => r.TableRowId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyDictionary<int, SourceValidity>)g.ToDictionary(
                    r => r.ColumnDefId,
                    r => new SourceValidity(r.ValidFrom, r.ValidTo)));

        return new PeriodRuleContext(rules, currentSequence, windows);
    }

    /// <summary>
    /// Посилання рядків зрізу на записи довідника разом із вікнами чинності.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableInstanceIds">
    /// Екземпляри таблиць одного періоду (P8: один запит на всі зрізи групи,
    /// а не на кожен).
    /// </param>
    /// <param name="periodKey">Період екземплярів — він же ключ партиції.</param>
    /// <param name="sourceColumns">Колонки, на які дивляться правила <c>SourceWindow</c>.</param>
    /// <returns>Незавершений запит.</returns>
    /// <remarks>
    /// ⛔ <c>PeriodKey</c> стоїть на ОБОХ партиціонованих таблицях, а не лише на
    /// <c>doc.CellValue</c>. Рівність по ключу партиції в умові з'єднання
    /// (<c>cell.PeriodKey = row.PeriodKey</c>) оптимізатор здебільшого
    /// розкриває транзитивно, але «здебільшого» — не критерій для гарячого
    /// шляху: досить одного плану, де він цього не зробив, і
    /// <c>doc.TableRow</c> читається всіма партиціями. Явний предикат коштує
    /// нуль і знімає питання.
    ///
    /// ⚠ <b>public static</b> — з тієї ж причини, що й
    /// <see cref="SliceRowsQuery"/>: сторож <c>WR-05</c> перевіряє
    /// <c>ToQueryString()</c> саме бойового запиту.
    /// </remarks>
    public static IQueryable<SourceWindowRow> SourceWindowQuery(
        EcrDbContext db, IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey,
        IReadOnlyCollection<int> sourceColumns)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        ArgumentNullException.ThrowIfNull(sourceColumns);

        return from cell in db.CellValues.AsNoTracking()
               join row in db.TableRows.AsNoTracking()
                   on new { cell.PeriodKeyValue, Id = cell.TableRowId }
                   equals new { row.PeriodKeyValue, row.Id }
               join entry in db.RegistryEntries.AsNoTracking()
                   on cell.ValueRegistryEntryId!.Value equals entry.Id
               where tableInstanceIds.Contains(row.TableInstanceId)
                     && cell.PeriodKeyValue == periodKey.Value
                     && row.PeriodKeyValue == periodKey.Value
                     && !row.IsDeleted
                     && cell.ValueRegistryEntryId != null
                     && sourceColumns.Contains(cell.ColumnDefId)
               select new SourceWindowRow(
                   cell.TableRowId, cell.ColumnDefId, entry.ValidFrom, entry.ValidTo);
    }

    /// <inheritdoc />
    public Task<EditDecision> CanSubmitAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => CanSubmitCoreAsync(profile, documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanSubmitCopyAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => CanSubmitCoreAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Подання аркуша (копія — <c>null</c>) або копії: стан — саме цієї копії (RS).</summary>
    private async Task<EditDecision> CanSubmitCoreAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var context = await BuildContextAsync(
                documentId, periodKey, sheetDefId, ct, sheetCopyId)
            .ConfigureAwait(false);
        context = await WithSheetCodeAsync(profile, documentId, context, ct).ConfigureAwait(false);
        context = await WithParticipationAsync(profile, documentId, context, ct).ConfigureAwait(false);

        if (DenyIfInvisible(profile, context) is { } invisible)
        {
            return invisible;
        }

        // ⚠ При поданні блокує БУДЬ-ЯКА помилка валідації будь-якого рівня
        // (ФВ-5.19), на відміну від запису, де блокує лише коміркова (D-90):
        // подана форма йде назовні цілком, і рядкова помилка в ній — це
        // неправильний звіт.
        //
        // ⛔ T2-01: тут НЕ читається збережений підсумок (`ErrorCount` останнього
        // «Перевірити»). Він застарілий одразу після правки даних: відмова `403`
        // «domain rule» за ним лишалась, хоч помилку вже виправлено (допомагав
        // лише ручний Validate). Блокування по помилках валідації робить сам
        // `SubmitSheetHandler` — СВІЖИМ прогоном під блокуванням аркуша
        // (422 ECR-SUB-4221 зі списком), тож рішення про права його не дублює.
        return EditRules.CanSubmit(profile, context, hasBlockingErrors: false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ C-7 (аудит 2026-11): те саме збагачення умов, що в <see cref="CanSubmitCoreAsync"/> (код аркуша, участь,
    /// період з <see cref="BuildContextAsync"/>), але без стану аркуша — відкликається поданий аркуш. Вікно доступу
    /// не рахується: відкликання не пише даних (як і доти).
    /// </remarks>
    public async Task<bool> HasSubmitGrantAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.IsSimulation)
        {
            return false;
        }

        var context = await BuildContextAsync(
                documentId, periodKey, sheetDefId, ct, sheetCopyId)
            .ConfigureAwait(false);
        context = await WithSheetCodeAsync(profile, documentId, context, ct).ConfigureAwait(false);
        context = await WithParticipationAsync(profile, documentId, context, ct).ConfigureAwait(false);

        return EditRules.MeetsSubmit(
            profile, context.ProjectId, EditRules.Effective(profile, context with { TableDefId = 0, ColumnDefId = 0 }));
    }

    /// <inheritdoc />
    public async Task<bool> TakesPartInSheetAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.IsSimulation)
        {
            return false;
        }

        var context = await BuildContextAsync(documentId, periodKey, sheetDefId, ct, sheetCopyId).ConfigureAwait(false);
        context = await WithSheetCodeAsync(profile, documentId, context, ct).ConfigureAwait(false);
        context = await WithParticipationAsync(profile, documentId, context, ct).ConfigureAwait(false);
        return EditRules.Effective(profile, context with { TableDefId = 0, ColumnDefId = 0 }) >= GrantLevel.Write
               || EditRules.ReachesApproval(profile, context);
    }

    /// <inheritdoc />
    public Task<EditDecision> CanApproveAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => CanApproveCoreAsync(profile, documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanApproveCopyAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => CanApproveCoreAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Затвердження аркуша або копії (RS).</summary>
    private async Task<EditDecision> CanApproveCoreAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ⛔ Поштучне рішення — пакетне з одним профілем: ОДИН шлях правил (AN-59).
        return (await CanApproveManyCoreAsync([profile], documentId, sheetDefId, periodKey, sheetCopyId, null, ct)
            .ConfigureAwait(false))[0];
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EditDecision>> CanApproveManyAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId,
        KnownStepRole? knownStep, CancellationToken ct)
        => CanApproveManyCoreAsync(profiles, documentId, sheetDefId, periodKey, sheetCopyId, knownStep, ct);

    /// <summary>
    /// Затвердження аркуша або копії для кількох профілів: умови аркуша, маршрут і крок читаються ОДИН раз, залежне від
    /// профілю (код аркуша, надання учасника, видимість) — у пам'яті або множинним запитом, рішення — те саме
    /// <see cref="EditRules.CanApprove"/> на кожен профіль.
    /// </summary>
    private async Task<IReadOnlyList<EditDecision>> CanApproveManyCoreAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId,
        KnownStepRole? knownStep, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (profiles.Count == 0)
        {
            return [];
        }

        var shared = await BuildContextAsync(
                documentId, periodKey, sheetDefId, ct, sheetCopyId)
            .ConfigureAwait(false);

        var contexts = new CellAccessContext[profiles.Count];
        for (var i = 0; i < profiles.Count; i++)
        {
            contexts[i] = await WithSheetCodeAsync(profiles[i], documentId, shared, ct).ConfigureAwait(false);
        }

        await ParticipationContextsAsync(profiles, documentId, contexts, ct).ConfigureAwait(false);
        await WithOwnWorkAsync(profiles, documentId, contexts, ct).ConfigureAwait(false);

        var decisions = new EditDecision[profiles.Count];
        int? stepRoleId = knownStep?.RoleId;
        int? alternativeRoleId = knownStep?.AlternativeRoleId;
        var stepRead = knownStep is not null;
        for (var i = 0; i < profiles.Count; i++)
        {
            if (DenyIfInvisible(profiles[i], contexts[i]) is { } invisible)
            {
                decisions[i] = invisible;
                continue;
            }

            // ⚠ Маршрут читається ЛИШЕ при затвердженні, а не в кожному рішенні
            // про доступ: затверджують рідко, а комірки читають тисячами.
            // ✎ P-1129-ACCESS: у режимі власника крок маршруту рішення не змінює (`EditRules.CanApprove`) — не читається.
            if (!stepRead && !profiles[i].IsOwnerScoped(contexts[i].ProjectId))
            {
                var step = await CurrentApprovalStepCoreAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct)
                    .ConfigureAwait(false);
                stepRoleId = step?.RoleId;
                alternativeRoleId = step?.AlternativeRoleId;
                stepRead = true;
            }

            decisions[i] = EditRules.CanApprove(profiles[i], contexts[i], stepRoleId, alternativeRoleId);
        }

        return decisions;
    }

    /// <inheritdoc />
    public async Task<AccessProfile?> BuildProfileByOwnRolesAsync(int userId, CancellationToken ct)
        => (await BuildProfilesAsync([userId], withGroups: false, ct).ConfigureAwait(false)).GetValueOrDefault(userId);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<int, AccessProfile>> BuildProfilesAsync(IReadOnlyCollection<int> userIds, CancellationToken ct)
        => BuildProfilesAsync(userIds, withGroups: true, ct);

    private async Task<IReadOnlyDictionary<int, AccessProfile>> BuildProfilesAsync(
        IReadOnlyCollection<int> userIds, bool withGroups, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);

        var result = new Dictionary<int, AccessProfile>();
        var batch = new List<int>();
        foreach (var id in userIds.Distinct())
        {
            // Групи беруться з токена лише для власної сесії — її профіль будується поштучно (як і в BuildProfileAsync).
            if (withGroups && GroupSidsFor(id).Count > 0)
            {
                try
                {
                    result[id] = await BuildProfileAsync(id, ct).ConfigureAwait(false);
                }
                catch (AccessDeniedException)
                {
                    // Вимкнений обліковий запис профілю не має.
                }
            }
            else
            {
                batch.Add(id);
            }
        }

        if (batch.Count == 0)
        {
            return result;
        }

        // Штамп, ознака учасника й призначення (усі, найновіші першими, як у BuildProfileAsync) — ОДНИМ запитом.
        var (dayBefore, dayAfter) = DaysAroundNow();
        var accounts = await db.Users
            .AsNoTracking()
            .Where(u => batch.Contains(u.Id) && u.IsActive)
            .Select(u => new { u.Id, u.SecurityStamp, Participates = db.EditAssignmentRecipients.Any(r => r.UserId == u.Id), StandsIn = db.OwnerStandIns.Any(s => s.StandInUserId == u.Id && s.EndedAt == null && s.FirstDay <= dayAfter && s.LastDay >= dayBefore), Assignments = db.RoleAssignments.Where(a => a.UserId == u.Id).OrderByDescending(a => a.Id).ToList() })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (accounts.Count == 0)
        {
            return result;
        }

        var byUser = accounts.ToDictionary(a => a.Id, a => a.Assignments);
        var ownerScoped = await OwnerScopedProjectsAsync(ct).ConfigureAwait(false);
        var calendar = await CalendarAsync(byUser.Values.Any(l => l.Exists(HasDates)), ct).ConfigureAwait(false);
        var roleIds = byUser.Values.SelectMany(l => l).Where(calendar.IsEffective).Select(a => a.RoleId).Distinct().ToList();
        IReadOnlyList<PermissionRow> permissions = [];
        IReadOnlyList<GrantRow> grants = [];
        if (roleIds.Count > 0)
        {
            permissions = await db.RolePermissions.AsNoTracking()
                .Where(rp => roleIds.Contains(rp.RoleId))
                .Select(rp => new PermissionRow(rp.RoleId, rp.PermissionCode))
                .ToListAsync(ct).ConfigureAwait(false);
            grants = await db.ResourceGrants.AsNoTracking()
                .Where(g => roleIds.Contains(g.RoleId))
                .Select(g => new GrantRow(g.RoleId, g.ResourceKind, g.ResourceId, g.Level, g.IsDeny))
                .ToListAsync(ct).ConfigureAwait(false);
        }

        foreach (var account in accounts)
        {
            var userId = account.Id;
            var stamp = account.SecurityStamp;
            var participates = account.Participates;
            var assignments = byUser.GetValueOrDefault(userId) ?? [];

            // Той самий ключ кешу, що й у BuildProfileAsync (без груп: відбиток груп порожній).
            var variant = OwnerScopedKeyed(ParticipationKeyed(
                AssignmentRowsFingerprint([.. assignments.Select(x => new AssignmentRow(
                    x.Id, x.RoleId, x.UserId, x.PrincipalSid, x.ScopeJson, x.ValidFrom, x.ValidTo))], calendar),
                participates), ownerScoped);

            var profile = await profileCache
                .GetOrCreateAsync(
                    userId, stamp, variant,
                    token => AssembleProfileAsync(userId, stamp, variant, participates, ownerScoped, assignments, calendar, permissions, grants, token),
                    ct)
                .ConfigureAwait(false);

            result[userId] = currentUser.IsIntegrationJob && currentUser.UserId == userId
                ? IntegrationWriter(profile)
                : await AdministratorAsync(profile, ct).ConfigureAwait(false);
        }

        var standing = accounts.Where(a => a.StandsIn && !result[a.Id].IsIntegrationWriter).Select(a => result[a.Id]).ToList();
        if (standing.Count > 0)
        {
            foreach (var profile in await WithStandInsAsync(standing, ct).ConfigureAwait(false))
            {
                result[profile.UserId] = profile;
            }
        }

        return result;
    }

    /// <inheritdoc />
    public Task<EditDecision> CanReopenAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => CanReopenCoreAsync(profile, documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanReopenCopyAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => CanReopenCoreAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Повернення в роботу аркуша або копії (RS).</summary>
    private async Task<EditDecision> CanReopenCoreAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var context = await BuildContextAsync(
                documentId, periodKey, sheetDefId, ct, sheetCopyId)
            .ConfigureAwait(false);
        context = await WithSheetCodeAsync(profile, documentId, context, ct).ConfigureAwait(false);
        context = await WithParticipationAsync(profile, documentId, context, ct).ConfigureAwait(false);

        if (DenyIfInvisible(profile, context) is { } invisible)
        {
            return invisible;
        }

        CellAccessContext[] own = [context];
        await WithOwnWorkAsync([profile], documentId, own, ct).ConfigureAwait(false);
        context = own[0];

        // ⛔ P2-4: роль кроку маршруту, як при затвердженні. Submitted — поточний крок; Approved — останній крок
        // (CurrentStepId після затвердження порожній). Маршруту немає — перевірки немає. Маршрут читається лише коли
        // стан дозволяє повернення й грант сягає Approve (чиста перевірка без бази) — решта не платить запитом.
        int? requiredRoleId = null;
        int? alternativeRoleId = null;
        // ✎ P-1129-ACCESS (10-v2.3): у режимі власника передумова — `IsOwnerModeApprover` (власник із Submit повертає),
        // а маршрут не читається (`EditRules.CanReopen` його ігнорує).
        if (context.SheetStatus is DocumentStatus.Submitted or DocumentStatus.Approved
            && !profile.IsOwnerScoped(context.ProjectId)
            && EditRules.ReachesApproval(profile, context))
        {
            if (context.SheetStatus == DocumentStatus.Submitted)
            {
                var step = await CurrentApprovalStepCoreAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct)
                    .ConfigureAwait(false);
                (requiredRoleId, alternativeRoleId) = (step?.RoleId, step?.AlternativeRoleId);
            }
            else
            {
                (requiredRoleId, alternativeRoleId) = await LastApprovalStepRoleAsync(documentId, periodKey, ct)
                    .ConfigureAwait(false);
            }
        }

        return EditRules.CanReopen(profile, context, requiredRoleId, alternativeRoleId);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-6: пакет для місяців річного аркуша (<c>submission-target</c>). Умови кожного періоду — ті самі поля, що
    /// <see cref="BuildContextAsync"/> (стан проєкту, ефективний стан періоду з винятком документа, стан аркуша, ознаки
    /// передач і блокувань рядків), але ДВОМА запитами на всі періоди; код аркуша й надання учасника — раз на документ
    /// (від періоду не залежать, рівень учасника рахується на період тим самим <see cref="ApplyParticipationAsync"/>);
    /// крок маршруту — з того самого читання стану аркуша; маршрут — раз на версію шаблону періоду і лише тоді, коли
    /// рішення без ролі кроку вже «так» (роль кроку лише ДОДАЄ відмову: <see cref="EditRules.CanApprove"/>,
    /// <see cref="EditRules.CanReopen"/>). Рішення — ті самі <c>EditRules</c>, що поштучно (тест еквівалентності
    /// <c>SheetPeriodRightsEquivalenceTests</c>). Період без рядка в календарі проєкту — поштучним шляхом.
    /// </remarks>
    public async Task<SheetPeriodRights> SheetPeriodRightsAsync(
        AccessProfile profile,
        long documentId,
        int sheetDefId,
        long? sheetCopyId,
        IReadOnlyCollection<PeriodKey> approve,
        IReadOnlyCollection<PeriodKey> submitGrant,
        IReadOnlyCollection<PeriodKey> reopen,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(approve);
        ArgumentNullException.ThrowIfNull(submitGrant);
        ArgumentNullException.ThrowIfNull(reopen);

        var approved = new HashSet<int>();
        var granted = new HashSet<int>();
        var reopened = new HashSet<int>();
        var keys = approve.Concat(submitGrant).Concat(reopen).Select(k => k.Value).Distinct().ToList();
        if (keys.Count == 0)
        {
            return new SheetPeriodRights(approved, granted, reopened);
        }

        var facts = await PeriodContextsAsync(documentId, sheetDefId, sheetCopyId, keys, ct).ConfigureAwait(false);

        // Код аркуша й надання учасника — від періоду не залежать: раз на документ.
        var contexts = new Dictionary<int, CellAccessContext>();
        if (facts.Count > 0)
        {
            var first = facts.Values.First().Context;
            var coded = await WithSheetCodeAsync(profile, documentId, first, ct).ConfigureAwait(false);
            IReadOnlyList<ParticipationGrant> grants = [];
            if (profile.HasDocumentParticipations
                && !profile.IsIntegrationWriter
                && first.HasEditAssignments
                && !profile.DeniesProject(first.ProjectId))
            {
                var locked = db.Database.CurrentTransaction is not null;
                grants = (await ParticipationGrantsAsync(profile, [documentId], ct, locked).ConfigureAwait(false))
                    .TryGetValue(documentId, out var mine) ? mine : [];
            }

            var sheetCode = coded.SheetCode;
            if (grants.Count > 0 && sheetCode is null)
            {
                sheetCode = SheetCodeOf(await SnapshotAsync(documentId, ct).ConfigureAwait(false), sheetDefId);
            }

            foreach (var (key, fact) in facts)
            {
                var context = coded.SheetCode is null ? fact.Context : fact.Context with { SheetCode = coded.SheetCode };
                if (grants.Count > 0)
                {
                    context = await ApplyParticipationAsync(documentId, context with { SheetCode = sheetCode }, grants, ct)
                        .ConfigureAwait(false);
                }

                contexts[key] = context;
            }
        }

        // Маршрут — раз на версію шаблону; альтернативна роль — раз на маршрут.
        var routes = new Dictionary<int, (Domain.Entities.Workflow.ApprovalRoute? Route, int? Alternative)>();
        async Task<(Domain.Entities.Workflow.ApprovalRoute? Route, int? Alternative)> RouteOfAsync(PeriodFacts fact)
        {
            if (!routes.TryGetValue(fact.TemplateVersionId, out var found))
            {
                var route = await workflow.FindRouteAsync(fact.Context.ProjectId, fact.TemplateVersionId, ct).ConfigureAwait(false);
                found = (route, route is null ? null : await AlternativeRoleOfAsync(route, ct).ConfigureAwait(false));
                routes[fact.TemplateVersionId] = found;
            }

            return found;
        }

        // Поточний крок — правило `CurrentApprovalStepCoreAsync` над прочитаним кроком.
        async Task<(int? RoleId, int? Alternative)> CurrentStepRolesAsync(PeriodFacts fact)
        {
            var (route, alternative) = await RouteOfAsync(fact).ConfigureAwait(false);
            if (route is null || route.Steps.Count == 0 || route.StepAt(fact.CurrentStepId) is not { } current)
            {
                return (null, null);
            }

            return (current.RoleId, alternative);
        }

        foreach (var key in approve.Select(k => k.Value).Distinct())
        {
            if (!facts.TryGetValue(key, out var fact))
            {
                if ((await this.CanApproveOfAsync(profile, documentId, sheetDefId, new PeriodKey(key), sheetCopyId, ct).ConfigureAwait(false)).IsAllowed)
                {
                    approved.Add(key);
                }

                continue;
            }

            var context = contexts[key];
            if (DenyIfInvisible(profile, context) is not null || !EditRules.CanApprove(profile, context).IsAllowed)
            {
                continue;
            }

            var (roleId, alternative) = await CurrentStepRolesAsync(fact).ConfigureAwait(false);
            if (EditRules.CanApprove(profile, context, roleId, alternative).IsAllowed)
            {
                approved.Add(key);
            }
        }

        foreach (var key in submitGrant.Select(k => k.Value).Distinct())
        {
            if (!facts.ContainsKey(key))
            {
                if (await HasSubmitGrantAsync(profile, documentId, sheetDefId, new PeriodKey(key), sheetCopyId, ct).ConfigureAwait(false))
                {
                    granted.Add(key);
                }

                continue;
            }

            var context = contexts[key];
            if (!profile.IsSimulation
                && EditRules.MeetsSubmit(profile, context.ProjectId, EditRules.Effective(profile, context with { TableDefId = 0, ColumnDefId = 0 })))
            {
                granted.Add(key);
            }
        }

        foreach (var key in reopen.Select(k => k.Value).Distinct())
        {
            if (!facts.TryGetValue(key, out var fact))
            {
                if ((await this.CanReopenOfAsync(profile, documentId, sheetDefId, new PeriodKey(key), sheetCopyId, ct).ConfigureAwait(false)).IsAllowed)
                {
                    reopened.Add(key);
                }

                continue;
            }

            var context = contexts[key];
            if (DenyIfInvisible(profile, context) is not null || !EditRules.CanReopen(profile, context).IsAllowed)
            {
                continue;
            }

            // ⛔ P2-4 (як `CanReopenCoreAsync`): Submitted — поточний крок, Approved — останній крок маршруту періоду.
            int? requiredRoleId = null;
            int? alternativeRoleId = null;
            if (context.SheetStatus is DocumentStatus.Submitted or DocumentStatus.Approved
                && !profile.IsOwnerScoped(context.ProjectId)
                && EditRules.ReachesApproval(profile, context))
            {
                if (context.SheetStatus == DocumentStatus.Submitted)
                {
                    (requiredRoleId, alternativeRoleId) = await CurrentStepRolesAsync(fact).ConfigureAwait(false);
                }
                else
                {
                    var (route, alternative) = await RouteOfAsync(fact).ConfigureAwait(false);
                    if (route is not null && route.Steps.Count > 0)
                    {
                        (requiredRoleId, alternativeRoleId) = (route.Steps.OrderBy(s => s.Ordinal).Last().RoleId, alternative);
                    }
                }
            }

            if (EditRules.CanReopen(profile, context, requiredRoleId, alternativeRoleId).IsAllowed)
            {
                reopened.Add(key);
            }
        }

        return new SheetPeriodRights(approved, granted, reopened);
    }

    /// <summary>Умови аркуша за період, версія шаблону періоду (маршрут) і поточний крок — для пакета D-6.</summary>
    private sealed record PeriodFacts(CellAccessContext Context, int TemplateVersionId, int? CurrentStepId);

    /// <summary>
    /// ✎ D-6: <see cref="BuildContextAsync"/> для КІЛЬКОХ періодів одного аркуша — документ і проєкт одним запитом, періоди
    /// (з версією шаблону, станом і кроком аркуша, винятком документа, блокуваннями рядків) — другим. Ті самі поля й те
    /// саме правило ефективного стану; періоду без рядка в календарі в результаті немає (його рішення — поштучне).
    /// </summary>
    private async Task<Dictionary<int, PeriodFacts>> PeriodContextsAsync(
        long documentId, int sheetDefId, long? sheetCopyId, IReadOnlyCollection<int> keys, CancellationToken ct)
    {
        var decisionNow = clock.UtcNow;
        var document = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new
                {
                    d.ProjectId,
                    d.CreatedByUserId,
                    d.TemplateId,
                    p.Status,
                    p.IsArchiving,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.WindowOffsetDays,
                    p.TimeZoneId,
                    HasAssignments = db.EditAssignments.Any(x => x.DocumentId == documentId),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-DOC-0404",
                $"Документ {documentId} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        var projectId = document.ProjectId;
        var templateId = document.TemplateId;
        var periodRows = db.Periods.AsNoTracking().Where(x => x.ProjectId == projectId && keys.Contains(x.PeriodKeyValue));
        var rows = await (templateId is { } own
                ? periodRows.Select(x => new
                {
                    Period = x,
                    TemplateVersionId = EcrDbContext.TemplateVersionOf(projectId, own, x.PeriodKeyValue),
                    Sheet = db.ApprovalStates.Where(a => a.DocumentId == documentId && a.SheetDefId == sheetDefId
                                                         && a.PeriodKey == x.PeriodKeyValue && a.SheetCopyId == sheetCopyId)
                        .Select(a => new { a.Status, a.CurrentStepId }).FirstOrDefault(),
                    Reopened = db.DocumentPeriodReopens.Any(r => r.DocumentId == documentId && r.PeriodKeyValue == x.PeriodKeyValue
                                                                 && r.ClosedAt == null && r.OpenUntil > decisionNow),
                    RowLocks = db.RowLocks.Any(r => r.DocumentId == documentId && r.PeriodKeyValue == x.PeriodKeyValue
                                                    && r.ReleasedAt == null && r.LockUntil > decisionNow),

                    // ✎ project-window (етап 2): правило власного шаблону документа в проєкті.
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == projectId && pt.TemplateId == own
                            from pp in db.PeriodPolicies.Where(p => (int?)p.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                })
                : periodRows.Select(x => new
                {
                    Period = x,
                    TemplateVersionId = EcrDbContext.VersionOf(projectId, x.PeriodKeyValue),
                    Sheet = db.ApprovalStates.Where(a => a.DocumentId == documentId && a.SheetDefId == sheetDefId
                                                         && a.PeriodKey == x.PeriodKeyValue && a.SheetCopyId == sheetCopyId)
                        .Select(a => new { a.Status, a.CurrentStepId }).FirstOrDefault(),
                    Reopened = db.DocumentPeriodReopens.Any(r => r.DocumentId == documentId && r.PeriodKeyValue == x.PeriodKeyValue
                                                                 && r.ClosedAt == null && r.OpenUntil > decisionNow),
                    RowLocks = db.RowLocks.Any(r => r.DocumentId == documentId && r.PeriodKeyValue == x.PeriodKeyValue
                                                    && r.ReleasedAt == null && r.LockUntil > decisionNow),

                    // ✎ project-window (етап 2): шаблон без TemplateId — шаблон версії ПЕРІОДУ.
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == projectId
                                  && db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                                                  && v.Id == EcrDbContext.VersionOf(projectId, x.PeriodKeyValue))
                            from pp in db.PeriodPolicies.Where(p => (int?)p.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                }))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        Domain.Services.YearGraceWindow? window = document.Status == ProjectStatus.Active
            ? await GraceAsync(document.PeriodStart, document.PeriodEnd, document.WindowOffsetDays, document.TimeZoneId, ct)
                .ConfigureAwait(false)
            : null;

        var result = new Dictionary<int, PeriodFacts>();
        foreach (var row in rows)
        {
            // Те саме правило, що `BuildContextAsync`: ефективний стан лише для активного проєкту, далі — виняток документа.
            var periodState = document.Status != ProjectStatus.Active
                ? row.Period.State
                : PeriodStates.Effective(row.Period, decisionNow, window);
            periodState = await TemplateRuleFacts.PeriodStateAsync(
                    periodState,
                    row.Rule,
                    row.Period,
                    document.Status == ProjectStatus.Active,
                    new Application.Ports.ProjectWindowFacts(
                        document.PeriodStart, document.PeriodEnd, document.WindowOffsetDays, document.TimeZoneId),
                    windowResolver,
                    windowDefaults,
                    decisionNow,
                    ct)
                .ConfigureAwait(false);
            periodState = Domain.Services.DocumentPeriodReopenRule.Apply(periodState, row.Reopened);

            var context = new CellAccessContext(
                projectId,
                sheetDefId,
                TableDefId: 0,
                ColumnDefId: 0,
                document.Status,
                document.IsArchiving,
                periodState,
                row.Sheet?.Status ?? DocumentStatus.Draft,
                ColumnIsComputed: false,
                ColumnIsReadOnly: false,
                RowIsReadOnly: false)
            {
                Period = new PeriodKey(row.Period.PeriodKeyValue),
                HasEditAssignments = document.HasAssignments,
                HasRowLocks = row.RowLocks,
                SheetCopyId = sheetCopyId,
                DocumentOwnerUserId = document.CreatedByUserId,
                DocumentId = documentId,
            };

            result[row.Period.PeriodKeyValue] = new PeriodFacts(context, row.TemplateVersionId, row.Sheet?.CurrentStepId);
        }

        return result;
    }

    /// <summary>
    /// Роль ОСТАННЬОГО кроку маршруту документа за період і ✎ B155 альтернативна роль (загальний <c>Approver</c> на
    /// маршруті шаблону); обидві <c>null</c> — маршруту немає.
    /// </summary>
    /// <remarks>
    /// ⛔ D2 (B155, 16.11): версія — та сама, що й для поточного кроку (<see cref="RouteScopeAsync"/>): версія
    /// ПЕРІОДУ шаблону документа (власного, B74, або основного). Доти тут стояла чинна версія ПРОЄКТУ, і для
    /// документа з власним шаблоном (або періоду іншої версії) роль повернення бралась із чужого маршруту.
    /// </remarks>
    private async Task<(int? RoleId, int? AlternativeRoleId)> LastApprovalStepRoleAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var scope = await RouteScopeAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return (null, null);
        }

        var route = await workflow.FindRouteAsync(scope.Value.ProjectId, scope.Value.TemplateVersionId, ct)
            .ConfigureAwait(false);
        if (route is null || route.Steps.Count == 0)
        {
            return (null, null);
        }

        return (route.Steps.OrderBy(s => s.Ordinal).Last().RoleId,
            await AlternativeRoleOfAsync(route, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ B155: альтернативна роль кроків маршруту — вбудований загальний <c>Approver</c>, лише для маршруту ШАБЛОНУ
    /// (<see cref="Domain.Entities.Workflow.ApprovalRoute.AllowsGeneralApprover"/>); інакше <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Одне місце для поточного кроку (затвердження, правка поданого, повернення поданого) і для повернення
    /// затвердженого (<see cref="LastApprovalStepRoleAsync"/>): різні відповіді дали б аркуш, який загальний погоджувач
    /// затверджує, але не може повернути.
    /// </remarks>
    private async Task<int?> AlternativeRoleOfAsync(Domain.Entities.Workflow.ApprovalRoute route, CancellationToken ct)
        => route.AllowsGeneralApprover
            ? await workflow.GeneralApproverRoleIdAsync(ct).ConfigureAwait(false)
            : null;

    /// <inheritdoc />
    public Task<ApprovalStepView?> CurrentApprovalStepAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => CurrentApprovalStepCoreAsync(documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<ApprovalStepView?> CurrentCopyApprovalStepAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => CurrentApprovalStepCoreAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Область вибору маршруту документа за період: проєкт і версія шаблону ПЕРІОДУ.</summary>
    /// <remarks>
    /// Одне місце для поточного кроку й ролі повернення (D2): дві копії вже розійшлися раз.
    /// </remarks>
    private async Task<(int ProjectId, int TemplateVersionId)?> RouteScopeAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var scope = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            // ✎ RPT-STABLE B2: маршрут - версії ПЕРІОДУ аркуша (шкала), не чинної версії проєкту.
            // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
            .Select(d => new
            {
                Id = d.ProjectId,
                TemplateVersionId = d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, periodKey.Value)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey.Value),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return scope is null ? null : (scope.Id, scope.TemplateVersionId);
    }

    /// <summary>Крок маршруту аркуша або копії (RS): копія має власний крок за період.</summary>
    private async Task<ApprovalStepView?> CurrentApprovalStepCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        var scope = await RouteScopeAsync(documentId, periodKey, ct).ConfigureAwait(false);

        if (scope is null)
        {
            return null;
        }

        var route = await workflow.FindRouteAsync(scope.Value.ProjectId, scope.Value.TemplateVersionId, ct)
            .ConfigureAwait(false);

        // ⛔ Немає маршруту — немає кроку, і затвердження лишається
        // одноетапним. Це найчастіший стан: seed не створює жодного маршруту.
        if (route is null || route.Steps.Count == 0)
        {
            return null;
        }

        var currentStepId = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => a.DocumentId == documentId
                        && a.SheetDefId == sheetDefId
                        && a.PeriodKey == periodKey.Value
                        && a.SheetCopyId == sheetCopyId)
            .Select(a => a.CurrentStepId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // ⛔ Перехід рахує ДОМЕН, а не служба. Друга реалізація «яка черга»
        // розійшлася б із першою на першій же правці маршруту, і розбіжність
        // була б видима лише тоді, коли документ застряг у погодженні.
        var current = route.StepAt(currentStepId);

        if (current is null)
        {
            return null;
        }

        var next = route.StepAfter(current.Id);

        return new ApprovalStepView(
            current.Id, current.Ordinal, current.RoleId, next?.Id, route.Steps.Count,
            await AlternativeRoleOfAsync(route, ct).ConfigureAwait(false));
    }

    /// <summary>Збирає умови доступу з бази в один <see cref="CellAccessContext"/>.</summary>
    /// <remarks>
    /// ⛔ <c>Project.CurrentPeriod</c> у цей ланцюг НЕ входить: інакше «пін»
    /// поточного періоду став би прихованим правом редагувати закрите (D-77).
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetDefId">Аркуш; <c>null</c> — рішення не про аркуш.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS) для стану; <c>null</c> — оригінал.</param>
    private async Task<CellAccessContext> BuildContextAsync(
        long documentId, PeriodKey periodKey, int? sheetDefId, CancellationToken ct, long? sheetCopyId = null)
    {
        // ⚠ `WR-04` п. 5: документ, проєкт, період і стан аркуша — ОДНИМ
        // запитом. Доти це були чотири окремі звернення з тим самим ключем
        // (`Documents` → `Projects` → `Periods` → `ApprovalStates`), і кожне
        // рішення про доступ на шляху запису платило за всі чотири.
        //
        // ⚠ Стан аркуша читається завжди, але з `sheet = 0`, коли аркуша не
        // названо: рядка з `SheetDefId = 0` не буває, тож підзапит дає `NULL`,
        // а нижче значення однаково відкидається — поведінка та сама, що й
        // доти, коли запит не виконувався зовсім.
        var periodValue = periodKey.Value;
        var sheetForStatus = sheetDefId ?? 0;
        var decisionNow = clock.UtcNow;

        var state = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new ContextStateRow
                {
                    DocumentId = d.Id,
                    ProjectId = d.ProjectId,
                    CreatedByUserId = d.CreatedByUserId,
                    Status = p.Status,
                    IsArchiving = p.IsArchiving,

                    // ⚠ ФВ-1.8: річне вікно — з того самого рядка проєкту, без
                    // окремого звернення (храповик `PatchCellsQueryCountTests`).
                    PeriodStart = p.PeriodStart,
                    PeriodEnd = p.PeriodEnd,
                    WindowOffsetDays = p.WindowOffsetDays,
                    TimeZoneId = p.TimeZoneId,

                    // ⛔ EA-B: ознака «у документа є передачі» — EXISTS у тому самому запиті,
                    // 0 нових звернень; документ без передач не читає їх ні в рішенні, ні під гейтом.
                    HasAssignments = db.EditAssignments.Any(x => x.DocumentId == documentId),

                    // ✎ B75: ознака «у документа за період є незняті й не прострочені блокування рядків» — EXISTS у тому
                    // самому запиті (0 нових звернень); документ без блокувань не читає їх у рішенні.
                    HasRowLocks = db.RowLocks.Any(x => x.DocumentId == documentId
                                                       && x.PeriodKeyValue == periodValue
                                                       && x.ReleasedAt == null
                                                       && x.LockUntil > decisionNow),

                    // ⛔ Приймальна 08.11 (i): закритий місяць, відкритий лише для ЦЬОГО документа, — EXISTS у тому
                    // самому запиті (0 нових звернень). Решта документів місяця винятку не мають і лишаються закриті.
                    DocumentReopened = db.DocumentPeriodReopens.Any(x => x.DocumentId == documentId
                                                                            && x.PeriodKeyValue == periodValue
                                                                            && x.ClosedAt == null
                                                                            && x.OpenUntil > decisionNow),
                    Period = db.Periods
                        .AsNoTracking()
                        .Where(x => x.ProjectId == d.ProjectId && x.PeriodKeyValue == periodValue)
                        .FirstOrDefault(),

                    // ✎ project-window (етап 2, §5.2 п. 3): правило шаблону документа в проєкті — підзапитом того самого
                    // запиту (храповик PatchCellsQueryCountTests: 0 нових звернень).
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == d.ProjectId
                                  && ((d.TemplateId != null && pt.TemplateId == d.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (d.TemplateId == null
                                              ? EcrDbContext.VersionOf(d.ProjectId, periodValue)
                                              : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodValue))))
                            from pp in db.PeriodPolicies.Where(x => (int?)x.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                    SheetStatus = db.ApprovalStates
                        .AsNoTracking()
                        .Where(a => a.DocumentId == documentId
                                    && a.SheetDefId == sheetForStatus
                                    && a.PeriodKey == periodValue
                                    // RS: стан САМЕ цієї копії (null — оригінал): затвердження оригіналу копію не замикає.
                                    && a.SheetCopyId == sheetCopyId)
                        .Select(a => (DocumentStatus?)a.Status)
                        .FirstOrDefault(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-DOC-0404",
                $"Документ {documentId} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        return await ContextOfStateAsync(state, periodKey, sheetDefId, sheetCopyId, decisionNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Рядок умов доступу документа за період (<see cref="BuildContextAsync"/>; ✎ D-603 пакет — <see cref="ContextStatesAsync"/>).
    /// </summary>
    private sealed record ContextStateRow
    {
        public long DocumentId { get; init; }

        public int ProjectId { get; init; }

        public int CreatedByUserId { get; init; }

        public ProjectStatus Status { get; init; }

        public bool IsArchiving { get; init; }

        public DateOnly PeriodStart { get; init; }

        public DateOnly PeriodEnd { get; init; }

        public int? WindowOffsetDays { get; init; }

        public string TimeZoneId { get; init; } = null!;

        public bool HasAssignments { get; init; }

        public bool HasRowLocks { get; init; }

        public bool DocumentReopened { get; init; }

        public Period? Period { get; init; }

        public TemplateRuleRow? Rule { get; init; }

        public DocumentStatus? SheetStatus { get; init; }
    }

    /// <summary>
    /// ✎ D-603/D-118 (пакет): рядки <see cref="BuildContextAsync"/> для БАГАТЬОХ документів одного періоду — одним
    /// запитом (ті самі підзапити, корельовані з документом), стани аркушів — другим (усі аркуші й копії документів за
    /// період). Документа, якого немає, у словнику немає — викликач іде поштучним шляхом і отримує ту саму відмову.
    /// </summary>
    private async Task<(Dictionary<long, ContextStateRow> Rows, Dictionary<(long DocumentId, int SheetDefId, long? SheetCopyId), DocumentStatus> Statuses)>
        ContextStatesAsync(IReadOnlyCollection<long> documentIds, PeriodKey periodKey, DateTime decisionNow, CancellationToken ct)
    {
        var ids = documentIds.Distinct().ToList();
        var periodValue = periodKey.Value;

        var rows = await (
                from d in db.Documents.AsNoTracking()
                where ids.Contains(d.Id)
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new ContextStateRow
                {
                    DocumentId = d.Id,
                    ProjectId = d.ProjectId,
                    CreatedByUserId = d.CreatedByUserId,
                    Status = p.Status,
                    IsArchiving = p.IsArchiving,
                    PeriodStart = p.PeriodStart,
                    PeriodEnd = p.PeriodEnd,
                    WindowOffsetDays = p.WindowOffsetDays,
                    TimeZoneId = p.TimeZoneId,
                    HasAssignments = db.EditAssignments.Any(x => x.DocumentId == d.Id),
                    HasRowLocks = db.RowLocks.Any(x => x.DocumentId == d.Id
                                                       && x.PeriodKeyValue == periodValue
                                                       && x.ReleasedAt == null
                                                       && x.LockUntil > decisionNow),
                    DocumentReopened = db.DocumentPeriodReopens.Any(x => x.DocumentId == d.Id
                                                                            && x.PeriodKeyValue == periodValue
                                                                            && x.ClosedAt == null
                                                                            && x.OpenUntil > decisionNow),
                    Period = db.Periods
                        .AsNoTracking()
                        .Where(x => x.ProjectId == d.ProjectId && x.PeriodKeyValue == periodValue)
                        .FirstOrDefault(),
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == d.ProjectId
                                  && ((d.TemplateId != null && pt.TemplateId == d.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (d.TemplateId == null
                                              ? EcrDbContext.VersionOf(d.ProjectId, periodValue)
                                              : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodValue))))
                            from pp in db.PeriodPolicies.Where(x => (int?)x.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // RS: стани оригіналів і копій — ключ (документ, аркуш, копія); перший знайдений, як `FirstOrDefault` поштучного.
        var states = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => ids.Contains(a.DocumentId) && a.PeriodKey == periodValue)
            .Select(a => new { a.DocumentId, a.SheetDefId, a.SheetCopyId, a.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var statuses = new Dictionary<(long DocumentId, int SheetDefId, long? SheetCopyId), DocumentStatus>();
        foreach (var state in states)
        {
            statuses.TryAdd((state.DocumentId, state.SheetDefId, state.SheetCopyId), state.Status);
        }

        return (rows.ToDictionary(r => r.DocumentId), statuses);
    }

    /// <summary>Умови доступу з рядка <see cref="ContextStateRow"/> — спільне для поштучного й пакетного читання.</summary>
    private async Task<CellAccessContext> ContextOfStateAsync(
        ContextStateRow state, PeriodKey periodKey, int? sheetDefId, long? sheetCopyId, DateTime decisionNow,
        CancellationToken ct)
    {
        var period = state.Period;

        // ⛔ F-08: стан для РІШЕННЯ — на `clock.UtcNow`, а не збережений.
        // Збережений змінює лише годинна задача, і перевідкритий період після
        // `ReopenedUntil` ще до години приймав запис. `Closed` не
        // повертається назад ніколи (`PeriodStateCalculator.Effective`).
        //
        // ⚠ Лише для АКТИВНОГО проєкту — як і в самій задачі: періоди чернетки
        // не відкриваються за датами, доки проєкт не активовано (`A7-25`), і
        // розрахунок тут відкрив би їх повз активацію.
        //
        // ⚠ ФВ-1.8: вікно — те саме, що передає `PeriodStateJob`; інакше задача
        // тримала б грудень у `Grace`, а рішення про запис сказало б `Closed`.
        var periodState = period is null
            ? PeriodState.Scheduled
            : state.Status == ProjectStatus.Active
                ? PeriodStates.Effective(
                    period,
                    decisionNow,
                    await GraceAsync(state.PeriodStart, state.PeriodEnd, state.WindowOffsetDays, state.TimeZoneId, ct)
                        .ConfigureAwait(false))
                : period.State;

        // ✎ project-window (етап 2): правило шаблону (помісячне чи «усе вікно — всі дані») — поверх стану проєкту; для
        // «як у проєкті» й «річних даних» (HSE401) нічого не читає і нічого не міняє.
        periodState = await TemplateRuleFacts.PeriodStateAsync(
                periodState,
                state.Rule,
                period,
                state.Status == ProjectStatus.Active,
                new Application.Ports.ProjectWindowFacts(state.PeriodStart, state.PeriodEnd, state.WindowOffsetDays, state.TimeZoneId),
                windowResolver,
                windowDefaults,
                decisionNow,
                ct)
            .ConfigureAwait(false);

        // Приймальна 08.11 (i): діючий виняток документа піднімає Closed → Grace лише для нього (правка — пізня, D-70).
        periodState = Domain.Services.DocumentPeriodReopenRule.Apply(periodState, state.DocumentReopened);

        var sheetStatus = sheetDefId is null ? null : state.SheetStatus;

        // ⛔ B100 (рішення людини 13.11, «варіант 1»): вікно доступу (ФВ-2.16) діє ЛИШЕ на введення/правку.
        // Подання, затвердження й reopen його не враховують, тож тут воно не рахується: правку комірки вирішує
        // `PeriodAccessRules.Evaluate` у `Decide` (зріз); окремої ознаки вікна в умовах немає (B106).
        // Рішення тут — про аркуш, не про комірку: колонки й таблиці немає, знімок шаблону не читається.
        return new CellAccessContext(
            state.ProjectId,
            sheetDefId ?? 0,
            TableDefId: 0,
            ColumnDefId: 0,

            // Відсутній період трактується як Scheduled: «періоду ще немає» і
            // «період не відкрито» для користувача — та сама відмова.
            state.Status,
            state.IsArchiving,
            periodState,
            sheetStatus ?? DocumentStatus.Draft,
            ColumnIsComputed: false,
            ColumnIsReadOnly: false,
            RowIsReadOnly: false)
        {
            // ⚠ D-214: період рішення відомий завжди; код аркуша подання й затвердження
            // добирають самі (`WithSheetCodeAsync`) і лише тоді, коли він комусь потрібен.
            Period = periodKey,
            HasEditAssignments = state.HasAssignments,
            HasRowLocks = state.HasRowLocks,
            SheetCopyId = sheetCopyId,

            // ✎ P-1129-ACCESS: власник — з того самого рядка документа; усі похідні умови (`with`) його несуть.
            DocumentOwnerUserId = state.CreatedByUserId,
            DocumentId = state.DocumentId,
        };
    }

    /// <summary>Код аркуша зі знімка; <c>null</c> — аркуша в знімку немає.</summary>
    private static string? SheetCodeOf(TemplateVersionSnapshot snapshot, int sheetDefId)
        => snapshot.Sheets.FirstOrDefault(s => s.Id == sheetDefId)?.Code;

    /// <summary>
    /// Додає до умов код аркуша — лише коли в проєкті є роль, звужена аркушами (D-214).
    /// </summary>
    /// <remarks>
    /// ⚠ Знімок шаблону на шляху подання й затвердження не читається навмисно
    /// (див. <see cref="BuildContextAsync"/>); тут — лише для профілю, якому
    /// код справді змінює рішення. Решта профілів не платить нічого.
    /// </remarks>
    private async Task<CellAccessContext> WithSheetCodeAsync(
        AccessProfile profile, long documentId, CellAccessContext context, CancellationToken ct)
    {
        if (context.SheetCode is not null
            || !profile.NarrowedLayersFor(context.ProjectId, context.DocumentOwnerUserId, context.DocumentId).Any(l => l.SheetCodes is not null))
        {
            return context;
        }

        var snapshot = await SnapshotAsync(documentId, ct).ConfigureAwait(false);
        // ✎ P-1201-LIMITS: аркуш старої версії шаблону (місяць до переносу) чинний знімок не знає, а код у версій спільний.
        var sheetCode = SheetCodeOf(snapshot, context.SheetDefId)
                        ?? await db.SheetDefs.AsNoTracking()
                            .Where(s => s.Id == context.SheetDefId)
                            .Select(s => (string?)s.Code)
                            .FirstOrDefaultAsync(ct)
                            .ConfigureAwait(false);
        return context with { SheetCode = sheetCode };
    }

    /// <summary>
    /// D-443: додає до умов аркуша надання учасника документа — рівень на аркуш (надання на документ чи на цей аркуш;
    /// надання на таблицю подавати/погоджувати аркуш не дає) і ознаку видимості.
    /// </summary>
    /// <remarks>
    /// ⚠ Лише для профілю-учасника, документа з передачами (ознака з того самого запиту умов) і без заборони
    /// проєкту; решта не платить нічого. Знімок шаблону — лише заради коду аркуша, якщо його ще немає.
    ///
    /// ⛔ D-443 debt: усередині транзакції дії (подання, затвердження, повернення в роботу, правка погоджувача —
    /// усі приймають рішення ще раз ПІСЛЯ блокування аркуша) надання читаються під спільними
    /// <c>REPEATABLEREAD, ROWLOCK</c>, як факти гейта запису (<c>IEditAssignmentStore.ReadFactsForGateAsync</c>).
    /// Доти читання йшло знімком RCSI: відкликання чи зниження рівня, зафіксоване ПІСЛЯ рішення під блокуванням і
    /// ДО коміту дії, лишалось непоміченим — подання/підпис фіксувались за наданням, якого вже не було. Тепер
    /// зафіксоване раніше видно (блокуюче читання не бере знімок), а зняття, що приходить пізніше, чекає коміту дії.
    /// Поза транзакцією (швидка відмова до блокування, читання) — знімок, як і доти: там нічого не пишеться.
    /// </remarks>
    private async Task<CellAccessContext> WithParticipationAsync(
        AccessProfile profile, long documentId, CellAccessContext context, CancellationToken ct)
    {
        if (!profile.HasDocumentParticipations
            || profile.IsIntegrationWriter
            || !context.HasEditAssignments
            || profile.DeniesProject(context.ProjectId))
        {
            return context;
        }

        var locked = db.Database.CurrentTransaction is not null;
        var grants = (await ParticipationGrantsAsync(profile, [documentId], ct, locked).ConfigureAwait(false))
            .TryGetValue(documentId, out var mine) ? mine : [];
        return await ApplyParticipationAsync(documentId, context, grants, ct).ConfigureAwait(false);
    }

    /// <summary>Надання учасника → умови аркуша (ОДНЕ місце для поштучного й пакетного шляхів).</summary>
    private async Task<CellAccessContext> ApplyParticipationAsync(
        long documentId, CellAccessContext context, IReadOnlyList<ParticipationGrant> grants, CancellationToken ct)
    {
        if (grants.Count == 0)
        {
            return context;
        }

        var sheetCode = context.SheetCode
                        ?? SheetCodeOf(await SnapshotAsync(documentId, ct).ConfigureAwait(false), context.SheetDefId);

        return context with
        {
            SheetCode = sheetCode,
            ParticipatesInDocument = true,
            ParticipationLevel = DocumentParticipation.LevelAt(grants, sheetCode, null, context.Period),
        };
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-17): ознака «виконавець цього аркуша» для рішень погодження в режимі власника — зі СИРИХ
    /// фактів передач (рядок виконавця є), а не з ДІЮЧИХ надань.
    /// </summary>
    /// <remarks>
    /// ⛔ Прострочена передача, делегатор без прав чи передана власність (B3) не скасовують того, що людина цю роботу
    /// зробила: за діючими наданнями вона могла б погодити власне подане. Ознака профілю
    /// <see cref="AccessProfile.HasDocumentParticipations"/> тут теж не питається. Невідомий код аркуша — закрито.
    /// ⚠ Legacy — жодного запиту; режим власника — лише документ із передачами і лише не-власник-суперкористувач. У транзакції
    /// дії — під тими самими спільними блокуваннями, що й <see cref="WithParticipationAsync"/>.
    /// </remarks>
    private async Task WithOwnWorkAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, CellAccessContext[] contexts, CancellationToken ct)
    {
        var eligible = new List<int>();
        for (var i = 0; i < profiles.Count; i++)
        {
            if (contexts[i].HasEditAssignments
                && (profiles[i].ApprovesAt(contexts[i].ProjectId, contexts[i].SheetCode, contexts[i].Period)
                    || profiles[i].StandInFor(contexts[i].ProjectId, contexts[i].DocumentOwnerUserId, contexts[i].DocumentId) is { MayApprove: true })
                && contexts[i].DocumentOwnerUserId != profiles[i].UserId)
            {
                eligible.Add(i);
            }
        }

        if (eligible.Count == 0)
        {
            return;
        }

        var now = clock.UtcNow;
        var facts = new Dictionary<int, IReadOnlyList<EditAssignmentFact>>();
        if (db.Database.CurrentTransaction is not null)
        {
            foreach (var userId in eligible.Select(i => profiles[i].UserId).Distinct())
            {
                var locked = await EditAssignmentFactsReader
                    .LoadAsync(db, [documentId], userId, forUpdate: true, ct, now)
                    .ConfigureAwait(false);
                facts[userId] = locked.TryGetValue(documentId, out var found) ? found.Facts : [];
            }
        }
        else if (await EditAssignmentFactsReader
                     .LoadManyAsync(db, documentId, [.. eligible.Select(i => profiles[i].UserId)], now, ct)
                     .ConfigureAwait(false) is { } many)
        {
            foreach (var (userId, own) in many.ByUser)
            {
                facts[userId] = own;
            }
        }

        foreach (var i in eligible)
        {
            var work = (facts.TryGetValue(profiles[i].UserId, out var own) ? own : [])
                .Where(f => f.MyProgress is not null && f.Level >= GrantLevel.Write)
                .Select(f => new ParticipationGrant(f.Level, f.SheetCode, f.TableCode, f.Period, f.MonthNumber))
                .ToList();
            if (work.Count == 0)
            {
                continue;
            }

            var sheetCode = contexts[i].SheetCode
                            ?? SheetCodeOf(await SnapshotAsync(documentId, ct).ConfigureAwait(false), contexts[i].SheetDefId);
            contexts[i] = contexts[i] with
            {
                WorksOnSheetAsParticipant = sheetCode is null
                                            || DocumentParticipation.WorksOnSheet(work, sheetCode, contexts[i].Period),
            };
        }
    }

    /// <summary>
    /// AN-59: <see cref="WithParticipationAsync"/> для КІЛЬКОХ профілів одного документа (затвердження кроку). Ті самі
    /// умови відбору й та сама побудова умов; факти передач читаються двома запитами на всіх, а перевірка прав
    /// делегаторів (<see cref="WithDelegatorRightsAsync"/>) — раз на документ, бо від виконавця не залежить.
    /// </summary>
    /// <remarks>
    /// ⚠ Один профіль або транзакція дії (читання під блокуванням) — поштучний шлях без змін: пакет не бере блокувань.
    /// </remarks>
    private async Task ParticipationContextsAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, CellAccessContext[] contexts, CancellationToken ct)
    {
        var eligible = new List<int>();
        for (var i = 0; i < profiles.Count; i++)
        {
            if (profiles[i].HasDocumentParticipations
                && !profiles[i].IsIntegrationWriter
                && contexts[i].HasEditAssignments
                && !profiles[i].DeniesProject(contexts[i].ProjectId))
            {
                eligible.Add(i);
            }
        }

        if (eligible.Count == 0)
        {
            return;
        }

        if (eligible.Count == 1 || db.Database.CurrentTransaction is not null)
        {
            foreach (var i in eligible)
            {
                contexts[i] = await WithParticipationAsync(profiles[i], documentId, contexts[i], ct).ConfigureAwait(false);
            }

            return;
        }

        var now = clock.UtcNow;
        var many = await EditAssignmentFactsReader
            .LoadManyAsync(db, documentId, [.. eligible.Select(i => profiles[i].UserId)], now, ct)
            .ConfigureAwait(false);
        if (many is null)
        {
            return;
        }

        var active = await ActiveOfManyAsync(documentId, many, now, ct).ConfigureAwait(false);
        foreach (var i in eligible)
        {
            contexts[i] = await ApplyParticipationAsync(documentId, contexts[i], active[profiles[i].UserId], ct).ConfigureAwait(false);
        }
    }

    /// <summary>Аркуш, якому належить таблиця.</summary>
    private static int SheetOf(TemplateVersionSnapshot snapshot, int tableDefId)
    {
        foreach (var sheet in snapshot.Sheets)
        {
            foreach (var table in sheet.Tables)
            {
                if (table.Id == tableDefId)
                {
                    return sheet.Id;
                }
            }
        }

        return 0;
    }

    /// <summary>Проєкт документа.</summary>
    /// <inheritdoc />
    public Task<int?> DocumentProjectIdAsync(long documentId, CancellationToken ct)
        => db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, int>> DocumentProjectIdsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var ids = documentIds.Distinct().ToArray();
        return ids.Length == 0
            ? new Dictionary<long, int>()
            : await db.Documents
                .AsNoTracking()
                .Where(d => ids.Contains(d.Id))
                .Select(d => new { d.Id, d.ProjectId })
                .ToDictionaryAsync(d => d.Id, d => d.ProjectId, ct)
                .ConfigureAwait(false);
    }

    /// <summary>Проєкт і власник документа одним запитом (✎ P-1129-ACCESS).</summary>
    private async Task<(int ProjectId, int OwnerUserId)> ProjectAndOwnerAsync(long documentId, CancellationToken ct)
    {
        var row = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.ProjectId, d.CreatedByUserId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-DOC-0404",
                $"Документ {documentId} не знайдено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        return (row.ProjectId, row.CreatedByUserId);
    }

    private async Task<int> ProjectIdAsync(long documentId, CancellationToken ct)
        => await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false)
           ?? throw new NotFoundException(
               "ECR-DOC-0404",
               $"Документ {documentId} не знайдено.",
               new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-DOC-0404.document",
                   ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
               });

    /// <summary>Знімок структури шаблону документа.</summary>
    private async Task<TemplateVersionSnapshot> SnapshotAsync(long documentId, CancellationToken ct)
    {
        var scope = await SnapshotScopes(db.Documents.AsNoTracking().Where(d => d.Id == documentId))
            .FirstAsync(ct)
            .ConfigureAwait(false);

        // ✎ RPT-STABLE Part B: проєкт з кількома версіями за періодами - знімок-обʼєднання (колонки старих періодів теж відомі).
        return await ProjectReadSnapshotAsync(scope.ProjectId, scope.TemplateVersionId, scope.Multi, ct).ConfigureAwait(false);
    }

    /// <summary>Проєкт, версія й «кілька версій» документів для знімка (<see cref="SnapshotAsync"/>, пакет D-603).</summary>
    private sealed record SnapshotScope(long DocumentId, int ProjectId, int TemplateVersionId, bool Multi);

    /// <summary>
    /// Вираз знімка документів — один на поштучний і пакетний шлях (D-603/D-118: пакет не додає читань версії проєкту).
    /// </summary>
    private IQueryable<SnapshotScope> SnapshotScopes(IQueryable<Document> documents)
        => documents
            // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа і шкала лише цього шаблону; без пари — як доти.
            .Join(db.Projects, d => d.ProjectId, p => p.Id, (d, p) => new SnapshotScope(
                d.Id,
                d.ProjectId,
                db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId,
                db.ProjectTemplateVersions.Any(t => t.ProjectId == p.Id
                    && (d.TemplateId == null || t.TemplateId == d.TemplateId)
                    && t.TemplateVersionId != (db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId))));
}

/// <summary>Посилання однієї комірки на запис довідника разом із вікном чинності.</summary>
/// <param name="TableRowId">Рядок, який обрав запис.</param>
/// <param name="ColumnDefId">Колонка, у якій стоїть посилання.</param>
/// <param name="ValidFrom">Початок чинності запису; <c>null</c> — необмежений.</param>
/// <param name="ValidTo">Кінець чинності запису; <c>null</c> — необмежений.</param>
/// <remarks>
/// ⚠ Іменований тип замість анонімного потрібен рівно тому, що запит став
/// <c>public static</c> (див. <see cref="AccessDecisionService.SourceWindowQuery"/>):
/// анонімний тип не можна повернути з <c>IQueryable&lt;T&gt;</c>.
/// </remarks>
public sealed record SourceWindowRow(
    long TableRowId, int ColumnDefId, DateOnly? ValidFrom, DateOnly? ValidTo);
