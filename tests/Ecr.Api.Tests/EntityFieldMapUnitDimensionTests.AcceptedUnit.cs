// tests/Ecr.Api.Tests/EntityFieldMapUnitDimensionTests.AcceptedUnit.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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
/// A person who declares another unit of the source says it about the collected points too: every open month must be worked out again,
/// not only the months the next collection reads. A unit the collection itself noticed is another case: the points before it are in the
/// unit of their time, and so are the numbers.
/// </summary>
public sealed partial class EntityFieldMapUnitDimensionTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_unit_declared_by_a_person_is_applied_to_the_open_months_and_a_closed_month_stays()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var corrected = await UnitAsync(units.MassDimension, "kg3", 0.001m).ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        await OpenTwoMonthsAsync(chain).ConfigureAwait(true);
        var direct = await SourceEntityAsync().ConfigureAwait(true);
        var bound = await SourceEntityAsync().ConfigureAwait(true);
        var january = chain.ColumnDefIds[^1];

        try
        {
            int directMap, boundMap;
            await using (var db = NewDb())
            {
                var row = Map(direct, "Declared_direct", chain.ColumnDefIds[1], rowKeys[0], units.Mass, units.MassOther);
                var raw = Map(bound, "Declared_bound", january, null, units.Mass, units.MassOther);
                db.EntityFieldMaps.AddRange(row, raw);
                await db.SaveChangesAsync().ConfigureAwait(true);
                (directMap, boundMap) = (row.Id, raw.Id);
                db.CellSourceBindings.Add(CellSourceBinding.Create(
                    boundMap, chain.TableDefId, january, rowKeys[2], AggregationKind.Avg, isStep: false,
                    CellWindowSpec.CalendarMonth, allowManualOverride: true, createdByUserId: 1,
                    new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var queueing = app.WithWebHostBuilder(b => b.UseSetting("Jobs:Queue:Mode", "Database"));
            using var signedIn = await ManagerAsync(app, chain.ProjectId, queueing.CreateClient).ConfigureAwait(true);

            await AcceptAsync(signedIn, app, directMap, corrected).ConfigureAwait(true);
            Assert.Equal([202601, 202602], await QueuedMonthsAsync(direct, chain.ProjectId).ConfigureAwait(true));

            // The column of January has a window in January only.
            await AcceptAsync(signedIn, app, boundMap, corrected).ConfigureAwait(true);
            Assert.Equal([202601], await QueuedMonthsAsync(bound, chain.ProjectId).ConfigureAwait(true));
        }
        finally
        {
            await RemoveMapsAsync(direct).ConfigureAwait(true);
            await RemoveMapsAsync(bound).ConfigureAwait(true);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_unit_the_collection_noticed_leaves_the_months_before_it_as_they_are()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var changed = await UnitAsync(units.MassDimension, "kg4", 0.01m).ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        await OpenTwoMonthsAsync(chain).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);

        try
        {
            int mapId;
            await using (var db = NewDb())
            {
                var map = Map(entityId, "Noticed", chain.ColumnDefIds[1], rowKeys[0], units.Mass, units.MassOther);
                db.EntityFieldMaps.Add(map);
                await db.SaveChangesAsync().ConfigureAwait(true);
                mapId = map.Id;
                var code = (await db.Units.AsNoTracking().SingleAsync(u => u.Id == changed).ConfigureAwait(true)).Code;
                await new CollectionStore(db, new TestClock(new DateTime(2026, 9, 18, 3, 0, 0, DateTimeKind.Utc)))
                    .PauseForSourceUnitChangeAsync(mapId, code, changed, CancellationToken.None).ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            using var watched = app.WithWebHostBuilder(
                b => b.ConfigureTestServices(services => services.AddSingleton(jobs)));
            using var signedIn = await ManagerAsync(app, chain.ProjectId, watched.CreateClient).ConfigureAwait(true);

            await AcceptAsync(signedIn, app, mapId, null).ConfigureAwait(true);

            var asked = jobs.ReceivedCalls().Select(c => c.GetMethodInfo().Name).ToList();
            Assert.Contains(nameof(IBackgroundJobScheduler.EnqueueAsync), asked);
            Assert.DoesNotContain(asked, name => name.StartsWith("EnqueueCoalesced", StringComparison.Ordinal));
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    private static async Task AcceptAsync(HttpClient client, EcrApiFactory app, int mapId, int? unitId)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/entity-field-maps/{mapId}/accept-unit-change", UriKind.Relative), new { sourceUnitId = unitId })
            .ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");
    }

    /// <summary>January and February are open, March is closed; each has its table instance.</summary>
    private async Task OpenTwoMonthsAsync(TestDocument chain)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202602)).ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202603)).ConfigureAwait(false);
        var open = (byte)PeriodState.Open;
        var closed = (byte)PeriodState.Closed;
        await using var db = NewDb();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = CASE WHEN PeriodKey = 202603 THEN {closed} ELSE {open} END WHERE ProjectId = {chain.ProjectId}")
            .ConfigureAwait(false);
    }

    /// <summary>Months for which a fold of the source was put into the queue, whatever became of it since.</summary>
    private async Task<List<int>> QueuedMonthsAsync(int entityId, int projectId)
    {
        var start = string.Create(CultureInfo.InvariantCulture, $"materialize:{entityId}:{projectId}:");
        var like = $"%{start}%";
        await using var db = NewDb();
        var keys = await db.Database
            .SqlQuery<string>($"SELECT TargetKey AS Value FROM itg.JobProgress WHERE TargetKey LIKE {like}")
            .ToListAsync().ConfigureAwait(false);

        return [.. keys
            .Select(k => int.Parse(k.Split(start)[1].Split(':')[0], CultureInfo.InvariantCulture))
            .Distinct()
            .Order()];
    }
}
