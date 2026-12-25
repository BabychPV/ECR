using System.Text.RegularExpressions;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// The list of jobs speaks to a person: a tester read «baseline stamps 0», «IRecalculationJob-3f2…» and «202612» there, in English under
/// every language.
/// </summary>
public sealed partial class JobMessagesInWordsTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData("en", "period", "202612", "December 2026")]
    [InlineData("ru", "period", "202612", "Декабрь 2026")]
    [InlineData("kz", "periodKey", "202612", "Желтоқсан 2026")]
    [InlineData("en", "period", "2026-12", "December 2026")]
    [InlineData("en", "periods", "202612,202701", "December 2026, January 2027")]
    [InlineData("en", "periods", "202612,202701,2027…", "December 2026, January 2027, …")]
    [InlineData("en", "period", "2026", "2026")]
    public async Task A_month_is_named_in_the_language_of_the_reader(string language, string name, string value, string expected)
    {
        var strings = new Dictionary<string, string>(StringComparer.Ordinal) { ["jobs.any"] = $"At {{{name}}}." };
        foreach (var key in new[] { "periods.monthOf", "periods.month.1", "periods.month.12" })
        {
            strings[key] = SeedText(key, language);
        }

        var catalog = Substitute.For<IUiStringCatalog>();
        catalog.GetScopedAsync(language, UiStringScope.Private, Arg.Any<CancellationToken>())
            .Returns(new UiStringCatalog(language, 1, strings));

        var text = await JobProgressMessageResolver.ResolveAsync(
            catalog,
            language,
            JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope("jobs.any", new Dictionary<string, string> { [name] = value })),
            CancellationToken.None);

        Assert.Equal($"At {expected}.", text);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void No_text_of_a_job_shows_the_id_of_another_job()
    {
        var shown = JobText().Matches(SeedSql.Text).Where(m => m.Groups["text"].Value.Contains("{jobId}", StringComparison.Ordinal))
            .Select(m => $"{m.Groups["key"].Value} {m.Groups["lang"].Value}");

        Assert.Empty(shown);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void No_job_reports_a_sentence_of_the_code_instead_of_a_text_of_the_catalog()
    {
        var root = Path.GetFullPath(Path.Combine(SeedSql.SeedDirectory(), "..", "..", "..", ".."));
        var raw = JobFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .SelectMany(file => RawSentence().Matches(File.ReadAllText(file)).Select(m => $"{Path.GetFileName(file)}: {m.Value.ReplaceLineEndings(" ")}"))
            .Order(StringComparer.Ordinal);

        Assert.Empty(raw);
    }

    private static readonly string[] JobFolders = ["Ecr.Infrastructure/Jobs", "Ecr.Application/Sources"];

    private static string SeedText(string key, string language)
        => Regex.Match(SeedSql.Text, $@"\(N'{Regex.Escape(key)}',\s*N'{language}',\s*N'(?<text>(?:[^']|'')*)'").Groups["text"].Value;

    [GeneratedRegex(@"\(N'(?<key>jobs\.[^']+)',\s*N'(?<lang>en|ru|kz)',\s*N'(?<text>(?:[^']|'')*)'\s*(?:,\s*\d+\s*)?\)")]
    private static partial Regex JobText();

    /// <summary>A text put together in the code and handed to the progress of a job.</summary>
    [GeneratedRegex(@"\.ReportAsync\(\s*[^,;]+,\s*(?:string\.Create\([^;]{0,80}|\$?""[^""]{0,60})|message = string\.Create\(")]
    private static partial Regex RawSentence();
}
