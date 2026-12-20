using System.Globalization;
using System.Text;

namespace Ecr.Application.Ports;

/// <summary>
/// Audit log cursor format: <c>v2|order|ticks|id|userId|name</c> in base64 (the name is last and may contain <c>|</c>).
/// </summary>
/// <remarks>
/// ⛔ The cursor carries the sort order: the reader rejects a cursor of a different order (<c>auditCursorSortMismatch</c>) instead of reading it silently.
/// Lives in Application because it is built by more than the reader (<c>SheetActivityQuery</c> hands the reader the position after a row
/// from another source). A corrupted or old cursor (only <c>Id</c> / <c>ticks:id</c>) is <see langword="null"/> (the start).
/// </remarks>
public static class AuditCursorCodec
{
    private const string Prefix = "v2";

    /// <summary>Кодує позицію.</summary>
    /// <param name="sort">Порядок, у якому курсор виданий.</param>
    /// <param name="at">Момент останнього рядка (UTC).</param>
    /// <param name="id">Його <c>Id</c>.</param>
    /// <param name="userId">Автор (0 — немає); потрібен порядкам «за користувачем».</param>
    /// <param name="name">Ключ імені автора; <see langword="null"/> — порожній.</param>
    public static string Encode(AuditSort sort, DateTime at, long id, int userId, string? name)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join(
            '|',
            Prefix,
            ((int)sort).ToString(CultureInfo.InvariantCulture),
            at.Ticks.ToString(CultureInfo.InvariantCulture),
            id.ToString(CultureInfo.InvariantCulture),
            userId.ToString(CultureInfo.InvariantCulture),
            name ?? string.Empty)));

    /// <summary>Розбирає курсор; <see langword="null"/> — порожній, зіпсований або старий формат.</summary>
    /// <param name="cursor">Значення від клієнта.</param>
    public static (AuditSort Sort, DateTime At, long Id, int UserId, string Name)? TryDecode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        }
        catch (FormatException)
        {
            return null;
        }

        var parts = text.Split('|', 6);
        if (parts.Length != 6
            || parts[0] != Prefix
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sortCode)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var userId)
            || ticks > DateTime.MaxValue.Ticks
            || !Enum.IsDefined(typeof(AuditSort), sortCode))
        {
            return null;
        }

        return ((AuditSort)sortCode, new DateTime(ticks, DateTimeKind.Utc), id, userId, parts[5]);
    }
}
