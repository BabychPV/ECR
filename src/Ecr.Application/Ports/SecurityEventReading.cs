namespace Ecr.Application.Ports;

/// <summary>Подія безпеки в журналі, як її бачить читач аудиту (ФВ-5.24, ФВ-6.11).</summary>
/// <param name="ChangedAt">Момент події в UTC.</param>
/// <param name="EventType">Тип: <c>AccessDenied</c>, <c>RoleAssigned</c>, <c>SheetSubmitWarningsAcknowledged</c> тощо.</param>
/// <param name="TargetUserId">Користувач, якого стосується подія; <c>null</c> — не стосується.</param>
/// <param name="TargetRoleId">Роль, якої стосується подія; <c>null</c> — не стосується.</param>
/// <param name="DetailsJson">Деталі події (без PII; для <c>AccessDenied</c> — метод, шаблон маршруту, право/причина).</param>
/// <param name="ChangedByUserId">Хто спричинив подію — <b>UserId</b>, не SID (R-A2, D-86).</param>
/// <param name="ChangedByDisplayName">Ім'я (<c>R-18</c>); <c>null</c> — запису користувача вже немає.</param>
/// <param name="CorrelationId">Ідентифікатор кореляції запиту — той самий, що в тілі відмови.</param>
/// <param name="SiteTimeZoneId">
/// ✎ debt-1110: пояс майданчика (IANA), у якому клієнт друкує час події — як журнал «Reopen» друкує свій час у поясі
/// з конверта причини. Подія безпеки не належить проєкту, тож «майданчик» — спільний пояс УСІХ проєктів установки;
/// проєктів немає або пояси різні — <c>null</c>, і клієнт лишає пояс читача (вгаданий пояс гірший за чесний).
/// </param>
public sealed record SecurityEventView(
    DateTime ChangedAt,
    string EventType,
    int? TargetUserId,
    int? TargetRoleId,
    string? DetailsJson,
    int ChangedByUserId,
    string? ChangedByDisplayName = null,
    string? CorrelationId = null,
    string? SiteTimeZoneId = null);

/// <summary>
/// ✎ P-1124-4: автор для фільтра «By user» журналів аудиту — номер і ім'я. ⛔ Не SID і не e-mail (R-A2, D-86).
/// </summary>
/// <param name="UserId">Номер користувача — значення фільтра.</param>
/// <param name="DisplayName">Ім'я; порожнє ім'я в записі — <c>null</c> (клієнт покаже «користувач #id»).</param>
/// <param name="Login">
/// ✎ AC-7 (audit-filters-contract, рішення координатора 26.11): логін (<c>sec.User.UserName</c>) — ЛИШЕ коли таке саме
/// непорожнє ім'я (точний збіг) має ще бодай один користувач переліку, щоб «By user» розрізнив однакові імена (тимчасові
/// акаунти вікон) логіном, а не «#id». Унікальне ім'я або без імені — <c>null</c>: логіни решти людей не віддаються.
/// Право — те саме, що відкриває перелік (<c>Security.ViewAudit</c>).
/// </param>
/// <param name="Key">
/// ✎ fx-admin-polish-2 (AC-3): стабільний непрозорий ключ автора для адреси екрана (<c>?author=</c>) замість номера
/// <c>UserId</c>; сервер приймає його як <c>authorKey</c>. Це НЕ логін: логін унікальним іменам не віддається (AC-7).
/// </param>
public sealed record AuditAuthorView(int UserId, string? DisplayName, string? Login = null, string? Key = null)
{
    /// <summary>Ключ автора за логіном: <c>a-</c> + 12 hex SHA-256 від логіна без урахування регістру.</summary>
    /// <param name="userName">Логін (<c>sec.User.UserName</c>).</param>
    public static string KeyOf(string userName)
    {
        ArgumentNullException.ThrowIfNull(userName);
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return "a-" + Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }
}

/// <summary>Фільтр журналу подій безпеки.</summary>
/// <remarks>
/// ⛔ Вікно часу — обов'язкове, як і в інших журналах: <c>aud.SecurityEvent</c>
/// лежить на схемі партицій <c>ps_AuditByMonth</c>, запит без меж пішов би по всіх.
/// </remarks>
/// <param name="From">Початок вікна в UTC, включно.</param>
/// <param name="To">Кінець вікна в UTC, виключно.</param>
/// <param name="EventType">Тип події (точний збіг); <c>null</c> — усі.</param>
/// <param name="ChangedByUserId">Автор події — <b>UserId</b>.</param>
/// <param name="Sort">Порядок сторінок (типово — найновіші першими).</param>
public sealed record SecurityEventFilter(
    DateTime From,
    DateTime To,
    string? EventType = null,
    int? ChangedByUserId = null,
    AuditSort Sort = AuditSort.ChangedAtDesc);
