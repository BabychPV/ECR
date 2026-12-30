using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-visible-messages-en: texts a person sees without any message key — the reason of a stored job, the reason of a journal record,
/// the body of a mail — are an envelope of a catalogue key (read in the language of the reader) or plain English, never a Ukrainian sentence.
/// </summary>
/// <remarks>
/// Mutation: put the Ukrainian sentence back into <c>AbandonedWorkSweeper.AbandonedJobReason</c> or into one of the call sites below —
/// the matching test is red and names the key.
/// </remarks>
public sealed partial class VisibleJobMessagesTests
{
    /// <summary>The keys, the file that writes each one, and the placeholders every language must carry.</summary>
    public static TheoryData<string, string, string> Keys => new()
    {
        { "jobs.abandoned", "src/Ecr.Infrastructure/Jobs/AbandonedWorkSweeper.cs", string.Empty },
        { "jobs.workerRestarted", "src/Ecr.Infrastructure/Jobs/JobWorker.cs", string.Empty },
        { "jobs.applicationRestarted", "src/Ecr.Api/Startup/LeftBehindJobsStartupStep.cs", string.Empty },
        { "jobs.processEndsTooOften", "src/Ecr.Infrastructure/Jobs/QuartzDelayedJobRecovery.cs", "count" },
        { "jobs.notResolvable", "src/Ecr.Infrastructure/Jobs/JobWorker.cs", "jobCode" },
        { "jobs.notRegistered", "src/Ecr.Infrastructure/Jobs/JobWorker.cs", "jobCode" },
        { "integrationAudit.sourceEventReconcileRemoved", "src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.cs", "event,map,row,period,run" },
    };

    [Theory]
    [MemberData(nameof(Keys))]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Ключ_має_текст_en_ru_kz_з_тими_самими_підстановками_і_його_пише_код(string key, string writer, string placeholders)
    {
        var seed = SeedSql.Text;
        var expected = placeholders.Length == 0 ? Array.Empty<string>() : placeholders.Split(',').Order(StringComparer.Ordinal).ToArray();

        foreach (var lang in new[] { "en", "ru", "kz" })
        {
            var row = Row(key, lang).Match(seed);
            Assert.True(row.Success, $"{key} ({lang}): the catalogue row is missing in the seed.");

            var found = Placeholder().Matches(row.Groups[1].Value).Select(m => m.Groups[1].Value)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            Assert.True(expected.SequenceEqual(found), $"{key} ({lang}): placeholders {string.Join(",", found)}, expected {placeholders}.");
        }

        var source = File.ReadAllText(Path.Combine(SourceTree.Root, writer.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Contains($"\"{key}\"", source, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Причина_покинутої_задачі_конверт_ключа_а_не_речення()
    {
        Assert.True(JobProgressMessageCodec.TryDecode(AbandonedWorkSweeper.AbandonedJobReason, out var envelope));
        Assert.Equal(AbandonedWorkSweeper.AbandonedJobKey, envelope.Key);
        Assert.Equal("jobs.abandoned", envelope.Key);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Текст_листа_й_причина_прогону_обслуговування_без_кирилиці()
    {
        // Mail and the details of a maintenance run have no language of the reader: plain English.
        Assert.DoesNotMatch(Cyrillic(), AbandonedWorkSweeper.AbandonedRunReason);
        Assert.Equal("[connection #7]", CollectionJob.ConnectionTag(7));
        Assert.DoesNotMatch(Cyrillic(), CollectionJob.ConnectionTag(12));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Помилка_cron_для_людини_англійською()
    {
        Assert.False(QuartzJobScheduler.IsValidCron("  ", out var error));
        Assert.Equal("the expression is empty", error);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Клієнт_знає_ключ_запису_журналу()
    {
        var client = File.ReadAllText(Path.Combine(
            SourceTree.Root, "src", "Ecr.Web", "src", "features", "audit", "structureChangeReason.ts"));
        Assert.Contains("case 'integrationAudit.sourceEventReconcileRemoved':", client, StringComparison.Ordinal);
    }

    private static Regex Row(string key, string lang)
        => new(@"\(\s*N'" + Regex.Escape(key) + @"'\s*,\s*N'" + lang + @"'\s*,\s*N'((?:[^']|'')*)'", RegexOptions.None, TimeSpan.FromSeconds(5));

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"[Ѐ-ӿ]")]
    private static partial Regex Cyrillic();
}
