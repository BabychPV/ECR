// tools/Ecr.MethodologyScriptMigration/Flaring/FlertMethodologies.cs
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.MethodologyScriptMigration.Flaring;

/// <summary>Розрахунок факелів FLERT як окрема сутність (DESIGN-pi-composition-methodology v2, L2): суб'єкт і його джерело.</summary>
/// <param name="Code">Код суб'єкта = код методології (FLERT_INT_SG…).</param>
/// <param name="Name">Назва для екрана.</param>
/// <param name="Grain">Зернистість рядка.</param>
/// <param name="Key">Колонки ключа рядка через <c>;</c>.</param>
/// <param name="Date">Колонка дати рядка (вибір версії, довідник на дату).</param>
/// <param name="UsesHse400">Скрипт читає склад HSE400 (<c>DOCVALUE</c>) — суб'єкту потрібен проєкт документа HSE400.</param>
/// <param name="Columns">Колонки, які дає запит.</param>
/// <param name="Query">Запит рядків періоду (<c>@PeriodStart</c> включно, <c>@PeriodEnd</c> виключно).</param>
public sealed record FlertSubject(
    string Code, string Name, CalcSubjectGrain Grain, string Key, string Date, bool UsesHse400, IReadOnlyList<string> Columns, string Query);

/// <summary>Версія методології суб'єкта: згенерований текст скрипта, чинний від дати.</summary>
/// <param name="Code">Код методології.</param>
/// <param name="EffectiveFrom">Від якої дати чинна (межі вікон формул старої системи).</param>
/// <param name="Text">Текст скрипта (LF).</param>
public sealed record FlertScriptVersion(string Code, DateOnly EffectiveFrom, string Text);

/// <summary>
/// Каталог розрахунків факелів FLERT: <c>tools/flert/flert-subjects.json</c> і згенеровані <c>tools/flert/scripts/*.ecrs</c>
/// (<c>gen_flert_methodologies.py</c> з AF_Formulas/AF_Constants старої системи), вбудовані в збірку інструмента.
/// </summary>
public static class FlertMethodologies
{
    /// <summary>Група методологій на екрані.</summary>
    public const string Group = "FLERT";

    /// <summary>Префікс вбудованих ресурсів каталогу.</summary>
    public const string ResourcePrefix = "FlertMethodologies/";

    private static readonly Lazy<IReadOnlyList<FlertSubject>> LazySubjects = new(LoadSubjects);
    private static readonly Lazy<IReadOnlyList<FlertScriptVersion>> LazyVersions = new(LoadVersions);

    /// <summary>Суб'єкти в порядку каталогу.</summary>
    public static IReadOnlyList<FlertSubject> Subjects => LazySubjects.Value;

    /// <summary>Усі версії всіх методологій (за кодом, далі за датою).</summary>
    public static IReadOnlyList<FlertScriptVersion> Versions => LazyVersions.Value;

    /// <summary>Версії однієї методології за датою.</summary>
    /// <param name="code">Код методології.</param>
    public static IReadOnlyList<FlertScriptVersion> VersionsOf(string code)
        => [.. Versions.Where(v => string.Equals(v.Code, code, StringComparison.Ordinal)).OrderBy(v => v.EffectiveFrom)];

    /// <summary>Версія, чинна на дату рядка (як <c>CalcSubjectEvaluator.VersionOn</c>): остання, що почалася не пізніше.</summary>
    /// <param name="code">Код методології.</param>
    /// <param name="date">Дата рядка.</param>
    public static FlertScriptVersion? VersionOn(string code, DateOnly date)
        => VersionsOf(code).LastOrDefault(v => v.EffectiveFrom <= date);

    private static Assembly Assembly => typeof(FlertMethodologies).Assembly;

    private static string Read(string name)
    {
        using var stream = Assembly.GetManifestResourceStream(ResourcePrefix + name)
            ?? throw new InvalidOperationException($"Вбудованого ресурсу {ResourcePrefix}{name} немає: каталог FLERT зібрано без нього.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static List<FlertSubject> LoadSubjects()
    {
        using var json = JsonDocument.Parse(Read("flert-subjects.json"));
        return [.. json.RootElement.GetProperty("subjects").EnumerateArray().Select(s => new FlertSubject(
            s.GetProperty("code").GetString()!,
            s.GetProperty("name").GetString()!,
            Enum.Parse<CalcSubjectGrain>(s.GetProperty("grain").GetString()!),
            s.GetProperty("key").GetString()!,
            s.GetProperty("date").GetString()!,
            s.GetProperty("hse400").GetBoolean(),
            [.. s.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)],
            s.GetProperty("query").GetString()!))];
    }

    private static List<FlertScriptVersion> LoadVersions()
    {
        var found = new List<FlertScriptVersion>();
        foreach (var resource in Assembly.GetManifestResourceNames()
                     .Where(r => r.StartsWith(ResourcePrefix, StringComparison.Ordinal) && r.EndsWith(".ecrs", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            // <КОД>@<рррр-мм-дд>.ecrs
            var name = resource[ResourcePrefix.Length..^".ecrs".Length];
            var at = name.IndexOf('@', StringComparison.Ordinal);
            var code = name[..at];
            var from = DateOnly.ParseExact(name[(at + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            found.Add(new FlertScriptVersion(code, from, Read(resource[ResourcePrefix.Length..]).Replace("\r\n", "\n", StringComparison.Ordinal)));
        }

        return found;
    }
}
