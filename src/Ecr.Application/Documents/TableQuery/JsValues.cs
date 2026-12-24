using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>
/// Cell values exactly as the browser sees them, and the few JavaScript operations the client engine applies to them
/// (<c>String(x)</c>, <c>trim</c>, <c>Number(x)</c>, <c>toFixed</c>). The server engine must give the client's result
/// (doc-server-paging §2, R10), so these follow ECMAScript, not .NET defaults.
/// </summary>
public static partial class JsValues
{
    /// <summary>
    /// Cell value in its client form: what the compact slice puts on the wire and <c>JSON.parse</c> gives back.
    /// Decimal - its normalized text (<c>CompactTableSliceDto.Normalize</c>: no trailing zeros); date - the JSON text of
    /// the date; whole numbers (registry ids) - a number; text and bool as they are.
    /// </summary>
    /// <param name="value">Value from <c>CellValueMapping.ToRuleValue</c>.</param>
    /// <returns><c>null</c>, string, bool or double.</returns>
    public static object? FromCell(object? value) => value switch
    {
        null => null,
        string or bool or double => value,
        decimal number => Dto.CompactTableSliceDto.Normalize(number).ToString(CultureInfo.InvariantCulture),
        DateTime date => JsonSerializer.Serialize(date).Trim('"'),
        DateTimeOffset date => JsonSerializer.Serialize(date).Trim('"'),
        long or int or short or byte => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        float single => (double)single,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>JavaScript <c>\s</c> / <c>trim</c> white space.</summary>
    private static bool IsJsSpace(char c) => c != '\u0085' && (char.IsWhiteSpace(c) || c == '\uFEFF');

    /// <summary>Client <c>isBlank</c>: <c>null</c> or text of white space only.</summary>
    /// <param name="value">Client value.</param>
    /// <returns>Whether the value is blank.</returns>
    public static bool IsBlank(object? value)
        => value is null || (value is string text && text.All(IsJsSpace));

    // \z, not $: a .NET $ also matches before a final "\n", the JS $ of the client (no m flag) does not.
    [GeneratedRegex("^[+-]?([0-9]+\\.?[0-9]*|\\.[0-9]+)([eE][+-]?[0-9]+)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberText();

    /// <summary>Client <c>parseNumber</c>: number from a cell or an input (comma or dot, space separators).</summary>
    /// <param name="value">Client value or operand.</param>
    /// <returns>The number or <c>null</c>.</returns>
    public static double? ParseNumber(object? value)
    {
        if (value is double number)
        {
            return double.IsFinite(number) ? number : null;
        }

        if (value is not string text)
        {
            return null;
        }

        var compact = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!IsJsSpace(c))
            {
                compact.Append(c);
            }
        }

        // JavaScript `replace(',', '.')` replaces the first comma only.
        var plain = compact.ToString();
        var comma = plain.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0)
        {
            plain = string.Concat(plain.AsSpan(0, comma), ".", plain.AsSpan(comma + 1));
        }

        if (plain.Length == 0 || !NumberText().IsMatch(plain))
        {
            return null;
        }

        var parsed = double.Parse(plain, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(parsed) ? parsed : null;
    }

    /// <summary>JavaScript <c>Number(x.toFixed(digits))</c>: rounding half away from zero on the exact binary value.</summary>
    /// <param name="value">Number.</param>
    /// <param name="digits">Digits after the point, 0..20.</param>
    /// <returns>The rounded number.</returns>
    public static double ToFixed(double value, int digits)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= 1e21 || value == 0)
        {
            return value;
        }

        // ⚠ Not `ToString("F2")`: .NET rounds 0.125 to "0.12", ECMAScript toFixed to "0.13" (the fixture's
        // `number-scale-rounding-0.13`). toFixed takes the EXACT binary value and, of two equally near results, the
        // larger magnitude. The exact value of man * 2^exp is (man * 5^k) / 10^k with k = -exp.
        var bits = BitConverter.DoubleToInt64Bits(Math.Abs(value));
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0xF_FFFF_FFFF_FFFFL;
        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }

        var k = 1075 - exponent;
        if (k <= digits)
        {
            return value; // no more fraction digits than asked: exact already
        }

        var exact = mantissa * BigInteger.Pow(5, k); // value = exact / 10^k
        var unit = BigInteger.Pow(10, k - digits);
        var quotient = BigInteger.DivRem(exact, unit, out var remainder);
        if (remainder * 2 >= unit)
        {
            quotient += 1;
        }

        var text = quotient.ToString(CultureInfo.InvariantCulture).PadLeft(digits + 1, '0');
        var fixedText = digits == 0 ? text : text[..^digits] + "." + text[^digits..];
        var rounded = double.Parse(fixedText, NumberStyles.Float, CultureInfo.InvariantCulture);
        return value < 0 ? -rounded : rounded;
    }

    /// <summary>JavaScript <c>String(x)</c> of a client value (<c>null</c> gives <c>''</c>, as the engine uses it).</summary>
    /// <param name="value">Client value.</param>
    /// <returns>Text.</returns>
    public static string ToText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        bool flag => flag ? "true" : "false",
        double number => NumberToString(number),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>JavaScript <c>String(x).toLowerCase()</c>.</summary>
    /// <param name="value">Client value.</param>
    /// <returns>Lower-case text; <c>''</c> for <c>null</c>.</returns>
    public static string Lower(object? value) => ToText(value).ToLowerInvariant();

    /// <summary>ECMAScript <c>Number::toString</c> (shortest round-trip digits, exponent outside 1e-7..1e21).</summary>
    /// <param name="number">Number.</param>
    /// <returns>Text.</returns>
    public static string NumberToString(double number)
    {
        if (double.IsNaN(number))
        {
            return "NaN";
        }

        if (double.IsInfinity(number))
        {
            return number > 0 ? "Infinity" : "-Infinity";
        }

        if (number == 0)
        {
            return "0";
        }

        var sign = number < 0 ? "-" : string.Empty;
        var shortest = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture);
        var e = shortest.IndexOfAny(['E', 'e']);
        var mantissa = e < 0 ? shortest : shortest[..e];
        var exponent = e < 0 ? 0 : int.Parse(shortest[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var point = mantissa.IndexOf('.', StringComparison.Ordinal);
        var intDigits = point < 0 ? mantissa.Length : point;
        var digits = mantissa.Replace(".", string.Empty, StringComparison.Ordinal);
        var leading = digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        var k = digits.Length;
        var n = intDigits + exponent - leading;

        string body;
        if (k <= n && n <= 21)
        {
            body = digits + new string('0', n - k);
        }
        else if (n > 0 && n <= 21)
        {
            body = string.Concat(digits.AsSpan(0, n), ".", digits.AsSpan(n));
        }
        else if (n > -6 && n <= 0)
        {
            body = "0." + new string('0', -n) + digits;
        }
        else
        {
            var exp = n - 1;
            var expText = (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString(CultureInfo.InvariantCulture);
            body = k == 1 ? digits + "e" + expText : digits[..1] + "." + digits[1..] + "e" + expText;
        }

        return sign + body;
    }
}
