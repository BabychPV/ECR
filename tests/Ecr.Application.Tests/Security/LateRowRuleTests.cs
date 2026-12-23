using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>R4: which rows are later than an approval (<see cref="LateRowRule"/>).</summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
public sealed class LateRowRuleTests
{
    private const int Sheet = 10;
    private const int OtherSheet = 20;
    private const int Jan = 202601;
    private const int Feb = 202602;
    private const long Mark = 500;

    [Theory]
    [InlineData(499L, false)]
    [InlineData(500L, false)] // the mark itself is taken from the sequence: no row has it
    [InlineData(501L, true)]
    public void Row_with_an_id_above_the_mark_is_late(long rowId, bool late)
        => Assert.Equal(late, LateRowRule.IsLate(Approved(Feb), Row(rowId)));

    /// <summary>
    /// A row of the template belongs to every month whatever its id: a version migration may have given it a new one. A row from a permit
    /// is a row like any other: the month was approved without it.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Row_of_the_template_is_never_late(bool ofTemplate, bool late)
    {
        var row = Row(501) with { IsTemplateRow = ofTemplate };

        Assert.Equal(late, LateRowRule.IsLate(Approved(Feb), row));
        Assert.Equal(late ? [(Sheet, Feb)] : [], LateRowRule.OlderApprovals([Approved(Feb)], row));
    }

    [Fact]
    public void Without_a_mark_nothing_is_late()
        => Assert.False(LateRowRule.IsLate(Approved(Feb, mark: null), Row(501)));

    [Theory]
    [InlineData(400L, false)] // the month had the row; only the first month of the year got it again later
    [InlineData(500L, false)]
    [InlineData(502L, true)]  // an old update wrote the mirror after the approval
    public void Mirror_of_the_month_older_than_the_mark_belongs_to_the_approval(long mirrorId, bool late)
        => Assert.Equal(late, LateRowRule.IsLate(Approved(Feb), Row(501, (Feb, mirrorId))));

    [Fact]
    public void Mirror_of_another_month_does_not_count()
        => Assert.True(LateRowRule.IsLate(Approved(Feb), Row(501, (Jan + 2, 400))));

    /// <summary>A restored row has a NEW id (the version migration gives it one or refuses): the id is all the rule can see.</summary>
    [Theory]
    [InlineData(Jan)]
    [InlineData(Feb)]
    public void Restored_row_with_its_new_id_is_late(int month)
        => Assert.True(LateRowRule.IsLate(Approved(month), Row(900)));

    [Theory]
    [InlineData(499L, false)]
    [InlineData(501L, true)]
    public void First_month_of_the_year_holds_the_row_itself_and_not_a_mirror(long rowId, bool late)
        => Assert.Equal(late, LateRowRule.IsLate(Approved(Jan), Row(rowId)));

    [Theory]
    [InlineData(DocumentStatus.Draft)]
    [InlineData(DocumentStatus.Submitted)]
    [InlineData(DocumentStatus.Rejected)]
    public void Only_an_approved_month_has_late_rows(DocumentStatus status)
        => Assert.False(LateRowRule.IsLate(Approved(Feb) with { Status = status }, Row(501)));

    [Fact]
    public void Version_without_approval_has_no_late_rows_although_an_old_state_says_approved()
        => Assert.False(LateRowRule.IsLate(Approved(Feb) with { Workflow = WorkflowMode.None }, Row(501)));

    /// <summary>A copy has rows of its own and no mirrors: the id of the row itself against the approval of its own copy.</summary>
    [Theory]
    [InlineData(499L, false)]
    [InlineData(501L, true)]
    public void Row_of_a_sheet_copy_is_compared_with_the_approval_of_its_copy(long rowId, bool late)
    {
        var row = Row(rowId) with { SheetCopyId = 7 };
        var approvals = new[] { Approved(Feb) with { SheetCopyId = 7 }, Approved(Jan), Approved(Jan) with { SheetCopyId = 8 } };

        Assert.Equal(late, LateRowRule.IsLate(approvals[0], row));
        Assert.Equal(late ? [(Sheet, Feb)] : [], LateRowRule.OlderApprovals(approvals, row));
    }

    [Fact]
    public void Every_approval_is_compared_with_its_own_mark()
    {
        var older = LateRowRule.OlderApprovals(
            [
                Approved(Jan, mark: 600), Approved(Feb, mark: 500),
                Approved(Jan, mark: 500, sheet: OtherSheet), Approved(Feb, mark: 600, sheet: OtherSheet),
            ],
            Row(550));

        Assert.Equal([(Sheet, Feb), (OtherSheet, Jan)], older.Order());
    }

    /// <summary>Another sheet protects the row as long as ONE of its copies was approved with it.</summary>
    [Theory]
    [InlineData(500L, true)]
    [InlineData(600L, false)]
    public void Another_sheet_is_older_only_when_all_its_copies_are(long markOfTheCopy, bool older)
    {
        var approvals = new[]
        {
            Approved(Feb, mark: 500, sheet: OtherSheet),
            Approved(Feb, mark: markOfTheCopy, sheet: OtherSheet) with { SheetCopyId = 7 },
        };

        Assert.Equal(older, LateRowRule.OlderApprovals(approvals, Row(550)).Contains((OtherSheet, Feb)));
    }

    /// <summary>A copy that is only a draft approves nothing, so it neither protects the row nor lifts the protection.</summary>
    [Fact]
    public void Copy_that_is_not_approved_does_not_count()
    {
        var approvals = new[]
        {
            Approved(Feb, sheet: OtherSheet),
            Approved(Feb, sheet: OtherSheet) with { SheetCopyId = 7, Status = DocumentStatus.Draft, RowMark = null },
        };

        Assert.Equal([(OtherSheet, Feb)], LateRowRule.OlderApprovals(approvals, Row(550)));
    }

    /// <summary>The own sheet is asked by the row's own copy only: the approval of a copy says nothing about the original.</summary>
    [Fact]
    public void Approval_of_another_copy_of_the_own_sheet_does_not_count()
    {
        var approvals = new[] { Approved(Feb, mark: 600), Approved(Feb, mark: 500) with { SheetCopyId = 7 } };

        Assert.Empty(LateRowRule.OlderApprovals(approvals, Row(550)));
    }

    private static SheetMonthApproval Approved(int month, long? mark = Mark, int sheet = Sheet)
        => new(sheet, null, month, DocumentStatus.Approved, WorkflowMode.SubmitApprove, mark);

    private static RowOfYear Row(long id, params (int Month, long Id)[] mirrors)
        => new(Sheet, null, id, mirrors.ToDictionary(m => m.Month, m => m.Id));
}
