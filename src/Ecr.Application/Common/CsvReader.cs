using System.Text;

namespace Ecr.Application.Common;

/// <summary>Розбір CSV за RFC 4180 — дзеркало <see cref="CsvFormat"/>.</summary>
public static class CsvReader
{
    /// <summary>Розбирає текст на записи; BOM і завершальний порожній рядок ігноруються.</summary>
    /// <param name="text">Вміст файлу.</param>
    /// <exception cref="FormatException">Файл закінчується всередині незакритої лапки.</exception>
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var rows = new List<IReadOnlyList<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var i = text.Length > 0 && text[0] == '﻿' ? 1 : 0;

        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"' && field.Length == 0)
            {
                // ⚠ L5-11 (RFC 4180): лапка відкриває режим лише на ПОЧАТКУ поля. `Труба 2"` — літерал;
                // раніше така лапка вмикала режим лапок, і решта файлу з'їдалась в одне поле.
                quoted = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else
            {
                field.Append(c);
            }
        }

        if (quoted)
        {
            // L5-11: файл обірвано всередині лапок — мовчки прийняти «що встигли» означало б втратити хвіст.
            throw new FormatException("CSV: незакрита лапка наприкінці файлу.");
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>Знімає префікси <c>'</c>, якими <see cref="CsvFormat.Field"/> нейтралізує формулу.</summary>
    /// <param name="value">Поле з файлу.</param>
    /// <remarks>
    /// ⛔ CNT-2: префікс стоїть не лише на початку поля, а й на кожному «початку комірки» після <c>; TAB CR LF</c>
    /// усередині нього. Знімається рівно той апостроф, який поставив би запис (те саме правило
    /// <see cref="CsvFormat.StartsFormula"/>), тож <c>UnescapeFormula(Field(x)) == x</c> для будь-якого <c>x</c>.
    /// </remarks>
    public static string UnescapeFormula(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        StringBuilder? result = null;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\'' && CsvFormat.IsCellStart(value, i) && CsvFormat.StartsFormula(value, i + 1))
            {
                result ??= new StringBuilder(value.Length).Append(value, 0, i);
                continue;
            }

            result?.Append(value[i]);
        }

        return result?.ToString() ?? value;
    }
}
