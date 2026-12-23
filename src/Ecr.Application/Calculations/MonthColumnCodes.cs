// src/Ecr.Application/Calculations/MonthColumnCodes.cs
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Ecr.Application.Calculations;

/// <summary>
/// ms-bindings-month-metadata: how the month columns of a template are named when the template does not link them itself
/// (<c>cfg.MonthInputAlias</c>). A setting of the installation, read only here.
/// </summary>
/// <remarks>
/// ⚠ Temporary: the links decide first. When the links of the existing templates are filled from their bindings (after R4), the
/// setting and its default go away.
/// </remarks>
public sealed class MonthColumnCodes
{
    /// <summary>Configuration key.</summary>
    public const string Key = "Templates:MonthColumnCode";

    /// <summary>The pattern of the templates that exist today.</summary>
    public const string DefaultPattern = CodeToken + "_M" + PaddedMonthToken;

    private const string CodeToken = "{code}";
    private const string MonthToken = "{month}";
    private const string PaddedMonthToken = "{month:00}";

    private readonly string _before;
    private readonly string _between;
    private readonly string _after;
    private readonly bool _codeFirst;
    private readonly string _format;

    private MonthColumnCodes(string before, string between, string after, bool codeFirst, string format)
    {
        _before = before;
        _between = between;
        _after = after;
        _codeFirst = codeFirst;
        _format = format;
    }

    /// <summary>The default pattern.</summary>
    public static MonthColumnCodes Default { get; } = From(null);

    /// <summary>Reads the pattern; an empty one is the default.</summary>
    /// <param name="pattern">Pattern from the configuration.</param>
    /// <exception cref="ArgumentException">The pattern is not valid; the start of the service refuses it before (<see cref="TryParse"/>).</exception>
    public static MonthColumnCodes From(string? pattern)
        => TryParse(string.IsNullOrWhiteSpace(pattern) ? DefaultPattern : pattern.Trim(), out var codes)
            ? codes
            : throw new ArgumentException($"'{pattern}' is not a pattern of month column codes.", nameof(pattern));

    /// <summary>
    /// A pattern has <c>{code}</c> and <c>{month}</c> or <c>{month:00}</c>, each once, with a letter or an underscore between them (else
    /// <c>OUT1</c> in month 1 and <c>OUT</c> in month 11 are one code). Everything else is what a column code may hold, and the code
    /// starts with a letter.
    /// </summary>
    /// <param name="pattern">Pattern.</param>
    /// <param name="codes">Parsed pattern.</param>
    public static bool TryParse(string pattern, [NotNullWhen(true)] out MonthColumnCodes? codes)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        codes = null;

        var month = pattern.Contains(PaddedMonthToken, StringComparison.Ordinal) ? PaddedMonthToken : MonthToken;
        var codeAt = pattern.IndexOf(CodeToken, StringComparison.Ordinal);
        var monthAt = pattern.IndexOf(month, StringComparison.Ordinal);
        if (codeAt < 0 || monthAt < 0)
        {
            return false;
        }

        var codeFirst = codeAt < monthAt;
        var (first, firstLength) = codeFirst ? (codeAt, CodeToken.Length) : (monthAt, month.Length);
        var (second, secondLength) = codeFirst ? (monthAt, month.Length) : (codeAt, CodeToken.Length);
        var before = pattern[..first];
        var between = pattern[(first + firstLength)..second];
        var after = pattern[(second + secondLength)..];

        if (!(before + between + after).All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            || between.All(char.IsAsciiDigit)
            || (before.Length > 0 ? !char.IsAsciiLetter(before[0]) : !codeFirst))
        {
            return false;
        }

        codes = new MonthColumnCodes(before, between, after, codeFirst, month == PaddedMonthToken ? "00" : "0");
        return true;
    }

    /// <summary>Code of the column that holds the name in the month.</summary>
    /// <param name="name">Name of an output or an input.</param>
    /// <param name="month">Month 1..12.</param>
    public string CodeOf(string name, int month)
    {
        var number = month.ToString(_format, CultureInfo.InvariantCulture);
        return _codeFirst
            ? _before + name + _between + number + _after
            : _before + number + _between + name + _after;
    }

    /// <summary>Name the column of the month belongs to; <c>null</c> when its code does not follow the pattern.</summary>
    /// <param name="columnCode">Column code.</param>
    /// <param name="month">Month of the column.</param>
    public string? NameOf(string columnCode, int month)
    {
        ArgumentNullException.ThrowIfNull(columnCode);
        var number = month.ToString(_format, CultureInfo.InvariantCulture);
        var start = _codeFirst ? _before : _before + number + _between;
        var end = _codeFirst ? _between + number + _after : _after;
        return columnCode.Length > start.Length + end.Length
               && columnCode.StartsWith(start, StringComparison.OrdinalIgnoreCase)
               && columnCode.EndsWith(end, StringComparison.OrdinalIgnoreCase)
            ? columnCode[start.Length..^end.Length]
            : null;
    }
}
