// tests/Ecr.Infrastructure.Tests/Jobs/LongJobReasonTests.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-stored-reason-long-list: the reason of a failed job is kept in 2000 characters as a key with parameters. A long list of
/// months is cut at whole entries and says how many more there are; the reader never gets a half of the stored envelope.
/// </summary>
public sealed class LongJobReasonTests
{
    private const int Sheets = 20;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void A_long_list_of_months_is_cut_at_whole_sheets_and_counted()
    {
        var stored = JobRetryPolicy.FailureText(LockedMonths(), "c-1");

        Assert.True(stored.Length <= IJobProgressStore.MaxErrorLength, stored.Length.ToString(CultureInfo.InvariantCulture));
        Assert.True(JobProgressMessageCodec.TryDecode(stored, out var envelope), stored);
        Assert.Equal("err.ECR-DOC-0409.migrateLockedMonths", envelope.Key);
        var lists = envelope.Params!.Where(p => p.Key.StartsWith("sheetMonths", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, lists.Count);
        foreach (var (key, value) in lists)
        {
            var parts = value.Split("; ");
            var more = parts[^1];
            Assert.StartsWith("… (+", more, StringComparison.Ordinal);
            Assert.Equal(Sheets, parts.Length - 1 + int.Parse(more[4..^1], CultureInfo.InvariantCulture));
            Assert.All(parts[..^1], p => Assert.EndsWith(".2026", p, StringComparison.Ordinal));
            Assert.True(parts.Length > 3, key + ": " + value);
        }
    }

    /// <summary>
    /// H13: a refusal of twenty sheets. The person has to return every one of them, so every one has to be in what the job keeps: the short
    /// reason leaves those behind "(+N)" out, the details beside it name them.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    [InlineData("kz")]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void Every_sheet_of_a_long_refusal_can_be_found_in_the_job(string language)
    {
        Assert.True(JobProgressMessageCodec.TryDecode(
            JobRetryPolicy.FailureDetails(LockedMonths()) ?? JobRetryPolicy.FailureText(LockedMonths(), "c-1"), out var envelope));
        var kept = string.Join(' ', envelope.Params!.Values);

        var missing = Names().Values.Select(n => n.Values[language]).Where(n => !kept.Contains(n, StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, $"{missing.Count} of {Sheets} sheets are kept nowhere: {string.Join(", ", missing)}");
    }

    /// <summary>The details have a bound of their own, and what is left out there is counted: named and counted make the whole list.</summary>
    [Theory]
    [InlineData(200, false)]
    [InlineData(5000, true)]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void The_details_are_bounded_and_count_what_is_left_out(int sheets, bool cut)
    {
        var details = JobRetryPolicy.FailureDetails(LockedMonths(sheets));

        Assert.NotNull(details);
        Assert.True(details.Length <= IJobProgressStore.MaxErrorDetailsLength, details.Length.ToString(CultureInfo.InvariantCulture));
        Assert.True(JobProgressMessageCodec.TryDecode(details, out var envelope));
        foreach (var (key, value) in envelope.Params!.Where(p => p.Key.StartsWith("sheetMonths", StringComparison.Ordinal)))
        {
            var parts = value.Split("; ");
            var more = parts[^1].StartsWith("… (+", StringComparison.Ordinal);
            Assert.True(cut == more, $"{key}: {details.Length} characters, {parts.Length} entries");
            Assert.Equal(sheets, more ? parts.Length - 1 + int.Parse(parts[^1][4..^1], CultureInfo.InvariantCulture) : parts.Length);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void A_reason_that_fits_is_stored_whole()
    {
        var error = new ConcurrencyConflictException(
            ErrorCodes.DocumentSubmitted,
            "x",
            new Dictionary<string, object?> { ["messageKey"] = "k", ["months"] = "A: 01.2026; B: 02.2026" });

        Assert.True(JobProgressMessageCodec.TryDecode(JobRetryPolicy.FailureText(error, "c-1"), out var envelope));
        Assert.Equal("A: 01.2026; B: 02.2026", envelope.Params!["months"]);
        Assert.Null(JobRetryPolicy.FailureDetails(error));
    }

    /// <summary>Twenty sheets with all twelve months each: the case the finding H12 names.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Static)]
    [Trait("Finding", "H12")]
    public void Twenty_sheets_with_twelve_months_each_stay_a_readable_reason()
    {
        var months = Enumerable.Range(1, Sheets)
            .SelectMany(i => Enumerable.Range(1, 12).Select(m => ($"SHEET{i:00}", 202600 + m)))
            .ToList();
        var error = new ConcurrencyConflictException(
            ErrorCodes.DocumentSubmitted, "x",
            new Dictionary<string, object?> { ["messageKey"] = "k", ["months"] = DependentMonthsRule.Describe(months) });

        var stored = JobRetryPolicy.FailureText(error, "c-1");

        Assert.True(stored.Length <= IJobProgressStore.MaxErrorLength, stored.Length.ToString(CultureInfo.InvariantCulture));
        Assert.True(JobProgressMessageCodec.TryDecode(stored, out _), stored);
    }

    /// <summary>A parameter that is no list of sheets (a long text, one sheet with everything) is shortened too, not the finished JSON.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Static)]
    [Trait("Finding", "H12")]
    public void A_long_parameter_without_entries_is_shortened_itself()
    {
        var error = new ConcurrencyConflictException(
            ErrorCodes.DocumentSubmitted, "x",
            new Dictionary<string, object?> { ["messageKey"] = "k", ["reason"] = new string('a', 3000), ["count"] = "7" });

        var stored = JobRetryPolicy.FailureText(error, "c-1");

        Assert.True(stored.Length <= IJobProgressStore.MaxErrorLength, stored.Length.ToString(CultureInfo.InvariantCulture));
        Assert.True(JobProgressMessageCodec.TryDecode(stored, out var envelope), stored[^60..]);
        Assert.Equal("7", envelope.Params!["count"]);
        Assert.StartsWith("aaaa", envelope.Params["reason"], StringComparison.Ordinal);
    }

    private static Dictionary<string, LocalizedText> Names(int sheets = Sheets)
    {
        return Enumerable.Range(1, sheets).ToDictionary(
            i => $"SHEET{i:00}",
            i => new LocalizedText(new Dictionary<string, string>
            {
                ["en"] = $"Emissions of the plant number {i:00}",
                ["ru"] = $"Выбросы установки номер {i:00}",
                ["kz"] = $"{i:00} нөмірлі қондырғының шығарындылары",
            }),
            StringComparer.Ordinal);
    }

    /// <summary>The refusal of a move to another version: twenty sheets with six approved months each.</summary>
    internal static ConcurrencyConflictException LockedMonths(int sheets = Sheets)
    {
        var names = Names(sheets);
        var months = names.Keys
            .SelectMany(code => Enumerable.Range(1, 12).Where(m => m % 2 == 1).Select(m => (code, 202600 + m)))
            .ToList();
        return new ConcurrencyConflictException(
            ErrorCodes.DocumentSubmitted,
            "The move would change values that approved months show.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.migrateLockedMonths",
                ["months"] = DependentMonthsRule.Describe(months),
                ["sheetMonths"] = DependentMonthsRule.Describe(months, names),
            });
    }
}
