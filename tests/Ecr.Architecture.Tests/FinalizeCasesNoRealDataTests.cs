using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ 16.12 (рішення людини 14.12: репозиторій публічний, реальних значень ECR/live у git немає):
/// <c>tools/Ecr.MethodologyScriptMigration/window/finalize-cases</c> - лише синтетика. Випадки з реальними значеннями
/// (<c>ref-cases.json</c> - рядки ECR, <c>*-golden.json</c> - рядки старої системи) лежать локально
/// (<c>C:\EcrData\land-legacy\finalize-cases</c>), фаза вікна й Test-LandScriptParity беруть їх через -RealCasesDir.
/// </summary>
public sealed class FinalizeCasesNoRealDataTests
{
    // Число з >= 10 значущими цифрами (без провідних і кінцевих нулів) - підпис значення рядка, не написаного руками.
    private static readonly Regex LongNumber = new(@"(?<![\w""])-?(\d+)\.(\d+)", RegexOptions.CultureInvariant);

    private static string Dir => Path.Combine(
        SourceTree.Root, "tools", "Ecr.MethodologyScriptMigration", "window", "finalize-cases");

    [Fact]
    public void У_finalize_cases_немає_файлів_і_чисел_реальних_даних()
    {
        var files = Directory.GetFiles(Dir, "*.json");
        Assert.True(files.Length > 0, "finalize-cases без json - сторож нічого б не перевірив");
        var problems = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("ref-cases", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-golden.json", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{name}: файл реальних випадків");
                continue;
            }

            foreach (Match m in LongNumber.Matches(File.ReadAllText(file)))
            {
                var digits = (m.Groups[1].Value + m.Groups[2].Value.TrimEnd('0')).TrimStart('0');
                if (digits.Length >= 10)
                {
                    problems.Add($"{name}: {m.Value}");
                    break;
                }
            }
        }

        Assert.True(problems.Count == 0,
            "Реальні значення ECR/live у публічному git: " + string.Join("; ", problems)
            + ". Їм місце - C:\\EcrData\\land-legacy\\finalize-cases (-RealCasesDir).");
    }
}
