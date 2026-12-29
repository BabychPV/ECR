// tests/Ecr.Api.Tests/EntityFieldMapUnitDimensionTests.RowUnit.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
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

    /// <summary>What the finding tells the administrator to do: remove the binding and bind the cell again. Nothing else is needed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_binding_without_the_unit_of_its_cell_is_put_right_by_removing_it_and_binding_again()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        await OpenTwoMonthsAsync(chain).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);
        var month = chain.ColumnDefIds[^1];

        try
        {
            int bindingId;
            await using (var db = NewDb())
            {
                var map = Map(entityId, "Old_wrong", month, null, null, null);
                db.EntityFieldMaps.Add(map);
                await db.SaveChangesAsync().ConfigureAwait(true);
                var old = CellSourceBinding.Create(
                    map.Id, chain.TableDefId, month, rowKeys[0], AggregationKind.Avg, isStep: false,
                    Ecr.Domain.ValueObjects.CellWindowSpec.CalendarMonth, allowManualOverride: true, createdByUserId: 1,
                    new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
                db.CellSourceBindings.Add(old);
                await db.SaveChangesAsync().ConfigureAwait(true);
                bindingId = old.Id;
            }

            using var app = new EcrApiFactory(sql);
            using var queueing = app.WithWebHostBuilder(b => b.UseSetting("Jobs:Queue:Mode", "Database"));
            using var client = await ManagerAsync(app, chain.ProjectId, queueing.CreateClient).ConfigureAwait(true);

            using var removed = await client.DeleteAsync(new Uri($"/api/v1/cell-bindings/{bindingId}", UriKind.Relative)).ConfigureAwait(true);
            Assert.True(removed.StatusCode == HttpStatusCode.NoContent, $"{removed.StatusCode}: {app.ErrorsText}");

            using var bound = await client.PostAsJsonAsync(
                new Uri("/api/v1/cell-bindings", UriKind.Relative),
                new
                {
                    rowKey = rowKeys[0],
                    columnDefIds = new[] { month },
                    sourceEntityId = entityId,
                    sourceField = "Old_wrong",
                    aggregation = "Avg",
                    isStep = false,
                    dryRun = false,
                }).ConfigureAwait(true);
            Assert.True(bound.StatusCode == HttpStatusCode.Created, $"{bound.StatusCode}: {app.ErrorsText}");

            await using var after = NewDb();
            var stored = await after.EntityFieldMaps.AsNoTracking().SingleAsync(m => m.SourceEntityId == entityId).ConfigureAwait(true);
            Assert.Equal(((int?)units.MassOther, (int?)units.MassOther), (stored.SourceUnitId, stored.TargetUnitId));
            Assert.Equal([202601], await QueuedMonthsAsync(entityId, chain.ProjectId).ConfigureAwait(true));

            await RunConsistencyCheckAsync().ConfigureAwait(true);
            Assert.False((await FindingsAsync().ConfigureAwait(true)).ContainsKey(stored.Id));
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The field fills a registry, and the registry takes the number as it is. With the unit of a cell it would be converted there too as soon
    /// as the source names another one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_field_that_fills_a_registry_keeps_its_own_unit_when_a_cell_is_bound_to_it()
    {
        var units = await UnitsAsync().ConfigureAwait(true);
        var (chain, rowKeys) = await ChainWithRowUnitAsync(units.MassOther).ConfigureAwait(true);
        var entityId = await SourceEntityAsync().ConfigureAwait(true);

        try
        {
            await using (var db = NewDb())
            {
                var registryField = await db.RegistryFieldDefs.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).FirstAsync().ConfigureAwait(true);
                db.EntityFieldMaps.Add(EntityFieldMap.ToRegistryField(entityId, "Of_registry", registryField));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await ManagerAsync(app, chain.ProjectId).ConfigureAwait(true);
            using var bound = await client.PostAsJsonAsync(
                new Uri("/api/v1/cell-bindings", UriKind.Relative),
                new
                {
                    rowKey = rowKeys[0],
                    columnDefIds = new[] { chain.ColumnDefIds[^1] },
                    sourceEntityId = entityId,
                    sourceField = "Of_registry",
                    aggregation = "Avg",
                    isStep = false,
                    dryRun = false,
                }).ConfigureAwait(true);
            Assert.True(bound.StatusCode == HttpStatusCode.Created, $"{bound.StatusCode}: {app.ErrorsText}");

            await using var after = NewDb();
            var stored = await after.EntityFieldMaps.AsNoTracking().SingleAsync(m => m.SourceEntityId == entityId).ConfigureAwait(true);
            Assert.Null(stored.SourceUnitId);
            Assert.Null(stored.TargetUnitId);
        }
        finally
        {
            await RemoveMapsAsync(entityId).ConfigureAwait(true);
        }
    }

    /// <summary>The finding names the buttons as they stand on the screen and says what becomes of the numbers.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("en", "What happens to the numbers", "open periods")]
    [InlineData("ru", "Что будет с числами", "открытые периоды")]
    [InlineData("kz", "Сандар:", "ашық кезеңдер")]
    public async Task The_finding_names_the_buttons_of_the_repair_and_what_becomes_of_the_numbers(string language, string numbers, string months)
    {
        var text = await UiTextAsync("consistency.finding.SOURCE_UNIT_NOT_OF_CELL", language).ConfigureAwait(true);

        Assert.Contains(await UiTextAsync("piBinding.legacy.open", language).ConfigureAwait(true), text, StringComparison.Ordinal);
        Assert.Contains(await UiTextAsync("piBinding.remove", language).ConfigureAwait(true), text, StringComparison.Ordinal);
        Assert.Contains(numbers, text, StringComparison.Ordinal);
        Assert.Contains(months, text, StringComparison.Ordinal);
    }

    private async Task<string> UiTextAsync(string key, string language)
    {
        await using var db = NewDb();
        return await db.Database
            .SqlQuery<string>($"SELECT Value FROM sys_ecr.UiString WHERE [Key] = {key} AND LanguageCode = {language}")
            .SingleAsync().ConfigureAwait(false);
    }

    /// <summary>A table whose rows have a unit, except the second one, and whose columns have none; the last column is a month column.</summary>
    private async Task<(TestDocument Chain, IReadOnlyList<string> RowKeys)> ChainWithRowUnitAsync(int unitId, int monthColumns = 1)
    {
        var chain = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(monthColumns: monthColumns, ct: CancellationToken.None).ConfigureAwait(false);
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
    /// <remarks>Only the test deletes a binding, so it first deletes what the queue has already folded for it; the product switches a binding off.</remarks>
    private async Task RemoveMapsAsync(int entityId)
    {
        await using var db = NewDb();
        var bindings = db.CellSourceBindings.Where(b => db.EntityFieldMaps.Any(m => m.Id == b.EntityFieldMapId && m.SourceEntityId == entityId));
        await db.CellSourceValues.Where(v => bindings.Any(b => b.Id == v.BindingId)).ExecuteDeleteAsync().ConfigureAwait(false);
        await db.CellFormulaOverrides.Where(o => bindings.Any(b => b.Id == o.BindingId)).ExecuteDeleteAsync().ConfigureAwait(false);
        await bindings.ExecuteDeleteAsync().ConfigureAwait(false);
        await db.EntityFieldMaps.Where(m => m.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(false);
        await DeactivateAsync(entityId).ConfigureAwait(false);
    }

    private sealed record FoundText(long EntityId, string Message);
}
