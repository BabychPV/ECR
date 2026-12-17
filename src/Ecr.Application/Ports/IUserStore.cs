using Ecr.Domain.Entities.Security;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до облікових записів для use-cases безпеки.
/// </summary>
/// <remarks>
/// Окремий порт, а не <see cref="IRepository{T, TId}"/>: сценаріям безпеки
/// потрібні не «знайти за Id», а питання — чи є вже адміністратор, чи
/// заблокований запис, чи існує bootstrap. Записані як методи порту, вони
/// перевіряються без бази; записані як <c>IQueryable</c>, вони протекли б у
/// use-case разом із провайдером.
/// </remarks>
public interface IUserStore
{
    /// <summary>Технічний запис первинного налаштування; <c>null</c> — його немає.</summary>
    public Task<User?> FindBootstrapAdminAsync(CancellationToken ct);

    /// <summary>Обліковий запис за іменем входу.</summary>
    public Task<User?> FindByUserNameAsync(string userName, CancellationToken ct);

    /// <summary>Обліковий запис за ідентифікатором.</summary>
    public Task<User?> FindByIdAsync(int userId, CancellationToken ct);

    /// <summary>
    /// Чи є **активний доменний** користувач із правом
    /// <paramref name="permissionCode"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме з правом, а не «будь-який доменний». Інакше перший рядовий
    /// співробітник, що увійшов у систему, вимкнув би bootstrap-адміністратора
    /// — і налаштовувати систему стало б нікому (D-97).
    ///
    /// ⛔ S1-01 (аудит 5): адміністратором рахується лише той, хто СПРАВДІ може
    /// адмініструвати: вже входив через Windows (SID підтверджено каталогом),
    /// не заблокований, має чинне на <paramref name="utcNow"/> безобласне
    /// призначення активної ролі. Інакше хибний SID, підміна «з понеділка» чи
    /// роль з областю вимикали bootstrap, не давши натомість нікого.
    /// </remarks>
    /// <param name="permissionCode">Право адміністратора.</param>
    /// <param name="utcNow">Момент перевірки: блокування й чинність призначення.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> HasActiveDomainAdminAsync(string permissionCode, DateTime utcNow, CancellationToken ct);

    /// <summary>P-1201-LIMITS: календар строків ролей (пояси проєктів і майданчика) на момент.</summary>
    /// <param name="utcNow">Момент (UTC).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Security.RoleValidityCalendar> RoleValidityCalendarAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Скільки активних незаблокованих записів тримає <paramref name="permissionCode"/>
    /// через ЧИННЕ особисте призначення, крім <paramref name="exceptUserId"/> (BE-12).
    /// </summary>
    /// <remarks>
    /// ⚠ Групові призначення не рахуються: членство в групах відоме лише з квитка
    /// власної сесії (<c>P-02</c>), тож чужого «адміністратора через групу» сховище не бачить.
    /// </remarks>
    public Task<int> CountActivePermissionHoldersAsync(
        string permissionCode, int? exceptUserId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Серіалізує зміни, що можуть прибрати останнього адміністратора: блокування,
    /// транзакційний замок до коміту. Викликати лише всередині транзакції.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task AcquireAdministratorGuardAsync(CancellationToken ct);

    /// <summary>Обліковий запис за SID каталогу.</summary>
    public Task<User?> FindByWindowsSidAsync(string sid, CancellationToken ct);

    /// <summary>Додає новий обліковий запис.</summary>
    public void Add(User user);

    /// <summary>
    /// ✎ B150: забуває доданий, але не збережений запис — після програшу гонитви за унікальним індексом, щоб наступне
    /// збереження не намагалося вставити його вдруге.
    /// </summary>
    /// <param name="user">Запис, доданий через <see cref="Add"/>.</param>
    public void ForgetAdded(User user);

    /// <summary>Фіксує спробу входу — вдалу чи ні.</summary>
    /// <remarks>
    /// Пишеться й для НЕІСНУЮЧОГО імені: інакше підбір імен не лишав би сліду
    /// взагалі, а саме він і є першою фазою атаки.
    /// </remarks>
    public void RecordAttempt(LoginAttempt attempt);

    /// <summary>Призначає роль записові; застосовується разом із транзакцією.</summary>
    public Task GrantRoleAsync(User user, string roleCode, CancellationToken ct);

    /// <summary>
    /// Замінює НАБІР ролей користувача цілком.
    /// </summary>
    /// <remarks>
    /// ⛔ Способу призначити роль наявному користувачеві не існувало взагалі:
    /// ролі можна було видати лише при створенні, а форма створення надсилала
    /// порожній перелік. Обліковий запис виходив працездатним на вигляд і
    /// безправним насправді, і виправити це було нічим.
    ///
    /// ⚠ Заміна набором, а не «додати/прибрати»: набір ролей — це і є
    /// повноваження людини, і бачити його треба цілком, а не як історію
    /// правок.
    /// </remarks>
    /// <param name="userId">Користувач.</param>
    /// <param name="roleCodes">Коди ролей; порожньо — прибрати всі.</param>
    /// <param name="validity">
    /// Межі чинності за кодом ролі (<c>ФВ-6.16</c>) — підміна на час
    /// відпустки; <c>null</c> або код без запису тут — роль безстрокова.
    /// </param>
    /// <param name="scopes">
    /// Області дії за кодом ролі (<c>ФВ-6.14</c>), уже перевірені. <c>null</c>
    /// — область кожного переназначеного призначення ЗБЕРІГАЄТЬСЯ; словник —
    /// роль без запису в ньому діє в усіх проєктах.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки ролей тепер призначено.</returns>
    public Task<int> ReplaceRolesAsync(
        int userId,
        IReadOnlyList<string> roleCodes,
        IReadOnlyDictionary<string, Security.RoleValidityWindow>? validity,
        IReadOnlyDictionary<string, Domain.Entities.Security.RoleAssignmentScope>? scopes,
        CancellationToken ct);

    /// <summary>
    /// Коди БЕЗСТРОКОВИХ ролей користувача.
    /// </summary>
    /// <remarks>
    /// ⚠ Строкові призначення (підміна на час відпустки) сюди не входять і
    /// не редагуються цим шляхом: інакше збереження форми перетворювало б
    /// тимчасове на постійне — людина бачить роль у списку і лишає її.
    /// </remarks>
    public Task<IReadOnlyList<string>> ListUserRolesAsync(int userId, CancellationToken ct);

    /// <summary>
    /// Усі особисті призначення користувача — безстрокові й строкові — з
    /// областю дії (<c>ФВ-6.14</c>). Групові сюди не входять.
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<Security.UserRoleAssignmentView>> ListUserRoleAssignmentsAsync(
        int userId, CancellationToken ct);

    /// <summary>Сторінка облікових записів.</summary>
    /// <remarks>⛔ Хеш пароля і <c>SecurityStamp</c> не покидають сховище (ФВ-6.11).</remarks>
    public Task<Common.PagedResult<Security.UserView>> ListAsync(
        Common.CursorRequest page, DateTime utcNow, CancellationToken ct);

    /// <summary>Ролі з їхніми правами.</summary>
    public Task<IReadOnlyList<Security.RoleView>> ListRolesAsync(CancellationToken ct);

    /// <summary>Роль за ідентифікатором прямим запитом (не крізь обрізаний список); <c>null</c> — немає.</summary>
    /// <param name="roleId">Ідентифікатор.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Роль або <c>null</c>.</returns>
    public Task<Security.RoleView?> FindRoleAsync(int roleId, CancellationToken ct);

    /// <summary>Чи існує роль із таким кодом (порівняння за collation БД, як UQ_Role).</summary>
    /// <param name="code">Код ролі.</param>
    /// <param name="exceptRoleId">Роль, яку не враховувати (власний код при перейменуванні); 0 — усі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⛔ Прямий запит, а не пошук у <see cref="ListRolesAsync"/>: той обрізаний.</remarks>
    public Task<bool> RoleCodeExistsAsync(string code, int exceptRoleId, CancellationToken ct);

    /// <summary>Створює роль із набором прав; повертає її ідентифікатор.</summary>
    public Task<int> AddRoleAsync(Role role, IReadOnlyList<string> permissionCodes, CancellationToken ct);

    /// <summary>Скільки призначень (осіб і груп) і ресурсних грантів тримається на ролі.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Призначення рахуються ВСІ, включно з простроченими підмінами: рядок
    /// у <c>sec.RoleAssignment</c> посилається на роль незалежно від дат, і
    /// видалення впало б на зовнішньому ключі.
    /// </remarks>
    public Task<Security.RoleUsage> CountRoleUsageAsync(int roleId, CancellationToken ct);

    /// <summary>
    /// ✎ AZ-2: скільки призначень ролі (осіб і груп, зокрема строкових) мають область дії (<c>ScopeJson IS NOT NULL</c>).
    /// </summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountScopedAssignmentsAsync(int roleId, CancellationToken ct);

    /// <summary>Змінює код ролі; збереження — за обробником.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="code">Новий код.</param>
    /// <param name="name">Нова назва мовами каталогу; <c>null</c> — лишити чинну.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task RenameRoleAsync(
        int roleId, string code, IReadOnlyDictionary<string, string>? name, CancellationToken ct);

    /// <summary>Прибирає роль разом із її набором прав; збереження — за обробником.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>false</c> — ролі вже немає (її щойно видалив паралельний запит); нічого не позначено.</returns>
    public Task<bool> RemoveRoleAsync(int roleId, CancellationToken ct);

    /// <summary>Залишає з переліку лише **небезпечні** права (<c>ФВ-6.12</c>).</summary>
    /// <summary>Ресурсні гранти ролі.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<Security.ResourceGrantDto>> ListGrantsAsync(int roleId, CancellationToken ct);

    /// <summary>
    /// Замінює набір ресурсних грантів ролі цілком.
    /// </summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="grants">Новий набір; порожній прибирає всі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Саме ЗАМІНА, а не додавання: набір грантів — це відповідь на питання
    /// «що покриває роль», і вона має бути повною. Часткові правки лишають
    /// стан, у якому джерело доступу не відновлюється (ФВ-6.6).
    /// </remarks>
    public Task ReplaceGrantsAsync(
        int roleId, IReadOnlyList<Security.ResourceGrantDto> grants, CancellationToken ct);

    /// <summary>
    /// Бере <c>UPDLOCK</c> на рядку ролі до кінця поточної транзакції.
    /// </summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>false</c> — ролі немає.</returns>
    /// <remarks>
    /// ⛔ Має сенс лише ВСЕРЕДИНІ явної транзакції: поза нею блокування
    /// звільняється разом із самим <c>SELECT</c>. Серіалізує заміни набору
    /// грантів однієї ролі — звірка версії й запис стають атомарними.
    /// </remarks>
    public Task<bool> LockRoleForUpdateAsync(int roleId, CancellationToken ct);

    /// <summary>
    /// Прокручує <c>SecurityStamp</c> усім носіям ролі.
    /// </summary>
    /// <param name="roleId">Роль, доступ якої змінився.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки сеансів довелося перевидати.</returns>
    /// <remarks>
    /// ⛔ Без цього зміна доступу не діє (`A7-23`). Профіль доступу кешується
    /// на 30 хвилин під ключем «користувач + штамп», і припущення кешу
    /// записане прямо в ньому: «зміна ролей або пароля змінює штамп». Для
    /// ГРАНТІВ воно не виконувалося, тому виданий доступ не з'являвся, а
    /// знятий — не зникав, і обидва по пів години.
    ///
    /// ⚠ Небезпечний бік саме другий. «Видали, але ще діє» — це доступ, який
    /// адміністратор уже вважає закритим.
    /// </remarks>
    public Task<int> RotateStampsForRoleAsync(int roleId, CancellationToken ct);

    /// <summary>Замінює набір прав ролі цілком (без власного збереження — коміт робить обробник).</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="permissionCodes">Новий набір кодів прав (відомих каталогу).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task ReplaceRolePermissionsAsync(int roleId, IReadOnlyList<string> permissionCodes, CancellationToken ct);

    /// <summary>
    /// Носії ролі на дату: користувачі з ЧИННИМ особистим призначенням (з правами їхніх інших чинних ролей) і
    /// групи з чинним призначенням — для попереднього перегляду зміни прав ролі.
    /// </summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="utcNow">Момент чинності призначень (UTC).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Security.RoleCarriers> ListRoleCarriersAsync(int roleId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Призначення ролей, адресовані особі <b>або</b> будь-якому з переданих
    /// SID груп — разом із тим, чи діють вони на дату.
    /// </summary>
    /// <param name="userId">Користувач; його особисті призначення входять завжди.</param>
    /// <param name="groupSids">SID груп із квитка сесії; порожньо — лише особисті.</param>
    /// <param name="utcNow">Момент (UTC), на який рахується чинність (місцева доба, P-1201-LIMITS).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Повертає призначення, а не самі ролі, і <b>разом із нечинними</b>:
    /// це діагностика (`H-21`), і «роль була, але підміна на час відпустки
    /// скінчилася» — відповідь, а «ролей немає» — ні. Відфільтрувати нечинні
    /// в запиті означало б стерти рівно ту різницю, заради якої питали.
    ///
    /// ⚠ Чинність рахує <b>доменний метод</b> (<c>RoleAssignment.IsEffectiveOn</c>),
    /// а не копія його умови в SQL (`H-23a`): друге формулювання того самого
    /// правила розходиться з першим тихо.
    /// </remarks>
    public Task<IReadOnlyList<Security.RoleAssignmentTrace>> ListAssignmentsAsync(
        int userId, IReadOnlyList<string> groupSids, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Усі призначення, адресовані ГРУПАМ, незалежно від чийогось членства.
    /// </summary>
    /// <param name="utcNow">Момент (UTC), на який рахується чинність (місцева доба, P-1201-LIMITS).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Єдина відповідь на «у яку групу мене треба додати». Членство
    /// приходить із квитка (`ФВ-6.15a`), а квитка чужої сесії в нас немає
    /// (`P-02`) — тож про чужий запис система не може сказати, у яких він
    /// групах, зате може сказати, які групи взагалі щось дають. З цим
    /// адміністратор іде до відділу AD; без цього — нікуди.
    ///
    /// ⚠ Перелік видно лише носієві <c>Security.ManageUsers</c>: він показує,
    /// яка саме AD-група дає адміністративну роль.
    /// </remarks>
    public Task<IReadOnlyList<Security.RoleAssignmentTrace>> ListGroupAssignmentsAsync(
        DateTime utcNow, CancellationToken ct);

    /// <summary>Усі групові призначення з ідентифікаторами — для керування ними.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ <c>PrincipalName</c> тут завжди <c>null</c>: ім'я резолвить обробник, не сховище.</remarks>
    public Task<IReadOnlyList<Security.GroupRoleAssignmentView>> ListGroupRoleAssignmentsAsync(CancellationToken ct);

    /// <summary>Додає призначення на групу; збереження — за обробником.</summary>
    /// <param name="assignment">Призначення з <c>PrincipalSid</c>.</param>
    public void AddGroupAssignment(RoleAssignment assignment);

    /// <summary>Групове призначення за ідентифікатором; особисті сюди не потрапляють.</summary>
    /// <param name="assignmentId">Ідентифікатор призначення.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<RoleAssignment?> FindGroupAssignmentAsync(int assignmentId, CancellationToken ct);

    /// <summary>Прибирає групове призначення; збереження — за обробником.</summary>
    /// <param name="assignment">Призначення, знайдене <see cref="FindGroupAssignmentAsync"/>.</param>
    public void RemoveGroupAssignment(RoleAssignment assignment);

    /// <summary>Коди прав із переданих, яких у каталозі НЕМАЄ.</summary>
    /// <param name="permissionCodes">Коди, які просять видати.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Питається саме про НЕВІДОМІ, а не про відомі: відповідь — це вже
    /// готовий перелік для повідомлення користувачеві, і його не треба
    /// вираховувати відніманням на кожному виклику.
    /// </remarks>
    public Task<IReadOnlyList<string>> FilterUnknownAsync(
        IReadOnlyList<string> permissionCodes, CancellationToken ct);

    public Task<IReadOnlyList<string>> FilterDangerousAsync(
        IReadOnlyList<string> permissionCodes, CancellationToken ct);

    /// <summary>
    /// ПОВНИЙ каталог системних прав — усі, незалежно від того, чи видано
    /// комусь.
    /// </summary>
    /// <remarks>
    /// ⚠ На відміну від <see cref="FilterUnknownAsync"/> і
    /// <see cref="FilterDangerousAsync"/>, які звіряють ЧУЖИЙ перелік кодів із
    /// каталогом, цей метод повертає каталог ЦІЛКОМ: він відповідає на питання
    /// «що взагалі можна видати», а не «що з переданого існує».
    /// </remarks>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<Security.PermissionCatalogItem>> ListPermissionsAsync(CancellationToken ct);

    /// <summary>
    /// Чи можна дивитися очима <paramref name="userId"/> (<c>D-210</c>): прапорець
    /// і роль первинного налаштування та небезпечні права (<c>IsDangerous</c>)
    /// з його ОСОБИСТИХ призначень.
    /// </summary>
    /// <param name="userId">Ціль «View as».</param>
    /// <param name="utcNow">Поточний момент; прострочені підміни не рахуються.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Не з профілю доступу: профіль викидає ГЛОБАЛЬНІ права ролі з областю
    /// (ФВ-6.14), а область небезпечності не знімає. Тут рахується кожне право
    /// кожного призначення — з областю чи без, чинного чи ще не чинного
    /// (майбутнє почне діяти посеред сеансу, бо профіль сеансу будується на
    /// кожен запит).
    ///
    /// ⚠ Групові призначення не входять: членство чужого запису невідоме
    /// (<c>P-02</c>), і профіль сеансу симуляції груп суб'єкта теж не бере.
    /// </remarks>
    public Task<SimulationTargetPrivileges> GetSimulationTargetPrivilegesAsync(
        int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>Політика паролів запису або типова.</summary>
    /// <remarks>
    /// Повертає завжди щось: відсутня політика не має означати «без обмежень» —
    /// це був би тихий спосіб вимкнути перевірку довжини одним порожнім полем.
    /// </remarks>
    public Task<PasswordPolicy> GetPolicyAsync(User user, CancellationToken ct);

    /// <summary>
    /// Рахує невдалу спробу АТОМАРНО — одним оновленням рядка в сховищі
    /// (S8(в), ФВ-6.4a).
    /// </summary>
    /// <param name="userId">Обліковий запис.</param>
    /// <param name="maxFailedAttempts">Поріг блокування; ≤ 0 — не блокувати.</param>
    /// <param name="lockoutMinutes">На скільки блокувати; ≤ 0 — 15 хв.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стан лічильника ПІСЛЯ цієї спроби.</returns>
    /// <remarks>
    /// ⛔ Не «прочитати → <c>User.RegisterFailedAttempt</c> → зберегти»:
    /// <c>sec.User</c> не має маркера паралельності, і дві одночасні хибні
    /// спроби читали той самий лічильник та обидві писали N+1 — підбір у
    /// кілька потоків не доходив до порогу ніколи.
    ///
    /// ⚠ Правило — те саме, що в <c>User.RegisterFailedAttempt</c>: минуле
    /// блокування скидає лічильник, чинне не скорочується. Сховище зберігає
    /// рядок само; сутність у пам'яті викликача цим методом НЕ змінюється.
    /// </remarks>
    public Task<FailedAttemptOutcome> RegisterFailedAttemptAsync(
        int userId, int maxFailedAttempts, int lockoutMinutes, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Виправляє SID доменного запису, ЯКЩО він ще не входив, — одним <c>UPDATE</c> з умовою (Z4-01).
    /// </summary>
    /// <param name="userId">Обліковий запис.</param>
    /// <param name="windowsSid">Канонічний SID.</param>
    /// <param name="securityStamp">Новий штамп (виправлення міняє зіставлення — сесій немає, але правило одне).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — SID замінено; <c>false</c> — запис уже входив (чи не доменний, чи зник): нічого не змінено.</returns>
    /// <remarks>
    /// ⛔ «Не входив» перевірялося на сутності, прочитаній ДО запису, а <c>SaveChanges</c> писав SID безумовно: вхід,
    /// що встиг між читанням і записом, лишав підтверджений каталогом SID перезаписаним — ролі чужої людини.
    /// Умова <c>LastSignInAt IS NULL</c> тепер у самому <c>UPDATE</c>. Сутність у пам'яті НЕ змінюється.
    /// </remarks>
    public Task<bool> TryCorrectUnconfirmedWindowsSidAsync(
        int userId, string windowsSid, string securityStamp, CancellationToken ct);

    /// <summary>
    /// РЕЗЕРВУЄ спробу входу АТОМАРНО — до перевірки пароля (AN-90/L1-03, ФВ-6.4a).
    /// </summary>
    /// <param name="userId">Обліковий запис.</param>
    /// <param name="maxFailedAttempts">Поріг блокування; ≤ 0 — бюджету немає.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// <c>true</c> — спробу зарезервовано (лічильник +1), пароль можна перевіряти; <c>false</c> — запис
    /// заблоковано (паралельними спробами чи адміністратором) або бюджет «Max перевірок між блокуваннями» уже
    /// роздано іншим спробам.
    /// </returns>
    /// <remarks>
    /// ⛔ Без резервування пачка з N паралельних запитів проходила перевірку «не заблоковано» ВСІ разом і
    /// перевіряла N паролів до того, як перша хибна спроба поставила блокування: межа Max не трималася, а
    /// правильний пароль у пачці міг пройти. Тепер перевірка паролів обмежена Max за блокування, скільки б
    /// запитів не надійшло. Минуле блокування скидає лічильник (як <see cref="RegisterFailedAttemptAsync"/>).
    /// Програш — це відмова «як хибний пароль» (401) на боці обробника.
    /// </remarks>
    public Task<bool> TryReserveAttemptAsync(int userId, int maxFailedAttempts, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// РЕЗЕРВУЄ перевірку пароля ЗАБЛОКОВАНОГО запису АТОМАРНО — до перевірки (WEB-1, аудит 2026-12).
    /// </summary>
    /// <param name="userId">Обліковий запис.</param>
    /// <param name="ceiling">Стеля лічильника: при <c>FailedAttempts ≥ ceiling</c> пароль більше не звіряється.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// <c>true</c> — запис заблоковано і стелю не досягнуто: лічильник +1, пароль можна звірити (щоб власникові з
    /// правильним паролем сказати 423); <c>false</c> — запис не заблоковано (блокування минуло чи зняте) або стелю
    /// досягнуто.
    /// </returns>
    /// <remarks>
    /// ⛔ Той самий захист від пачки, що й <see cref="TryReserveAttemptAsync"/>: один <c>UPDATE</c> з умовою, тож
    /// паралельні запити не звірять більше паролів, ніж дозволяє стеля. Блокування не змінюється.
    /// </remarks>
    public Task<bool> TryReserveLockedAttemptAsync(int userId, int ceiling, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Фіксує ПРОВАЛ зарезервованої спроби: блокує запис, якщо бюджет вичерпано (AN-90).
    /// </summary>
    /// <param name="userId">Обліковий запис.</param>
    /// <param name="maxFailedAttempts">Поріг блокування; ≤ 0 — не блокувати.</param>
    /// <param name="lockoutMinutes">На скільки блокувати; ≤ 0 — 15 хв.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стан лічильника ПІСЛЯ відмови; лічильник тут НЕ збільшується — його збільшило резервування.</returns>
    public Task<FailedAttemptOutcome> RegisterReservedFailureAsync(
        int userId, int maxFailedAttempts, int lockoutMinutes, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Фіксує ВДАЛИЙ вхід АТОМАРНО — одним <c>UPDATE</c> з умовою «запис не заблоковано» (L1-03).
    /// </summary>
    /// <param name="userId">Обліковий запис.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// <c>true</c> — вхід зафіксовано (лічильник скинуто, <c>LastSignInAt</c> оновлено);
    /// <c>false</c> — запис заблоковано (паралельними хибними спробами чи адміністратором) або його немає.
    /// </returns>
    /// <remarks>
    /// ⛔ Не «<c>User.RegisterSuccessfulLogin</c> → зберегти»: сутність прочитано ДО паралельних хибних спроб, і
    /// її запис мовчки знімав щойно виставлене блокування й видавав cookie правильному паролю з пачки підбору.
    /// Сутність у пам'яті викликача цим методом НЕ змінюється.
    /// </remarks>
    public Task<bool> TryRegisterSuccessfulLoginAsync(int userId, DateTime utcNow, CancellationToken ct);
    /// <summary>
    /// ✎ integ-ad-email (огляд #1289): записує адресу з AD ОДНИМ умовним <c>UPDATE</c> — лише якщо в базі зараз адреса
    /// порожня й не стерта адміністратором, або вже взята з AD і відрізняється (правило
    /// <see cref="Domain.Entities.Security.User.AcceptsDirectoryEmail"/>).
    /// </summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="email">Адреса, уже нормалізована <see cref="Domain.Entities.Security.User.NormalizeDirectoryEmail"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — адресу записано.</returns>
    /// <remarks>
    /// ⛔ Не «сутність → <c>ApplyDirectoryEmail</c> → зберегти»: між читанням запису і відповіддю AD (до 2 с) адміністратор
    /// міг вписати адресу, і безумовний запис мовчки зробив би її «з AD». Сутність у пам'яті викликача НЕ змінюється.
    /// </remarks>
    public Task<bool> TryApplyDirectoryEmailAsync(int userId, string email, CancellationToken ct);
}

/// <summary>Стан лічильника невдалих спроб після атомарного оновлення.</summary>
/// <param name="FailedAttempts">Лічильник після спроби.</param>
/// <param name="LockedUntil">Межа блокування після спроби; <c>null</c> — не заблоковано.</param>
/// <param name="LockedNow">Саме ця спроба заблокувала запис.</param>
/// <remarks>
/// ⚠ Структура, а не клас: підставне сховище без налаштування віддає
/// <c>default</c> — «не заблоковано», а не <c>null</c>, на якому впав би обробник.
/// </remarks>
public readonly record struct FailedAttemptOutcome(int FailedAttempts, DateTime? LockedUntil, bool LockedNow);

/// <summary>Привілеї цілі «View as», що забороняють симуляцію (<c>D-210</c>).</summary>
/// <param name="IsBootstrapAdmin">Прапорець запису або роль <c>BootstrapAdministrator</c>.</param>
/// <param name="DangerousPermissions">Небезпечні права з особистих призначень; порожньо — немає.</param>
public sealed record SimulationTargetPrivileges(bool IsBootstrapAdmin, IReadOnlyList<string> DangerousPermissions)
{
    /// <summary>
    /// Причина відмови (<c>bootstrapTarget</c>, <c>dangerousTarget</c>); <c>null</c> — ціль дозволена.
    /// </summary>
    /// <remarks>
    /// ⚠ Одне місце рішення для старту сеансу (<c>StartSimulationHandler</c>) і для кожного
    /// запиту під ним (<c>SimulationService.BuildProfileAsync</c>): два формулювання однієї
    /// стелі розійшлися б тихо.
    /// </remarks>
    public string? DenyReason
        => IsBootstrapAdmin ? "bootstrapTarget"
            : DangerousPermissions.Count > 0 ? "dangerousTarget"
            : null;
}
