// tests/Ecr.Api.Tests/CellSourceOverrideHttpFlowTests.TwoProcesses.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Two API processes on one database. The list of bindings lives in the memory of each for a short time: a cell bound in one is an ordinary
/// cell in the other until then, and a number typed there carries no mark of a manual value.
/// </summary>
public sealed partial class CellSourceOverrideHttpFlowTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task A_number_typed_in_a_process_that_does_not_know_the_new_binding_yet_stays()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone);
        var periodKey = (today.Year * 100) + today.Month;
        var from = TimeZoneInfo.ConvertTimeToUtc(new DateTime(today.Year, today.Month, 1), SiteZone);
        var document = await builder.BuildAsync(periodKey, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Mixed, monthColumns: 12);
        await builder.OpenPeriodAsync(document);
        await using var db = builder.CreateContext();
        var column = await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == document.MonthColumnDefIds[today.Month - 1]);
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey && r.TableInstanceId == document.TableInstanceId)
            .OrderBy(r => r.Ordinal)
            .Select(r => r.RowKeyValue)
            .ToListAsync();

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = new DataSource(EcrCode.Create($"PIB{tag}"), Name("D-603"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"PibEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var map = EntityFieldMap.ToColumn(entity.Id, $"Flare_{tag}", column.Id);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
        var s = new Scenario(builder, document, periodKey, column.Id, column.Code, rows, []);
        var writer = await NewUserAsync(s, GrantLevel.Write);

        using var first = new EcrApiFactory(sql);
        using var second = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(5));
        using var client = await SignInAsync(second, writer);
        await SliceAsync(second, client, s);

        // The other process binds both cells, and the first numbers of the source come.
        var author = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var bound = rows.ConvertAll(row => CellSourceBinding.Create(
            map.Id, document.TableDefId, column.Id, row, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
            allowManualOverride: true, author, DateTime.UtcNow));
        db.CellSourceBindings.AddRange(bound);
        await db.SaveChangesAsync();
        await CollectAsync(0);
        Assert.Equal(5m, await StoredAsync(s, rows[0]));

        await ExpectAsync(
            second, HttpStatusCode.OK, PatchAsync(client, s, rows[0], "7", null, await VersionAsync(client, s, rows[0])));
        Assert.Equal(7m, await StoredAsync(s, rows[0]));

        await CollectAsync(5);
        Assert.Equal(10m, await StoredAsync(s, rows[1]));
        Assert.Equal(7m, await StoredAsync(s, rows[0]));
        Assert.Equal((CellOverrideSourceKind.Pi, (int?)bound[0].Id), await MarkAsync(s, rows[0]));

        // Five points more, one each, and the job of the collection.
        async Task CollectAsync(int start)
        {
            var points = Enumerable.Range(start, 5)
                .Select(n => new SourceDataPoint(map.SourceField, from.AddSeconds(n + 1), 1m, null, null, "Good"))
                .ToList();
            await using var own = builder.CreateContext();
            var store = new CollectionStore(own, new TestClock(DateTime.UtcNow));
            var run = await store.StartRunAsync(entity.Id, from, from.AddMinutes(1), false, null, CancellationToken.None);
            await store.UpsertRawPointsAsync(run, entity.Id, points, CancellationToken.None);

            await using var scope = first.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
                new MaterializeTask(
                    entity.Id, document.ProjectId, document.DocumentId, document.TableInstanceId, periodKey, from, from.AddDays(1)),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
        }
    }
}
