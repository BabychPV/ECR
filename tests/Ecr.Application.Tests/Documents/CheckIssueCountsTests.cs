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
            ],
            SheetOfTable);

        Assert.Equal(
            new List<CheckSheetCount> { new(0, 1, 0, 0, 0), new(3, 1, 2, 0, 0), new(4, 1, 3, 0, 3) }, counts.Sheets);
        Assert.Equal(new List<CheckEmptyRequiredRow> { new(41, "R1", 0), new(41, "R2", 1) }, counts.EmptyRequired);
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

        var saved = CheckIssueCounts.Of(messages, SheetOfTable).AppendTo(json);

        using var parsed = JsonDocument.Parse(saved);
        Assert.Equal(findings + 2, parsed.RootElement.GetArrayLength());
        var rows = parsed.RootElement[findings].GetRawText();
        Assert.Equal(rows.Length, parsed.RootElement[findings + 1].GetProperty("IssueCounts").GetProperty("rows").GetInt32());
        Assert.Equal(json, CheckIssueCounts.Strip(saved));
        Assert.Equal(json, CheckIssueCounts.Strip(json));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Counts_that_do_not_fit_the_end_of_the_text_are_not_saved()
    {
        var tables = Enumerable.Range(1, 400).ToDictionary(t => t);
        var messages = tables.Keys.Select(t => Finding("CAP", t, "R1")).ToList();
        var json = JsonSerializer.Serialize(messages);

        Assert.Equal(json, CheckIssueCounts.Of(messages, tables).AppendTo(json));
    }

    private static ValidationMessage Finding(string rule, int table, string? row, ValidationSeverity severity = ValidationSeverity.Error)
        => new(severity, rule, "synthetic", table, row, null, false);
}
