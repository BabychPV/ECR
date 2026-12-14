using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Registries;

namespace Ecr.TestKit;

/// <summary>
/// ✎ no-hardcode-templates PR2: рядки шести таблиць шаблону HSE400 копії live (фікстура
/// <c>tests/Ecr.Application.Tests/Registries/Oracle/hse400-rows-live.json</c>) з назвами для розрахунків, які їм ставить
/// міграція NH01 (<c>NH01ExportNamesData.cs</c>), — тобто ДАНІ шаблону, з яких справжній читач бере імена показників.
/// </summary>
public static partial class Hse400LiveTemplateRows
{
    /// <summary>Таблиця → рядки в порядку відображення.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<SourceExportRow>> Load()
    {
        var root = Root();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            root, "tests", "Ecr.Application.Tests", "Registries", "Oracle", "hse400-rows-live.json")));
        var data = DataRow()
            .Matches(File.ReadAllText(Path.Combine(
                root, "src", "Ecr.Infrastructure", "Persistence", "Migrations", "NH01ExportNamesData.cs")))
            .ToDictionary(
                m => (m.Groups["t"].Value, m.Groups["k"].Value),
                m => (Name: Sql(m.Groups["n"].Value), Aliases: Sql(m.Groups["a"].Value)));

        return doc.RootElement.GetProperty("tables").EnumerateObject().ToDictionary(
            t => t.Name,
            t => (IReadOnlyList<SourceExportRow>)t.Value.EnumerateArray()
                .Select(e => e.GetString()!)
                .Select(k => data.TryGetValue((t.Name, k), out var d)
                    ? SourceExportNames.Row(k, d.Name, d.Aliases)
                    : SourceExportNames.Row(k, null, null))
                .ToList(),
            StringComparer.Ordinal);
    }

    private static string? Sql(string literal)
        => literal == "NULL" ? null : literal[2..^1].Replace("''", "'", StringComparison.Ordinal);

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Не знайдено кореня репозиторію.");
    }

    [GeneratedRegex(@"\(N'(?<t>[^']+)', N'(?<k>[^']+)', (?<n>NULL|N'(?:[^']|'')*'), (?<a>NULL|N'(?:[^']|'')*')\)")]
    private static partial Regex DataRow();
}
