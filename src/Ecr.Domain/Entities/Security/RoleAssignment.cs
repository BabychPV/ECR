// src/Ecr.Domain/Entities/Security/RoleAssignment.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Security;

/// <summary>
/// Призначення ролі. Основний спосіб для доменних користувачів — **на
/// AD-групу** (ФВ-6.15), для локальних — на користувача.
/// </summary>
/// <remarks>
/// Членство в групі береться з токена входу, а не запитом до каталогу на
/// кожну перевірку (ФВ-6.15a): недоступність каталогу не має розривати сеанс
/// уже автентифікованого користувача.
/// </remarks>
public sealed class RoleAssignment : Entity<int>
{
    private RoleAssignment() { }

    public RoleAssignment(int roleId, int? userId, string? principalSid)
    {
        RoleId = roleId;
        UserId = userId;
        PrincipalSid = principalSid;
    }

    /// <summary>Призначення на ще НЕ збереженого користувача.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="user">Користувач.</param>
    /// <remarks>
    /// ⚠ Потрібно рівно для одного сценарію — створення bootstrap-адміністратора
    /// разом із роллю в ОДНІЙ транзакції. З окремими збереженнями збій між
    /// ними лишив би адміністратора без жодного права — і систему без входу,
    /// бо повторний старт уже не створить запис (D-97).
    /// </remarks>
    public RoleAssignment(int roleId, User user)
    {
        ArgumentNullException.ThrowIfNull(user);

        RoleId = roleId;
        User = user;
    }

    public int RoleId { get; private set; }

    /// <summary>Призначення на особу. Взаємовиключне з <see cref="PrincipalSid"/>.</summary>
    public int? UserId { get; private set; }

    /// <summary>Навігація на особу; потрібна лише для вставки разом із користувачем.</summary>
    public User? User { get; private set; }

    /// <summary>SID AD-групи. Це **не** авторство — воно завжди `UserId` (D-86).</summary>
    public string? PrincipalSid { get; private set; }

    /// <summary>
    /// Область дії (ФВ-6.14); <c>null</c> — призначення діє в усіх проєктах,
    /// як і до появи областей. Формат — <see cref="RoleAssignmentScope"/>.
    /// </summary>
    public string? ScopeJson { get; private set; }

    /// <summary>Задає або знімає область дії.</summary>
    /// <param name="scope">Область; <c>null</c> — діє в усіх проєктах.</param>
    public void SetScope(RoleAssignmentScope? scope) => ScopeJson = scope?.ToJson();

    /// <summary>Переносить область попереднього призначення без змін.</summary>
    /// <param name="previous">Призначення, яке заміняється.</param>
    /// <remarks>
    /// ⚠ Дослівно, а не через розбір: зіпсований JSON має лишитися
    /// зіпсованим (роль не діє ніде), а не загубитися (роль діяла б скрізь).
    /// </remarks>
    public void CarryScopeFrom(RoleAssignment previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ScopeJson = previous.ScopeJson;
    }

    /// <summary>
    /// Проєкти, у яких діє призначення; <c>null</c> — області немає, діє скрізь.
    /// </summary>
    /// <remarks>
    /// ⛔ Зіпсований <see cref="ScopeJson"/> дає ПОРОЖНІЙ перелік (роль не діє
    /// ніде), а не <c>null</c>: помилка в даних має відбирати права, а не
    /// роздавати їх по всіх проєктах.
    /// </remarks>
    public IReadOnlyList<int>? ScopedProjectIds() => ScopedProjectIdsOf(ScopeJson);

    /// <summary>Те саме правило над збереженою областю (читачі, що беруть із бази лише стовпці, а не сутність).</summary>
    /// <param name="scopeJson">Збережена область; <c>null</c> — діє скрізь.</param>
    public static IReadOnlyList<int>? ScopedProjectIdsOf(string? scopeJson)
        => scopeJson is null ? null : RoleAssignmentScope.TryParse(scopeJson)?.ProjectIds ?? [];

    /// <summary>Початок дії призначення; <c>null</c> — від завжди.</summary>
    /// <remarks>
    /// Строкове призначення — це підміна на час відпустки: без меж її доводиться
    /// знімати руками, а того, хто мав би зняти, саме й немає на місці.
    /// </remarks>
    public DateOnly? ValidFrom { get; private set; }

    /// <summary>Кінець дії; <c>null</c> — безстроково.</summary>
    public DateOnly? ValidTo { get; private set; }

    /// <summary>Чи діє призначення на вказану дату.</summary>
    /// <param name="on">Місцева дата: у поясі проєкту області або майданчика (P-1201-LIMITS, <c>RoleValidityCalendar</c>).</param>
    /// <returns><c>true</c> — призначення чинне на цю дату.</returns>
    /// <remarks>
    /// ⛔ Це ЄДИНЕ формулювання правила меж дії (<c>H-23a</c>). Копія цієї
    /// умови жила у запиті <c>AccessDecisionService.LoadAsync</c>, а сам метод
    /// не кликав ніхто: він був покритий тестом і недосяжний. Дослівний збіг
    /// двох формулювань не рятує — він тримається рівно до першої правки
    /// одного з них, і розходження тут не ламає нічого видимого: підміна на
    /// час відпустки просто не закінчується, а адміністратор вважає її
    /// закритою.
    ///
    /// ⚠ Межі ВКЛЮЧНІ з обох боків. Призначення «до 31 травня» діє 31 травня:
    /// напівінтервал тут відібрав би права на день раніше, ніж написано в
    /// наказі.
    ///
    /// ⛔ Це **єдиний виняток** із напівінтервального правила системи, і він
    /// свідомий (крок <c>I.10</c>, <c>D2-123</c>). Перевірено при переході на
    /// <c>[from, to)</c>: <see cref="ValidTo"/> тут не походить із міграції —
    /// його набирає адміністратор із наказу про підміну, у якому написано
    /// «до 31 травня». Трьох «нескінченностей» джерела
    /// (<c>9999-*</c>, <c>23:59:59</c>, <c>12:59:59</c>), заради яких
    /// заведено напівінтервал, у <c>sec.RoleAssignment</c> немає: таблиця
    /// наповнюється тільки нами. Тому тут <c>&gt;=</c> лишається, і саме тому
    /// поруч стоїть це пояснення, а не мовчазна нерівність.
    /// </remarks>
    public bool IsEffectiveOn(DateOnly on) => IsWithin(ValidFrom, ValidTo, on);

    /// <summary>Те саме правило меж над збереженими датами (єдине формулювання; див. <see cref="IsEffectiveOn(DateOnly)"/>).</summary>
    /// <param name="validFrom">Початок дії; <c>null</c> — від завжди.</param>
    /// <param name="validTo">Кінець дії; <c>null</c> — безстроково.</param>
    /// <param name="on">Місцева дата.</param>
    public static bool IsWithin(DateOnly? validFrom, DateOnly? validTo, DateOnly on)
        => (validFrom is null || validFrom <= on) && (validTo is null || validTo >= on);

    /// <summary>
    /// Виставляє межі чинності — підміна ролі на час відпустки (ФВ-6.16,
    /// `#48`).
    /// </summary>
    /// <param name="validFrom">Початок дії; <c>null</c> — від завжди.</param>
    /// <param name="validTo">Кінець дії; <c>null</c> — безстроково.</param>
    /// <remarks>
    /// ⛔ До цього методу задати межі не міг ЖОДЕН прикладний шлях: поля мали
    /// лише приватний сетер, і єдиним місцем, що заповнювало їх узагалі, була
    /// рефлексія у тестовій фікстурі (`FakeUserStore.SetValidity`) — факт про
    /// систему, а не про зручність тесту. <see cref="IsEffectiveOn(DateOnly)"/>
    /// перевіряв межі коректно, але жодне збережене призначення їх не мало:
    /// підміна на час відпустки (<c>ФВ-6.16</c>) лишалася полем схеми без
    /// шляху запису.
    ///
    /// ⚠ Порядок меж НЕ перевіряється тут: <c>validFrom &gt; validTo</c> —
    /// помилка ЗАПИТУ (переплутані дати в наказі про підміну), а не
    /// доменного інваріанта, і ловить її прикладний шар до виклику
    /// (<c>ReplaceUserRolesHandler</c>, <c>ECR-REQ-0422</c>) — так відповідь
    /// називає поле форми, а не абстрактний «внутрішній стан недійсний».
    /// </remarks>
    public void SetValidity(DateOnly? validFrom, DateOnly? validTo)
    {
        ValidFrom = validFrom;
        ValidTo = validTo;
    }
}
