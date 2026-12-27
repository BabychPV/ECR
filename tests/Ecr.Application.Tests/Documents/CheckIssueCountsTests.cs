// tests/Ecr.Application.Tests/Documents/CheckIssueCountsTests.cs
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Validation;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>fx-doc-list-year-issue-counts: counts of a saved check by sheet, and how they are kept with its text.</summary>
public sealed class CheckIssueCountsTests
{
    private static readonly Dictionary<int, int> SheetOfTable = new() { [31] = 3, [32] = 3, [41] = 4 };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Counts_are_by_sheet_and_leave_out_what_is_not_an_issue()
    {
        var counts = CheckIssueCounts.Of(
            [
                Finding("CAP", 31, "R1"), Finding("CAP", 32, "R1", ValidationSeverity.Warning), Finding("CAP", 32, "R2", ValidationSeverity.Info),
                Finding(CheckIssueCounts.EmptyRequiredInputRule, 41, "R1", ValidationSeverity.Warning),
                Finding(CheckIssueCounts.EmptyRequiredCellRule, 41, "R1"),
                Finding(CheckIssueCounts.EmptyRequiredInputRule, 41, "R2", ValidationSeverity.Warning),
                Finding(CheckIssueCounts.EmptyRequiredInputRule, 41, row: null, ValidationSeverity.Warning),
                Finding("FORMULA-ERROR", 31, "R9"),
                Finding("ISSUES-OUTDATED", 0, null, ValidationSeverity.Info),
                Finding("ECR-SUB-4221", 0, null) with { MessageKey = "err.ECR-SUB-4221.ownRecalculationPending" },
                Finding("ECR-SUB-4221", 0, null) with { MessageKey = "err.ECR-SUB-4221.sourceMonthNotApproved" },
                Finding("ECR-SUB-4221", 0, null) with { MessageKey = "err.ECR-SUB-4221.sourceMonthNotApprovedHidden" },
                Finding("ECR-SUB-4221", 0, null) with { MessageKey = "err.ECR-SUB-4221.sourceDataChanged" },
            ],
            SheetOfTable);

        Assert.Equal(
            new List<CheckSheetCount> { new(0, 1, 0, 0, 0), new(3, 1, 2, 0, 0), new(4, 1, 3, 0, 3) }, counts.Sheets);
        Assert.Equal(new List<CheckEmptyRequiredRow> { new(41, "R1", 0), new(41, "R2", 1) }, counts.EmptyRequired);
    }

    /// <summary>F12: the line "and 37 more numbers are not listed" stands for 37 issues, not for one. A line without a readable number is one.</summary>
    [Theory]
    [InlineData("37", 37)]
    [InlineData("0", 1)]
    [InlineData("many", 1)]
    [InlineData(null, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Numbers_that_are_not_listed_are_counted(string? count, int expected)
    {
        var more = Finding(UnitLimitIssues.RuleCode, 31, row: null) with
        {
            MessageKey = ValidationMessageTemplates.UnitMore,
            Params = count is null ? null : new Dictionary<string, string> { ["count"] = count },
        };

        var counts = CheckIssueCounts.Of(
            [Finding(UnitLimitIssues.RuleCode, 31, "R1"), more, more with { TableDefId = 41, Severity = ValidationSeverity.Warning }], SheetOfTable);

        Assert.Equal(new List<CheckSheetCount> { new(3, 1 + expected, 0, 0, 0), new(4, 0, expected, 0, 0) }, counts.Sheets);
    }

    /// <summary>The list compares the note as text: its place and form at the start of the saved text are fixed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Note_about_the_source_is_at_the_start_of_the_text()
    {
        var counts = CheckIssueCounts.Of([], SheetOfTable) with { Source = new CheckSourceNote(2, "AB12", 77) };

        var saved = counts.AddTo("[]");

        Assert.StartsWith("[" + CheckIssueCounts.SavedStart + "\"src\":{\"n\":2,\"st\":\"AB12\",\"run\":77},", saved, StringComparison.Ordinal);
        Assert.Equal("[]", CheckIssueCounts.Strip(saved));
        Assert.StartsWith("[" + CheckIssueCounts.SavedStart, CheckIssueCounts.Of([], SheetOfTable).AddTo("[]"), StringComparison.Ordinal);
    }

    /// <summary>The refusal "the source has changed since" is an issue of the document: it is counted, and nothing about it stands in the note.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Finding_that_the_source_has_changed_is_counted_with_the_sheets()
    {
        var note = new CheckSourceNote(2, "AB12", 77);
        var counts = CheckIssueCounts.Of(
            [Finding("ECR-SUB-4221", 0, null) with { MessageKey = "err.ECR-SUB-4221.sourceDataChanged" }], SheetOfTable, note);

        Assert.Equal(1, Assert.Single(counts.Sheets).Errors);
        Assert.Equal(note, counts.Source);
    }

    /// <summary>
    /// A check made while a recalculation is awaited does not count what the recalculation will clear. If that recalculation fails, its
    /// number is too small and nothing would say so: such a check never gives the list an exact number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Check_made_while_a_recalculation_is_awaited_belongs_to_no_run()
    {
        var note = new CheckSourceNote(2, "AB12", 77);
        foreach (var gate in SheetMonthState.ShortLivedGateKeys)
        {
            var counts = CheckIssueCounts.Of(
                [
                    Finding("ECR-SUB-4221", 0, null) with { MessageKey = gate },
                    Finding("ECR-SUB-4221", 0, null) with { MessageKey = "err.ECR-SUB-4221.sourceDataChanged" },
                ],
                SheetOfTable,
                note);

            Assert.True(counts.Source == note with { RunId = CheckSourceNote.Awaited }, $"{gate}: {counts.Source}");
        }

        Assert.Equal(note, CheckIssueCounts.Of([Finding("CAP", 31, "R1")], SheetOfTable, note).Source);
        Assert.Null(CheckIssueCounts.Of([], SheetOfTable).Source);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Text_comes_back_as_it_was_and_stays_a_json_array(int findings)
    {
        // A value that looks like the marker cannot be taken for it: its quotes are escaped.
        var messages = Enumerable.Range(1, findings)
            .Select(i => Finding(CheckIssueCounts.EmptyRequiredCellRule, 41, CheckIssueCounts.RowsMarker + i)).ToList();
        var json = JsonSerializer.Serialize(messages);

        var saved = CheckIssueCounts.Of(messages, SheetOfTable).AddTo(json);

        using var parsed = JsonDocument.Parse(saved);
        Assert.Equal(findings + 2, parsed.RootElement.GetArrayLength());
        var rows = parsed.RootElement[1].GetRawText();
        Assert.Equal(rows.Length, parsed.RootElement[0].GetProperty("IssueCounts").GetProperty("rows").GetInt32());
        Assert.Equal(json, CheckIssueCounts.Strip(saved));
        Assert.Equal(json, CheckIssueCounts.Strip(json));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Counts_that_do_not_fit_the_start_of_the_text_are_not_saved()
    {
        var tables = Enumerable.Range(1, 400).ToDictionary(t => t);
        var messages = tables.Keys.Select(t => Finding("CAP", t, "R1")).ToList();
        var json = JsonSerializer.Serialize(messages);

        Assert.Equal(json, CheckIssueCounts.Of(messages, tables).AddTo(json));
    }

    private static ValidationMessage Finding(string rule, int table, string? row, ValidationSeverity severity = ValidationSeverity.Error)
        => new(severity, rule, "synthetic", table, row, null, false);
}
