// tests/Ecr.Api.Tests/CellSourceOverrideHttpFlowTests.TwoProcesses.cs
using System.Net;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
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
        var (s, map, bound, writer) = await BoundCellsAsync();
        using var first = new EcrApiFactory(sql);
        using var second = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(5));
        using var client = await SignInAsync(second, writer);
        await SliceAsync(second, client, s);

        // The other process binds both cells, and the first numbers of the source come.
        await BindAsync(s, bound);
        await CollectAsync(first.Services, s, map, 0);
        Assert.Equal(5m, await StoredAsync(s, s.RowKeys[0]));

        await ExpectAsync(
            second, HttpStatusCode.OK, PatchAsync(client, s, s.RowKeys[0], "7", null, await VersionAsync(client, s, s.RowKeys[0])));
        Assert.Equal(7m, await StoredAsync(s, s.RowKeys[0]));

        await CollectAsync(first.Services, s, map, 5);
        Assert.Equal(10m, await StoredAsync(s, s.RowKeys[1]));
        Assert.Equal(7m, await StoredAsync(s, s.RowKeys[0]));
        Assert.Equal((CellOverrideSourceKind.Pi, (int?)bound[0].Id), await MarkAsync(s, s.RowKeys[0]));
    }

    /// <summary>
    /// The look at the numbers of people reads the journal of the documents. A cell given back to the source has none any more: without that every
    /// fold of the next 30 days would read them again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task A_cell_given_back_to_the_source_is_not_looked_at_again_by_every_fold()
    {
        var (s, map, bound, writer) = await BoundCellsAsync();
        using var first = new EcrApiFactory(sql);
        using var second = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(5));
        using var late = await SignInAsync(second, writer);
        await SliceAsync(second, late, s);
        await BindAsync(s, bound);
        await CollectAsync(first.Services, s, map, 0);

        // Typed over with a mark, then back to the source.
        var corrector = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission);
        using var client = await SignInAsync(first, corrector);
        await ExpectAsync(
            first, HttpStatusCode.OK, PatchAsync(client, s, s.RowKeys[0], "7", "checked by hand", await VersionAsync(client, s, s.RowKeys[0])));
        await ExpectAsync(
            first, HttpStatusCode.OK, PatchAsync(client, s, s.RowKeys[0], null, null, await VersionAsync(client, s, s.RowKeys[0])));
        Assert.Null(await MarkAsync(s, s.RowKeys[0]));
        Assert.Equal(CellChangeOrigins.SourceRestored, (await LastChangeAsync(s, s.RowKeys[0])).Origin);

        var looks = Substitute.For<IFieldMapConversionStore>();
        using var watched = first.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton(looks)));
        await CollectAsync(watched.Services, s, map, 5);
        Assert.Equal(10m, await StoredAsync(s, s.RowKeys[0]));
        Assert.Empty(looks.ReceivedCalls());

        // The same fold does look when a number without a mark is there.
        await ExpectAsync(
            second, HttpStatusCode.OK, PatchAsync(late, s, s.RowKeys[1], "9", null, await VersionAsync(late, s, s.RowKeys[1])));
        await CollectAsync(watched.Services, s, map, 10);
        Assert.Single(looks.ReceivedCalls());
    }

    /// <summary>A document of this month, a field of a source and the bindings of its two cells, not saved yet; a person who may write.</summary>
    private async Task<(Scenario Scenario, EntityFieldMap Map, List<CellSourceBinding> Bindings, string Writer)> BoundCellsAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone);
        var periodKey = (today.Year * 100) + today.Month;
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
        var scenario = new Scenario(builder, document, periodKey, column.Id, column.Code, rows, []);
        var writer = await NewUserAsync(scenario, GrantLevel.Write);

        var author = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var bound = rows.ConvertAll(row => CellSourceBinding.Create(
            map.Id, document.TableDefId, column.Id, row, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
            allowManualOverride: true, author, DateTime.UtcNow));

        return (scenario, map, bound, writer);
    }

    private static async Task BindAsync(Scenario s, List<CellSourceBinding> bound)
    {
        await using var db = s.Builder.CreateContext();
        db.CellSourceBindings.AddRange(bound);
        await db.SaveChangesAsync();
    }

    /// <summary>Five points more, one each, and the job of the collection.</summary>
    private static async Task CollectAsync(IServiceProvider services, Scenario s, EntityFieldMap map, int start)
    {
        var from = TimeZoneInfo.ConvertTimeToUtc(new DateTime(s.PeriodKey / 100, s.PeriodKey % 100, 1), SiteZone);
        var points = Enumerable.Range(start, 5)
            .Select(n => new SourceDataPoint(map.SourceField, from.AddSeconds(n + 1), 1m, null, null, "Good"))
            .ToList();
        await using var own = s.Builder.CreateContext();
        var store = new CollectionStore(own, new TestClock(DateTime.UtcNow));
        var run = await store.StartRunAsync(map.SourceEntityId, from, from.AddMinutes(1), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(run, map.SourceEntityId, points, CancellationToken.None);

        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                map.SourceEntityId, s.Document.ProjectId, s.Document.DocumentId, s.Document.TableInstanceId, s.PeriodKey, from, from.AddDays(1)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }
}
