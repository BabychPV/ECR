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
}
