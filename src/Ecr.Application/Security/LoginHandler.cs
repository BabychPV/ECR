using System.Collections.Concurrent;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Security;

/// <summary>Результат успішного входу — усе, що потрібно для cookie.</summary>
/// <param name="UserId">Ідентифікатор у нашій базі (<b>не</b> SID, D-86).</param>
/// <param name="UserName">Ім'я входу.</param>
/// <param name="DisplayName">Ім'я для показу.</param>
/// <param name="SecurityStamp">Штамп; перевіряється на кожен запит.</param>
/// <param name="MustChangePassword">Пароль виданий разово (ФВ-6.18).</param>
/// <param name="GroupSids">
/// SID груп із квитка, на які в системі Є призначення ролі, — лише вони йдуть
/// у cookie (ФВ-6.15a). Увесь квиток (десятки–сотні SID) у cookie не влазить.
/// ⚠ Наслідок: зміна членства в AD і ПЕРШЕ призначення на групу, якої досі
/// не було серед призначень, діють з наступного входу користувача.
/// </param>
public sealed record LoginResult(
    int UserId,
    string UserName,
    string DisplayName,
    string SecurityStamp,
    bool MustChangePassword,
    IReadOnlyList<string> GroupSids);

/// <summary>
/// Вхід локального користувача (ФВ-6.1, ФВ-6.4a).
/// </summary>
/// <remarks>
/// ⚠ Відповідь на «немає такого користувача» і «невірний пароль» **однакова**,
/// і однакова не лише за текстом, а й за часом: інакше ендпоінт стає засобом
/// перебору імен, а перебір імен — половина роботи зловмисника.
/// </remarks>
/// <param name="users">Сховище облікових записів.</param>
/// <param name="hasher">Хешер паролів.</param>
/// <param name="uow">Одиниця роботи.</param>
/// <param name="clock">Годинник.</param>
/// <param name="logger">Журнал.</param>
/// <param name="disableBootstrap">
/// Вимкнення bootstrap після Windows-входу доменного адміністратора (S1-01).
/// У продукті його завжди дає DI; <c>null</c> — лише в тестах, яким цей крок не потрібен.
/// </param>
/// <param name="journal">
/// Журнал входів у <c>aud.SecurityEvent</c> (PSS-24): успішні входи, невдалі спроби й блокування. У продукті його
/// завжди дає DI; <c>null</c> — лише в тестах, яким цей запис не потрібен. Запис не кидає (див. порт).
/// </param>
/// <param name="directory">
/// ✎ integ-ad-email (16.12): адреса з AD під час Windows-входу. <c>null</c> — лише тести, яким цей крок не потрібен;
/// у продукті його дає DI (вимикач — <c>Auth:Windows:SyncEmailFromDirectory</c> у самому адаптері).
/// </param>
public sealed partial class LoginHandler(
    IUserStore users,
    IPasswordHasher hasher,
    IUnitOfWork uow,
    IClock clock,
    ILogger<LoginHandler> logger,
    DisableBootstrapAdminHandler? disableBootstrap = null,
    ILoginAuditJournal? journal = null,
    IDirectoryEmailLookup? directory = null)
{
    /// <summary>
    /// Хеш, об який «перевіряється» пароль неіснуючого користувача.
    /// </summary>
    /// <remarks>
    /// Однакове повідомлення без однакового часу — напівзахист: PBKDF2 з
    /// 200 000 ітерацій добре видно на графіку затримок, і невідповідь у
    /// 200 мс сама каже, що імені немає.
    ///
    /// ⛔ S8(а): статично, раз на процес, а не полем екземпляра. Обробник —
    /// Scoped, тобто новий на кожен запит, і поле рахувало приманку ЗАНОВО
    /// щоразу: невідоме ім'я коштувало Hash + Verify (2× PBKDF2), наявне з
    /// хибним паролем — лише Verify (1×). Різниця в один PBKDF2 і була тим
    /// самим перелічувачем імен, від якого приманка мала захищати.
    ///
    /// ⚠ Ключ — ТИП хешера: у продукті він один (<c>PasswordHasher</c>), а в
    /// тестах підставні хешери різних типів не мають ділити одну приманку —
    /// рядок одного формату інший хешер відкинув би без PBKDF2.
    /// </remarks>
    private static readonly ConcurrentDictionary<Type, Lazy<string>> DecoyHashes = new();

    /// <summary>
    /// Адреса сокета поточного входу для журналу безпеки (PSS-24). ⚠ Поле, а не параметр кожної відмови: обробник —
    /// Scoped, тобто на один запит, і пише його лише на початку входу.
    /// </summary>
    private string? _socketIp;

    /// <summary>Довжина колонок імені входу (<c>sec.User.UserName</c>, <c>sec.LoginAttempt.UserName</c>).</summary>
    public const int UserNameMaxLength = 200;

    /// <summary>
    /// У скільки разів поріг блокування ЗАПИСУ вищий за <c>MaxFailedAttempts</c> політики (WEB-1, аудит 2026-12).
    /// </summary>
    /// <remarks>
    /// ⛔ Було: <c>MaxFailedAttempts</c> (5) хибних паролів з БУДЬ-ЯКОЇ адреси блокували запис на 15 хв — анонім
    /// зачиняв чужий запис (і зміну пароля в нього) п'ятьма запитами, скільки завгодно разів поспіль. Тепер
    /// <c>MaxFailedAttempts</c> — межа пари «ім'я + адреса» (<c>LoginFailureThrottle</c> в API): одна адреса підбирає
    /// не більше за неї й чужий запис не блокує. Блокування запису лишається страховкою від підбору з БАГАТЬОХ
    /// адрес — на цьому, вищому порозі.
    /// </remarks>
    public const int AccountLockoutFactor = 3;

    /// <summary>Скільки перевірок пароля дає заблокований запис понад поріг блокування (див. <see cref="LockedVerificationCeiling"/>).</summary>
    private const int DefaultLockedVerifications = 5;

    /// <summary>Поріг блокування запису за політикою: <c>MaxFailedAttempts × AccountLockoutFactor</c>; ≤ 0 — блокування вимкнено.</summary>
    /// <param name="policy">Політика паролів запису.</param>
    public static int AccountLockThreshold(PasswordPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return policy.MaxFailedAttempts <= 0
            ? policy.MaxFailedAttempts
            : (int)Math.Min(int.MaxValue / 2, (long)policy.MaxFailedAttempts * AccountLockoutFactor);
    }

    /// <summary>
    /// Стеля лічильника, до якої ЗАБЛОКОВАНИЙ запис ще звіряє пароль (щоб сказати власникові 423).
    /// </summary>
    /// <param name="policy">Політика паролів запису.</param>
    /// <remarks>
    /// ⛔ Звіряти пароль під час блокування без стелі = блокування більше не обмежує підбір: «423» замість «401»
    /// і є відповіддю «вгадав». Тож понад поріг дається ще <c>MaxFailedAttempts</c> перевірок (кожна +1 до того самого
    /// <c>FailedAttempts</c>, атомарно); далі — приманка і 401 навіть на правильний пароль. Разом на одне вікно
    /// блокування — не більше <c>MaxFailedAttempts × (AccountLockoutFactor + 1)</c> перевірок, з будь-якої кількості
    /// адрес. Для адміністративного блокування та сама стеля (лічильник знімає лише <c>Unlock</c>).
    /// </remarks>
    public static int LockedVerificationCeiling(PasswordPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var extra = policy.MaxFailedAttempts > 0 ? policy.MaxFailedAttempts : DefaultLockedVerifications;
        return (int)Math.Min(int.MaxValue / 2, (long)Math.Max(0, AccountLockThreshold(policy)) + extra);
    }

    /// <summary>Виконує вхід.</summary>
    /// <param name="userName">Ім'я входу.</param>
    /// <param name="password">Пароль.</param>
    /// <param name="ipAddress">Адреса клієнта для журналу спроб.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="socketIp">Адреса сокета для журналу безпеки (лише коли відрізняється від <paramref name="ipAddress"/>).</param>
    /// <exception cref="AccessDeniedException">Невірні дані — <c>ECR-AUTH-0401</c>.</exception>
    /// <exception cref="BusinessRuleException">Запис заблоковано, а пароль ПРАВИЛЬНИЙ — <c>ECR-AUTH-0423</c> (WEB-1).</exception>
    public async Task<LoginResult> HandleAsync(
        string userName, string password, string? ipAddress, CancellationToken ct, string? socketIp = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        _socketIp = socketIp;

        var now = clock.UtcNow;

        // ⛔ WEB-2 (аудит 2026-12): пароль довший за стелю хешера (PasswordPolicyCheck.MaxLength) не може бути паролем
        // ЖОДНОГО запису — його не приймає ні створення, ні зміна пароля. Відхиляється ДО пошуку запису: хешер на такий
        // пароль не робить PBKDF2 ні для запису, ні для приманки, і час відповіді визначали б самі звернення до бази —
        // у наявного локального імені їх більше, ніж у невідомого (перелічувач імен). Тут — та сама 401, жодного
        // звернення до запису і жодної невдачі на чийсь лічильник; у журнал — лише категорія, ім'я усічене до колонки.
        if (password is { Length: > PasswordPolicyCheck.MaxLength })
        {
            var journalName = userName.Length > UserNameMaxLength ? userName[..UserNameMaxLength] : userName;
            await FailAsync(journalName, "PasswordTooLong", ipAddress, now, ct).ConfigureAwait(false);
            throw InvalidCredentials();
        }

        // ⛔ L1-12: ім'я довше за колонку (LoginAttempt.UserName, User.UserName — 200) не може належати
        // жодному запису; без межі запис спроби в журнал давав truncation і 500 замість 401. Відповідь і
        // час — як на невідоме ім'я; у журнал іде усічене ім'я.
        if (userName.Length > UserNameMaxLength)
        {
            Decoy(password);
            await FailAsync(userName[..UserNameMaxLength], "UnknownUser", ipAddress, now, ct).ConfigureAwait(false);
            throw InvalidCredentials();
        }

        var user = await users.FindByUserNameAsync(userName, ct).ConfigureAwait(false);

        // ⛔ Службовий запис (`svc-integration`) не входить НІКОЛИ — навіть із
        // правильним паролем, який міг з'явитися після скидання адміністратором.
        // Відповідь і час — ті самі, що на невідоме ім'я: інакше форма входу
        // підтверджувала б, що такий запис існує.
        if (user is null || user.Provider != AuthProvider.Local || !user.IsActive || user.IsServiceAccount)
        {
            // Пароль однаково «перевіряється»: без цього відповідь на невідоме
            // ім'я приходила б помітно швидше.
            Decoy(password);

            // ⚠ PSS-24 (рев'ю): відповідь і час — як на невідоме ім'я, але журнал безпеки (його читають лише власники
            // `Security.ViewAudit`) пише СПРАВЖНЮ причину й користувача: спроба ввійти під вимкненим, службовим чи не
            // локальним записом — саме те, що розслідувачеві треба бачити. `sec.LoginAttempt` лишає `UnknownUser`.
            var realReason = user is null ? "UnknownUser"
                : user.IsServiceAccount ? "ServiceAccount"
                : user.Provider != AuthProvider.Local ? "NotLocal"
                : "Disabled";
            await FailAsync(userName, "UnknownUser", ipAddress, now, ct, userId: user?.Id, journalReason: realReason)
                .ConfigureAwait(false);
            throw InvalidCredentials();
        }

        // ⚠ Політика читається ДО гілки блокування: та сама кількість звернень до бази, що й на хибний пароль.
        var policy = await users.GetPolicyAsync(user, ct).ConfigureAwait(false);
        var lockThreshold = AccountLockThreshold(policy);

        if (user.IsLockedOut(now))
        {
            // ⛔ WEB-1 (аудит 2026-12): було — 423 одразу, без пароля. Анонім бачив «ім'я існує й заблоковане» (невідоме
            // ім'я завжди дає 401) і після п'яти хибних спроб мав готовий перелічувач імен. Тепер блокування видно
            // лише тому, хто назвав ПРАВИЛЬНИЙ пароль: законний власник однаково дізнається, що запис заблоковано, і
            // не підбирає пароль, який давно правильний (D3-13, ФВ-6.4a), — а решта отримує рівно те, що на хибний
            // пароль (статус, код, ключ, один PBKDF2). Звірки під час блокування резервуються атомарно й обмежені
            // стелею (див. `LockedVerificationCeiling`): без стелі «423» замість «401» був би оракулом підбору.
            var mayVerify = await users
                .TryReserveLockedAttemptAsync(user.Id, LockedVerificationCeiling(policy), now, ct).ConfigureAwait(false);
            var correct = mayVerify && user.PasswordHash is not null
                ? hasher.Verify(password, user.PasswordHash)
                : DecoyRejects(password);

            if (correct)
            {
                await FailAsync(
                    userName, "LockedOut", ipAddress, now, ct, userId: user.Id, journalReason: "LockedOutCorrectPassword")
                    .ConfigureAwait(false);
                throw Locked(user);
            }

            // ⚠ Ідемпотентний виклик (чинне блокування не змінює) — заради ТІЄЇ САМОЇ кількості звернень до бази,
            // що й у гілки хибного пароля нижче: інакше заблокований запис відповідав би помітно швидше.
            await users.RegisterReservedFailureAsync(user.Id, lockThreshold, policy.LockoutMinutes, now, ct)
                .ConfigureAwait(false);
            await FailAsync(userName, "LockedOut", ipAddress, now, ct, userId: user.Id).ConfigureAwait(false);
            throw InvalidCredentials();
        }

        // ⛔ AN-90/L1-03: спроба РЕЗЕРВУЄТЬСЯ атомарно ДО перевірки пароля. Без цього пачка з N паралельних
        // запитів проходила перевірку «не заблоковано» вище ВСІ разом і перевіряла N паролів, перш ніж перша
        // хибна спроба поставила блокування: межа Max не трималася. Бюджет вичерпано (чи запис заблоковано
        // паралельними спробами) — пароль НЕ перевіряється, відповідь як на хибний (401, без оракула 423/401);
        // приманка вирівнює час. ✎ WEB-1: бюджет — поріг блокування ЗАПИСУ (`AccountLockThreshold`), а не
        // `MaxFailedAttempts`: той тепер межа пари «ім'я + адреса» в API.
        if (!await users.TryReserveAttemptAsync(user.Id, lockThreshold, now, ct).ConfigureAwait(false))
        {
            Decoy(password);

            // ⚠ Бюджет вичерпано, а блокування ще немає (спроби в польоті або поріг у політиці знизили нижче
            // лічильника): без цього рядка запис лишився б без блокування і без жодної можливості резервування.
            // Виклик ідемпотентний — чинне блокування не змінює.
            var exhausted = await users.RegisterReservedFailureAsync(
                user.Id, lockThreshold, policy.LockoutMinutes, now, ct).ConfigureAwait(false);

            await FailAsync(userName, "LockedOut", ipAddress, now, ct, userId: user.Id, lockedNow: exhausted.LockedNow)
                .ConfigureAwait(false);
            throw InvalidCredentials();
        }

        // ⚠ Запис без хеша теж платить один Verify (приманкою): інакше він
        // відповідав би швидше за будь-який інший хибний вхід.
        var verified = user.PasswordHash is null
            ? DecoyRejects(password)
            : hasher.Verify(password, user.PasswordHash);

        if (!verified)
        {
            // ⛔ S8(в)/AN-90: лічильник уже збільшило резервування — одним UPDATE рядка, а не сутність у пам'яті
            // з наступним збереженням (lost update). Тут лише блокування, коли бюджет вичерпано.
            var outcome = await users.RegisterReservedFailureAsync(
                user.Id, lockThreshold, policy.LockoutMinutes, now, ct).ConfigureAwait(false);

            await FailAsync(
                userName, outcome.LockedNow ? "LockedOut" : "BadPassword", ipAddress, now, ct,
                userId: user.Id, lockedNow: outcome.LockedNow).ConfigureAwait(false);

            throw InvalidCredentials();
        }

        // ⛔ L1-03: успіх фіксується ОДНИМ UPDATE з умовою «не заблоковано». Сутність `user` прочитано до паралельних
        // хибних спроб; її запис через EF знімав виставлене ними блокування, і правильний пароль з пачки підбору
        // отримував cookie після блокування. 0 рядків — запис заблоковано (чи зник): відмова як на хибний пароль.
        if (!await users.TryRegisterSuccessfulLoginAsync(user.Id, now, ct).ConfigureAwait(false))
        {
            // ⛔ L1-03: тут саме 401, а не 423. Хибні спроби тієї ж пачки дістають 401, тож 423 для єдиного
            // «іншого» запиту розрізняв би правильний пароль у пачці підбору (оракул). Законний власник на
            // наступній спробі однаково отримає 423 — з гілки IsLockedOut вище. Саму гонку «пачка перевіряє
            // більше за Max паролів» закриває резервування спроби до Verify (AN-90) вище.
            // ⚠ PSS-24 (рев'ю): ПРАВИЛЬНИЙ пароль у гонці з блокуванням — окрема причина в журналі безпеки (хоч відповідь
            // клієнтові лишається 401, як на хибний): для розслідувача це «пароль підібрано, але запис уже заблоковано».
            await FailAsync(
                userName, "LockedOut", ipAddress, now, ct, userId: user.Id, journalReason: "LockedOutCorrectPassword")
                .ConfigureAwait(false);
            throw InvalidCredentials();
        }

        users.RecordAttempt(new LoginAttempt(userName, AuthProvider.Local, true, now, ipAddress));
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        await JournalAsync(
            LoginAuditEventTypes.Succeeded, userName, AuthProvider.Local, null, ipAddress, user.Id, now, ct)
            .ConfigureAwait(false);

        return new LoginResult(
            user.Id, user.UserName, user.DisplayName, user.SecurityStamp, user.MustChangePassword, GroupSids: []);
    }

    /// <summary>
    /// Фіксує спробу, відбиту межею пари «ім'я + адреса» (WEB-1), — у журнал входів і журнал безпеки.
    /// </summary>
    /// <param name="userName">Ім'я входу, як його надіслав клієнт.</param>
    /// <param name="ipAddress">Адреса клієнта.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="socketIp">Адреса сокета для журналу безпеки.</param>
    /// <remarks>
    /// ⚠ Без пошуку запису (і тому без <c>userId</c>): межа діє однаково на будь-яке ім'я, і запис у журналі теж не
    /// має залежати від того, чи ім'я існує. Сам слід потрібен: інакше підбір, що впирається в межу, зникав би з
    /// журналу саме тоді, коли він найнаполегливіший.
    /// </remarks>
    public async Task RecordThrottledAsync(string userName, string? ipAddress, CancellationToken ct, string? socketIp = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        _socketIp = socketIp;

        var name = userName.Length > UserNameMaxLength ? userName[..UserNameMaxLength] : userName;
        await FailAsync(name, "Throttled", ipAddress, clock.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Вихід: прокручує <c>SecurityStamp</c>, щоб cookie цього входу — і будь-яка
    /// її копія — перестала бути дійсною на сервері, а не лише в браузері (S21).
    /// </summary>
    /// <param name="userId">Хто виходить (з cookie, не з симуляції).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ До S21 вихід лише стирав cookie в браузері. Скопійована cookie
    /// (перехоплена, лишена в чужому профілі) жила далі до кінця ковзного строку:
    /// сервер не мав чим відрізнити «вийшов» від «не заходив з цього браузера».
    ///
    /// ⚠ Наслідок, свідомо прийнятий: серверного переліку сесій немає, одиниця
    /// відкликання — штамп КОРИСТУВАЧА, тож вихід завершує ВСІ його сесії (інші
    /// браузери й пристрої) — ту саму дію вже роблять зміна пароля, ролей і
    /// блокування (ФВ-6.7). Вікно — не більше за кеш штампа
    /// (<c>Auth:StampCacheSeconds</c>, 5 с) на кожному вузлі.
    /// </remarks>
    public async Task SignOutAsync(int userId, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(userId, ct).ConfigureAwait(false);
        if (user is null)
        {
            return; // запису вже немає — відкликати нічого
        }

        user.RefreshSecurityStamp();
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Знаходить або заводить доменного користувача за SID (ФВ-6.2).</summary>
    /// <param name="sid">SID із токена Windows.</param>
    /// <param name="userName">Ім'я входу.</param>
    /// <param name="displayName">Ім'я для показу.</param>
    /// <param name="groupSids">SID груп безпеки з квитка; для діагностики доступу.</param>
    /// <param name="ipAddress">Адреса клієнта.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="socketIp">Адреса сокета для журналу безпеки (лише коли відрізняється від <paramref name="ipAddress"/>).</param>
    /// <remarks>
    /// Нижче рівня входу різниці між провайдерами немає ніде: обидва дають ту
    /// саму cookie і той самий <c>ICurrentUser</c> (ФВ-6.2).
    ///
    /// ⚠ <paramref name="groupSids"/> — параметр, а не читання
    /// <c>ICurrentUser</c> зсередини: на цьому шляху «поточний користувач» ще
    /// не наш, а Negotiate-принципал, і приховане читання зробило б вхід
    /// залежним від того, що стоїть у конвеєрі вище.
    /// </remarks>
    public async Task<LoginResult> HandleWindowsAsync(
        string sid,
        string userName,
        string displayName,
        IReadOnlyList<string> groupSids,
        string? ipAddress,
        CancellationToken ct,
        string? socketIp = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sid);
        _socketIp = socketIp;
        ArgumentNullException.ThrowIfNull(groupSids);

        var now = clock.UtcNow;
        var user = await users.FindByWindowsSidAsync(sid, ct).ConfigureAwait(false);

        // ⛔ Службовий запис не входить і через Windows: ні SID, прив'язаним до
        // нього, ні доменним обліковим записом із тим самим логіном (другий
        // інакше пішов би в `CreateDomain` поруч зі службовим).
        if (user?.IsServiceAccount == true || (user is null && User.IsServiceAccountName(userName)))
        {
            await FailAsync(userName, "ServiceAccount", ipAddress, now, ct, AuthProvider.Windows).ConfigureAwait(false);
            throw InvalidCredentials();
        }

        if (user is null)
        {
            // ⛔ X5-01: ім'я з квитка вже зайняте записом з ІНШИМ SID — друкарська помилка в
            // SID, набраному в `POST /users`, або локальний запис з тим самим ім'ям. Раніше
            // `CreateDomain` падав на `UQ_User_Name`: 500, а невдала спроба відкочувалась разом
            // зі збоєм — на екрані безпеки слідів не було. Тепер 409 з причиною, спроба в журналі
            // входів, а Warning каже адміністраторові, який запис виправити і на який SID
            // (`PUT /users/{id}/windows-sid`, поки запис ще не входив).
            var taken = await users.FindByUserNameAsync(userName, ct).ConfigureAwait(false);

            // ⛔ B150: запис з тим самим ім'ям і ТИМ САМИМ SID — це переможець одночасного першого входу, що
            // закомітився між пошуком за SID вище і цим пошуком за ім'ям. Не «інший SID», а той самий користувач.
            if (taken is not null && string.Equals(taken.WindowsSid, sid, StringComparison.OrdinalIgnoreCase))
            {
                user = taken;
            }
            else if (taken is not null)
            {
                await FailAsync(userName, "SidMismatch", ipAddress, now, ct, AuthProvider.Windows, taken.Id).ConfigureAwait(false);
                LogSidMismatch(logger, userName, taken.Id, sid);
                throw SidMismatch(userName, sid);
            }
        }

        if (user is null)
        {
            user = User.CreateDomain(userName, displayName, sid, now);
            users.Add(user);

            // ⛔ B150 (рішення координатора 16.11): два одночасні ПЕРШІ входи того самого доменного користувача обидва
            // не бачать запису за SID і обидва його створюють. Програшна вставка відбивається унікальним індексом
            // (ім'я або SID → 409 ECR-USR-0409). 409 на вході — не відповідь людині: програшний бере запис
            // ПЕРЕМОЖЦЯ (той самий SID) і входить далі, як звичайний повторний вхід. Немає запису за SID, але ім'я
            // зайняте — `windowsSidMismatch` (B161); немає ні того, ні іншого — відмова лишається відмовою.
            try
            {
                await uow.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (BusinessRuleException race) when (race.ErrorCode == Domain.Errors.ErrorCodes.UserDuplicate)
            {
                users.ForgetAdded(user);
                var winner = await users.FindByWindowsSidAsync(sid, ct).ConfigureAwait(false);
                if (winner is null)
                {
                    // ⛔ B161: за SID переможця немає — отже конфлікт був на ІМЕНІ, і його щойно зайняв запис з ІНШИМ
                    // SID (закомітився між пошуком за ім'ям вище і вставкою). Та сама відмова, що й послідовний шлях
                    // X5-01 вище: `windowsSidMismatch`, спроба в журналі входів і Warning адміністраторові — а не
                    // `userNameTaken`, який людині на екрані входу нічого не каже.
                    if (await users.FindByUserNameAsync(userName, ct).ConfigureAwait(false) is { } nameHolder)
                    {
                        await FailAsync(userName, "SidMismatch", ipAddress, now, ct, AuthProvider.Windows, nameHolder.Id).ConfigureAwait(false);
                        LogSidMismatch(logger, userName, nameHolder.Id, sid);
                        throw SidMismatch(userName, sid);
                    }

                    throw;
                }

                user = winner;
            }
        }

        if (!user.IsActive)
        {
            await FailAsync(userName, "Disabled", ipAddress, now, ct, AuthProvider.Windows, user.Id).ConfigureAwait(false);
            throw InvalidCredentials();
        }

        // ⛔ Без цієї перевірки адміністративне блокування (BE-12) доменного
        // запису тривало б до наступного входу: RegisterSuccessfulLogin нижче
        // сам знімає LockedUntil.
        if (user.IsLockedOut(now))
        {
            await FailAsync(userName, "LockedOut", ipAddress, now, ct, AuthProvider.Windows, user.Id).ConfigureAwait(false);
            throw Locked(user);
        }

        user.RegisterSuccessfulLogin(now);
        await SyncDirectoryEmailAsync(user, sid, ct).ConfigureAwait(false);
        users.RecordAttempt(new LoginAttempt(userName, AuthProvider.Windows, true, now, ipAddress));
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        await JournalAsync(
            LoginAuditEventTypes.Succeeded, userName, AuthProvider.Windows, null, ipAddress, user.Id, now, ct)
            .ConfigureAwait(false);

        var assigned = await MatchGroupsAsync(user.Id, userName, groupSids, now, ct).ConfigureAwait(false);

        // ⛔ S1-01 (аудит 5): доменний адміністратор рахується лише після
        // СВОГО входу — до того його SID ніщо не підтверджує, і запис із
        // друкарською помилкою вимикав bootstrap, лишаючи систему без
        // адміністратора. Тож вимикає bootstrap саме цей вхід (D-97: «щойно
        // з'явився») — після коміту `LastSignInAt` вище, інакше запит його не бачить.
        if (disableBootstrap is not null)
        {
            await disableBootstrap.HandleAsync(user.Id, ct).ConfigureAwait(false);
        }

        return new LoginResult(
            user.Id, user.UserName, user.DisplayName, user.SecurityStamp, MustChangePassword: false, assigned);
    }

    /// <summary>
    /// ✎ integ-ad-email (рішення людини 16.12): адреса з атрибута <c>mail</c> AD — порожню заповнює, узяту раніше з AD
    /// оновлює, ручну адресу адміністратора не чіпає (і каталог тоді навіть не питається).
    /// </summary>
    /// <remarks>
    /// ⛔ Вхід від каталогу не залежить: адаптер обмежений 2 с і кешує результат, а будь-який збій тут — рядок журналу,
    /// не відмова. Без цього кроку на копії live не було жодної адреси, і листи подання/повернення не йшли нікому.
    /// ✎ огляд #1289: запис — умовним <c>UPDATE</c> сховища (<see cref="IUserStore.TryApplyDirectoryEmailAsync"/>), а не
    /// через сутність і спільний <c>SaveChanges</c>: адресу, яку адмін вписав, поки йшов запит до AD, не перезаписує.
    /// У журналі — лише Id користувача й тип збою (без імені, адреси, SID і тексту винятку).
    /// </remarks>
    private async Task SyncDirectoryEmailAsync(User user, string sid, CancellationToken ct)
    {
        if (directory is null || !user.AcceptsDirectoryEmail)
        {
            return;
        }

        DirectoryEmailResult found;
        try
        {
            found = await directory.FindEmailAsync(sid, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Пошта з AD — не умова входу.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            var error = ex.GetType().Name;
            LogDirectoryEmailFailed(logger, user.Id, error);

            return;
        }

        if (found.Outcome == DirectoryEmailOutcome.Found
            && User.NormalizeDirectoryEmail(found.Email) is { } email
            && await users.TryApplyDirectoryEmailAsync(user.Id, email, ct).ConfigureAwait(false))
        {
            LogDirectoryEmailApplied(logger, user.Id);
        }
    }

    /// <summary>Пошту користувача заповнено з AD.</summary>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Windows-вхід користувача #{UserId}: пошту взято з AD.")]
    private static partial void LogDirectoryEmailApplied(ILogger logger, int userId);

    /// <summary>Пошук у каталозі впав — вхід іде далі.</summary>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Windows-вхід користувача #{UserId}: пошту з AD не отримано ({Error}); вхід триває без змін.")]
    private static partial void LogDirectoryEmailFailed(ILogger logger, int userId, string error);

    /// <summary>
    /// Відбирає SID груп із призначеннями і пише <c>Warning</c>, коли жоден
    /// SID групи з квитка не дав ролі.
    /// </summary>
    /// <param name="userId">Обліковий запис, який щойно увійшов.</param>
    /// <param name="userName">Ім'я входу — щоб рядок журналу був адресний.</param>
    /// <param name="groupSids">SID груп із квитка.</param>
    /// <param name="now">Момент входу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Саме <c>Warning</c>, а не помилка. Нуль збігів — <b>законний</b> стан
    /// для нового співробітника, якого ще не додали в жодну групу, і робити з
    /// нього відмову означало б не пускати в систему тих, кого вона має
    /// зустріти порожнім, але робочим екраном.
    ///
    /// ⛔ Але й не мовчання. `ФВ-6.15` призначає ролі доменних користувачів
    /// НА ГРУПУ; на живому домені без налаштованих груп нуль збігів дістанеться
    /// більшості, і виглядатиме це точнісінько як справна система без даних.
    /// Рядок у журналі — перше місце, де ця тиша стає видимою.
    ///
    /// ⚠ У рядку — <b>перелік SID, які не збіглися</b>, а не сам факт. Без
    /// переліку адміністраторові нема з чим іти до відділу AD: «у когось немає
    /// прав» — не запит, «група S-1-5-21-… нічого не дає» — запит.
    ///
    /// ⚠ Збігом вважається лише ЧИННЕ призначення: строкова підміна, яка
    /// скінчилася, доступу не дає, і рахувати її збігом означало б мовчати
    /// саме тоді, коли людина щойно втратила права.
    ///
    /// ⚠ Ціна — один індексований запит на ВХІД (не на запит). Профіль доступу
    /// будується тим самим набором рядків одразу після цього, тож ідеться про
    /// подвоєння того, що й так робиться раз на сесію.
    /// </remarks>
    /// <returns>
    /// SID із квитка, на які є ХОЧ ОДНЕ призначення — саме вони йдуть у cookie.
    /// ⚠ Навмисно й нечинні: чинність профіль рахує на кожен запит
    /// (<c>IsEffectiveOn</c>), тож підміна, що почнеться завтра, запрацює без
    /// повторного входу, а та, що скінчилася, прав не дасть.
    /// </returns>
    private async Task<IReadOnlyList<string>> MatchGroupsAsync(
        int userId, string userName, IReadOnlyList<string> groupSids, DateTime now, CancellationToken ct)
    {
        var assignments = await users
            .ListAssignmentsAsync(userId, groupSids, now, ct)
            .ConfigureAwait(false);

        var assignedSids = assignments
            .Where(a => a.PrincipalSid is not null)
            .Select(a => a.PrincipalSid!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> matched =
            [.. groupSids.Where(assignedSids.Contains).Distinct(StringComparer.OrdinalIgnoreCase)];

        if (assignments.Any(a => a.IsEffective && a.PrincipalSid is not null))
        {
            return matched;
        }

        // ⚠ Порожній квиток пишеться окремим словом, а не порожнім переліком:
        // «SID: —» означає, що Negotiate не поклав у квиток жодної групи, і це
        // дефект налаштування контуру, а не адміністрування ролей.
        var sids = groupSids.Count == 0
            ? "—"
            : string.Join(", ", groupSids.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal));

        LogNoGroupMatch(
            logger,
            userName,
            groupSids.Count,
            sids,
            assignments.Count(a => a.IsEffective && a.PrincipalSid is null));

        return matched;
    }

    /// <summary>Рядок журналу про вхід без жодного збігу за групами.</summary>
    /// <param name="logger">Журнал.</param>
    /// <param name="userName">Ім'я входу.</param>
    /// <param name="sidCount">Скільки SID груп було в квитку.</param>
    /// <param name="sids">Перелік SID, які не збіглися.</param>
    /// <param name="personalRoles">Скільки ролей призначено особисто.</param>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Вхід {UserName}: жоден SID групи з квитка не дав ролі. "
                  + "SID у квитку: {SidCount} ({Sids}). Особистих призначень: {PersonalRoles}.")]
    private static partial void LogNoGroupMatch(
        ILogger logger, string userName, int sidCount, string sids, int personalRoles);

    /// <summary>Рядок журналу про Windows-вхід, чиє ім'я зайняте записом з іншим SID (X5-01).</summary>
    /// <param name="logger">Журнал.</param>
    /// <param name="userName">Ім'я входу з квитка.</param>
    /// <param name="userId">Запис, що тримає ім'я.</param>
    /// <param name="sid">SID із квитка — на нього запис і треба виправити.</param>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Windows-вхід {UserName} відхилено: ім'я зайняте записом #{UserId} з іншим SID. "
                  + "SID у квитку: {Sid}. Виправлення — PUT /api/v1/users/<id запису>/windows-sid, поки запис не входив.")]
    private static partial void LogSidMismatch(ILogger logger, string userName, int userId, string sid);

    /// <summary>Відмова Windows-входу: ім'я входу прив'язане до іншого SID (X5-01).</summary>
    /// <remarks>
    /// ⚠ SID у подробиці — власний SID того, хто входить (його вже автентифікував домен):
    /// людині є що передати адміністраторові. Ключ — у ПУБЛІЧНІЙ області, як
    /// <c>invalidCredentials</c>: це екран входу.
    /// </remarks>
    private static BusinessRuleException SidMismatch(string userName, string sid)
        => new(
            "ECR-USR-0409", $"Обліковий запис «{userName}» прив'язаний до іншого SID; зверніться до адміністратора.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-USR-0409.windowsSidMismatch",
                ["userName"] = userName,
                ["sid"] = sid,
            });

    /// <summary>Записує невдалу спробу і зберігає зміни.</summary>
    /// <remarks>
    /// ⛔ S1-05 (аудит 5): провайдер — параметр. Відмови Windows-входу писалися як <c>Local</c>, і журнал
    /// входів (фільтр за провайдером, облік спроб на доменний запис) їх губив.
    /// </remarks>
    /// <remarks>
    /// ✎ PSS-24: те саме йде й у журнал безпеки (<c>aud.SecurityEvent</c>, незмінний): <c>LoginFailed</c> завжди, а
    /// коли ця спроба вичерпала бюджет і заблокувала запис (<paramref name="lockedNow"/>) — ще й <c>AccountLocked</c>.
    /// <paramref name="userId"/> — лише для ІСНУЮЧОГО запису, чиє існування відповідь входу й так не приховує (хибний
    /// пароль, блокування); для «немає такого» — <c>null</c> (див. виклики).
    /// </remarks>
    private async Task FailAsync(
        string userName, string reason, string? ipAddress, DateTime now, CancellationToken ct,
        AuthProvider provider = AuthProvider.Local, int? userId = null, bool lockedNow = false,
        string? journalReason = null)
    {
        // ⛔ У журнал іде КАТЕГОРІЯ відмови, а не подробиці: ні введеного
        // пароля, ні його довжини, ні фрагмента (ФВ-6.11).
        users.RecordAttempt(
            new LoginAttempt(userName, provider, false, now, ipAddress, reason));

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        await JournalAsync(
            LoginAuditEventTypes.Failed, userName, provider, journalReason ?? reason, ipAddress, userId, now, ct)
            .ConfigureAwait(false);

        if (lockedNow)
        {
            await JournalAsync(
                LoginAuditEventTypes.AccountLocked, userName, provider, journalReason ?? reason, ipAddress, userId, now, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Подія входу в журнал безпеки; <c>null</c>-журнал (тести) — нічого.</summary>
    private Task JournalAsync(
        string eventType, string userName, AuthProvider provider, string? reason, string? ipAddress, int? userId,
        DateTime now, CancellationToken ct)
        => journal is null
            ? Task.CompletedTask
            : journal.RecordAsync(
                new LoginAuditEntry(eventType, userName, provider, reason, ipAddress, userId, now, _socketIp), ct);

    /// <summary>«Перевірка» пароля неіснуючого користувача — заради часу відповіді.</summary>
    private void Decoy(string password)
    {
        var decoy = DecoyHashes
            .GetOrAdd(
                hasher.GetType(),
                static (_, h) => new Lazy<string>(
                    () => h.Hash("decoy-for-constant-time-comparison"), LazyThreadSafetyMode.ExecutionAndPublication),
                hasher)
            .Value;

        hasher.Verify(password ?? string.Empty, decoy);
    }

    /// <summary>Приманка для запису без хеша; результат — завжди «не підійшов».</summary>
    private bool DecoyRejects(string password)
    {
        Decoy(password);
        return false;
    }

    /// <summary>Відмова заблокованому запису: причина — лічильник спроб чи адміністратор.</summary>
    /// <remarks>
    /// ⚠ <c>internal</c>: ту саму відмову дає і зміна пароля (S9) — блокування
    /// одне, і форма відмови про нього теж має бути одна.
    /// </remarks>
    internal static BusinessRuleException Locked(User user)
        => user.IsLockedByAdministrator
            ? new BusinessRuleException(
                "ECR-AUTH-0423", "Обліковий запис заблоковано адміністратором.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0423.lockedByAdministrator" })
            : new BusinessRuleException(
                "ECR-AUTH-0423", "Обліковий запис тимчасово заблоковано після невдалих спроб входу.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0423.lockedAfterFailures" });

    /// <summary>Відмова входу: ім'я або пароль не підійшли (`U-01`).</summary>
    /// <remarks>
    /// ⛔ Ключ обов'язковий, а не прикраса. `ErrorAlert.tsx` (рішення
    /// 2026-09-20) показує подробицю ЛИШЕ тоді, коли сервер позначив її
    /// <c>messageKey</c>, — і без ключа користувач із хибним паролем бачив
    /// саму лише вказівку «Sign in to continue.» плюс код: жодного слова про
    /// те, що сталося. Українське речення лишається запасним: резолвер
    /// повертається до нього, коли ключа в каталозі немає.
    ///
    /// ⚠ Область ключа в сіді — ПУБЛІЧНА (0), як у
    /// <c>err.ECR-AUTH-0401.signInRequired</c>: це перший екран продукту, і
    /// приватний зріз каталогу тут ще недоступний (ФВ-14.9b).
    ///
    /// ⚠ Причина відмови НЕ уточнюється (ні «такого користувача немає», ні
    /// «пароль не той»): усі три кидки дають один текст навмисно — інакше
    /// форма входу перетворюється на перелічувач імен облікових записів
    /// (ФВ-6.11).
    /// </remarks>
    private static AccessDeniedException InvalidCredentials()
        => new(
            "ECR-AUTH-0401", "Невірне ім'я користувача або пароль.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.invalidCredentials" });
}
