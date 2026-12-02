using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.MethodologyScriptMigration.Conversion;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ b29 na-not-applicable (AC-1, паритет): нові версії ECW_C07_07/C07_08/C11_13/C12_02
/// (<c>docs/release-notes/na-not-applicable</c>) — це чинні тексти з копії плюс лише речення <c>when (…)</c>, які відтворює
/// конвертер; на фікстурі «кожна категорія мап × три набори входів × обидва числові режими» значення нової версії ТІ САМІ,
/// що в чинної, нова не додає жодної проблеми, а <c>#N/A</c> незастосовних пар зникає.
/// </summary>
/// <remarks>
/// Категорія фікстури задається колонкою (<c>var Category = row.Cat;</c>) — однаково в обох текстах: реальна формула категорії
/// читає довідники (REGFIELD/key), яких стенд не має; решта тексту — як у версії.
/// </remarks>
public sealed partial class ScriptApplicabilityParityTests
{
    public static TheoryData<string, string> Versions => new()
    {
        { "ECW_C07_07.V3", "ECW_C07_07.V4" },
        { "ECW_C07_08.V2", "ECW_C07_08.V3" },
        { "ECW_C11_13.V3", "ECW_C11_13.V4" },
        { "ECW_C12_02.V3", "ECW_C12_02.V4" },
    };

    [Theory]
    [MemberData(nameof(Versions))]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-5")]
    public void Нова_версія_це_чинна_плюс_лише_речення_when_від_конвертера(string current, string next)
    {
        var before = Read(current);
        var after = Read(next);

        Assert.Equal(before, ApplicabilityDeclarer.Strip(after));
        Assert.Equal(after, ApplicabilityDeclarer.Declare(before).Text);
        Assert.Contains(" when (", after, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-1")]
    public async Task Значення_не_змінюються_а_NA_незастосовних_пар_зникає(string current, string next)
    {
        var fixedNa = 0;
        var compared = 0;
        foreach (var mode in new[] { NumericMode.Legacy, NumericMode.Strict })
        {
            var before = Fixture(Read(current), mode);
            var after = Fixture(Read(next), mode);
            foreach (var row in before.Main.Rows.Select(r => r.Key))
            {
                var (old, oldError) = await RunAsync(before, row);
                var (@new, newError) = await RunAsync(after, row);

                Assert.Equal(oldError, newError);
                if (old is null || @new is null)
                {
                    continue;
                }

                Assert.Equal(Values(old), Values(@new));
                compared += old.Values.Count;
                if (@new.StepError is { } error)
                {
                    // Нова версія не додає помилок: рядок мав помилку й раніше, невдалих виходів не більше (знято лише
                    // незастосовні; першим тоді може стати інший вихід чи код).
                    Assert.NotNull(old.StepError);
                    Assert.InRange(error.FailedSteps, 1, old.StepError!.FailedSteps);
                }
                else if (old.StepError is { ErrorCode: "#N/A" })
                {
                    fixedNa++;
                }
            }
        }

        Assert.True(compared > 0, "фікстура не дала жодного значення — паритет нічого не довів");
        Assert.True(fixedNa > 0, "жодна незастосовна пара не дала #N/A у чинній версії — фікстура не перевіряє виправлення");
    }

    private static List<(string, long?, decimal, CalculationResultKind)> Values(CalculationOutput output)
        => [.. output.Values
            .Select(v => (v.OutputCode, (long?)v.SubstanceEntryId, v.Value, v.Kind))
            .OrderBy(v => v.OutputCode, StringComparer.Ordinal).ThenBy(v => v.Item2)];

    private static async Task<(CalculationOutput? Output, string? Error)> RunAsync(ScriptStand stand, string row)
    {
        try
        {
            return ((await stand.RunAsync(row)).Output, null);
        }
        catch (DomainException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>Стенд версії: таблиця першого <c>rows from</c>, усі поля рядка, усі категорії мап × три набори входів.</summary>
    private static ScriptStand Fixture(string text, NumericMode mode)
    {
        text = CategoryLine().Replace(text, "var Category = row.Cat;");
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(mode, IsLibrary: false)).Script
                       ?? throw new InvalidOperationException("фікстура не компілюється");
        var categories = compiled.Constants.Values
            .Where(c => c.Map is not null)
            .SelectMany(c => c.Map!.Keys)
            .Where(k => !k.All(char.IsDigit) || k.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var fields = RowField().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        var text1 = new HashSet<string>(StringComparer.Ordinal) { "Cat", "Land_NAE", "Land_TypePetrStation" };

        var stand = new ScriptStand(text, mode)
            .WithSubstances([.. compiled.Substances.Select((code, i) => (code, 9000 + i))]);
        var table = stand.AddTable(compiled.Rows[0].Tables[0].TableCode);
        foreach (var field in fields)
        {
            table.Column(field, text1.Contains(field) ? CellDataType.String : CellDataType.Decimal);
        }

        foreach (var category in categories)
        {
            var nae = category.Split('_')[0];
            foreach (var (name, number) in new (string, decimal?)[] { ("n", 1.5m), ("z", 0m), ("e", null) })
            {
                var cells = new List<(string, object?)> { ("Cat", category), ("Land_NAE", nae), ("Land_TypePetrStation", "Ground level tank - Наземный резервуар") };
                var i = 0;
                foreach (var field in fields.Where(f => !text1.Contains(f)))
                {
                    // «e» — порожні необов'язкові поля (гілки `X? == null`), решта як у «n».
                    decimal? value = number is null && field.Contains("Component", StringComparison.Ordinal)
                        ? null
                        : field is "Winter" ? (number == 0m ? 0m : 1m)
                        : (number ?? 1.5m) == 0m ? 0m : (number ?? 1.5m) + (0.25m * i++);
                    cells.Add((field, value));
                }

                table.Row(category + "|" + name, [.. cells]);
            }
        }

        return stand;
    }

    private static string Read(string name)
        => File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "release-notes", "na-not-applicable", name + ".ecrs"));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Немає Ecr.sln.");
    }

    [GeneratedRegex(@"^var Category = .*;\r?$", RegexOptions.Multiline)]
    private static partial Regex CategoryLine();

    [GeneratedRegex(@"\brow\.([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex RowField();
}
