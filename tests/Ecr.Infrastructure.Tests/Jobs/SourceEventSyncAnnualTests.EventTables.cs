using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F337: which tables of a year document hold other rows in every month, and where those rows are.</summary>
public sealed partial class SourceEventSyncAnnualTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F337")]
    public async Task A_table_with_an_event_map_is_found_with_its_instances_of_the_year()
    {
        await using var stand = await ArrangeAsync();
        await AddInstanceAsync(stand, 202603);
        await AddInstanceAsync(stand, 202701);
        await using var db = sql.CreateContext();
        var version = await db.SheetDefs.Where(s => s.Id == stand.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        var table = new TemplateBuilder { TemplateVersionId = version, NextId = stand.TableDefId - 1 };
        var events = table.Table(table.Sheet("PLANT"), "EVENTS", TableRowMode.Dynamic, TableLayoutKind.Static);
        var manual = table.Table(table.Sheet("OTHER"), "MANUAL", TableRowMode.Dynamic, TableLayoutKind.Static);
        var snapshot = table.Build() with { YearLayout = true };
        Assert.Equal(stand.TableDefId, events.Id);
        var reader = new MonthlyEventTablesReader(db);

        var found = await reader.ReadAsync(stand.DocumentId, snapshot, 2026, default);

        Assert.Equal(stand.TableDefId, Assert.Single(found.TableDefIds));
        Assert.DoesNotContain(manual.Id, found.TableDefIds);
        Assert.Equal([202601, 202603], found.Months.Select(m => m.PeriodKey));
        Assert.Equal(stand.InstanceId, found.Months[0].TableInstanceId);
        Assert.All(found.Months, m => Assert.Equal((stand.TableDefId, stand.TableDefId, version), (m.TableDefId, m.InstanceTableDefId, m.TemplateVersionId)));

        // A paused map: the events it wrote are still in their months.
        await ExecuteAsync($"UPDATE ext.SourceEventMap SET IsActive = 0 WHERE Id = {stand.MapId}");
        Assert.Equal(stand.TableDefId, Assert.Single((await reader.ReadAsync(stand.DocumentId, snapshot, 2026, default)).TableDefIds));

        // A document with a copy for every month has its months already, and a document of quarters has no months.
        Assert.Empty((await reader.ReadAsync(stand.DocumentId, snapshot with { YearLayout = false }, 2026, default)).TableDefIds);
        await ExecuteAsync($"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Quarterly} WHERE Id = {stand.ProjectId}");
        Assert.Empty((await reader.ReadAsync(stand.DocumentId, snapshot, 2026, default)).TableDefIds);
    }
}
