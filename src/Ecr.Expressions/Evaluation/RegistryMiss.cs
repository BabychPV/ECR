// src/Ecr.Expressions/Evaluation/RegistryMiss.cs
using System.Globalization;

namespace Ecr.Expressions.Evaluation;

/// <summary>A search by the primary key of a registry that found no record: what the reason of <c>#N/A</c> needs.</summary>
/// <remarks>The text is made only when somebody asks: a formula may handle many such searches with <c>IFERROR</c>.</remarks>
/// <param name="registryCode">Code of the registry as the formula names it.</param>
/// <param name="keyParts">Parts of the key that was looked for.</param>
/// <param name="cause">Why there is no value.</param>
public sealed class RegistryMiss(
    string registryCode, IReadOnlyList<ExpressionValue> keyParts, RegistryMissCause cause = RegistryMissCause.Unknown) : IEquatable<RegistryMiss>
{
    /// <summary>Longest text of the value; a longer one is cut and ends with an ellipsis.</summary>
    public const int MaxTextLength = 100;

    /// <summary>Code of the registry as the formula names it.</summary>
    public string RegistryCode { get; } = registryCode;

    /// <summary>Why there is no value.</summary>
    public RegistryMissCause Cause { get; } = cause;

    /// <summary>
    /// Whether <c>IfAbsent</c> puts its second value here: two documents, a source that is not approved and a name that is not in the list are
    /// mistakes to correct, and an unknown cause may be one.
    /// </summary>
    public bool IsAbsence
        => Cause is RegistryMissCause.Draft or RegistryMissCause.Ended or RegistryMissCause.NotYet or RegistryMissCause.NotChosen
            or RegistryMissCause.NoTable or RegistryMissCause.NoDocument;

    /// <summary>Whether it is told where was searched and for what; <c>false</c> - only the cause is left.</summary>
    public bool NamesSearch => RegistryCode.Length > 0;

    /// <summary>The same cause without the registry and the key: the reader may have no access to them.</summary>
    public RegistryMiss OnlyCause() => new(string.Empty, [], Cause);

    /// <summary>The value that was looked for: the parts of the key in their order, not longer than <see cref="MaxTextLength"/>.</summary>
    public string KeyText()
    {
        var text = string.Join(", ", keyParts.Select(Text));
        if (text.Length <= MaxTextLength)
        {
            return text;
        }

        var end = MaxTextLength - 1;
        if (char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }

        return string.Concat(text.AsSpan(0, end), "\u2026");
    }

    /// <inheritdoc />
    public bool Equals(RegistryMiss? other)
        => other is not null
           && Cause == other.Cause
           && string.Equals(RegistryCode, other.RegistryCode, StringComparison.OrdinalIgnoreCase)
           && string.Equals(KeyText(), other.KeyText(), StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as RegistryMiss);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(RegistryCode);

    private static string? Text(ExpressionValue part)
        => part.Value switch
        {
            decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
            DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            var value => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
}
