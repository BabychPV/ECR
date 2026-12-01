using System.Text;

namespace Ecr.TestKit;

/// <summary>
/// ✎ hse400-direct-ref P3: текст моста складу, який рахували версії Land до v25 (v2…v24, довідник складу), відновлений із чинного
/// тексту моделі (<c>DOCVALUE('HSE400', потік, показник)</c>).
/// </summary>
/// <remarks>
/// Довідник, підміна й прив'язка живуть до P4 (відкат AC-7), тож їхні тести рахують СТАРИЙ текст. Зникає разом із ними в P4.
/// </remarks>
public static class CompositionBridgeText
{
    private const string Head = "DOCVALUE('HSE400', ";

    /// <summary>Замінює кожен <c>DOCVALUE('HSE400', …)</c> на читання довідника складу за роком і місяцем періоду.</summary>
    /// <param name="expression">Чинний текст моделі.</param>
    /// <returns>Текст до переходу; тексту без <c>DOCVALUE</c> немає що відновлювати — виняток.</returns>
    public static string BeforeDirectRef(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!expression.Contains(Head, StringComparison.Ordinal))
        {
            throw new ArgumentException($"У тексті немає DOCVALUE: {expression}", nameof(expression));
        }

        var text = new StringBuilder();
        var position = 0;
        for (var at = expression.IndexOf(Head, StringComparison.Ordinal); at >= 0; at = expression.IndexOf(Head, position, StringComparison.Ordinal))
        {
            var from = at + Head.Length;
            var close = Close(expression, from);
            text.Append(expression, position, at - position)
                .Append("REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, [Period].Sequence, ")
                .Append(expression, from, close - from)
                .Append("), 'VALUE')");
            position = close + 1;
        }

        return text.Append(expression, position, expression.Length - position).ToString();
    }

    private static int Close(string expression, int from)
    {
        var depth = 0;
        var quoted = false;
        for (var i = from; i < expression.Length; i++)
        {
            switch (expression[i])
            {
                case '\'':
                    quoted = !quoted;
                    break;
                case '(' when !quoted:
                    depth++;
                    break;
                case ')' when !quoted && depth == 0:
                    return i;
                case ')' when !quoted:
                    depth--;
                    break;
            }
        }

        throw new ArgumentException($"DOCVALUE не закрито: {expression}", nameof(expression));
    }
}
