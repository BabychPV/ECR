using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ 14.12 (рішення людини: репозиторій публічний, реальних значень ECR/live у git немає - як каталог FLERT 10.12):
/// золоті тести script-live у репозиторії - лише синтетичні (код <c>SYN_*</c>/<c>PARITY_*</c>); реальні (<c>LEG*</c> тощо)
/// пише <c>Export-LandScriptLiveTests -RealOutFile</c> поза git, а <c>Build-LandTemplate -RealTestsFile</c> бере їх локально.
/// </summary>
public sealed class LandScriptLiveSyntheticTestsOnlyTests
{
    private static readonly Regex Synthetic = new("^(SYN_|PARITY_)", RegexOptions.CultureInvariant);

    private static string LiveDir => Path.Combine(
        SourceTree.Root, "docs", "delivery", "reference-data", "land-template", "script-live");

    [Fact]
    public void У_тестах_script_live_лише_синтетичні_коди()
    {
        var files = Directory.GetFiles(LiveDir, "tests*.json");
        Assert.Contains(files, f => Path.GetFileName(f) == "tests.json");
        var real = new List<string>();
        var total = 0;
        foreach (var file in files)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var m in json.RootElement.GetProperty("methodologies").EnumerateArray())
            {
                var mcode = m.GetProperty("code").GetString() ?? "";
                // ✎ 16.12: методологія з DOCVALUE (склад HSE400 live) - очікування на реальних даних, у git тестів немає.
                var text = Directory.GetFiles(LiveDir, mcode + "-*.ecrs").Select(File.ReadAllText).FirstOrDefault() ?? "";
                var readsDocument = Regex.IsMatch(text, @"\bDOCVALUE\s*\(");
                foreach (var t in m.GetProperty("tests").EnumerateArray())
                {
                    total++;
                    if (readsDocument)
                    {
                        real.Add($"{Path.GetFileName(file)}: {mcode}/{t.GetProperty("code").GetString()} (DOCVALUE)");
                        continue;
                    }

                    var code = t.GetProperty("code").GetString() ?? "";
                    // ✎ 16.12: число з > 6 знаками після коми - значення рядка live (напр. Vddg PARITY_1 C12_02), не написане руками.
                    var liveNumber = t.GetProperty("input").TryGetProperty("arguments", out var args)
                        && args.ValueKind == JsonValueKind.Array
                        && args.EnumerateArray().Any(a => a.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number
                            && v.GetRawText().Split('e', 'E')[0] is var mant && mant.Contains('.') && mant.Split('.')[1].Length > 6);
                    if (!Synthetic.IsMatch(code) || liveNumber)
                    {
                        real.Add($"{Path.GetFileName(file)}: {m.GetProperty("code").GetString()}/{code}");
                    }
                }
            }
        }

        Assert.True(total > 0, "тестів script-live не знайдено - сторож нічого б не перевірив");
        Assert.True(real.Count == 0,
            "Тести з реальними значеннями (не SYN_/PARITY_) у публічному git: " + string.Join("; ", real)
            + ". Їм місце - локальний файл поза git (Export-LandScriptLiveTests -RealOutFile).");
    }

    [Fact]
    public void Файла_реальних_тестів_у_репозиторії_немає_а_експорт_їх_відділяє()
    {
        var docs = Path.Combine(SourceTree.Root, "docs");
        Assert.Empty(Directory.GetFiles(docs, "tests-real*.json", SearchOption.AllDirectories));
        var export = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "land", "Export-LandScriptLiveTests.ps1"));
        Assert.Contains("Test-LandSyntheticTestCode", export, StringComparison.Ordinal);
        Assert.Contains("$RealOutFile", export, StringComparison.Ordinal);
    }
}
