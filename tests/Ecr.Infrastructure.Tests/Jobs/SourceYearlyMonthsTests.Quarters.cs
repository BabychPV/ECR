// tests/Ecr.Infrastructure.Tests/Jobs/SourceYearlyMonthsTests.Quarters.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F231: a project of quarters. The key of a period holds the number of the quarter (1-4), so the second quarter is April-June: an edit
/// there names these months and recalculates the second quarter of the readers, not other quarters.
/// </summary>
public sealed partial class SourceYearlyMonthsTests
{
    private static readonly int SecondQuarter = SourceDependencyWorld.Period(2);

    /// <summary>The months of an edit of the second quarter go with the job; a month of another quarter means "not known, the whole year".</summary>
    [Theory]
    [Trait("Finding", "F231")]
    [InlineData(5, "5")]
    [InlineData(6, "6")]
    [InlineData(2, null)]
    public async Task An_edit_of_the_second_quarter_names_only_its_own_months(int month, string? expected)
    {
        var world = new SourceDependencyWorld(Sql);
        var (linkId, _) = world.Link();
        var source = await QuarterSourceAsync();
        await world.BindingAsync(source.TemplateId, linkId);

        await using (var host = NewHost())
        {
            var jobs = Scheduler(host);
            await new SourceDocumentChangeHook(host.Db, jobs, Trigger(host.Db, jobs))
                .OnCellsEditedAsync(
                    new ChangedPeriodsDictionary
                    {
                        [source.DocumentId] = [SecondQuarter],
                        ChangedColumns = new Dictionary<int, IReadOnlySet<int>>
                        {
                            [SecondQuarter] = new HashSet<int> { source.MonthColumnDefIds[month - 1] },
                        },
                    },
                    CancellationToken.None);
        }

        Assert.Equal(expected, SourceMonthsOf(Assert.Single(await RecalculationRowsAsync(source)).Payload));
    }

    /// <summary>May and June changed in the source: of the four quarters of the reader only the second is calculated again.</summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task A_change_of_May_and_June_recalculates_only_the_second_quarter_of_the_reader()
    {
        var world = new SourceDependencyWorld(Sql);
        var (linkId, code) = world.Link();
        var source = await QuarterSourceAsync();
        var consumer = await world.DocumentAsync([1, 2, 3, 4], code);
        var bindingId = await world.BindingAsync(source.TemplateId, linkId);

        await using (var host = NewHost())
        {
            var completed = new ChangedPeriodsDictionary
            {
                [source.DocumentId] = [SecondQuarter],
                SourceMonths = new Dictionary<int, IReadOnlySet<int>> { [SecondQuarter] = new HashSet<int> { 5, 6 } },
            };
            await new SourceDocumentChangeHook(host.Db, Scheduler(host)).OnSucceededAsync(completed, 0, CancellationToken.None);
        }

        foreach (var parent in await ParentRowsAsync(bindingId))
        {
            await RunParentAsync(parent.Payload!);
        }

        var cascade = Assert.Single(await RecalculationRowsAsync(consumer));
        var periods = JsonDocument.Parse(cascade.Payload!).RootElement.GetProperty("cascadePeriods").EnumerateArray()
            .Select(e => e.GetInt32()).ToArray();
        Assert.Equal([SecondQuarter], periods);
    }

    /// <summary>A document of a project of quarters with the columns M1..M12 in the open second quarter.</summary>
    private async Task<TestDocument> QuarterSourceAsync()
    {
        var document = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(periodKey: SecondQuarter, monthColumns: 12);
        await using var db = Sql.CreateContext();
        await db.Projects.Where(p => p.Id == document.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        return document;
    }
}
