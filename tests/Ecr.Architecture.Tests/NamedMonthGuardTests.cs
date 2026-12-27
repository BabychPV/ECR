using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A text or an answer that tells a month or a sheet follows the months of the role. Each one stands in one list with the reason why it
/// does, so a new one is not written without the question being asked.
/// </summary>
/// <remarks>
/// Found: every key of the catalogue used in the server whose English text has a month or a sheet in it, and every schema of an answer in
/// <c>contracts/openapi.snapshot.json</c> with a field of a month. For the reasons <c>Shared</c> and <c>Job</c> the code is asked too.
/// The reasons, and texts with a moment or a number of a month, are read at the review.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class NamedMonthGuardTests
{
    private const string ListRelative = "tests/Ecr.Architecture.Tests/Baselines/named-months.txt";

    private static readonly string[] Reasons =
        ["Shared", "Job", "OwnCheck", "Echo", "WholeProject", "NotADocumentMonth", "OwnerDecision"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_text_and_answer_with_a_month_is_in_the_list()
    {
        var texts = Texts();
        var answers = Answers(File.ReadAllText(Path.Combine(SourceTree.Root, "contracts", "openapi.snapshot.json")));

        Assert.NotEmpty(texts);
        Assert.NotEmpty(answers);
        var (missing, stale) = Compare([.. texts.Keys.Select(k => $"text|{k}"), .. answers.Select(a => $"answer|{a}")], [.. Rows().Select(r => r.Name)]);
        Assert.True(
            missing.Count == 0,
            $"This tells a month. Ask NamedMonths, or name the reason in {ListRelative}:\n{string.Join("\n", missing)}");
        Assert.True(stale.Count == 0, $"This is gone: remove its row in {ListRelative}:\n{string.Join("\n", stale)}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_row_has_one_known_reason()
    {
        var rows = Rows();

        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Contains(r.Reason, Reasons));
        Assert.Empty(rows.GroupBy(r => r.Name).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_text_of_the_shared_place_is_told_in_a_file_that_asks_it()
    {
        var texts = Texts();
        var others = Rows().Where(r => r.Reason == "Shared" && r.Name.StartsWith("text|", StringComparison.Ordinal))
            .Select(r => r.Name["text|".Length..])
            .Where(key => texts.TryGetValue(key, out var text) && !text.Files.Any(f => f.Text.Contains("NamedMonths", StringComparison.Ordinal)))
            .Select(key => $"{key}: {string.Join(", ", texts[key].Files.Select(f => f.Path))}")
            .ToList();

        Assert.True(others.Count == 0, $"The months of these texts do not pass NamedMonths:\n{string.Join("\n", others)}");
    }

    /// <summary>A job is written without knowing who will read it: its months are taken out of the parameters known at reading.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_text_of_a_job_has_its_months_in_a_parameter_known_at_reading()
    {
        var reading = File.ReadAllText(Path.Combine(SourceTree.Root, "src", "Ecr.Application", "Integration", "JobMonthsByRight.cs"));
        var texts = Texts();
        var others = Rows().Where(r => r.Reason == "Job")
            .Select(r => r.Name["text|".Length..])
            .Where(texts.ContainsKey)
            .SelectMany(key => MonthPlace().Matches(texts[key].English).Select(m => (key, Parameter: m.Groups[1].Value)))
            .Where(p => !reading.Contains($"\"{p.Parameter}\"", StringComparison.Ordinal))
            .Select(p => $"{p.key}: {p.Parameter}")
            .ToList();

        Assert.True(others.Count == 0, $"JobMonthsByRight does not know these parameters:\n{string.Join("\n", others)}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_new_name_and_a_row_without_one_are_both_found()
    {
        var (missing, stale) = Compare(["text|a", "text|new"], ["text|a", "answer|gone"]);

        Assert.Equal(["text|new"], missing);
        Assert.Equal(["answer|gone"], stale);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_scan_finds_a_month_inside_an_answer_and_not_in_a_request()
        => Assert.Equal(["Inner"], Answers("""
            {"paths":{"/a":{"post":{
                "requestBody":{"schema":{"$ref":"#/components/schemas/Request"}},
                "responses":{"200":{"schema":{"$ref":"#/components/schemas/Outer"}}}}}},
             "components":{"schemas":{
                "Request":{"properties":{"periodKey":{}}},
                "Outer":{"properties":{"items":{"items":{"$ref":"#/components/schemas/Inner"}}}},
                "Inner":{"properties":{"sourcePeriodKey":{}}}}}}
            """));

    [Theory]
    [InlineData("Closed: {months}.", true)]
    [InlineData("Sheet {sheetDefId}, period {periodKey}", true)]
    [InlineData("Period policy {periodPolicyId}", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_scan_knows_the_place_of_a_month(string english, bool found)
        => Assert.Equal(found, MonthPlace().IsMatch(english));

    private static (List<string> Missing, List<string> Stale) Compare(IReadOnlyCollection<string> current, IReadOnlyCollection<string> listed)
        => ([.. current.Except(listed).Order(StringComparer.Ordinal)], [.. listed.Except(current).Order(StringComparer.Ordinal)]);

    private static List<(string Name, string Reason)> Rows()
        =>
        [
            .. File.ReadAllLines(Path.Combine(SourceTree.Root, ListRelative.Replace('/', Path.DirectorySeparatorChar)))
                .Where(l => l.Length > 0 && l[0] != '#')
                .Select(l => l.Split('|'))
                .Select(p => ($"{p[0]}|{p[1]}", p[2])),
        ];

    /// <summary>Keys of the catalogue with a month or a sheet in the English text, and the server files that use them.</summary>
    private static Dictionary<string, (string English, List<SourceFile> Files)> Texts()
    {
        var english = new Dictionary<string, string>(StringComparer.Ordinal);
        var seed = Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql", "seed");
        foreach (var path in Directory.EnumerateFiles(seed, "*.sql", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            foreach (Match row in EnglishRow().Matches(File.ReadAllText(path)))
            {
                if (MonthPlace().IsMatch(row.Groups[2].Value))
                {
                    english[row.Groups[1].Value] = row.Groups[2].Value;
                }
            }
        }

        var files = new Dictionary<string, List<SourceFile>>(StringComparer.Ordinal);
        foreach (var file in SourceTree.Production())
        {
            foreach (var key in Literal().Matches(file.Text).Select(m => m.Groups[1].Value).Where(english.ContainsKey).Distinct(StringComparer.Ordinal))
            {
                if (!files.TryGetValue(key, out var list))
                {
                    files[key] = list = [];
                }

                list.Add(file);
            }
        }

        return files.ToDictionary(f => f.Key, f => (english[f.Key], f.Value), StringComparer.Ordinal);
    }

    /// <summary>Schemas reached from an answer that have a field of a month.</summary>
    private static List<string> Answers(string openApi)
    {
        using var document = JsonDocument.Parse(openApi);
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var reached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in document.RootElement.GetProperty("paths").EnumerateObject().SelectMany(p => p.Value.EnumerateObject()))
        {
            if (operation.Value.ValueKind == JsonValueKind.Object && operation.Value.TryGetProperty("responses", out var responses))
            {
                Collect(responses, reached);
            }
        }

        var open = new Queue<string>(reached);
        while (open.TryDequeue(out var name))
        {
            if (schemas.TryGetProperty(name, out var schema))
            {
                var inner = new HashSet<string>(StringComparer.Ordinal);
                Collect(schema, inner);
                foreach (var next in inner.Where(reached.Add))
                {
                    open.Enqueue(next);
                }
            }
        }

        return
        [
            .. reached.Where(n => schemas.TryGetProperty(n, out var schema)
                                  && schema.TryGetProperty("properties", out var properties)
                                  && properties.EnumerateObject().Any(p => MonthField().IsMatch(p.Name)))
                .Order(StringComparer.Ordinal),
        ];
    }

    private static void Collect(JsonElement element, HashSet<string> names)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Collect(item, names);
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("$ref") && property.Value.ValueKind == JsonValueKind.String)
                {
                    names.Add(property.Value.GetString()!.Split('/')[^1]);
                }
                else
                {
                    Collect(property.Value, names);
                }
            }
        }
    }

    [GeneratedRegex(@"N?'([\w.\-]+)'\s*,\s*N?'en'\s*,\s*N?'((?:[^']|'')*)'")]
    private static partial Regex EnglishRow();

    [GeneratedRegex(@"\{(period|periodKeys?|periods|months?|monthNumber|sheets?|sheetCode|sheetDefId|sheetMonths|lockedSheets)\}")]
    private static partial Regex MonthPlace();

    [GeneratedRegex("\"([A-Za-z][\\w.\\-]+)\"")]
    private static partial Regex Literal();

    [GeneratedRegex("(periodKeys?|PeriodKeys?|^months|Months|^periods|Periods|MonthNumber|^month)$")]
    private static partial Regex MonthField();
}
