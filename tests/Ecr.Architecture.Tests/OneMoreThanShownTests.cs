using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Integration;
using Ecr.Application.Search;
using Ecr.Application.Security;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A list in the browser asks for one more than it shows, to say that there are others. The address must take that number: above its limit
/// it refuses, and the whole list is an error, or it cuts in silence, and "there are more" is never said.
/// </summary>
/// <remarks>
/// Found: <c>String(Name + 1)</c> and <c>Name + 1</c> as the last argument of a call, when the browser cuts a list by the same
/// <c>Name</c> (<c>slice(0, Name)</c>). Not found: a number without a name, a sum written in another way. A request that is not in
/// <see cref="Endpoints"/> is red: its address and the limit of its handler belong there.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class OneMoreThanShownTests
{
    /// <summary>Name of the constant in the browser: the address it goes to, and the most its handler gives.</summary>
    private static readonly Dictionary<string, (string Address, int Most)> Endpoints = new(StringComparer.Ordinal)
    {
        ["FailedListLimit"] = ("/api/v1/jobs?", ListJobsHandler.MaxLimit),
        ["MyTasksLimit"] = ("/api/v1/jobs?", ListJobsHandler.MaxLimit),
        ["SearchShown"] = ("/api/v1/search?", SearchHandler.MaxLimit),
        ["UsersShown"] = ("/api/v1/users/search?", SearchUsersHandler.MaxLimit),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void One_more_than_is_shown_is_within_the_limit_of_its_address()
    {
        var files = Browser();
        var requests = Requests(files);
        var problems = new List<string>();
        foreach (var (file, name) in requests)
        {
            if (!Endpoints.TryGetValue(name, out var endpoint))
            {
                problems.Add($"  {file}: {name} + 1 is asked, and its address is not in {nameof(Endpoints)}.");
                continue;
            }

            if (!files[file].Contains(endpoint.Address, StringComparison.Ordinal))
            {
                problems.Add($"  {file}: {name} + 1 does not go to {endpoint.Address} any more.");
            }

            var asked = ValueOf(files.Values, name) + 1;
            if (asked is null)
            {
                problems.Add($"  {file}: the value of {name} is not a number or another constant plus or minus a number.");
            }
            else if (asked > endpoint.Most)
            {
                problems.Add($"  {file}: {name} + 1 = {asked}, but {endpoint.Address} gives {endpoint.Most} at most.");
            }
        }

        problems.AddRange(Endpoints.Keys.Except(requests.Select(r => r.Name)).Select(n => $"  {n} + 1 is not asked any more: remove its row."));

        Assert.NotEmpty(requests);
        Assert.True(problems.Count == 0, "One more than is shown:\n" + string.Join('\n', problems));
    }

    /// <summary>The page of the job list in the browser is the limit of the server: a shorter page means that the list has ended.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_browser_knows_the_limit_of_the_job_list()
        => Assert.Equal(ListJobsHandler.MaxLimit, ValueOf(Browser().Values, "JobListCeiling"));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("`/api/v1/x?limit=${String(Shown + 1)}`; list.slice(0, Shown)", true)]
    [InlineData("search(term, Shown + 1); list.slice(0, Shown)", true)]
    [InlineData("search(term, Shown + 1)", false)]
    [InlineData("issues.push({ row: Shown + 1, column: '' }); list.slice(0, Shown)", false)]
    [InlineData("// one more (`Shown + 1`)\nlist.slice(0, Shown)", false)]
    [InlineData("grid(area, shown + 1); list.slice(0, shown)", false)]
    public void The_scan_finds_requests_only(string code, bool found)
        => Assert.Equal(found, Requests(new Dictionary<string, string>(StringComparer.Ordinal) { ["a.ts"] = code }).Count == 1);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("export const Shown = 20;", 20)]
    [InlineData("const Most = 1_000;\nexport const Shown = Most - 1;", 999)]
    [InlineData("export const Shown: number = 20;", 20)]
    [InlineData("export const Shown = read();", null)]
    public void The_value_of_a_constant_is_read(string code, int? expected)
        => Assert.Equal(expected, ValueOf([code], "Shown"));

    private static Dictionary<string, string> Browser()
        => SourceTree.Walk(Path.Combine(SourceTree.Root, "src", "Ecr.Web", "src"))
            .Where(p => (p.EndsWith(".ts", StringComparison.Ordinal) || p.EndsWith(".tsx", StringComparison.Ordinal))
                        && !p.Contains("__tests__", StringComparison.Ordinal) && !p.Contains(".test.", StringComparison.Ordinal))
            .ToDictionary(p => Path.GetRelativePath(SourceTree.Root, p).Replace('\\', '/'), p => File.ReadAllText(p), StringComparer.Ordinal);

    private static List<(string File, string Name)> Requests(Dictionary<string, string> files)
    {
        var cut = files.Values.SelectMany(t => BrowserCut().Matches(t)).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. files
                .SelectMany(f => OneMore().Matches(f.Value).Select(m => (File: f.Key, Name: m.Groups[1].Value)))
                .Where(r => cut.Contains(r.Name))
                .Distinct()
                .OrderBy(r => r.File, StringComparer.Ordinal),
        ];
    }

    /// <summary>A number, or another constant plus or minus a number; <c>null</c> - something else.</summary>
    private static int? ValueOf(IReadOnlyCollection<string> texts, string name, int depth = 0)
    {
        var definition = new Regex(
            $@"\bconst {Regex.Escape(name)}(?:: number)? = (?:(\d[\d_]*)|([A-Z]\w*)(?: ([+-]) (\d+))?);", RegexOptions.CultureInvariant);
        var found = texts.Select(t => definition.Match(t)).FirstOrDefault(m => m.Success);
        if (found is null || depth > 5)
        {
            return null;
        }

        if (found.Groups[1].Success)
        {
            return int.Parse(found.Groups[1].Value.Replace("_", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
        }

        var step = found.Groups[4].Success ? int.Parse(found.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
        return ValueOf(texts, found.Groups[2].Value, depth + 1) + (found.Groups[3].Value == "-" ? -step : step);
    }

    [GeneratedRegex(@"(?:String\(|, )([A-Z]\w*) \+ 1\)")]
    private static partial Regex OneMore();

    [GeneratedRegex(@"\.slice\(\s*0,\s*(?:\w+\.)*([A-Z]\w*)\s*\)")]
    private static partial Regex BrowserCut();
}
