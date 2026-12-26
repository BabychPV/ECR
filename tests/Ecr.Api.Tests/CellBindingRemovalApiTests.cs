// tests/Ecr.Api.Tests/CellBindingRemovalApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-pi-binding-next AC-0 (tester, live b88): a PI binding can be removed COMPLETELY. Own draft template, row
/// M1..M12 bound by one request (the "raw" mapping is created with it), all 12 removed — after that both "discard draft" and
/// "delete mapping" succeed instead of hitting the removed (<c>IsActive = 0</c>) bindings or the mapping to the draft column.
/// </summary>
/// <remarks>
/// A rule, not a special case: the template, table, entity and tag are created in the test the regular way (version clone, HTTP).
/// Mutations: in <c>CollectionStore.RemoveFieldMapAsync</c> count all bindings, not only active ones — turns
/// <see cref="Removed_bindings_do_not_hold_the_mapping_it_can_be_deleted"/> red; in <c>TemplateVersionDiscardStore</c> drop
/// the <c>@M</c> set from <c>UsageSql</c> — turns <see cref="After_removing_all_bindings_the_draft_is_discarded_and_the_mapping_is_gone"/> red.
/// </remarks>
[Collection("SqlServer")]
public sealed class CellBindingRemovalApiTests(SqlServerFixture sql)
{
    private static readonly string[] Admin = ["Integration.Manage", "Template.View", "Template.Edit", "Template.Publish"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task After_removing_all_bindings_the_draft_is_discarded_and_the_mapping_is_gone()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.True(discard.StatusCode == HttpStatusCode.NoContent, $"{discard.StatusCode}: {await discard.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));

        // Review LOW: a successful discard writes MappingDeleted — one entry per removed mapping, with the old state and no new one.
        var journal = await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId);
        var deleted = Assert.Single(journal, j => j.Operation == "MappingDeleted");
        Assert.Contains(stand.Field, deleted.OldJson, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(deleted.NewJson), deleted.NewJson);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Removed_bindings_do_not_hold_the_mapping_it_can_be_deleted()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        using var delete = await admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        Assert.True(delete.StatusCode == HttpStatusCode.NoContent, $"{delete.StatusCode}: {await delete.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));

        // With the mapping gone, nothing holds the draft any more.
        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, discard.StatusCode);
    }

    /// <summary>
    /// AC-R: removed bindings whose PI values are stored in a document (<c>ext.CellSourceValue</c>) hold the mapping — it cannot
    /// be deleted (409 <c>mappingHasBindingHistory</c>, the regular way is pause), and NOTHING disappears: not the mapping, not
    /// the 12 removed bindings, not the values. The refusal is atomic: bindings without data also stay.
    /// </summary>
    /// <remarks>
    /// Mutation (local, build OK): in <c>CollectionStore.RemoveFieldMapAsync</c> drop <c>if (history &gt; 0)</c> — the
    /// test turns red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Removed_bindings_with_PI_values_hold_the_mapping_409_and_nothing_disappears()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        var mapId = await BindAndRemoveAllAsync(app, admin, stand);
        var withData = await IdsAsync($"SELECT TOP (2) Id FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId} ORDER BY Id");
        Assert.Equal(2, withData.Count);
        foreach (var bindingId in withData)
        {
            await ExecuteAsync(
                "INSERT INTO ext.CellSourceValue (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt) "
                + $"VALUES ({bindingId}, {stand.TableInstanceId}, 202601, 650, 100, 31, '2026-01-01', '2026-02-01', '2026-02-01');");
        }

        using var delete = await admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        var body = await delete.Content.ReadAsStringAsync();
        Assert.True(delete.StatusCode == HttpStatusCode.Conflict, $"{delete.StatusCode}: {body}\n{app.ErrorsText}");
        var refusal = JsonDocument.Parse(body).RootElement;
        Assert.Equal("err.ECR-INT-0409.mappingHasBindingHistory", refusal.GetProperty("messageKey").GetString());

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
        Assert.Equal(12, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId} AND IsActive = 0"));
        Assert.Equal(2, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.CellSourceValue v JOIN ext.CellSourceBinding b ON b.Id = v.BindingId WHERE b.EntityFieldMapId = {mapId}"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task An_active_binding_still_holds_the_mapping_409_with_a_clear_text()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();

        using var delete = await admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Equal("err.ECR-INT-0409.mappingHasCellBindings", (await JsonAsync(delete)).GetProperty("messageKey").GetString());

        // The draft's active bindings are its configuration: they are discarded with it, and the "raw" mapping fed only by them is gone.
        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, discard.StatusCode);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));

        // Review HIGH-3: the mapping removed together with the draft is in the structure change log, as for DELETE mapping.
        var journal = await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId);
        var deleted = Assert.Single(journal, j => j.Operation == "MappingDeleted");
        Assert.Contains(stand.Field, deleted.OldJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Human decision ("do what is best and logical"): PI points were already collected for the draft's mapping — the draft is
    /// discarded and the mapping is NOT deleted: it now points to the source version column with the same code and unit; tag,
    /// units and points are unchanged; the log has MappingRepointed (old and new state) and no MappingDeleted.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Collected_PI_points_move_the_draft_mapping_to_the_source_version_column()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);
        var expected = stand.SourceMonths[Array.IndexOf(stand.Months, before.Column)];

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        Assert.True(discard.StatusCode == HttpStatusCode.NoContent, $"{discard.StatusCode}: {await discard.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        var after = await MapStateAsync(mapId);
        Assert.Equal(expected, after.Column);
        Assert.NotEqual(before.Column, after.Column);
        Assert.Equal(before with { Column = after.Column }, after);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.RawDataPoint WHERE SourceEntityId = {stand.EntityId} AND SourcePath = N'{stand.Field}'"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));

        var journal = await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId);
        Assert.DoesNotContain(journal, j => j.Operation == "MappingDeleted");
        var moved = Assert.Single(journal, j => j.Operation == "MappingRepointed");
        Assert.Contains($"\"targetColumnDefId\":{before.Column}", moved.OldJson, StringComparison.Ordinal);
        Assert.Contains($"\"targetColumnDefId\":{expected}", moved.NewJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Same situation, but the source version column with the same code has a DIFFERENT unit — nowhere to move: a refusal that
    /// names the user's action (publish the draft), with tag and column; nothing changed — not the draft, the mapping or the log.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Collected_PI_points_without_a_same_unit_source_column_are_refused_and_nothing_changes()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);
        await ExecuteAsync(
            $"UPDATE cfg.ColumnDef SET UnitId = (SELECT TOP (1) u.Id FROM uom.Unit u WHERE u.Id <> ISNULL(c.UnitId, -1) ORDER BY u.Id) "
            + $"FROM cfg.ColumnDef c WHERE c.Id = {before.Column};");

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await discard.Content.ReadAsStringAsync();
        Assert.True(discard.StatusCode == HttpStatusCode.Conflict, $"{discard.StatusCode}: {body}\n{app.ErrorsText}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal("err.ECR-TMPL-0409.discardCollectedNoSourceColumn", root.GetProperty("messageKey").GetString());
        Assert.Contains(stand.Field, body, StringComparison.Ordinal);

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(before, await MapStateAsync(mapId));
        Assert.Equal(12, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId} AND IsActive = 1"));
        Assert.DoesNotContain(
            await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId),
            j => j.Operation is "MappingDeleted" or "MappingRepointed");
    }

    /// <summary>
    /// Review MED: codes are unique including soft-deleted rows. The source version's twin column (same code and unit) is
    /// soft-deleted, so there is nowhere live to move the mapping: refused, nothing changes (draft, mapping, log).
    /// Mutation: drop <c>sc.IsDeleted = 0</c> from RepointSql — the mapping moves onto the deleted column, the test turns red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Collected_PI_points_with_a_soft_deleted_source_twin_are_refused_and_nothing_changes()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);
        var twin = stand.SourceMonths[Array.IndexOf(stand.Months, before.Column)];
        await ExecuteAsync(FrozenStructure.RemoveColumns($"Id = {twin}"));

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await discard.Content.ReadAsStringAsync();
        Assert.True(discard.StatusCode == HttpStatusCode.Conflict, $"{discard.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-TMPL-0409.discardCollectedNoSourceColumn", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(before, await MapStateAsync(mapId));
        Assert.DoesNotContain(
            await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId),
            j => j.Operation is "MappingDeleted" or "MappingRepointed");
    }

    /// <summary>
    /// Review LOW, all-or-nothing: two draft mappings with collected points; the first has a live twin, the second's twin is
    /// soft-deleted. Refused, and NEITHER mapping moved — the matching one is not re-pointed alone; the draft and log unchanged.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Two_mappings_one_without_a_source_twin_nothing_moves()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var first = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(first.StatusCode == HttpStatusCode.Created, $"{first.StatusCode}: {app.ErrorsText}");
        var firstId = (await JsonAsync(first)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        var other = stand with { Field = stand.Field + "2", Row = stand.Row + "_2", Months = [stand.Months[1]] };
        using var second = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(other));
        Assert.True(second.StatusCode == HttpStatusCode.Created, $"{second.StatusCode}: {app.ErrorsText}");
        var secondId = (await JsonAsync(second)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        await CollectedPointAsync(stand);
        await CollectedPointAsync(stand, other.Field);

        var firstBefore = await MapStateAsync(firstId);
        var secondBefore = await MapStateAsync(secondId);
        Assert.NotEqual(firstBefore.Column, secondBefore.Column);
        await ExecuteAsync(
            FrozenStructure.RemoveColumns($"Id = {stand.SourceMonths[Array.IndexOf(stand.Months, secondBefore.Column)]}"));

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await discard.Content.ReadAsStringAsync();
        Assert.True(discard.StatusCode == HttpStatusCode.Conflict, $"{discard.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-TMPL-0409.discardCollectedNoSourceColumn", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(firstBefore, await MapStateAsync(firstId));
        Assert.Equal(secondBefore, await MapStateAsync(secondId));
        foreach (var id in new[] { firstId, secondId })
        {
            Assert.DoesNotContain(
                await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", id),
                j => j.Operation is "MappingDeleted" or "MappingRepointed");
        }
    }

    /// <summary>
    /// Review HIGH-3, the NOT EXISTS branch: the mapping is also fed by bindings of ANOTHER version, so it is not "the draft's own
    /// anchor": discard does not delete it (refused as before — "mappings", no SQL table names); the mapping, the bindings of
    /// both versions and the draft stay, and there is no mapping delete in the log.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task A_mapping_shared_with_another_versions_binding_is_not_deleted_by_discard()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var mapId = (await JsonAsync(created)).GetProperty("fieldMap").GetProperty("id").GetInt32();
        var foreignId = await ForeignBindingAsync(stand, mapId);
        await CollectedPointAsync(stand);
        var before = await MapStateAsync(mapId);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await discard.Content.ReadAsStringAsync();
        Assert.True(discard.StatusCode == HttpStatusCode.Conflict, $"{discard.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-TMPL-0409.discardUsedBy.mappings", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());

        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
        Assert.Equal(13, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE Id = {foreignId}"));
        Assert.Equal(before, await MapStateAsync(mapId));
        Assert.DoesNotContain(
            await StructureChangeProbe.ReadAsync(sql.ConnectionString, "ext.EntityFieldMap", mapId),
            j => j.Operation is "MappingDeleted" or "MappingRepointed");

        await ExecuteAsync($"DELETE FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}; DELETE FROM ext.EntityFieldMap WHERE Id = {mapId};");
    }

    /// <summary>
    /// Review MED: DELETE mapping while another transaction has inserted (and not yet committed) an active binding to it. Under
    /// RCSI "count, then delete" did not see it and failed on FK_CSB_Map (500); now the count under UPDLOCK waits and refuses 409.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Race_deleting_a_mapping_with_an_uncommitted_binding_gives_409_not_500()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);
        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        await using var racing = Db();
        await using var transaction = await racing.Database.BeginTransactionAsync();
        var userId = await ScalarAsync($"SELECT TOP (1) CreatedByUserId FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}");
        racing.CellSourceBindings.Add(CellSourceBinding.Create(
            mapId, stand.TableDefId, stand.Months[0], stand.Row, AggregationKind.Sum, false, CellWindowSpec.CalendarMonth, true, userId,
            new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc)));
        await racing.SaveChangesAsync();
        var racingSession = await racing.Database.SqlQuery<short>($"SELECT CAST(@@SPID AS smallint) AS [Value]").SingleAsync();

        var delete = admin.DeleteAsync(new Uri($"/api/v1/entity-field-maps/{mapId}", UriKind.Relative));
        await WaitBlockedByAsync(racingSession, delete);
        await transaction.CommitAsync();

        using var response = await delete;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-INT-0409.mappingHasCellBindings", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {mapId}"));
    }

    /// <summary>
    /// Review MED, reverse order: the mapping is being deleted (an uncommitted transaction holds its row), and the binding POST
    /// found it still active. The insert waits on the FK check and after commit gets 404 fieldMap, not 500.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Race_binding_while_the_mapping_is_deleted_gives_404_not_500()
    {
        var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);
        var mapId = await BindAndRemoveAllAsync(app, admin, stand);

        await using var removing = Db();
        await using var transaction = await removing.Database.BeginTransactionAsync();
        var map = await removing.EntityFieldMaps.SingleAsync(m => m.Id == mapId);
        await new CollectionStore(removing, new TestClock(new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc)))
            .RemoveFieldMapAsync(map, CancellationToken.None);
        var removingSession = await removing.Database.SqlQuery<short>($"SELECT CAST(@@SPID AS smallint) AS [Value]").SingleAsync();

        var create = admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        await WaitBlockedByAsync(removingSession, create);
        await transaction.CommitAsync();

        using var response = await create;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-INT-0404.fieldMap", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE EntityFieldMapId = {mapId}"));
    }

    /// <summary>
    /// AC-2: a field mapping created by a person on a draft column (no bindings) still blocks the discard, but the refusal
    /// text is human-readable, from the catalog, without SQL table names.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Discard_refusal_for_a_draft_with_a_mapping_has_no_SQL_table_names()
    {
        var stand = await ArrangeAsync();
        await using (var db = Db())
        {
            db.EntityFieldMaps.Add(EntityFieldMap.ToColumn(stand.EntityId, stand.Field, stand.Months[0]));
            await db.SaveChangesAsync();
        }

        using var app = new EcrApiFactory(sql);
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, Admin);

        using var discard = await admin.DeleteAsync(new Uri($"/api/v1/template-versions/{stand.DraftId}", UriKind.Relative));
        var body = await JsonAsync(discard);
        Assert.Equal(HttpStatusCode.Conflict, discard.StatusCode);
        Assert.Equal("err.ECR-TMPL-0409.discardUsedBy.mappings", body.GetProperty("messageKey").GetString());
        var detail = body.GetProperty("detail").GetString() ?? string.Empty;
        Assert.DoesNotContain("ext.", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("EntityFieldMap", detail, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.TemplateVersion WHERE Id = {stand.DraftId}"));

        await ExecuteAsync($"DELETE FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId}");
    }

    /// <summary>
    /// pi-binding-year: month columns of a yearly template (<c>YearWithMonthColumns</c> layout) are bound as in a regular one, in
    /// "months in columns" and in "instance per period", and the support answer the dialog asks for says so.
    /// </summary>
    /// <remarks>The layout registry is pinned to the test's version: the real one reads the shared database (B121).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Month_columns_of_a_yearly_layout_are_bound_as_in_a_regular_one()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var year = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Fixed, monthColumns: 12,
            layoutKind: TableLayoutKind.MonthsInColumns, ct: CancellationToken.None);
        var perPeriod = await builder.AddTableAsync(year, TableLayoutKind.PerPeriodInstance, monthColumns: 12, rowCount: 1);
        var plain = await ArrangeAsync();

        using var app = new EcrApiFactory(sql) { LayoutRegistry = new PinnedYearRegistry(year.TemplateVersionId, year.SheetDefId) };
        // Unlike the drafts of the other tests, this table is used by a project: a binding needs the Manage grant on it.
        using var admin = await SystemHealthControllerTests.SignedInManagerAsync(sql, app, year.ProjectId, Admin);

        foreach (var tableId in new[] { year.TableDefId, perPeriod.TableDefId })
        {
            using var support = await admin.GetAsync(new Uri($"/api/v1/tables/{tableId}/cell-binding-support", UriKind.Relative));
            Assert.True(support.StatusCode == HttpStatusCode.OK, $"{support.StatusCode}: {app.ErrorsText}");
            var body = await JsonAsync(support);
            Assert.True(body.GetProperty("bindable").GetBoolean(), body.GetRawText());
            Assert.Equal(JsonValueKind.Null, body.GetProperty("reasonKey").ValueKind);
        }

        await using var db = Db();
        var row = await db.RowDefs.Where(r => r.TableDefId == year.TableDefId).Select(r => r.RowKeyValue).SingleAsync();
        using var bound = await admin.PostAsJsonAsync(
            new Uri("/api/v1/cell-bindings", UriKind.Relative),
            Body(plain with { DraftId = 0, TableDefId = year.TableDefId, Months = [.. year.MonthColumnDefIds], Row = row }));
        var made = await JsonAsync(bound);
        Assert.True(bound.StatusCode == HttpStatusCode.Created, $"{bound.StatusCode}: {made.GetRawText()}\n{app.ErrorsText}");
        Assert.Equal(12, made.GetProperty("bindings").GetArrayLength());
        await ExecuteAsync($"DELETE FROM ext.CellSourceBinding WHERE TableDefId = {year.TableDefId}");

        using var ok = await admin.GetAsync(new Uri($"/api/v1/tables/{plain.TableDefId}/cell-binding-support", UriKind.Relative));
        var okBody = await JsonAsync(ok);
        Assert.True(okBody.GetProperty("bindable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, okBody.GetProperty("reasonKey").ValueKind);

        using var missing = await admin.GetAsync(new Uri("/api/v1/tables/999999999/cell-binding-support", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    /// <summary>
    /// pi-binding-year: a table kept once a year has cells without a month column: of the month of their row, or of the whole year. They are
    /// bound too; in an ordinary table such a column stays refused.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_cell_without_a_month_column_is_bound_in_a_yearly_layout_only()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var year = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Fixed, monthColumns: 0,
            layoutKind: TableLayoutKind.PerPeriodInstance, ct: CancellationToken.None);
        var ordinary = await ArrangeAsync();

        using var app = new EcrApiFactory(sql) { LayoutRegistry = new PinnedYearRegistry(year.TemplateVersionId, year.SheetDefId) };
        // Unlike the drafts of the other tests, this table is used by a project: a binding needs the Manage grant on it.
        using var admin = await SystemHealthControllerTests.SignedInManagerAsync(sql, app, year.ProjectId, Admin);

        await using var db = Db();
        var row = await db.RowDefs.Where(r => r.TableDefId == year.TableDefId).Select(r => r.RowKeyValue).SingleAsync();
        using var bound = await admin.PostAsJsonAsync(
            new Uri("/api/v1/cell-bindings", UriKind.Relative),
            Body(ordinary with { DraftId = 0, TableDefId = year.TableDefId, Months = [year.ColumnDefIds[1]], Row = row }));
        var made = await JsonAsync(bound);
        Assert.True(bound.StatusCode == HttpStatusCode.Created, $"{bound.StatusCode}: {made.GetRawText()}\n{app.ErrorsText}");
        Assert.Equal(JsonValueKind.Null, Assert.Single(made.GetProperty("bindings").EnumerateArray()).GetProperty("monthNumber").ValueKind);
        await ExecuteAsync($"DELETE FROM ext.CellSourceBinding WHERE TableDefId = {year.TableDefId}");

        foreach (var (table, expected) in new[] { (year.TableDefId, true), (ordinary.TableDefId, false) })
        {
            using var support = await admin.GetAsync(new Uri($"/api/v1/tables/{table}/cell-binding-support", UriKind.Relative));
            Assert.Equal(expected, (await JsonAsync(support)).GetProperty("yearCells").GetBoolean());
        }
    }

    /// <summary>A layout registry with one yearly version (and its sheet) — for this test only.</summary>
    private sealed class PinnedYearRegistry(int versionId, int sheetId) : Ecr.Application.Ports.ITemplateLayoutRegistry
    {
        public bool HasAny => true;

        public bool IsYearVersion(int templateVersionId) => templateVersionId == versionId;

        public bool IsYearSheet(int sheetDefId) => sheetDefId == sheetId;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<int> BindAndRemoveAllAsync(EcrApiFactory app, HttpClient admin, Stand stand)
    {
        using var created = await admin.PostAsJsonAsync(new Uri("/api/v1/cell-bindings", UriKind.Relative), Body(stand));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {await created.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        var body = await JsonAsync(created);
        var mapId = body.GetProperty("fieldMap").GetProperty("id").GetInt32();
        var ids = body.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(12, ids.Count);

        foreach (var id in ids)
        {
            using var removed = await admin.DeleteAsync(new Uri($"/api/v1/cell-bindings/{id}", UriKind.Relative));
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        using var list = await admin.GetAsync(new Uri($"/api/v1/tables/{stand.TableDefId}/cell-bindings", UriKind.Relative));
        Assert.Equal(0, (await JsonAsync(list)).GetArrayLength());

        return mapId;
    }

    private static object Body(Stand stand)
        => new
        {
            rowKey = stand.Row,
            columnDefIds = stand.Months,
            sourceEntityId = stand.EntityId,
            sourceField = stand.Field,
            aggregation = "Sum",
            isStep = false,
            window = (object?)null,
            dryRun = false,
        };

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;

    private sealed record Stand(
        int DraftId, int TableDefId, int[] Months, int EntityId, string Field, string Row, int[] SourceMonths, long TableInstanceId = 0);

    /// <summary>
    /// Own template: a version with a document (the clone source) and its draft clone — bindings go to the DRAFT's table, as
    /// for the tester (template 7, draft of version 30). Entity and tag are new on every run.
    /// </summary>
    private async Task<Stand> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Mixed, monthColumns: 12, ct: CancellationToken.None);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = Db();

        // The rows that are bound here are rows of the template.
        string[] templateRows = [$"ROW_{tag}", $"ROW_{tag}_2"];
        db.RowDefs.AddRange(templateRows.Select((key, i) => new RowDef(
            doc.TableDefId, RowKey.Create(key), i + 1, new LocalizedText(new Dictionary<string, string> { ["en"] = key }), RowKind.Item)));
        await db.SaveChangesAsync();

        var draftId = await new TemplateVersionStore(db).CloneAsync(
            doc.TemplateVersionId, $"7.{tag.GetHashCode() & 0xFFF}.0.1", 1,
            new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        var sourceTableCode = await db.TableDefs.AsNoTracking().Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var tableId = await db.TableDefs.AsNoTracking()
            .Where(t => t.Code == sourceTableCode && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == draftId))
            .Select(t => t.Id).SingleAsync();
        var months = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableId && c.IsMonthColumn)
            .OrderBy(c => c.MonthNumber).Select(c => c.Id).ToArrayAsync();
        Assert.Equal(12, months.Length);

        var source = new DataSource(
            EcrCode.Create($"CBRSRC{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "AC-0" }),
            ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"CbrTag{tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        // The clone source's month columns, straight from the fixture's table id (the expected move targets, by month number).
        var sourceMonths = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == doc.TableDefId && c.IsMonthColumn)
            .OrderBy(c => c.MonthNumber).Select(c => c.Id).ToArrayAsync();
        Assert.Equal(12, sourceMonths.Length);

        return new Stand(draftId, tableId, months, entity.Id, $"Flare_{tag}.Volume", $"ROW_{tag}", sourceMonths, doc.TableInstanceId);
    }

    /// <summary>Waits until a request is blocked by session <paramref name="session"/> (server state, not timing).</summary>
    private async Task WaitBlockedByAsync(short session, Task pending)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (await ScalarAsync($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {session}") == 0)
        {
            Assert.False(pending.IsCompleted, "the request finished without waiting for the other transaction's lock");
            Assert.True(DateTime.UtcNow < until, $"no request queued behind session {session} within 30 s");
            await Task.Delay(50);
        }
    }

    /// <summary>One collected PI point for the stand's (entity, field) pair — as from a collection run.</summary>
    private async Task CollectedPointAsync(Stand stand, string? field = null)
    {
        var at = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = Db())
        {
            var run = new Ecr.Domain.Entities.Integration.CollectionRun(stand.EntityId, at, at.AddDays(1), isCatchUp: false, triggeredByUserId: null, at);
            db.CollectionRuns.Add(run);
            await db.SaveChangesAsync();
            await ExecuteAsync(
                "INSERT INTO ext.RawDataPoint (SourceEntityId, SourcePath, [Timestamp], ValueNumeric, ValueString, UnitId, Quality, RetrievedAt, CollectionRunId) "
                + $"VALUES ({stand.EntityId}, N'{field ?? stand.Field}', '2026-01-15', 650, NULL, NULL, N'Good', '2026-01-15', {run.Id});");
        }
    }

    /// <summary>A binding of the same mapping to the table of the clone's source version (another version) — as from a sibling template.</summary>
    private async Task<int> ForeignBindingAsync(Stand stand, int mapId)
    {
        await using var db = Db();
        var sourceVersion = await db.TemplateVersions.AsNoTracking().Where(v => v.Id == stand.DraftId).Select(v => v.ClonedFromVersionId).SingleAsync();
        var code = await db.TableDefs.AsNoTracking().Where(t => t.Id == stand.TableDefId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs.AsNoTracking()
            .Where(t => t.Code == code && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == sourceVersion))
            .Select(t => t.Id).SingleAsync();
        var column = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == table && c.IsMonthColumn && c.MonthNumber == 1).Select(c => c.Id).SingleAsync();
        var userId = await db.CellSourceBindings.AsNoTracking().Where(b => b.EntityFieldMapId == mapId).Select(b => b.CreatedByUserId).FirstAsync();

        var binding = CellSourceBinding.Create(
            mapId, table, column, stand.Row, AggregationKind.Sum, false, CellWindowSpec.CalendarMonth, true, userId,
            new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc));
        db.CellSourceBindings.Add(binding);
        await db.SaveChangesAsync();

        return binding.Id;
    }

    /// <summary>What the move must not change (tag, units, transform), plus the target column.</summary>
    private sealed record MapState(int Column, int EntityId, string Field, int SourceUnit, int TargetUnit, string Transform);

    private async Task<MapState> MapStateAsync(int mapId)
    {
        await using var db = Db();
        return await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId)
            .Select(m => new MapState(
                m.TargetColumnDefId ?? 0, m.SourceEntityId, m.SourceField, m.SourceUnitId ?? 0, m.TargetUnitId ?? 0, m.TransformCode ?? ""))
            .SingleAsync();
    }

    private async Task<int> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;

        return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task<List<int>> IdsAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private EcrDbContext Db()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
