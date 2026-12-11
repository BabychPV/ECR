// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/RuleMatcher.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN §2): правила потоку — вибір методології рядка (перше, що збіглося), фільтр обʼєкта проєкту
/// (усі правила разом), відповідність форми дозволу. Порівняння текстове, без регістру; числа й дати — в інваріантній
/// культурі.
/// </summary>
public static class RuleMatcher
{
    /// <summary>Чи значення задовольняє правило.</summary>
    /// <param name="op">Операція.</param>
    /// <param name="expected">Значення правила.</param>
    /// <param name="actual">Значення рядка.</param>
    public static bool Matches(CalcSubjectRuleOp op, string? expected, object? actual)
    {
        var text = Text(actual);
        return op switch
        {
            CalcSubjectRuleOp.Any => true,
            CalcSubjectRuleOp.IsEmpty => string.IsNullOrWhiteSpace(text),
            CalcSubjectRuleOp.Equals => text is not null && string.Equals(text.Trim(), expected?.Trim(), StringComparison.OrdinalIgnoreCase),
            CalcSubjectRuleOp.StartsWith => text is not null && expected is not null
                                            && text.TrimStart().StartsWith(expected, StringComparison.OrdinalIgnoreCase),
            CalcSubjectRuleOp.Contains => text is not null && expected is not null
                                          && text.Contains(expected, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    /// <summary>
    /// Методологія рядка: перше правило, що збіглося. Правил немає — <paramref name="defaultMethodologyId"/>; правила є, а
    /// жодне не збіглося — <c>null</c> (рядок без методології — проблема прогону, не мовчазне «за замовчуванням»; щоб
    /// решта рядків брала методологію потоку, останнім правилом ставиться <see cref="CalcSubjectRuleOp.Any"/>).
    /// </summary>
    /// <param name="rules">Правила за порядком.</param>
    /// <param name="values">Значення рядка (без регістру імені).</param>
    /// <param name="defaultMethodologyId">Методологія потоку.</param>
    public static int? MethodologyFor(
        IReadOnlyList<CalcSubjectRuleInfo> rules, IReadOnlyDictionary<string, object?> values, int? defaultMethodologyId)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(values);
        if (rules.Count == 0)
        {
            return defaultMethodologyId;
        }

        foreach (var rule in rules.OrderBy(r => r.Ordinal))
        {
            if (Matches(rule.Op, rule.Value, Value(values, rule.Column)))
            {
                return rule.MethodologyId ?? defaultMethodologyId;
            }
        }

        return null;
    }

    /// <summary>Рядок проходить УСІ правила фільтра; порожній фільтр — так.</summary>
    /// <param name="filter">Правила.</param>
    /// <param name="values">Значення рядка.</param>
    public static bool PassesAll(IReadOnlyList<CalcSubjectRuleInfo> filter, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(values);
        return filter.All(rule => Matches(rule.Op, rule.Value, Value(values, rule.Column)));
    }

    private static object? Value(IReadOnlyDictionary<string, object?> values, string? column)
        => column is not null && values.TryGetValue(column, out var value) ? value : null;

    /// <summary>Текст значення для порівняння.</summary>
    /// <param name="value">Значення.</param>
    public static string? Text(object? value) => value switch
    {
        null => null,
        string s => s,
        DateTime t => t.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
