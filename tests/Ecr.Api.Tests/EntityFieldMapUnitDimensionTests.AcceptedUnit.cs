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
/// not only the months the next collection reads. After a unit the collection itself noticed, the points say which months it is about: they
/// keep the unit the source named.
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

    /// <summary>
    /// The source changed its unit: the points of January are in the old one, and so is its number. Or the mapping named the unit wrongly from
    /// the start (it took the unit of the cell): the points of January are in the accepted one, and only now can they be worked out.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_unit_the_collection_noticed_is_applied_to_the_months_whose_points_are_in_it(bool collectedInIt)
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
            }

            List<int> expected = collectedInIt ? [202601] : [];
            var point = new DateTime(2026, 1, 10, 1, 0, 0, DateTimeKind.Utc);
            Assert.Equal(expected, await MonthsAfterNoticedUnitAsync(chain, entityId, mapId, changed, collectedInIt ? changed : units.Mass, point).ConfigureAwait(true));
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    /// <summary>The cell of February takes the points from the 26th of January to the 26th of February: a point of the 28th of January is its own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_noticed_unit_is_applied_to_the_month_whose_window_has_the_points_and_not_to_the_month_of_the_calendar()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var changed = await UnitAsync(units.MassDimension, "kg5", 0.01m).ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther, monthColumns: 2).ConfigureAwait(true);
        await OpenTwoMonthsAsync(chain).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);

        try
        {
            int mapId;
            await using (var db = NewDb())
            {
                var map = Map(entityId, "Noticed", chain.ColumnDefIds[^1], null, units.Mass, units.MassOther);
                db.EntityFieldMaps.Add(map);
                await db.SaveChangesAsync().ConfigureAwait(true);
                mapId = map.Id;
                foreach (var column in chain.ColumnDefIds.TakeLast(2))
                {
                    db.CellSourceBindings.Add(CellSourceBinding.Create(
                        mapId, chain.TableDefId, column, rowKeys[0], AggregationKind.Avg, isStep: false,
                        CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0), allowManualOverride: true, createdByUserId: 1,
                        new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)));
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var point = new DateTime(2026, 1, 28, 12, 0, 0, DateTimeKind.Utc);
            Assert.Equal([202602], await MonthsAfterNoticedUnitAsync(chain, entityId, mapId, changed, changed, point).ConfigureAwait(true));
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    /// <summary>The collection reads one point and stops at another unit, a person accepts it: the months put into the queue.</summary>
    private async Task<List<int>> MonthsAfterNoticedUnitAsync(
        TestDocument chain, int entityId, int mapId, int noticedUnitId, int pointUnitId, DateTime point)
    {
        await using (var db = NewDb())
        {
            var codes = await db.Units.AsNoTracking().Where(u => u.Id == noticedUnitId || u.Id == pointUnitId)
                .ToDictionaryAsync(u => u.Id, u => u.Code).ConfigureAwait(false);
            var store = new CollectionStore(db, new TestClock(new DateTime(2026, 9, 18, 3, 0, 0, DateTimeKind.Utc)));
            var runId = await store
                .StartRunAsync(entityId, point.AddHours(-1), point.AddDays(1), isCatchUp: false, triggeredByUserId: null, CancellationToken.None)
                .ConfigureAwait(false);
            await store.UpsertRawPointsAsync(
                runId, entityId, [new SourceDataPoint("Noticed", point, 10m, null, codes[pointUnitId], "Good")], CancellationToken.None)
                .ConfigureAwait(false);
            await store.PauseForSourceUnitChangeAsync(mapId, codes[noticedUnitId], noticedUnitId, CancellationToken.None).ConfigureAwait(false);
        }

        using var app = new EcrApiFactory(sql);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        using var watched = app.WithWebHostBuilder(
            b => b.ConfigureTestServices(services => services.AddSingleton(jobs)));
        using var signedIn = await ManagerAsync(app, chain.ProjectId, watched.CreateClient).ConfigureAwait(false);

        await AcceptAsync(signedIn, app, mapId, null).ConfigureAwait(false);

        var asked = jobs.ReceivedCalls().ToList();
        Assert.Contains(asked, c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueAsync));
        var start = string.Create(CultureInfo.InvariantCulture, $"materialize:{entityId}:{chain.ProjectId}:");
        return [.. asked
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .Select(c => (string)c.GetArguments()[0]!)
            .Where(key => key.StartsWith(start, StringComparison.Ordinal))
            .Select(key => int.Parse(key[start.Length..].Split(':')[0], CultureInfo.InvariantCulture))];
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
