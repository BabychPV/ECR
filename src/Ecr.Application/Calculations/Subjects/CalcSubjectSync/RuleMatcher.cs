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

    /// <summary>
    /// ✎ fx-script-check-external-streams: чи прогін суб'єкта може дати рядки методології <paramref name="methodologyId"/> — те
    /// саме правило, що й прогін (<c>RunCalcSubjectHandler</c>): суб'єкт із запитом (не потік) рахує лише свою методологію;
    /// потік — методологію <see cref="MethodologyFor"/> рядка, тобто будь-яку з образу цієї функції (правил немає — методологія
    /// потоку; є — методологія кожного правила, без своєї — методологія потоку). Ним перевірка скрипта розв'язує
    /// <c>rows from &lt;код потоку&gt;</c>, а не другим переліком.
    /// </summary>
    /// <param name="rules">Правила методології потоку.</param>
    /// <param name="defaultMethodologyId">Методологія суб'єкта.</param>
    /// <param name="isStream">Суб'єкт — потік (має сутність джерела); інакше правила прогін не читає.</param>
    /// <param name="methodologyId">Методологія, про яку питають.</param>
    public static bool CanRun(
        IReadOnlyList<CalcSubjectRuleInfo> rules, int? defaultMethodologyId, bool isStream, int methodologyId)
        => RunMethodologies(rules, defaultMethodologyId, isStream).Contains(methodologyId);

    /// <summary>
    /// ✎ debts-1216 (огляд #1273): методологія рядка в прогоні суб'єкта — ЄДИНЕ правило для <c>RunCalcSubjectHandler</c> і
    /// перевірки скрипта. Потік — <see cref="MethodologyFor"/> рядка; суб'єкт із запитом — своя методологія (правил не читає).
    /// </summary>
    /// <param name="rules">Правила методології потоку (для суб'єкта з запитом не читаються).</param>
    /// <param name="values">Значення рядка.</param>
    /// <param name="defaultMethodologyId">Методологія суб'єкта.</param>
    /// <param name="isStream">Суб'єкт — потік (має сутність джерела).</param>
    public static int? RunMethodologyFor(
        IReadOnlyList<CalcSubjectRuleInfo> rules, IReadOnlyDictionary<string, object?> values, int? defaultMethodologyId, bool isStream)
        => isStream ? MethodologyFor(rules, values, defaultMethodologyId) : defaultMethodologyId;

    /// <summary>
    /// ✎ debts-1216: методології, які може дати прогін суб'єкта, — образ <see cref="RunMethodologyFor"/> по всіх можливих
    /// рядках. Порожньо — довідковий потік: прогін відмовляє, перевірка скрипта його не розв'язує.
    /// </summary>
    /// <param name="rules">Правила методології потоку.</param>
    /// <param name="defaultMethodologyId">Методологія суб'єкта.</param>
    /// <param name="isStream">Суб'єкт — потік.</param>
    public static IReadOnlySet<int> RunMethodologies(
        IReadOnlyList<CalcSubjectRuleInfo> rules, int? defaultMethodologyId, bool isStream)
    {
        ArgumentNullException.ThrowIfNull(rules);
        IEnumerable<int?> image = !isStream || rules.Count == 0
            ? [defaultMethodologyId]
            : rules.Select(rule => rule.MethodologyId ?? defaultMethodologyId);
        return image.OfType<int>().ToHashSet();
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1284 MED): довідковий суб'єкт — ЄДИНИЙ предикат для прогону (відмова 0409), синку (брудні
    /// періоди знімаються без постановки прогону) і перевірки скрипта: прогін не може дати жодної методології.
    /// </summary>
    /// <param name="rules">Правила методології потоку (для суб'єкта з запитом — порожньо).</param>
    /// <param name="defaultMethodologyId">Методологія суб'єкта.</param>
    /// <param name="isStream">Суб'єкт — потік.</param>
    public static bool IsReference(IReadOnlyList<CalcSubjectRuleInfo> rules, int? defaultMethodologyId, bool isStream)
        => RunMethodologies(rules, defaultMethodologyId, isStream).Count == 0;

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
