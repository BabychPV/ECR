// tests/Ecr.Application.Tests/Workflow/OutOfDateRecordTests.cs
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>What an approver knew fits the column: whole entries, the total always there, nothing hidden is named.</summary>
[Trait("Requirement", "fx-approve-outdated")]
public sealed class OutOfDateRecordTests
{
    private static readonly DateTime At = new(2026, 12, 25, 1, 2, 3, DateTimeKind.Utc);

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void A_long_list_keeps_whole_entries_and_the_total(int sheets)
    {
        var text = OutOfDateRecord.Write(Facts(sheets, hidden: 3));

        Assert.True(text.Length <= OutOfDateRecord.MaxLength, $"{text.Length}");
        var record = Parse(text);
        Assert.Equal(sheets + 1, record.GetProperty("n").GetInt32());
        Assert.Equal(3, record.GetProperty("h").GetInt32());
        var kept = record.GetProperty("s").GetArrayLength();
        Assert.True(sheets == 1 ? kept == 2 : kept is > 0 and < 50, $"{kept}");
        Assert.Equal(1, record.GetProperty("s")[0].GetProperty("i").GetInt32());
    }

    [Fact]
    public void A_name_longer_than_the_column_leaves_the_total()
    {
        var facts = Facts(1, hidden: 0);
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = new('x', 2000) });
        var record = Parse(OutOfDateRecord.Write(facts with { Changes = [facts.Changes[0] with { SheetName = name }] }));

        Assert.Equal((2, 0), (record.GetProperty("n").GetInt32(), record.GetProperty("s").GetArrayLength()));
    }

    [Fact]
    public void A_reader_with_fewer_rights_gets_a_number_instead_of_a_name()
    {
        var record = Parse(OutOfDateRecord.ForReader(OutOfDateRecord.Write(Facts(2, hidden: 1)), (id, _) => id == 2, (_, _) => true)!);

        Assert.Equal((1, 3), (record.GetProperty("n").GetInt32(), record.GetProperty("h").GetInt32()));
        Assert.Equal(2, Assert.Single(record.GetProperty("s").EnumerateArray()).GetProperty("i").GetInt32());
    }

    [Fact]
    public void Of_a_sheet_seen_in_part_the_reader_gets_no_person_and_no_time()
    {
        var facts = Facts(2, hidden: 0) with { Registries = [new OutOfDateRegistry("FUEL", Name("Fuels"), At)] };
        var record = Parse(OutOfDateRecord.ForReader(OutOfDateRecord.Write(facts), (_, _) => true, (id, _) => id == 2)!);

        Assert.Equal((4, 0), (record.GetProperty("n").GetInt32(), record.GetProperty("h").GetInt32()));
        Assert.Equal(
            [(2, true, true), (900, false, false), (0, true, false), (1, false, false)],
            record.GetProperty("s").EnumerateArray().Select(e => (e.GetProperty("i").GetInt32(), e.TryGetProperty("at", out _), e.TryGetProperty("by", out _))));
    }

    [Fact]
    public void The_month_of_the_change_is_asked_too_and_an_unknown_one_as_unknown()
    {
        var facts = Facts(3, hidden: 0);
        var months = new int?[] { 202601, 202602, null };
        facts = facts with { Changes = [.. facts.Changes.Select((c, i) => c with { PeriodKey = months[i] })] };
        var record = Parse(OutOfDateRecord.ForReader(OutOfDateRecord.Write(facts), (_, _) => true, (_, month) => month == 202602)!);

        Assert.Equal(
            [2],
            record.GetProperty("s").EnumerateArray().Where(e => e.TryGetProperty("at", out _) || e.TryGetProperty("by", out _)).Select(e => e.GetProperty("i").GetInt32()));
    }

    /// <summary>The reader sees the sheets in February, the month of the approval, and the second one also in January: only there the month is told.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "fx-old-number-of-other-month")]
    public void The_month_of_a_change_is_told_only_to_a_reader_who_sees_the_sheet_in_it(bool withTime)
    {
        var facts = Facts(2, hidden: 0);
        facts = facts with { Changes = [.. facts.Changes.Select(c => withTime ? c : c with { ChangedAt = null, ChangedBy = null })] };
        var text = OutOfDateRecord.ForReader(
            OutOfDateRecord.Write(facts), (id, month) => month is null or 202602 || id == 2, (id, _) => id == 2)!;

        Assert.Equal(
            [(2, true, withTime), (900, false, false), (1, false, false)],
            Parse(text).GetProperty("s").EnumerateArray()
                .Select(e => (e.GetProperty("i").GetInt32(), e.TryGetProperty("m", out _), e.TryGetProperty("at", out _))));
        Assert.Equal((3, 0), (Parse(text).GetProperty("n").GetInt32(), Parse(text).GetProperty("h").GetInt32()));
    }

    [Fact]
    public void A_registry_is_named_to_every_reader()
    {
        var facts = Facts(1, hidden: 0) with { Registries = [new OutOfDateRegistry("FUEL", Name("Fuels"), At)] };
        var record = Parse(OutOfDateRecord.ForReader(OutOfDateRecord.Write(facts), (_, _) => false, (_, _) => false)!);

        Assert.Equal((1, 2), (record.GetProperty("n").GetInt32(), record.GetProperty("h").GetInt32()));
        var entry = Assert.Single(record.GetProperty("s").EnumerateArray());
        Assert.Equal(("FUEL", OutOfDateRecord.Registry), (entry.GetProperty("s").GetString(), entry.GetProperty("w").GetString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("numbers of unit 4 are wrong")]
    [InlineData("outOfDate=soon")]
    [InlineData("outOfDate={not json")]
    [InlineData("outOfDate={}")]
    public void The_text_of_a_person_comes_back_as_it_is(string? reason)
        => Assert.Equal(reason, OutOfDateRecord.ForReader(reason, (_, _) => false, (_, _) => false));

    private static OutOfDateFacts Facts(int sheets, int hidden)
        => new(
            "hash", OutOfDateFacts.Changed, At,
            [.. Enumerable.Range(1, sheets).Select(i => new OutOfDateChange(i, $"S{i}", Name($"Sheet {i}"), 202601, At, "Person", "UserEdit"))],
            [new OutOfDateSource(900, "SRC", Name("Source"), NeverCalculated: false)], [], hidden);

    private static LocalizedText Name(string name) => new(new Dictionary<string, string> { ["en"] = name });

    private static JsonElement Parse(string text)
    {
        Assert.StartsWith("outOfDate={", text, StringComparison.Ordinal);
        return JsonDocument.Parse(text["outOfDate=".Length..]).RootElement;
    }
}
