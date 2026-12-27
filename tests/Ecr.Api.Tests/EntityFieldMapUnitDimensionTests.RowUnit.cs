// tests/Ecr.Api.Tests/EntityFieldMapUnitDimensionTests.RowUnit.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The unit of a cell may stand on its row and not on its column (a table with a quantity of its own in each row). A source mapped to
/// such a cell must take that unit, as a cell binding does: a mapping without units writes the number of the source as it is.
/// </summary>
public sealed partial class EntityFieldMapUnitDimensionTests
{
    private const string CellUnitRule = "SOURCE_UNIT_NOT_OF_CELL";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_mapping_to_a_row_with_a_unit_takes_that_unit_and_refuses_another()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);
        var column = chain.ColumnDefIds[1];

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await ManagerAsync(app, chain.ProjectId).ConfigureAwait(true);

            // The form sends no units.
            var plain = await MapRowAsync(client, entityId, "Row_plain", column, rowKeys[0], null, null).ConfigureAwait(true);
            Assert.True(plain.StatusCode == HttpStatusCode.OK, $"{plain.StatusCode}: {app.ErrorsText}");

            // The source is named in kg: the target is still the unit of the row.
            var named = await MapRowAsync(client, entityId, "Row_named", column, rowKeys[2], units.Mass, null).ConfigureAwait(true);
            Assert.True(named.StatusCode == HttpStatusCode.OK, $"{named.StatusCode}: {app.ErrorsText}");

            var refused = await MapRowAsync(client, entityId, "Row_other", column, rowKeys[3], units.Mass, units.Mass).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Equal(
                "err.ECR-REQ-0422.fieldMapTargetNotRowUnit",
                (await JsonAsync(refused).ConfigureAwait(true)).GetProperty("messageKey").GetString());

            // A row without a unit: as before.
            var free = await MapRowAsync(client, entityId, "Row_free", column, rowKeys[1], units.Mass, units.Mass).ConfigureAwait(true);
            Assert.True(free.StatusCode == HttpStatusCode.OK, $"{free.StatusCode}: {app.ErrorsText}");

            await using var db = NewDb();
            var stored = await db.EntityFieldMaps.AsNoTracking()
                .Where(m => m.SourceEntityId == entityId)
                .ToDictionaryAsync(m => m.SourceField, m => (m.SourceUnitId, m.TargetUnitId))
                .ConfigureAwait(true);
            Assert.Equal(3, stored.Count);
            Assert.Equal(((int?)units.MassOther, (int?)units.MassOther), stored["Row_plain"]);
            Assert.Equal(((int?)units.Mass, (int?)units.MassOther), stored["Row_named"]);
            Assert.Equal(((int?)units.Mass, (int?)units.Mass), stored["Row_free"]);
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_mapping_set_up_before_without_the_unit_of_its_cell_is_named_to_the_administrator()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);
        var column = chain.ColumnDefIds[1];
        var month = chain.ColumnDefIds[^1];

        try
        {
            int bare, right, free, paused, bound;
            await using (var db = NewDb())
            {
                var bareMap = Map(entityId, "Old_bare", column, rowKeys[0], null, null);
                var rightMap = Map(entityId, "Old_right", column, rowKeys[2], units.Mass, units.MassOther);
                var freeMap = Map(entityId, "Old_free", column, rowKeys[1], null, null);
                var pausedMap = Map(entityId, "Old_paused", column, rowKeys[3], null, null);
                pausedMap.Pause();
                var boundMap = Map(entityId, "Old_bound", month, null, null, null);
                db.EntityFieldMaps.AddRange(bareMap, rightMap, freeMap, pausedMap, boundMap);
                await db.SaveChangesAsync().ConfigureAwait(true);
                (bare, right, free, paused, bound) = (bareMap.Id, rightMap.Id, freeMap.Id, pausedMap.Id, boundMap.Id);

                db.CellSourceBindings.Add(CellSourceBinding.Create(
                    bound, chain.TableDefId, month, rowKeys[0], AggregationKind.Avg, isStep: false,
                    Ecr.Domain.ValueObjects.CellWindowSpec.CalendarMonth, allowManualOverride: true, createdByUserId: 1,
                    new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            await RunConsistencyCheckAsync().ConfigureAwait(true);

            var found = await FindingsAsync().ConfigureAwait(true);
            Assert.True(found.TryGetValue(bare, out var text), "The mapping without the unit of its row is not named.");
            Assert.Contains("\"consistency.finding.SOURCE_UNIT_NOT_OF_CELL\"", text, StringComparison.Ordinal);
            Assert.Contains("Old_bare", text, StringComparison.Ordinal);
            Assert.Contains(rowKeys[0], text, StringComparison.Ordinal);
            Assert.True(found.ContainsKey(bound), "The mapping of a bound cell without its unit is not named.");
            Assert.False(found.ContainsKey(right));
            Assert.False(found.ContainsKey(free));
            Assert.False(found.ContainsKey(paused));
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_field_that_fills_nothing_yet_takes_the_unit_of_the_cell_it_is_bound_to()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);
        var month = chain.ColumnDefIds[^1];

        try
        {
            await using (var db = NewDb())
            {
                db.EntityFieldMaps.Add(Map(entityId, "Old_raw", month, null, null, null));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await ManagerAsync(app, chain.ProjectId).ConfigureAwait(true);
            var bound = await client.PostAsJsonAsync(
                new Uri("/api/v1/cell-bindings", UriKind.Relative),
                new
                {
                    rowKey = rowKeys[0],
                    columnDefIds = new[] { month },
                    sourceEntityId = entityId,
                    sourceField = "Old_raw",
                    aggregation = "Avg",
                    isStep = false,
                    dryRun = false,
                }).ConfigureAwait(true);
            Assert.True(bound.StatusCode == HttpStatusCode.Created, $"{bound.StatusCode}: {app.ErrorsText}");

            await using var after = NewDb();
            var stored = await after.EntityFieldMaps.AsNoTracking().SingleAsync(m => m.SourceEntityId == entityId).ConfigureAwait(true);
            Assert.Equal(((int?)units.MassOther, (int?)units.MassOther), (stored.SourceUnitId, stored.TargetUnitId));
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    /// <summary>A table whose rows have a unit, except the second one, and whose columns have none; the last column is a month column.</summary>
    private async Task<(TestDocument Chain, IReadOnlyList<string> RowKeys)> ChainWithRowUnitAsync(int unitId)
    {
        var chain = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(monthColumns: 1, ct: CancellationToken.None).ConfigureAwait(false);
        var free = chain.RowDefIds[1];
        await using var db = NewDb();
        await db.RowDefs.Where(r => r.TableDefId == chain.TableDefId && r.Id != free)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.UnitId, unitId)).ConfigureAwait(false);
        var keys = await db.RowDefs.AsNoTracking()
            .Where(r => r.TableDefId == chain.TableDefId)
            .OrderBy(r => r.Ordinal)
            .Select(r => r.RowKeyValue)
            .ToListAsync().ConfigureAwait(false);

        return (chain, keys);
    }

    private static EntityFieldMap Map(int entityId, string field, int columnDefId, string? rowKey, int? sourceUnitId, int? targetUnitId)
    {
        var map = EntityFieldMap.ToColumn(entityId, field, columnDefId);
        map.SetUnits(sourceUnitId, targetUnitId);
        if (rowKey is not null)
        {
            map.SetMaterialization(rowKey, AggregationKind.Avg);
        }

        return map;
    }

    private static Task<HttpResponseMessage> MapRowAsync(
        HttpClient client, int entityId, string field, int columnDefId, string rowKey, int? sourceUnitId, int? targetUnitId)
        => client.PostAsJsonAsync(
            new Uri("/api/v1/entity-field-maps", UriKind.Relative),
            new
            {
                sourceEntityId = entityId,
                sourceField = field,
                targetKind = "Column",
                targetColumnDefId = columnDefId,
                sourceUnitId,
                targetUnitId,
                targetRowKey = rowKey,
                aggregation = "Avg",
            });

    private async Task RunConsistencyCheckAsync()
    {
        await using var db = NewDb();
        var job = new ConsistencyCheckJob(
            db,
            Substitute.For<IOrphanScanner>(),
            new TestClock(new DateTime(2026, 9, 18, 3, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IConsistencyMetrics>());
        await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Open findings of the rule: mapping - text.</summary>
    private async Task<Dictionary<long, string>> FindingsAsync()
    {
        await using var db = NewDb();
        var rows = await db.Database
            .SqlQuery<FoundText>($"SELECT EntityId, Message FROM aud.ConsistencyIssue WHERE RuleCode = {CellUnitRule} AND ResolvedAt IS NULL")
            .ToListAsync().ConfigureAwait(false);

        return rows.ToDictionary(r => r.EntityId, r => r.Message);
    }

    /// <summary>The mappings go away with the test: another run of the check in the same database must not find them.</summary>
    private async Task RemoveMapsAsync(int entityId)
    {
        await using var db = NewDb();
        await db.CellSourceBindings
            .Where(b => db.EntityFieldMaps.Any(m => m.Id == b.EntityFieldMapId && m.SourceEntityId == entityId))
            .ExecuteDeleteAsync().ConfigureAwait(false);
        await db.EntityFieldMaps.Where(m => m.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(false);
        await DeactivateAsync(entityId).ConfigureAwait(false);
    }

    private sealed record FoundText(long EntityId, string Message);
}
