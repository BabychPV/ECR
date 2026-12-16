// src/Ecr.Domain/Entities/Security/User.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Domain.Entities.Security;

/// <summary>
/// Користувач. Один із двох провайдерів, але **одна ідентичність застосунку**
/// (ФВ-6.1, ФВ-6.2): нижче рівня входу різниці немає ніде.
/// </summary>
/// <remarks>
/// <see cref="WindowsSid"/> **або** <see cref="PasswordHash"/>, ніколи обидва —
/// це перевіряє <c>CK_User_Provider</c> у базі. Саме тому автором дії в аудиті
/// є <c>Id</c>, а не SID: у локального користувача SID не існує (D-37, D-86).
/// </remarks>
public sealed class User : Entity<int>
{
    private User() { }

    public User(string userName, string displayName, AuthProvider provider)
    {
        UserName = userName;
        DisplayName = displayName;
        Provider = provider;
        SecurityStamp = Guid.NewGuid().ToString("N");
        IsActive = true;
    }

    public string UserName { get; private set; } = null!;

    /// <summary>Логін технічного запису інтеграції — той самий, що в <c>09-seed.sql</c>.</summary>
    public const string IntegrationServiceUserName = "svc-integration";

    /// <summary>Чи ім'я належить службовому запису, яким не входять.</summary>
    /// <param name="userName">Ім'я входу.</param>
    /// <remarks>
    /// ⚠ Без урахування регістру: база порівнює логіни так само (колація), і
    /// «SVC-Integration» у формі входу знайшов би той самий запис.
    /// </remarks>
    public static bool IsServiceAccountName(string? userName)
        => string.Equals(userName?.Trim(), IntegrationServiceUserName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Службовий запис: автор фонових змін, яким НЕ можна увійти ні паролем, ні
    /// Windows, ні наявною cookie.
    /// </summary>
    /// <remarks>
    /// ⛔ Відсутності пароля недосить: адміністратор може скинути пароль будь-якому
    /// запису (<c>ResetPassword</c>), і після цього «ніхто не знає пароля»
    /// перестає бути правдою. Тому вхід відкидає сам запис, а не лише пароль.
    ///
    /// ⚠ Ознака за логіном, а не колонкою: логін незмінний (сетера немає), а
    /// права запису інтеграції від цієї ознаки НЕ залежать — їх дає лише
    /// контекст задачі (<c>JobActorScope.EnterIntegration</c>). Тут ім'я
    /// тільки ЗАБОРОНЯЄ, і помилка в ньому нічого не відкриває.
    /// </remarks>
    public bool IsServiceAccount => IsServiceAccountName(UserName);

    public string DisplayName { get; private set; } = null!;
    public string? Email { get; private set; }

    /// <summary>
    /// Чи отримує ця людина алерти про збої (<c>D-125</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Адресати — **дані, а не конфігурація**: список у змінних оточення
    /// довелося б міняти розгортанням щоразу, коли хтось іде у відпустку.
    ///
    /// ⛔ Прапорець без пошти беззмістовний і тому заборонений: він виглядав би
    /// як налаштований адресат, якому нічого не надсилається.
    /// </remarks>
    public bool ReceivesAlerts { get; private set; }

    /// <summary>Задає адресу для сповіщень.</summary>
    /// <param name="email">Адреса; <c>null</c> або порожньо — прибрати.</param>
    /// <remarks>
    /// ⛔ Сетера не було ЖОДНОГО, і поле не присвоювалося ніде в системі.
    /// Наслідок мовчазний і повний: <c>NotificationJob</c> завжди отримував
    /// порожній перелік адресатів, тобто сповіщення (<c>ФВ-12</c>) не
    /// надходили нікому — а перемикач «отримувати сповіщення» в інтерфейсі
    /// був вічно неактивним і виглядав як налаштування, яке просто вимкнули.
    ///
    /// ⚠ Адреса НЕ перевіряється на існування. Перевірка формату тут була б
    /// самообманом: адреса, яка виглядає правильно і нікому не належить,
    /// мовчить так само. Достовірність дає лише перший надісланий лист.
    /// </remarks>
    /// <remarks>
    /// ✎ integ-ad-email (16.12, огляд #1289): адресу, задану тут (адміністратором), синхронізація з AD НЕ перезаписує —
    /// джерело стає «ручне» (<see cref="EmailFromDirectory"/> = <c>false</c>). Та сама адреса (без огляду на регістр і
    /// пробіли) джерела не змінює. Стерта адреса, що була, — «ручна порожня»: AD її знову не заповнює.
    /// </remarks>
    public void SetEmail(string? email)
    {
        var value = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        var unchanged = string.Equals(Email, value, StringComparison.OrdinalIgnoreCase);
        var hadEmail = !string.IsNullOrWhiteSpace(Email);
        Email = value;
        if (!unchanged && (value is not null || hadEmail))
        {
            EmailFromDirectory = false;
        }
    }

    /// <summary>
    /// ✎ integ-ad-email (рішення людини 16.12 «email з AD при вході»): звідки <see cref="Email"/>. <c>true</c> — з
    /// атрибута <c>mail</c> AD під час Windows-входу; <c>false</c> — задав адміністратор (зокрема стер); <c>null</c> —
    /// ніхто не задавав (наявні до міграції адреси теж <c>null</c> і вважаються ручними).
    /// </summary>
    public bool? EmailFromDirectory { get; private set; }

    /// <summary>Найбільша довжина адреси (стовпець <c>sec.User.Email</c>).</summary>
    public const int EmailMaxLength = 320;

    /// <summary>Чи може синхронізація з AD записати адресу: порожня й не стерта адміном, або вже з AD.</summary>
    public bool AcceptsDirectoryEmail
        => EmailFromDirectory == true || (string.IsNullOrWhiteSpace(Email) && EmailFromDirectory is null);

    /// <summary>Значення <c>mail</c> з AD, придатне до запису, або <c>null</c> (порожнє, задовге, некоректне).</summary>
    /// <param name="email">Сире значення атрибута.</param>
    /// <returns>Обрізана адреса або <c>null</c>.</returns>
    public static string? NormalizeDirectoryEmail(string? email)
    {
        var value = email?.Trim();
        return string.IsNullOrEmpty(value) || value.Length > EmailMaxLength
            || !Notifications.SmtpSettings.IsValidAddress(value)
            ? null
            : value;
    }

    /// <summary>
    /// Застосовує адресу з AD за правилом <see cref="AcceptsDirectoryEmail"/>; ручну не чіпає.
    /// </summary>
    /// <param name="email">Значення атрибута <c>mail</c>; порожнє чи некоректне — нічого не змінює.</param>
    /// <returns><c>true</c> — адресу змінено.</returns>
    /// <remarks>
    /// ⚠ Порожній <c>mail</c> у AD адресу НЕ стирає: тимчасово порожній атрибут не має мовчки вимикати листи людині.
    /// ⛔ Для запису в БД — умовний UPDATE сховища (<c>IUserStore.TryApplyDirectoryEmailAsync</c>) з тим самим правилом:
    /// правка адміна між читанням запису і відповіддю AD інакше була б перезаписана.
    /// </remarks>
    public bool ApplyDirectoryEmail(string? email)
    {
        var value = NormalizeDirectoryEmail(email);
        if (value is null || !AcceptsDirectoryEmail || string.Equals(Email, value, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Email = value;
        EmailFromDirectory = true;
        return true;
    }

    /// <summary>Вмикає або вимикає отримання алертів.</summary>
    /// <param name="value">Чи отримує.</param>
    /// <exception cref="Abstractions.DomainException">Увімкнено без пошти.</exception>
    public void SetReceivesAlerts(bool value)
    {
        // ⛔ Родина USR, а не ROW. ROW — це помилки РЯДКА ТАБЛИЦІ ДОКУМЕНТА, і
        // клієнт маршрутизує саме за родиною: відмова облікового запису
        // приходила в обробник помилок сітки, де для неї немає ні місця, ні
        // тексту, — користувач бачив би її як збій редактора документа.
        if (value && string.IsNullOrWhiteSpace(Email))
        {
            throw new Abstractions.DomainException(
                ErrorCodes.UserInvalid,
                $"Користувач «{UserName}» не має пошти: вмикати отримання алертів немає куди.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-USR-0422.receivesAlertsRequiresEmail",
                    ["userName"] = UserName,
                });
        }

        ReceivesAlerts = value;
    }
    public AuthProvider Provider { get; private set; }

    /// <summary>Лише для доменних. Це **не** авторство, а зіставлення з каталогом.</summary>
    public string? WindowsSid { get; private set; }

    public string? PasswordHash { get; private set; }
    public int? PasswordPolicyId { get; private set; }

    /// <summary>Перевіряється на КОЖЕН запит: відкликання прав діє негайно (ФВ-6.7).</summary>
    public string SecurityStamp { get; private set; } = null!;

    public int FailedAttempts { get; private set; }
    public DateTime? LockedUntil { get; private set; }

    /// <summary>Момент останнього УСПІШНОГО входу (UTC); <c>null</c> — не входив ніколи (BE-12).</summary>
    /// <remarks>Ставиться лише входом, не кожним запитом: інакше це був би «останній запит».</remarks>
    public DateTime? LastSignInAt { get; private set; }

    /// <summary>Пароль виданий разово; доки прапорець стоїть — лише зміна пароля і вихід (ФВ-6.18).</summary>
    public bool MustChangePassword { get; private set; }

    /// <summary>Технічний запис первинного налаштування (D-97, D-115). Один на систему.</summary>
    public bool IsBootstrapAdmin { get; private set; }

    public bool IsActive { get; private set; }

    /// <summary>Момент створення запису.</summary>
    /// <remarks>
    /// Разом із <see cref="CreatedByUserId"/> відповідає на питання «хто і коли
    /// завів цього користувача». Для bootstrap-запису автора немає — його
    /// створює сама система (D-97), тому поле обнуляється.
    /// </remarks>
    public DateTime CreatedAt { get; private set; }

    /// <summary>Автор створення; <c>null</c> для bootstrap-запису.</summary>
    public int? CreatedByUserId { get; private set; }

    /// <summary>
    /// Створює технічний запис первинного налаштування (ФВ-6.18, D-97, D-115).
    /// </summary>
    /// <param name="userName">Ім'я запису; фіксоване, щоб було видно в аудиті.</param>
    /// <param name="passwordHash">Готовий хеш разового пароля.</param>
    /// <param name="utcNow">Момент створення.</param>
    /// <remarks>
    /// ⚠ Фабрика в домені, а не збирання полів у use-case. Три обмеження —
    /// <see cref="IsBootstrapAdmin"/>, <see cref="MustChangePassword"/> і
    /// відсутність автора — тримають цей запис безпечним; розкидані по
    /// викликачах, вони рано чи пізно розійдуться, і з'явиться другий, «майже
    /// такий самий» спосіб завести адміністратора.
    /// </remarks>
    public static User CreateBootstrap(string userName, string passwordHash, DateTime utcNow)
    {
        var user = new User(userName, "Bootstrap administrator", AuthProvider.Local)
        {
            IsBootstrapAdmin = true,
            CreatedAt = utcNow,

            // Автора немає навмисно: запис створює сама система (D-97), і
            // вигаданий CreatedByUserId зробив би аудит неправдивим.
            CreatedByUserId = null,
        };

        user.SetPassword(passwordHash);

        // ПІСЛЯ SetPassword: той знімає прапорець, бо у звичайному сценарії
        // зміна пароля і є виконанням вимоги.
        user.RequirePasswordChange();

        return user;
    }

    /// <summary>Заводить доменного користувача при першому вході (ФВ-6.2).</summary>
    /// <param name="userName">Ім'я входу.</param>
    /// <param name="displayName">Ім'я для показу.</param>
    /// <param name="windowsSid">SID у каталозі.</param>
    /// <param name="utcNow">Момент створення.</param>
    /// <remarks>
    /// Прав у нього немає жодних, поки адміністратор не призначить роль:
    /// членство в домені — це ідентичність, а не повноваження.
    /// </remarks>
    public static User CreateDomain(string userName, string displayName, string windowsSid, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowsSid);

        return new User(userName, displayName, AuthProvider.Windows)
        {
            WindowsSid = windowsSid,
            CreatedAt = utcNow,
        };
    }

    /// <summary>Змінює пароль і **обов'язково** крутить <c>SecurityStamp</c>.</summary>
    /// <param name="passwordHash">Готовий хеш; сам пароль сюди не потрапляє ніколи.</param>
    public void SetPassword(string passwordHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);

        PasswordHash = passwordHash;
        MustChangePassword = false;

        // ⚠ Без нового штампа старі сесії лишаться дійсними після зміни
        // пароля — і це буде тихою дірою (ФВ-6.7). Саме тому штамп крутиться
        // ТУТ, а не в use-case: забути його в одному з викликів неможливо.
        SecurityStamp = Guid.NewGuid().ToString("N");
    }

    /// <summary>Вимагає зміни пароля при наступному вході.</summary>
    /// <remarks>Ставиться bootstrap-запису і при адміністративному скиданні.</remarks>
    public void RequirePasswordChange() => MustChangePassword = true;

    /// <summary>Робить усі поточні сесії недійсними негайно (ФВ-6.7).</summary>
    /// <remarks>
    /// ⚠ Викликається при КОЖНІЙ зміні ролей, грантів або стану запису.
    /// <c>SecurityStamp</c> перевіряється на кожен запит, тому новий штамп —
    /// це і є «відкликати доступ зараз», а не «коли скінчиться cookie».
    /// Без нього відкликана роль жила б до кінця сесії, і побачити це було б
    /// нізвідки: у логах усе виглядало б штатно.
    /// </remarks>
    public void RefreshSecurityStamp() => SecurityStamp = Guid.NewGuid().ToString("N");

    /// <summary>Чи заблокований запис на момент <paramref name="utcNow"/>.</summary>
    /// <param name="utcNow">Поточний момент.</param>
    public bool IsLockedOut(DateTime utcNow) => LockedUntil is { } until && until > utcNow;

    /// <summary>Рахує невдалу спробу входу і блокує запис після межі (ФВ-6.4a).</summary>
    /// <param name="maxFailedAttempts">Скільки спроб дозволено.</param>
    /// <param name="lockoutMinutes">На скільки блокувати.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <returns><c>true</c>, якщо цією спробою запис заблоковано.</returns>
    /// <remarks>
    /// ⚠ Лічильник живе в домені, а не в обробнику входу. Інакше кожен новий
    /// спосіб автентифікації довелося б навчати рахувати спроби заново — і
    /// один із них неминуче навчити забули б.
    ///
    /// ⛔ S8(б): блокування, що вже МИНУЛО, скидає лічильник перед інкрементом.
    /// Без цього перша ж хибна спроба після блокування знову давала лічильник
    /// понад межу і блокувала ще на 15 хв — одна спроба на чверть години
    /// тримала законного власника зачиненим безстроково.
    ///
    /// ⚠ ЧИННЕ блокування спроба не скорочує і не подовжує: інакше хибний
    /// пароль перетворював би адміністративне «доки не розблокують» (BE-12) на
    /// 15 хвилин.
    ///
    /// ⚠ Обробник входу рахує спробу не цим методом, а одним <c>UPDATE</c>
    /// сховища (<c>IUserStore.RegisterFailedAttemptAsync</c>, S8(в) —
    /// атомарність під паралельними спробами). Правило там те саме; їхню
    /// рівність тримає <c>FailedAttemptAtomicTests</c>.
    /// </remarks>
    public bool RegisterFailedAttempt(int maxFailedAttempts, int lockoutMinutes, DateTime utcNow)
    {
        if (LockedUntil is { } until && until <= utcNow)
        {
            FailedAttempts = 0;
            LockedUntil = null;
        }

        FailedAttempts++;

        if (maxFailedAttempts <= 0 || FailedAttempts < maxFailedAttempts || IsLockedOut(utcNow))
        {
            return false;
        }

        LockedUntil = utcNow.AddMinutes(lockoutMinutes <= 0 ? 15 : lockoutMinutes);
        return true;
    }

    /// <summary>
    /// Резервує спробу входу ДО перевірки пароля (AN-90/L1-03): бюджет «не більше <paramref name="maxFailedAttempts"/>
    /// перевірок між блокуваннями» тримається і під пачкою паралельних запитів.
    /// </summary>
    /// <param name="maxFailedAttempts">Поріг блокування; ≤ 0 — бюджету немає.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <returns><c>false</c> — запис заблоковано або бюджет вичерпано: пароль перевіряти не можна.</returns>
    /// <remarks>
    /// ⚠ Правило — те саме, що в <c>IUserStore.TryReserveAttemptAsync</c> (SQL); їхню рівність тримає
    /// <c>FailedAttemptAtomicTests</c>. Блокування, що вже минуло, скидає лічильник — як у
    /// <see cref="RegisterFailedAttempt"/>.
    /// </remarks>
    public bool TryReserveAttempt(int maxFailedAttempts, DateTime utcNow)
    {
        if (LockedUntil is { } until)
        {
            if (until > utcNow)
            {
                return false;
            }

            FailedAttempts = 0;
            LockedUntil = null;
        }

        if (maxFailedAttempts > 0 && FailedAttempts >= maxFailedAttempts)
        {
            return false;
        }

        FailedAttempts++;
        return true;
    }

    /// <summary>
    /// Резервує перевірку пароля ЗАБЛОКОВАНОГО запису (WEB-1): лише поки лічильник нижчий за <paramref name="ceiling"/>.
    /// </summary>
    /// <param name="ceiling">Стеля лічильника; при досягненні пароль більше не звіряється.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <returns><c>false</c> — запис не заблоковано або стелю досягнуто.</returns>
    /// <remarks>
    /// ⚠ Правило — те саме, що в <c>IUserStore.TryReserveLockedAttemptAsync</c> (SQL); їхню рівність тримає
    /// <c>FailedAttemptAtomicTests</c>. Блокування не змінюється.
    /// </remarks>
    public bool TryReserveLockedAttempt(int ceiling, DateTime utcNow)
    {
        if (!IsLockedOut(utcNow) || FailedAttempts >= ceiling)
        {
            return false;
        }

        FailedAttempts++;
        return true;
    }

    /// <summary>
    /// Фіксує, що спробу, зарезервовану <see cref="TryReserveAttempt"/>, провалено: лічильник уже врахував її при
    /// резервуванні, тож тут лише блокування, коли бюджет вичерпано (AN-90).
    /// </summary>
    /// <param name="maxFailedAttempts">Поріг блокування; ≤ 0 — не блокувати.</param>
    /// <param name="lockoutMinutes">На скільки блокувати; ≤ 0 — 15 хв.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <returns><c>true</c>, якщо цією відмовою запис заблоковано.</returns>
    public bool LockIfAttemptBudgetSpent(int maxFailedAttempts, int lockoutMinutes, DateTime utcNow)
    {
        if (maxFailedAttempts <= 0 || FailedAttempts < maxFailedAttempts || IsLockedOut(utcNow))
        {
            return false;
        }

        LockedUntil = utcNow.AddMinutes(lockoutMinutes <= 0 ? 15 : lockoutMinutes);
        return true;
    }

    /// <summary>Межа адміністративного блокування: «доки не розблокують» (BE-12).</summary>
    /// <remarks>
    /// ⚠ Не <see cref="DateTime.MaxValue"/>: його сьомий знак дробу не влазить у
    /// <c>datetime2(3)</c> і округлився б за межу типу. Окремої колонки немає —
    /// блокування лягає в ту саму <see cref="LockedUntil"/>, яку вже читають вхід і перелік.
    /// </remarks>
    public static readonly DateTime AdministrativeLockUntil = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Чи заблокував запис адміністратор (а не лічильник невдалих спроб).</summary>
    public bool IsLockedByAdministrator => LockedUntil == AdministrativeLockUntil;

    /// <summary>Блокує запис безстроково і обриває всі його сесії (BE-12).</summary>
    public void LockByAdministrator()
    {
        LockedUntil = AdministrativeLockUntil;
        RefreshSecurityStamp();
    }

    /// <summary>Знімає будь-яке блокування — адміністративне чи після невдалих спроб.</summary>
    public void Unlock()
    {
        LockedUntil = null;
        FailedAttempts = 0;
    }

    /// <summary>Скидає лічильник після вдалого входу і запам'ятовує його момент.</summary>
    /// <param name="utcNow">Момент входу.</param>
    public void RegisterSuccessfulLogin(DateTime utcNow)
    {
        FailedAttempts = 0;
        LockedUntil = null;
        LastSignInAt = utcNow;
    }

    /// <summary>
    /// Виправляє SID доменного запису, якого ще ніхто не підтвердив входом (X5-01).
    /// </summary>
    /// <param name="windowsSid">Канонічний SID (форму перевіряє викликач).</param>
    /// <exception cref="Abstractions.DomainException">
    /// Не доменний запис — 422 <c>ECR-USR-0422</c>; запис уже входив — 409 <c>ECR-SEC-0409</c>.
    /// </exception>
    /// <remarks>
    /// ⛔ Лише до першого входу. Після нього SID підтверджено каталогом, і заміна SID
    /// означала б передати чужі ролі й історію іншій людині, а не виправити друкарську
    /// помилку. Штамп крутиться: сесій у такого запису ще немає, але правило «зміна
    /// зіставлення = нові сесії» одне для всіх змін облікового запису.
    /// </remarks>
    public void CorrectUnconfirmedWindowsSid(string windowsSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowsSid);

        if (Provider != AuthProvider.Windows)
        {
            throw new Abstractions.DomainException(
                ErrorCodes.UserInvalid,
                $"«{UserName}» — не доменний запис: SID у нього немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-USR-0422.windowsSidNotDomain",
                    ["userName"] = UserName,
                });
        }

        if (LastSignInAt is not null)
        {
            throw WindowsSidConfirmed(UserName);
        }

        WindowsSid = windowsSid;
        RefreshSecurityStamp();
    }

    /// <summary>
    /// Відмова «SID уже підтверджено входом» — 409 <c>ECR-SEC-0409</c>. Одна форма для перевірки в домені і для
    /// умовного <c>UPDATE</c> сховища (<c>IUserStore.TryCorrectUnconfirmedWindowsSidAsync</c>, Z4-01).
    /// </summary>
    /// <param name="userName">Ім'я входу запису.</param>
    public static Abstractions.DomainException WindowsSidConfirmed(string userName)
        => new(
            ErrorCodes.SecurityConflict,
            $"«{userName}» уже входив: його SID підтверджено каталогом і не виправляється.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-SEC-0409.windowsSidConfirmed",
                ["userName"] = userName,
            });

    /// <summary>Вимикає bootstrap-запис. **Не видаляє**: він потрібен в аудиті.</summary>
    public void DisableAsBootstrap()
    {
        IsActive = false;
        SecurityStamp = Guid.NewGuid().ToString("N");

        // IsBootstrapAdmin лишається як є: за ним потім видно, звідки взявся
        // перший адміністратор. Видалення запису стерло б цю відповідь.
    }
}
