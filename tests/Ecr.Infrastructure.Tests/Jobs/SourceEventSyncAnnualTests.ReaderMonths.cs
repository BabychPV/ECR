// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncAnnualTests.ReaderMonths.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-common-column-freshness: the sync removes a row of a year sheet, whose values belonged to all the months.</summary>
public sealed partial class SourceEventSyncAnnualTests
{
    /// <summary>The event is gone in the source: March was calculated with the volume of its row and is out of date now.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task A_removed_event_row_marks_the_months_that_read_its_values()
    {
        const int march = 202603;
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("FEB", Feb, 1m), Ev("MAY", May, 1m));
        await RunAsync(stand, source);

        await using var db = sql.CreateContext();
        var version = await db.SheetDefs.Where(s => s.Id == stand.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(version).Returns(true);
        await AddInstanceAsync(stand, march);
        await AddCalculatedReaderAsync(stand, march);
        try
        {
            await SetLayoutAsync(version, TemplateLayout.YearWithMonthColumns);
            source.Result = new SourceEventResult([Ev("MAY", May, 1m)], false, null);
            await RunAsync(stand, source, layouts: layouts);
        }
        finally
        {
            await SetLayoutAsync(version, TemplateLayout.PerMonthCopies);
        }

        Assert.Equal(["EF-MAY"], await RowKeysAsync(stand));
        Assert.Equal(
            [march],
            await db.Database.SqlQuery<int>(
                    $"""
                     SELECT PeriodKey AS Value FROM aud.RowChange
                      WHERE DocumentId = {stand.DocumentId} AND Origin = {CellChangeOrigins.ReadByOtherMonth}
                     """)
                .ToListAsync());
    }

    private async Task SetLayoutAsync(int templateVersionId, TemplateLayout layout)
    {
        await using var db = sql.CreateContext();
        await db.TemplateVersions.Where(v => v.Id == templateVersionId).ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, layout));
    }

    /// <summary>A script that reads the volume of the events, and a finished calculation of the month.</summary>
    private async Task AddCalculatedReaderAsync(Stand stand, int periodKey)
    {
        await using var db = sql.CreateContext();
        var volume = await db.ColumnDefs.Where(c => c.Id == stand.VolumeColumn).Select(c => c.Code).SingleAsync();
        var methodology = new Methodology(EcrCode.Create($"EV_{Guid.NewGuid():N}"[..20]), Name("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.Publish(2, "reader months", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        db.CalculationBindings.Add(new CalculationBinding(stand.TableDefId, stand.VolumeColumn, methodology.Id, "OUT", "{}"));
        var run = new CalculationRun(stand.ProjectId, periodKey, triggeredByUserId: null, Now.AddDays(-1), stand.DocumentId);
        run.Complete("Succeeded", Now.AddDays(-1), profileJson: null, errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, volume, otherMonths: false));
        await db.SaveChangesAsync();
    }
}
