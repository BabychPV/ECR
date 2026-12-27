// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.Quarters.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A project of quarters with a template of the year layout. Every quarter keeps its own copy of the document, whatever the layout (F245), so nothing is
/// kept in the first quarter for the others.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// The job of an edit of the second period is lost. In a project of quarters the second quarter is out of date; in a project of months the number is
    /// one of the year and January, which keeps it, is.
    /// </summary>
    /// <param name="kind">Periods of the project.</param>
    /// <param name="expected">The period that is out of date.</param>
    [Theory]
    [Trait("Finding", "C06")]
    [InlineData(PeriodKind.Quarterly, Feb)]
    [InlineData(PeriodKind.Monthly, Jan)]
    public async Task A_lost_job_marks_the_quarter_that_was_edited(PeriodKind kind, int expected)
    {
        var s = await ArrangeAsync(calculated: []);
        await BindAsync(s, 0);
        await AddFormulaAsync(s, s.Common, s.Doc.ColumnDefIds[2], 0, null);
        await SetPeriodsAsync(s, kind);

        await LoseAsync(s, new FormulaRecalculationRequest(0, Feb, [new DirtyCell(1, s.Common, PeriodKey: Feb)], s.Doc.DocumentId));

        Assert.Equal([expected], await OutOfDateAsync(s));
    }

    /// <summary>The first quarter is edited: the methodologies of the other quarters read their own copy and are not out of date.</summary>
    /// <param name="kind">Periods of the project.</param>
    /// <param name="marked">Whether the later periods are out of date.</param>
    [Theory]
    [Trait("Finding", "C06")]
    [InlineData(PeriodKind.Quarterly, false)]
    [InlineData(PeriodKind.Monthly, true)]
    public async Task An_edit_of_a_quarter_marks_no_other_quarter(PeriodKind kind, bool marked)
    {
        var s = await ArrangeAsync();
        await SetPeriodsAsync(s, kind);

        await EditAsync(s, s.Common);

        Assert.Equal(marked ? LaterMonths : None, await MarkedAsync(s));
    }

    /// <summary>
    /// The formulas of an edit of the first quarter wrote a column of the first or, through an offset, of the third one: only the quarter that holds the
    /// number and was not edited is out of date.
    /// </summary>
    /// <param name="written">Quarter whose copy was written.</param>
    /// <param name="expected">Quarters out of date.</param>
    [Theory]
    [Trait("Finding", "C06")]
    [InlineData(Jan, new int[0])]
    [InlineData(Mar, new[] { Mar })]
    public async Task What_the_formulas_of_an_edit_of_a_quarter_wrote_marks_the_quarter_that_holds_it(int written, int[] expected)
    {
        var s = await ArrangeAsync();
        await SetPeriodsAsync(s, PeriodKind.Quarterly);

        await using (var db = s.Builder.CreateContext())
        {
            var marks = Marks(db, s, metadata: await MetadataAsync(s));
            using var edit = marks.FollowFormulas([Jan]);
            await using var transaction = await db.Database.BeginTransactionAsync();
            await new AuditWriter(db, readerMonths: marks).WriteCellChangesAsync(
                [Change(s, s.Common, CellChangeOrigins.Recalculation, EditAt, period: written)], CancellationToken.None);
            await transaction.CommitAsync();
        }

        Assert.Equal(expected, await MarkedAsync(s));
    }

    private static async Task SetPeriodsAsync(Scenario s, PeriodKind kind)
    {
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Projects.Where(p => p.Id == s.Doc.ProjectId).ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind)));
    }
}
