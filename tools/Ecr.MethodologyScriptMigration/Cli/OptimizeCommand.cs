using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Domain.Enums;
using Ecr.Scripting.Optimization;
using Microsoft.EntityFrameworkCore;

namespace Ecr.MethodologyScriptMigration.Cli;

/// <summary>
/// ✎ ms-script-optimize: <c>optimize</c> — каталог шаблонів неоптимальності (AC-1) по всіх версіях-скриптах і оптимальна форма
/// тексту (<see cref="ScriptOptimizer"/>, AC-2). Базу лише читає; нові тексти — у теку, НЕ в базу.
/// </summary>
public static class OptimizeCommand
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Версія-скрипт з бази.</summary>
    internal sealed record ScriptVersion(
        int VersionId, int MethodologyId, string Code, string Version, DateOnly? EffectiveFrom, TemplateVersionStatus Status,
        NumericMode NumericMode, CalculationLevel Level, MethodologyKind Kind, string Text, bool IsActive,
        CalendarMode CalendarMode, TraceLevel TraceLevel, string RawText);

    /// <summary>Читає всі версії на рушії Script і позначає чинну (найпізніша дата набуття чинності серед опублікованих).</summary>
    /// <param name="connection">Рядок підключення (лише читання).</param>
    /// <param name="ct">Токен скасування.</param>
    internal static async Task<IReadOnlyList<ScriptVersion>> LoadAsync(string connection, CancellationToken ct)
    {
        await using var db = MigrationCli.CreateContext(connection, readOnly: true);
        var rows = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Engine == MethodologyEngine.Script && v.ScriptText != null)
            .Join(db.Methodologies.AsNoTracking(), v => v.MethodologyId, m => m.Id,
                (v, m) => new { v.Id, v.MethodologyId, m.Code, v.Version, v.EffectiveFrom, v.Status, v.NumericMode, v.Level, m.Kind, v.ScriptText, v.CalendarMode, v.TraceLevel })
            .ToListAsync(ct).ConfigureAwait(false);
        var active = rows
            .GroupBy(r => r.MethodologyId)
            .Select(g => (g.Where(r => r.Status == TemplateVersionStatus.Published).DefaultIfEmpty().Any(r => r is not null)
                    ? g.Where(r => r.Status == TemplateVersionStatus.Published)
                    : g)
                .OrderBy(r => r.EffectiveFrom ?? DateOnly.MinValue).ThenBy(r => r.Id).Last().Id)
            .ToHashSet();
        return [.. rows
            .OrderBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.EffectiveFrom ?? DateOnly.MinValue).ThenBy(r => r.Id)
            .Select(r => new ScriptVersion(
                r.Id, r.MethodologyId, r.Code, r.Version, r.EffectiveFrom, r.Status, r.NumericMode, r.Level, r.Kind,
                r.ScriptText!.Replace("\r\n", "\n", StringComparison.Ordinal), active.Contains(r.Id),
                r.CalendarMode, r.TraceLevel, r.ScriptText!))];
    }

    /// <summary>Параметри оптимізатора для версії.</summary>
    /// <param name="v">Версія.</param>
    /// <param name="mutation">Навмисна вада (лише перевірка доказу).</param>
    internal static ScriptOptimizeOptions OptionsFor(ScriptVersion v, ScriptOptimizerMutation mutation = ScriptOptimizerMutation.None)
        => new(v.NumericMode, IsLibrary: v.Kind == MethodologyKind.Library, Mutation: mutation);

    /// <summary>Виконує команду.</summary>
    /// <param name="args">Аргументи.</param>
    /// <param name="output">Вивід.</param>
    /// <param name="error">Помилки.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        string? connection = null, outDir = null;
        var allVersions = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--connection" when i + 1 < args.Length: connection = args[++i]; break;
                case "--out" when i + 1 < args.Length: outDir = args[++i]; break;
                case "--all-versions": allVersions = true; break;
                default:
                    await error.WriteLineAsync($"Невідомий або неповний параметр: {args[i]}").ConfigureAwait(false);
                    return MigrationCli.UsageOrEnvironment;
            }
        }

        if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(outDir))
        {
            await error.WriteLineAsync("optimize потребує: --connection <рядок, лише читання> --out <тека> [--all-versions]").ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        var versions = (await LoadAsync(connection, ct).ConfigureAwait(false)).Where(v => allVersions || v.IsActive).ToList();
        Directory.CreateDirectory(outDir);
        var utf8 = new UTF8Encoding(false);
        var totalsBefore = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var totalsAfter = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var methodologiesWith = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var report = new List<object>();
        foreach (var v in versions)
        {
            var result = ScriptOptimizer.Optimize(v.Text, OptionsFor(v));
            var before = ScriptAntiPatterns.Analyze(v.Text) ?? new Dictionary<string, int>();
            var after = ScriptAntiPatterns.Analyze(result.Text) ?? new Dictionary<string, int>();
            foreach (var (k, n) in before)
            {
                totalsBefore[k] = totalsBefore.GetValueOrDefault(k) + n;
                methodologiesWith[k] = methodologiesWith.GetValueOrDefault(k) + 1;
            }

            foreach (var (k, n) in after)
            {
                totalsAfter[k] = totalsAfter.GetValueOrDefault(k) + n;
            }

            await File.WriteAllTextAsync(ScriptFiles.PathOf(Path.Combine(outDir, "old"), v.Code, v.Version).EnsureDirectory(), v.Text, utf8, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(ScriptFiles.PathOf(Path.Combine(outDir, "new"), v.Code, v.Version).EnsureDirectory(), result.Text, utf8, ct).ConfigureAwait(false);
            report.Add(new
            {
                v.Code, v.Version, v.VersionId, v.NumericMode, v.Level, v.IsActive,
                oldLength = v.Text.Length, newLength = result.Text.Length, result.Changed, result.Refused,
                rules = result.Rewrites.GroupBy(r => r.Rule).ToDictionary(g => g.Key, g => g.Count()),
                antiPatternsBefore = before, antiPatternsAfter = after, rewrites = result.Rewrites,
            });
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{v.Code,-18} {v.Version,-8} {v.Text.Length,7} → {result.Text.Length,7}  {(result.Refused is null ? string.Empty : "ВІДМОВА " + result.Refused + "  ")}{string.Join(", ", result.Rewrites.GroupBy(r => r.Rule).Select(g => g.Key + "×" + g.Count()))}"))
                .ConfigureAwait(false);
        }

        await output.WriteLineAsync("Каталог (версій " + versions.Count + "): шаблон — входжень до → після (методологій)").ConfigureAwait(false);
        foreach (var (k, n) in totalsBefore.OrderByDescending(p => p.Value))
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"  {k,-40} {n,6} → {totalsAfter.GetValueOrDefault(k),6}  ({methodologiesWith[k]})")).ConfigureAwait(false);
        }

        await File.WriteAllTextAsync(Path.Combine(outDir, "optimize-report.json"), JsonSerializer.Serialize(new
        {
            format = "ecr-ms-optimize", formatVersion = 1, versions = report.Count, catalogBefore = totalsBefore, catalogAfter = totalsAfter,
            methodologiesWithPattern = methodologiesWith, items = report,
        }, Json) + "\n", utf8, ct).ConfigureAwait(false);
        return MigrationCli.Ok;
    }
}

/// <summary>Допоміжне для шляхів.</summary>
internal static class PathExtensions
{
    /// <summary>Створює теку файла й повертає шлях.</summary>
    /// <param name="path">Шлях файла.</param>
    public static string EnsureDirectory(this string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}
