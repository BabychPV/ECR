using System.Globalization;
using System.Text;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ perf-open (all1217): курсор сторінки зрізу — ключ порядку сітки (Ordinal опису рядка, Id рядка) останнього виданого
/// рядка, непрозорий для клієнта (Base64). Keyset, а не зсув: вставка чи видалення рядка між запитами не зсуває межу
/// наступної сторінки (конвенція API — курсор, не offset; <c>ApiConventionTests</c>).
/// </summary>
/// <remarks>⚠ Зіпсований курсор — <c>null</c> (перша сторінка), як <c>CampaignCursor</c> і <c>Cursor</c>.</remarks>
public static class TableSliceCursor
{
    private const int MaxLength = 64;
    private const string Prefix = "s1:";

    /// <summary>Ключ порядку рядка в сітці.</summary>
    /// <param name="Ordinal">Ordinal опису рядка (без опису — <see cref="int.MaxValue"/>).</param>
    /// <param name="RowId">Id рядка.</param>
    public readonly record struct Key(int Ordinal, long RowId) : IComparable<Key>
    {
        /// <inheritdoc />
        public int CompareTo(Key other)
            => Ordinal != other.Ordinal ? Ordinal.CompareTo(other.Ordinal) : RowId.CompareTo(other.RowId);

        /// <summary>Порівняння.</summary>
        public static bool operator <(Key left, Key right) => left.CompareTo(right) < 0;

        /// <summary>Порівняння.</summary>
        public static bool operator >(Key left, Key right) => left.CompareTo(right) > 0;

        /// <summary>Порівняння.</summary>
        public static bool operator <=(Key left, Key right) => left.CompareTo(right) <= 0;

        /// <summary>Порівняння.</summary>
        public static bool operator >=(Key left, Key right) => left.CompareTo(right) >= 0;
    }

    /// <summary>Кодує ключ.</summary>
    public static string Encode(Key key)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{Prefix}{key.Ordinal}:{key.RowId}")));

    /// <summary>Декодує; порожній чи зіпсований — <c>null</c> (з початку).</summary>
    public static Key? Decode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > MaxLength)
        {
            return null;
        }

        Span<byte> buffer = stackalloc byte[MaxLength];
        if (!Convert.TryFromBase64String(cursor, buffer, out var written))
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(buffer[..written]);
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = text[Prefix.Length..].Split(':');
        return parts.Length == 2
               && int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ordinal)
               && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rowId)
            ? new Key(ordinal, rowId)
            : null;
    }
}
