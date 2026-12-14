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

    // ✎ 16.12: заголовок, що називає джерело замовника - таблиці ECR (CalcResult_*, AF_*), referenceDatabase ECR,
    // книгу hse301.xlsx / аркуш AI_Int_SG / склад Current_20xx.
    private static readonly Regex SourceMarker = new(
        @"CalcResult_|\bAF_[A-Za-z]+_|""referenceDatabase""\s*:\s*""ECR|hse301\.xlsx|AI_Int_SG|Current_20\d\d",
        RegexOptions.CultureInvariant);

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

            var text = File.ReadAllText(file);
            if (SourceMarker.Match(text) is { Success: true } marker)
            {
                problems.Add($"{name}: джерело замовника «{marker.Value}»");
                continue;
            }

            foreach (Match m in LongNumber.Matches(text))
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

    [Fact]
    public void Фікстури_тестів_не_називають_джерел_замовника()
    {
        var dir = Path.Combine(SourceTree.Root, "tests", "Ecr.TestKit", "Fixtures");
        var files = Directory.GetFiles(dir, "*.json");
        Assert.True(files.Length > 0, "фікстур немає - сторож нічого б не перевірив");
        var problems = files
            .Select(f => (Name: Path.GetFileName(f), Marker: SourceMarker.Match(File.ReadAllText(f))))
            .Where(x => x.Marker.Success)
            .Select(x => $"{x.Name}: «{x.Marker.Value}»")
            .ToList();
        Assert.True(problems.Count == 0,
            "Фікстура з даними замовника (ECR/xlsx) у публічному git: " + string.Join("; ", problems)
            + ". Синтетичний склад тієї самої форми - у git, справжній - локально.");
    }
}
