using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class BindingMonthStoreCostTests
{
    /// <summary>
    /// The submission target is read at every opening of a sheet. Whether the sheet was calculated in a month depends on the runs of its own
    /// document and of the whole project, so the other documents of the project, each with its own run in every month, are not read.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-submit-never-calculated")]
    public async Task Other_documents_of_the_project_do_not_make_the_submission_calendar_dearer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var own = await builder.BuildAsync(ct: CancellationToken.None);
        var year = own.PeriodKey.Value / 100 * 100;
        for (var month = 1; month <= 12; month++)
        {
            await builder.AddPeriodAsync(own, new PeriodKey(year + month));
        }

        await using (var db = builder.CreateContext())
        {
            var methodology = new Methodology(EcrCode.Create($"SC_{own.TableDefId}"), LocalizedText.FromJson("""{"en":"Calendar"}"""));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(own.TableDefId, own.ColumnDefIds[1], methodology.Id, "OUT_A", "{}"));
            await db.SaveChangesAsync();
        }

        await CurrentRunAsync(builder, own, year + 1);
        try
        {
            await OtherYearsAsync(own, 100);
            var few = await CalendarAsync(own, year);
            await OtherYearsAsync(own, 1_900);
            var many = await CalendarAsync(own, year);

            output.WriteLine($"100 other documents: {few.Commands} commands, {few.Pages} pages ({few.Detail})");
            output.WriteLine($"2,000 other documents: {many.Commands} commands, {many.Pages} pages ({many.Detail})");
            Assert.True(few.Pages > 0, "the pages were not seen");
            Assert.Equal(few.Commands, many.Commands);
            Assert.True(
                many.Pages <= few.Pages + (2 * DeeperIndexes),
                $"100 other documents: {few.Pages} pages, 2,000: {many.Pages} pages\n{few.Detail}\n{many.Detail}");
        }
        finally
        {
            await RemoveYearsAsync(own);
        }
    }

    /// <summary>The calendar of the sheet: only the first month was calculated.</summary>
    private Task<(int Commands, long Pages, string Detail)> CalendarAsync(TestDocument own, int year)
        => PagesAsync(async db =>
        {
            var calendar = await new WorkflowStore(db).GetSubmissionCalendarAsync(
                own.DocumentId, own.SheetDefId, new DateTime(2026, 1, 10, 9, 0, 0, DateTimeKind.Utc), CancellationToken.None);
            Assert.Equal(
                Enumerable.Range(1, 12).Select(month => (year + month, month > 1)),
                calendar!.Periods.Select(p => (p.PeriodKey, p.NeverCalculated)).Order());
        });
}
