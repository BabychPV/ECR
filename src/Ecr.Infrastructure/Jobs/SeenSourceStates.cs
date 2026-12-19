// src/Ecr.Infrastructure/Jobs/SeenSourceStates.cs
namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-recalc-source-skew: водяні знаки джерел для детектора кнопки року. Ключ стану —
/// <c>{t шаблон}:{документ}:{період-власник}</c>, значення — відбиток рядків і результатів <c>F_</c> періоду джерела
/// (<see cref="Persistence.DocumentSourceIssues"/>). Порівнюються ДАНІ: перерахунок джерела з тими самими числами відбитка не
/// міняє, а годинники Api й воркера (60-хвилинний запас D-562) ролі не грають.
/// </summary>
/// <param name="recorded">Стан, який бачив актуальний прогін кожного місяця споживача; <c>null</c> — невідомо.</param>
/// <param name="now">Стан джерел зараз.</param>
internal sealed class SeenSourceStates(
    IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>?> recorded, IReadOnlyDictionary<string, string> now)
{
    /// <summary>Розбір <c>SourceStateJson</c>; <c>null</c> — стан невідомий (<c>NULL</c> до міграції, «?», зіпсований).</summary>
    /// <param name="json">Записаний стан.</param>
    /// <returns>Словник станів чи <c>null</c>.</returns>
    public static IReadOnlyDictionary<string, string>? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json) || string.Equals(json, Persistence.DocumentSourceIssues.UnknownState, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Чи змінилось джерело <paramref name="prefix"/> (<c>{t шаблон}:{документ}:</c>) для місяця <paramref name="month"/>
    /// споживача відтоді, як його бачив актуальний прогін місяця.
    /// </summary>
    /// <param name="month">Місяць споживача.</param>
    /// <param name="prefix">Джерело й документ.</param>
    /// <param name="covering">Покривний період джерела; <c>null</c> — дані року (усі періоди документа-джерела).</param>
    /// <returns>
    /// <c>true</c>/<c>false</c> — рішення за даними; <c>null</c> — записаного стану цього джерела немає (прогін до міграції,
    /// невідомий стан, джерела тоді не було, зв'язка «лише затверджене» стану не пише) чи дані року змінилися — рішення за
    /// журналами, як доти.
    /// </returns>
    public bool? Changed(int month, string prefix, int? covering)
    {
        if (recorded.GetValueOrDefault(month) is not { } seen)
        {
            return null;
        }

        if (covering is { } period)
        {
            var key = prefix + period.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!seen.TryGetValue(key, out var was))
            {
                return null;
            }

            // ✎ Огляд L #1353: запис v1 (до SQL-відбитка) проти «зараз» v2 — порівнювати нема чим: рішення за журналами.
            return !now.TryGetValue(key, out var current)
                ? true
                : Persistence.DocumentSourceIssues.SameFormat(was, current) ? !string.Equals(was, current, StringComparison.Ordinal) : null;
        }

        var before = seen.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (before.Count == 0)
        {
            return null;
        }

        // Дані року: відбиток періоду не розрізняє, ЩО змінилося (рядок, місячна чи не-місячна колонка), тож «однаково» —
        // рішення (нічого), а «інакше» — уточнює запит за журналами, як доти; після перерахунку місяць запише новий стан.
        if (before.Exists(p => now.TryGetValue(p.Key, out var current) && !Persistence.DocumentSourceIssues.SameFormat(p.Value, current)))
        {
            return null;
        }

        var after = now.Count(p => p.Key.StartsWith(prefix, StringComparison.Ordinal));
        var same = after == before.Count
                   && before.TrueForAll(p => now.TryGetValue(p.Key, out var current) && string.Equals(p.Value, current, StringComparison.Ordinal));
        return same ? false : null;
    }
}
