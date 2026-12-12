using System.Text;

namespace Ecr.Application.Common;

/// <summary>Рядок CSV за RFC 4180 із захистом від формул у табличних редакторах.</summary>
/// <remarks>
/// ⚠ Значення, що починається з <c>= + - @</c>, табуляції чи CR, Excel виконує
/// як формулу (CSV injection, OWASP). Префікс <c>'</c> робить його текстом;
/// ціна — апостроф у сирому файлі, і це свідомий вибір на користь безпеки.
/// ⛔ CNT-2 (аудит 2026-12): файл пишеться з комами і без рядка <c>sep=</c>, а Excel у ru/uk/kk-локалі ділить CSV за
/// РОЗДІЛЬНИКОМ СПИСКУ <c>;</c> — будь-де в рядку, бо лапка RFC посеред поля для нього літерал. Шматок після <c>;</c>
/// (а також після TAB чи переносу) стає початком НОВОЇ комірки, і <c>x;=1+1</c> виконувався. Тому «початок комірки» —
/// не лише початок поля, а й кожна позиція після <c>; TAB CR LF</c> усередині нього; тригер там (і після пробілів,
/// лапок, апострофів — <see cref="StartsFormula"/>) дістає той самий <c>'</c>. Поле з <c>;</c> чи TAB — ще й у лапках.
/// Зворотне перетворення — <see cref="CsvReader.UnescapeFormula"/>: власний файл імпортується назад без змін.
/// </remarks>
public static class CsvFormat
{
    /// <summary>Символи, через які поле береться в лапки: RFC 4180 і роздільники Excel інших локалей (CNT-2).</summary>
    private static readonly System.Buffers.SearchValues<char> QuoteTriggers = System.Buffers.SearchValues.Create(",\"\r\n;\t");

    /// <summary>Розділювач рядків — CRLF, як вимагає RFC 4180.</summary>
    public const string NewLine = "\r\n";

    /// <summary>Готує одне поле: нейтралізує формулу, бере в лапки за потреби.</summary>
    /// <param name="value">Сире значення; <c>null</c> — порожнє поле.</param>
    public static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        value = Neutralize(value);

        return value.AsSpan().IndexOfAny(QuoteTriggers) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }

    /// <summary>Позиція починає комірку для Excel: початок поля або місце відразу після <c>; TAB CR LF</c>.</summary>
    /// <param name="text">Значення поля.</param>
    /// <param name="index">Позиція в ньому.</param>
    internal static bool IsCellStart(string text, int index)
        => index == 0 || text[index - 1] is ';' or '\t' or '\r' or '\n';

    /// <summary>
    /// З позиції, пропустивши апострофи, пробіли й лапки, стоїть тригер формули <c>= + - @ TAB CR</c>.
    /// </summary>
    /// <param name="text">Значення поля.</param>
    /// <param name="index">Позиція початку комірки.</param>
    /// <remarks>
    /// ⚠ Пробіли й лапки — бо шматок <c>"=1"</c> Excel розлапковує, а провідний пробіл не гарантовано робить шматок
    /// текстом. Апостроф — заради зворотності: значення, що САМЕ починається з <c>'=</c>, отримує ще один <c>'</c>, і
    /// <see cref="CsvReader.UnescapeFormula"/> знімає рівно один, не плутаючи його з нашим.
    /// </remarks>
    internal static bool StartsFormula(string text, int index)
    {
        var i = index;
        while (i < text.Length && text[i] is '\'' or ' ' or '"')
        {
            i++;
        }

        return i < text.Length && text[i] is '=' or '+' or '-' or '@' or '\t' or '\r';
    }

    /// <summary>Ставить <c>'</c> на кожному початку комірки, з якого стартує формула.</summary>
    private static string Neutralize(string value)
    {
        StringBuilder? result = null;
        for (var i = 0; i < value.Length; i++)
        {
            if (IsCellStart(value, i) && StartsFormula(value, i))
            {
                result ??= new StringBuilder(value.Length + 4).Append(value, 0, i);
                result.Append('\'');
            }

            result?.Append(value[i]);
        }

        return result?.ToString() ?? value;
    }

    /// <summary>Складає рядок із полів разом із завершальним CRLF.</summary>
    /// <param name="fields">Поля рядка.</param>
    public static string Row(params string?[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var line = new StringBuilder();
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                line.Append(',');
            }

            line.Append(Field(fields[i]));
        }

        return line.Append(NewLine).ToString();
    }
}
