// src/Ecr.Application/ReportDatasets/ReportDatasetAutoMapper.cs
using Ecr.Domain.Entities.ReportDatasets;

namespace Ecr.Application.ReportDatasets;

/// <summary>Наскільки впевнена пропозиція автомапінгу.</summary>
public enum DatasetMapConfidence
{
    /// <summary>Пропозиції немає — колонку джерела обирає людина.</summary>
    None = 0,

    /// <summary>Назви схожі: людина має підтвердити.</summary>
    Similar = 1,

    /// <summary>Колонку джерела перейменовано з колонки з таким кодом (<c>cfg.ColumnRename</c>).</summary>
    Renamed = 2,

    /// <summary>Код колонки джерела той самий.</summary>
    Exact = 3,
}

/// <summary>Пропозиція мапінгу однієї колонки набору на нове джерело.</summary>
/// <param name="ColumnCode">Код колонки набору.</param>
/// <param name="SourceColumn">Запропонована колонка джерела; <c>null</c> — пропозиції немає.</param>
/// <param name="Confidence">Впевненість.</param>
public sealed record DatasetMapProposal(string ColumnCode, string? SourceColumn, DatasetMapConfidence Confidence);

/// <summary>Пара перейменування колонки таблиці шаблону: старий код → новий код.</summary>
/// <param name="From">Код до перейменування.</param>
/// <param name="To">Код після.</param>
public sealed record DatasetColumnRename(string From, string To);

/// <summary>
/// Автомапінг нового джерела (docs/design/report-datasets/PLAN.md, 7.4): за однаковим кодом → за перейменуваннями колонок
/// шаблону → за схожістю назв. Чиста функція: результат — ПРОПОЗИЦІЯ, яку підтверджує людина; у чернетку сама нічого не
/// пише.
/// </summary>
/// <remarks>
/// Пропонуються лише колонки даних джерела (службові й супутні — ні) і лише сумісного типу
/// (<see cref="ReportDatasetValidator.IsCompatible"/>): пропозиція, яку перевірка опису одразу відхилить, гірша за порожню.
/// Одну колонку джерела кільком колонкам набору «за схожістю» не пропонуємо: схожість двозначна — рішення людини.
/// </remarks>
public static class ReportDatasetAutoMapper
{
    /// <summary>Найменша довжина нормалізованої назви, з якої шукаємо схожість (коротші збігаються випадково).</summary>
    private const int MinSimilarLength = 4;

    /// <summary>Пропонує мапінг колонок набору на джерело.</summary>
    /// <param name="columns">Колонки набору.</param>
    /// <param name="source">Колонки стабільної вʼюхи джерела.</param>
    /// <param name="renames">Перейменування колонок таблиці джерела.</param>
    /// <returns>Пропозиція на кожну колонку набору, у порядку колонок.</returns>
    public static IReadOnlyList<DatasetMapProposal> Propose(
        IReadOnlyList<DatasetColumnSpec> columns, DatasetSourceSchema source, IReadOnlyList<DatasetColumnRename> renames)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(renames);

        var data = source.Columns.Where(c => !c.IsService && !c.IsCompanion).ToList();
        var result = new DatasetMapProposal[columns.Count];
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Той самий код.
        for (var i = 0; i < columns.Count; i++)
        {
            var match = data.FirstOrDefault(c => Same(c.Name, columns[i].Code) && Fits(c, columns[i]));
            if (match is not null)
            {
                result[i] = new DatasetMapProposal(columns[i].Code, match.Name, DatasetMapConfidence.Exact);
                taken.Add(match.Name);
            }
        }

        // 2. Перейменування: колонка джерела, до якої веде ланцюжок перейменувань від коду колонки набору (або навпаки —
        //    набір названо новим кодом, а джерело старої версії ще має старий).
        for (var i = 0; i < columns.Count; i++)
        {
            if (result[i] is not null)
            {
                continue;
            }

            var match = data.FirstOrDefault(c => !taken.Contains(c.Name) && Fits(c, columns[i]) && Linked(columns[i].Code, c.Name, renames));
            if (match is not null)
            {
                result[i] = new DatasetMapProposal(columns[i].Code, match.Name, DatasetMapConfidence.Renamed);
                taken.Add(match.Name);
            }
        }

        // 3. Схожість назв — лише однозначна: рівно один вільний кандидат.
        for (var i = 0; i < columns.Count; i++)
        {
            if (result[i] is not null)
            {
                continue;
            }

            var candidates = data.Where(c => !taken.Contains(c.Name) && Fits(c, columns[i]) && Similar(columns[i].Code, c.Name)).ToList();
            if (candidates.Count == 1 && columns.Count(other => Similar(other.Code, candidates[0].Name)) == 1)
            {
                result[i] = new DatasetMapProposal(columns[i].Code, candidates[0].Name, DatasetMapConfidence.Similar);
                taken.Add(candidates[0].Name);
            }
        }

        for (var i = 0; i < columns.Count; i++)
        {
            result[i] ??= new DatasetMapProposal(columns[i].Code, null, DatasetMapConfidence.None);
        }

        return result;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Fits(DatasetSourceColumn source, DatasetColumnSpec column)
        => ReportDatasetValidator.IsCompatible(source.Kind, column.Kind);

    /// <summary>Чи повʼязані два коди ланцюжком перейменувань (у будь-який бік, без циклів).</summary>
    internal static bool Linked(string from, string to, IReadOnlyList<DatasetColumnRename> renames)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { from };
        var queue = new Queue<string>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var rename in renames)
            {
                var next = Same(rename.From, current) ? rename.To : Same(rename.To, current) ? rename.From : null;
                if (next is null || !seen.Add(next))
                {
                    continue;
                }

                if (Same(next, to))
                {
                    return true;
                }

                queue.Enqueue(next);
            }
        }

        return false;
    }

    /// <summary>Схожість: однакові після нормалізації, одна назва містить іншу, або різниця в один-два знаки.</summary>
    private static bool Similar(string a, string b)
    {
        var x = Normalize(a);
        var y = Normalize(b);
        if (x.Length < MinSimilarLength || y.Length < MinSimilarLength)
        {
            return false;
        }

        if (x == y || x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal))
        {
            return true;
        }

        var allowed = Math.Min(x.Length, y.Length) >= 8 ? 2 : 1;
        return Math.Abs(x.Length - y.Length) <= allowed && Distance(x, y) <= allowed;
    }

    private static string Normalize(string value)
        => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Відстань Левенштейна (назви колонок короткі — два рядки таблиці досить).</summary>
    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
