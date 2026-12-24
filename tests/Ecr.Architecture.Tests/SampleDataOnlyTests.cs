using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The repository is public, so its sample data is invented. The test knows the FORM of invented data, not the customer's
/// values: a permit number has the invented authority code <c>TST</c>, the example dictionaries hold only numbered names,
/// a Windows path names no person.
/// </summary>
/// <remarks>
/// ⛔ No hashes of contractor or place names here: such names can be guessed from a list of companies or a map, so a hash
/// would publish them. Free text is checked by <c>.githooks/pre-push</c> against a list kept outside git
/// (<c>C:\EcrData\private\guard\patterns.txt</c>); this test covers permit numbers and paths everywhere, names in the lists.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class SampleDataOnlyTests
{
    private const string Reference = "docs/delivery/reference-data";

    [GeneratedRegex(@"KZ\d{2}(?!TST)[A-Z]{3}\d{8}", RegexOptions.IgnoreCase)]
    private static partial Regex ForeignPermit();

    [GeneratedRegex(@"\b[A-Z]:[\\/]+Users[\\/]+(?!(?:User|svc|Public|Default)\b)[A-Z]", RegexOptions.IgnoreCase)]
    private static partial Regex PersonalPath();

    [GeneratedRegex(@"^(Area \d{3}(?<y> \(north/south\), ""Sample"" yard)? - Участок \d{3}(?(y) \(север/юг\), двор «Пример»)|Объект \d{3} «Пример», цех/склад|Location \d{3}(, sample block)*( - Объект \d{3}(, пример блока)*)?|Contractor \d{3}( - Branch|, ""Sample"" LLP \(branch\))?|Water body \d{3}|KZ\d{2}TST\d{8}([_-]\d{4}){0,2})$")]
    private static partial Regex ExampleName();

    [Fact]
    public void Tracked_text_files_hold_no_foreign_permit_number_and_no_personal_path()
    {
        var problems = new List<string>();
        var read = 0;
        foreach (var relative in TrackedFiles())
        {
            var path = Path.Combine(SourceTree.Root, relative);
            if (!File.Exists(path) || IsBinary(path))
            {
                continue;
            }

            read++;
            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (Kind(line) is { } kind)
                {
                    // Only the place: the value itself would end up in a public CI log.
                    problems.Add($"{relative}:{number} ({kind})");
                }
            }
        }

        Assert.True(read > 1000, $"only {read} text files read - the guard would check nothing");
        Assert.True(problems.Count == 0, "Use invented sample data (permit KZ01TST00000001, path C:\\Users\\User): "
            + string.Join("; ", problems));
    }

    [Theory]
    [InlineData("permit KZ01TST00000001_2026", null)]
    [InlineData("permit KZ77|ABC12345678", "permit number")]
    [InlineData("KZ77|abc12345678-2030", "permit number")]
    [InlineData(@"C:\Users\User\x and C:\Users\<user>\y and /home/user", null)]
    [InlineData(@"C:\Users|\Somebody\x", "personal path")]
    public void Each_kind_is_recognised(string line, string? expected)
        => Assert.Equal(expected, Kind(line.Replace("|", string.Empty, StringComparison.Ordinal)));

    [Fact]
    public void Example_dictionaries_are_marked_and_hold_only_numbered_names()
    {
        var contract = Path.Combine(SourceTree.Root, Reference, "land-contract");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(contract, "header-fields.json")));
        Assert.True(manifest.RootElement.GetProperty("exampleData").GetBoolean());

        var names = new List<(string Where, string Name)>();
        foreach (var file in new[] { "area.csv", "contractor.csv", "location.csv", "permit.csv" })
        {
            var rows = ContractDictionaryChecker.ParseCsv(File.ReadAllText(Path.Combine(contract, file)));
            Assert.True(rows.Count > 9, $"{file}: no rows");
            names.AddRange(rows.Skip(1).Select((r, i) => ($"{file}:{i + 2}", r[1])));
        }

        using var model = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(SourceTree.Root, Reference, "land-template", "land-template.model.json")));
        var examples = 0;
        foreach (var registry in model.RootElement.GetProperty("registries").EnumerateArray())
        {
            var code = registry.GetProperty("code").GetString()!;
            if (code is not ("LAND_PERMITNUMBERS" or "LAND_PERMIT_WATER" or "LAND_WATER_BODY"))
            {
                continue;
            }

            examples++;
            Assert.True(registry.TryGetProperty("exampleData", out var mark) && mark.GetBoolean(), $"{code}: no exampleData mark");
            names.AddRange(registry.GetProperty("entries").EnumerateArray()
                .Select((e, i) => ($"{code}[{i}]", e.GetProperty("name").GetString()!)));
        }

        Assert.Equal(3, examples);
        var foreign = names.Where(n => !ExampleName().IsMatch(n.Name)).Select(n => n.Where).ToList();
        Assert.True(foreign.Count == 0, "Not an invented example name: " + string.Join(", ", foreign));
    }

    [Theory]
    [InlineData("Area 001 - Участок 001", true)]
    [InlineData("Location 001", true)]
    [InlineData("Location 002 - Объект 002", true)]
    [InlineData("Contractor 028 - Branch", true)]
    [InlineData("Contractor 005, \"Sample\" LLP (branch)", true)]
    [InlineData("Area 007 (north/south), \"Sample\" yard - Участок 007 (север/юг), двор «Пример»", true)]
    [InlineData("Объект 001 «Пример», цех/склад", true)]
    [InlineData("Location 007, sample block - Объект 007, пример блока", true)]
    [InlineData("Location 007, some plant", false)]
    [InlineData("Water body 010", true)]
    [InlineData("KZ08TST00000008_2023-2030", true)]
    [InlineData("Some Company LLP", false)]
    [InlineData("Contractor 001 LLP", false)]
    [InlineData("North base - Северная база", false)]
    public void Example_name_form(string name, bool expected) => Assert.Equal(expected, ExampleName().IsMatch(name));

    private static string? Kind(string line)
        => ForeignPermit().IsMatch(line) ? "permit number" : PersonalPath().IsMatch(line) ? "personal path" : null;

    private static bool IsBinary(string path)
    {
        Span<byte> head = stackalloc byte[8000];
        using var stream = File.OpenRead(path);
        var read = stream.Read(head);
        return head[..read].Contains((byte)0);
    }

    private static string[] TrackedFiles()
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = SourceTree.Root,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-c", "core.quotepath=off", "ls-files", "-z", "-co", "--exclude-standard" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var files = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);

        return files.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
