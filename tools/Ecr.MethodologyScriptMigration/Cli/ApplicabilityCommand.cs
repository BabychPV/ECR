using System.Text;
using Ecr.MethodologyScriptMigration.Conversion;

namespace Ecr.MethodologyScriptMigration.Cli;

/// <summary>
/// ✎ b29 na-not-applicable: <c>applicability --in чинна.ecrs --out нова.ecrs [--report звіт.md]</c> — текст нової версії
/// методології з реченнями <c>when (…)</c> (<see cref="ApplicabilityDeclarer"/>) і звіт виключень для перегляду до
/// публікації. Бази не торкається: публікація — через продукт, словом людини.
/// </summary>
internal static class ApplicabilityCommand
{
    public const string Usage = "applicability --in <чинна.ecrs> --out <нова.ecrs> [--report <звіт.md>]";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        string? input = null, target = null, report = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--in" when i + 1 < args.Length:
                    input = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    target = args[++i];
                    break;
                case "--report" when i + 1 < args.Length:
                    report = args[++i];
                    break;
                default:
                    await error.WriteLineAsync($"Невідомий аргумент: {args[i]}").ConfigureAwait(false);
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return MigrationCli.UsageOrEnvironment;
            }
        }

        if (input is null || target is null)
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        var text = await File.ReadAllTextAsync(input, ct).ConfigureAwait(false);
        var result = ApplicabilityDeclarer.Declare(text);
        await File.WriteAllTextAsync(target, result.Text, new UTF8Encoding(false), ct).ConfigureAwait(false);
        if (report is not null)
        {
            await File.WriteAllTextAsync(report, Report(Path.GetFileName(input), result), new UTF8Encoding(false), ct)
                .ConfigureAwait(false);
        }

        var declared = result.Outputs.Count(o => o.Clause is not null);
        await output.WriteLineAsync($"{Path.GetFileName(input)}: виходів {result.Outputs.Count}, з реченням when {declared}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Звіт виключень: вихід → мапи → незастосовні категорії і мапа без ключа.</summary>
    internal static string Report(string source, ApplicabilityResult result)
    {
        var text = new StringBuilder();
        text.Append("## ").AppendLine(source);
        foreach (var item in result.Outputs.Where(o => o.Clause is not null))
        {
            text.AppendLine()
                .Append("- `").Append(item.OutputCode).Append("` (рядок ").Append(item.Line).Append("), мапи: ")
                .AppendLine(string.Join(", ", item.Maps.Select(m => "`" + m + "`")))
                .Append("  - when: `").Append(item.Clause).AppendLine("`")
                .Append("  - незастосовні: ")
                .AppendLine(string.Join("; ", item.Excluded.Select(e => e.Item + " (немає в `" + e.MissingIn + "`)")));
        }

        if (!result.Changed)
        {
            text.AppendLine().AppendLine("Речень when не потрібно: кожен вихід має ключі в усіх мапах за категорією.");
        }

        return text.ToString();
    }
}
