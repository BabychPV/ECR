using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-small-findings-2312 (leftover): the status of a job while there is no scheduler is an envelope of a catalogue key with en/ru/kz text,
/// and the fallback text of the refusal is English.
/// </summary>
public sealed class SchedulerUnavailableTextTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Status_without_scheduler_is_a_key_with_text_in_three_languages_and_the_fallback_is_English()
    {
        var seed = SeedSql.Text;
        foreach (var lang in new[] { "en", "ru", "kz" })
        {
            Assert.Matches(
                new Regex(@"\(\s*N'jobs\.schedulerUnavailable'\s*,\s*N'" + lang + @"'\s*,\s*N'[^']+'", RegexOptions.None, TimeSpan.FromSeconds(5)), seed);
        }

        var source = File.ReadAllText(Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Jobs", "QuartzJobScheduler.cs"));
        Assert.Contains("StoredMessage.Encode(\"jobs.schedulerUnavailable\")", source, StringComparison.Ordinal);
        Assert.Contains("new JobStatus(jobId, \"Unavailable\", 0, UnavailableStatusMessage, UnavailableCode)", source, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("[Ѐ-ӿ]", RegexOptions.None, TimeSpan.FromSeconds(5)), ConstantText(source));
    }

    private static string ConstantText(string source)
    {
        var start = source.IndexOf("private const string UnavailableMessage", StringComparison.Ordinal);
        Assert.True(start >= 0, "UnavailableMessage is missing.");
        return source[start..source.IndexOf(';', start)];
    }
}
