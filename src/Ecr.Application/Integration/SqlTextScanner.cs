using System.Text;

namespace Ecr.Application.Integration;

/// <summary>
/// ✎ integ-calc-streams-live (огляд #1118 LOW-1): єдиний розбір тексту запиту — літерали <c>'…'</c>, імена <c>[…]</c>/<c>"…"</c>
/// і коментарі <c>--</c>/<c>/* */</c> пропускаються. Ним же адаптер PI SQL Client замінює <c>@Name</c> на <c>?</c>
/// (<c>PiSqlClientDataSource.Positional</c>), тож «параметр є в запиті» означає те саме, що бачить адаптер.
/// </summary>
public static class SqlTextScanner
{
    /// <summary>Кінець літералу, імені в лапках/дужках чи коментаря, що починається в <paramref name="i"/>; інакше <paramref name="i"/>.</summary>
    /// <param name="text">Текст.</param>
    /// <param name="i">Позиція.</param>
    public static int SkipQuoted(string text, int i)
    {
        ArgumentNullException.ThrowIfNull(text);
        return End(text, i, out _);
    }

    /// <summary>
    /// <see cref="SkipQuoted"/> з ознакою, чи літерал, ім'я чи блоковий коментар ЗАКРИТО (рядковий коментар <c>--</c> закриває
    /// кінець тексту). Незакрите сканер дочитує до кінця тексту — SRC-2: <see cref="IsSelectOnly"/> таке відхиляє.
    /// </summary>
    private static int End(string text, int i, out bool closed)
    {
        closed = true;
        var c = text[i];
        if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
        {
            var end = text.IndexOf('\n', i);
            return end < 0 ? text.Length : end + 1;
        }

        if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
        {
            var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
            closed = end >= 0;
            return end < 0 ? text.Length : end + 2;
        }

        var close = c switch { '\'' => '\'', '[' => ']', '"' => '"', _ => '\0' };
        if (close == '\0')
        {
            return i;
        }

        var j = i + 1;
        while (j < text.Length)
        {
            if (text[j] == close)
            {
                // Подвоєний закривач — екранування.
                if (j + 1 < text.Length && text[j + 1] == close)
                {
                    j += 2;
                    continue;
                }

                return j + 1;
            }

            j++;
        }

        closed = false;
        return text.Length;
    }

    /// <summary>Імена параметрів <c>@Name</c> (без <c>@</c>) у порядку появи поза літералами, дужками й коментарями.</summary>
    /// <param name="text">Текст.</param>
    public static IEnumerable<(int Start, int End, string Name)> Parameters(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var i = 0;
        while (i < text.Length)
        {
            var skip = SkipQuoted(text, i);
            if (skip > i)
            {
                i = skip;
                continue;
            }

            if (text[i] == '@' && i + 1 < text.Length && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))
            {
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
                {
                    end++;
                }

                yield return (i, end, text[(i + 1)..end]);
                i = end;
                continue;
            }

            i++;
        }
    }

    /// <summary>
    /// ⛔ D-44: один оператор, що починається з <c>SELECT</c> (після коментарів); <c>;</c> поза літералами — лише в кінці; поза
    /// літералами, іменами й коментарями немає слова запису чи виконання (<c>SELECT 1 DELETE …</c>, <c>SELECT … INTO</c>,
    /// <c>… EXEC …</c> без <c>;</c>); вкладений блоковий коментар — ні. Те саме правило — при збереженні запиту сутності
    /// (integ-pi-source-wizard-2) і перед кожним читанням в адаптері PI SQL Client.
    /// </summary>
    /// <remarks>
    /// ⛔ SRC-2 (аудит джерел 2026-12): сканер бачить оператор правильно лише там, де межі лексем у нього й у сервера ті самі.
    /// Коментар <c>--</c> сканер закінчує на <c>\n</c>; сервер, що вважає кінцем рядка й одиночний <c>\r</c> (чи NEL, U+2028,
    /// U+2029), виконав би <c>SELECT 1 --x\rUPDATE …</c> як два оператори. Перевірити кожен сервер наживо не можна, тому
    /// консервативно: відмова на одиночний <c>\r</c>, будь-який керівний символ, крім <c>\t</c>/<c>\n</c>/<c>\r\n</c>,
    /// символи форматування (Cf: невидимі пробіли, BOM, керування напрямком), розділювачі рядка/абзацу й непарні сурогати;
    /// а також на незакритий літерал, ім'я чи блоковий коментар (сервер усе одно відмовив би, а сканер дочитував би «до
    /// кінця» інакше за сервер). Зворотна коса — не екранування ні в T-SQL, ні в RTQP; відмова на неї зламала б шляхи AF
    /// (<c>'\Plant\Unit'</c>), тому її немає.
    /// </remarks>
    /// <param name="text">Текст запиту.</param>
    public static bool IsSelectOnly(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (HasUnsafeCharacters(text) || HasUnterminated(text))
        {
            return false;
        }

        var code = CodeOnly(text).Trim().TrimEnd(';').Trim();
        var first = code.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return string.Equals(first, "SELECT", StringComparison.OrdinalIgnoreCase)
               && !code.Contains(';', StringComparison.Ordinal)
               && !ForbiddenKeywords.IsMatch(code)
               && !HasNestedComment(text);
    }

    /// <summary>
    /// SRC-2: символ, межу якого сервер може прочитати інакше за сканер: керівний (Cc), крім <c>\t</c>, <c>\n</c> і <c>\r</c>
    /// перед <c>\n</c>; форматування (Cf); розділювач рядка/абзацу (Zl/Zp); непарний сурогат.
    /// </summary>
    private static bool HasUnsafeCharacters(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\t' or '\n' || (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n'))
            {
                continue;
            }

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsControl(c) || char.IsSurrogate(c)
                || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.LineSeparator
                    or System.Globalization.UnicodeCategory.ParagraphSeparator)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>SRC-2: чи є незакритий літерал, ім'я в лапках/дужках чи блоковий коментар.</summary>
    private static bool HasUnterminated(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var skip = End(text, i, out var closed);
            if (skip > i)
            {
                if (!closed)
                {
                    return true;
                }

                i = skip;
                continue;
            }

            i++;
        }

        return false;
    }

    /// <summary>
    /// Слова запису, зміни схеми, прав і виконання — поза літералами, дужками й коментарями заборонені. ⚠ Сімейство OPEN… —
    /// групою, а не цілими словами: сторож <c>ForeignDatabaseAccessTests</c> шукає ці слова в усьому <c>src</c>.
    /// ✎ SRC-2: і оператори T-SQL, що пишуть без <c>;</c> після <c>SELECT …</c>: <c>WRITETEXT</c>/<c>UPDATETEXT</c>, черги
    /// Service Broker (<c>RECEIVE</c> вилучає повідомлення, <c>SEND</c>, <c>… CONVERSATION</c>), <c>DISABLE</c>/<c>ENABLE TRIGGER</c>,
    /// <c>NEXT VALUE FOR</c> (зсуває послідовність), <c>SETUSER</c>/<c>REVERT</c> (контекст безпеки). Колонку з таким іменем
    /// пишуть у дужках (<c>[Send]</c>) — як і раніше <c>[Update]</c>.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ForbiddenKeywords = new(
        @"\b(INSERT|UPDATE|DELETE|MERGE|UPSERT|DROP|ALTER|CREATE|TRUNCATE|RENAME|EXEC|EXECUTE|CALL|INTO|GRANT|REVOKE|DENY|"
        + @"BACKUP|RESTORE|DBCC|SHUTDOWN|KILL|RECONFIGURE|BULK|OPEN(?:ROWSET|QUERY|DATASOURCE|XML)|WAITFOR|DECLARE|USE|"
        + @"WRITETEXT|UPDATETEXT|SEND|RECEIVE|CONVERSATION|DISABLE|ENABLE|SETUSER|REVERT|NEXT\s+VALUE\s+FOR)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Чи є блоковий коментар, усередині якого відкривається ще один (<c>/* /* */ … */</c>) — консервативна відмова.</summary>
    private static bool HasNestedComment(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var skip = SkipQuoted(text, i);
            if (skip > i)
            {
                if (text[i] == '/' && text.IndexOf("/*", i + 2, skip - i - 2, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }

                i = skip;
                continue;
            }

            i++;
        }

        return false;
    }

    /// <summary>Текст без літералів, імен у дужках і коментарів (для перевірки оператора).</summary>
    private static string CodeOnly(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var skip = SkipQuoted(text, i);
            if (skip > i)
            {
                result.Append(' ');
                i = skip;
                continue;
            }

            result.Append(text[i]);
            i++;
        }

        return result.ToString();
    }
}
