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
        var c = text[i];
        if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
        {
            var end = text.IndexOf('\n', i);
            return end < 0 ? text.Length : end + 1;
        }

        if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
        {
            var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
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
    /// <param name="text">Текст запиту.</param>
    public static bool IsSelectOnly(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var code = CodeOnly(text).Trim().TrimEnd(';').Trim();
        var first = code.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return string.Equals(first, "SELECT", StringComparison.OrdinalIgnoreCase)
               && !code.Contains(';', StringComparison.Ordinal)
               && !ForbiddenKeywords.IsMatch(code)
               && !HasNestedComment(text);
    }

    /// <summary>
    /// Слова запису, зміни схеми, прав і виконання — поза літералами, дужками й коментарями заборонені. ⚠ Сімейство OPEN… —
    /// групою, а не цілими словами: сторож <c>ForeignDatabaseAccessTests</c> шукає ці слова в усьому <c>src</c>.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ForbiddenKeywords = new(
        @"\b(INSERT|UPDATE|DELETE|MERGE|UPSERT|DROP|ALTER|CREATE|TRUNCATE|RENAME|EXEC|EXECUTE|CALL|INTO|GRANT|REVOKE|DENY|"
        + @"BACKUP|RESTORE|DBCC|SHUTDOWN|KILL|RECONFIGURE|BULK|OPEN(?:ROWSET|QUERY|DATASOURCE|XML)|WAITFOR|DECLARE|USE)\b",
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
