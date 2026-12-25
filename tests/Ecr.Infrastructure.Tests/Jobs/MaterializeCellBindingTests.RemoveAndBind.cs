using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// remove-mapping-and-bind: the mapping of a year table is not converted, the refusal tells to remove it and to bind the cell. A number a
/// person typed while the mapping was there is not lost on that way.
/// </summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// A person types a number, an administrator removes the mapping and binds the cell, all through the real handlers. The first number of PI
    /// does not replace that of the person, and the cell has the mark of a manual number, so the panel of the cell can give it back.
    /// </summary>
    /// <remarks>Known red: 744. Only the conversion of mappings marks the cells people have typed in, and it refuses year tables.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "remove-mapping-and-bind")]
    public async Task A_number_typed_before_the_mapping_was_replaced_by_a_binding_stays()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var (db, chain, entity, column) = (stand.Db, stand.Chain, stand.EntityId, stand.Chain.ColumnDefIds[1]);
        var field = await stand.LegacyMapAsync(column);
        var map = await db.EntityFieldMaps.Where(m => m.SourceEntityId == entity && m.SourceField == field).Select(m => m.Id).SingleAsync();
        db.ChangeTracker.Clear();
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        var person = await AdministratorAsync(stand);
        var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
        await using var provider = await YearProviderAsync();

        string rowKey = string.Empty;
        await AsPersonAsync(provider, person, async services =>
        {
            var row = Assert.Single(await services.GetRequiredService<IRowStore>()
                .GetRowsAsync(chain.TableInstanceId, chain.PeriodKey, CancellationToken.None));
            rowKey = row.RowKey;
            await services.GetRequiredService<PatchCellsHandler>().HandleAsync(
                new PatchCellsRequest(
                    chain.TableInstanceId, chain.PeriodKey.Value, CellChangeOrigins.UserEdit,
                    [new PatchRow(row.RowKey, row.RowVersion, [new PatchCell(code, 5m, Expected: new ExpectedCellValue(null))])]),
                CancellationToken.None);
        });
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));

        await AsPersonAsync(provider, person, services => services.GetRequiredService<DeleteEntityFieldMapHandler>()
            .HandleAsync(map, CancellationToken.None));
        await AsPersonAsync(provider, person, services => services.GetRequiredService<CreateCellBindingsHandler>().HandleAsync(
            new CreateCellBindingsCommand(
                rowKey, [column], entity, field, AggregationKind.Sum, IsStep: false, Window: null, AllowManualOverride: true, DryRun: false),
            CancellationToken.None));
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        var binding = await db.CellSourceBindings.Where(b => b.TableDefId == chain.TableDefId && b.ColumnDefId == column).Select(b => b.Id).SingleAsync();

        await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 1m, field);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(744m, (await stand.SourceValuesAsync(chain.TableInstanceId))[binding].Value);
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(1, await db.CellFormulaOverrides.CountAsync(o => o.BindingId == binding));
    }

    /// <summary>
    /// The same after the document moved to another template version: the cell stands under the new column, its history under the column of the
    /// version before, with the same code. The number is still that of a person.
    /// </summary>
    /// <remarks>Known red: 744. The search for the numbers of people compares the id of the column, not its code.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "remove-mapping-and-bind")]
    public async Task A_number_typed_before_the_move_to_another_template_version_stays_when_the_cell_is_bound()
    {
        var before = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 1);
        await using var cleanupBefore = before;
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var (db, chain, entity, column) = (stand.Db, stand.Chain, stand.EntityId, stand.Chain.ColumnDefIds[1]);
        var former = before.Chain.ColumnDefIds[1];
        // Each template of the kit has column codes of its own; the versions of one template share them.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.ColumnDef SET Code = (SELECT Code FROM cfg.ColumnDef WHERE Id = {column}) WHERE Id = {former}");
        await EnterAsync(stand, column, 5m, journalColumn: former);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, chain, 0);
        var person = await AdministratorAsync(stand);
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        await using var provider = await YearProviderAsync();

        await AsPersonAsync(provider, person, services => services.GetRequiredService<CreateCellBindingsHandler>().HandleAsync(
            new CreateCellBindingsCommand(
                rowKey, [column], entity, stand.Field, AggregationKind.Sum, IsStep: false, Window: null, AllowManualOverride: true, DryRun: false),
            CancellationToken.None));
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));

        await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 1m);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
    }

    /// <summary>
    /// January is approved and holds a number of a person. Binding its cell marks the number as manual and touches nothing an approval is compared
    /// with: neither the row and its version nor the journal nor the state of the sheet, so the month is not called out of date.
    /// </summary>
    /// <remarks>Mutation: touch the row together with the mark.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task Binding_a_cell_of_an_approved_month_marks_the_number_and_changes_nothing_else()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var (db, chain, entity, column) = (stand.Db, stand.Chain, stand.EntityId, stand.Chain.ColumnDefIds[1]);
        await EnterAsync(stand, column, 5m);
        var january = new ApprovalState(chain.DocumentId, chain.SheetDefId, 202601);
        january.Submit(userId: 1, AfterAll);
        january.Approve(userId: 1, AfterAll);
        db.ApprovalStates.Add(january);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, chain, 0);
        var person = await AdministratorAsync(stand);
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        await using var provider = await YearProviderAsync();
        var before = await ComparedWithAsync();

        await AsPersonAsync(provider, person, services => services.GetRequiredService<CreateCellBindingsHandler>().HandleAsync(
            new CreateCellBindingsCommand(
                rowKey, [column], entity, stand.Field, AggregationKind.Sum, IsStep: false, Window: null, AllowManualOverride: true, DryRun: false),
            CancellationToken.None));
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));

        Assert.Equal(before, await ComparedWithAsync());
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(1, await db.CellFormulaOverrides.CountAsync(o => o.PeriodKeyValue == 202601 && o.ColumnDefId == column));

        async Task<string> ComparedWithAsync()
        {
            var document = chain.DocumentId;
            var rows = await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == document)
                .Join(db.TableRows, i => new { i.PeriodKeyValue, i.Id }, r => new { r.PeriodKeyValue, Id = r.TableInstanceId }, (_, r) => r)
                .OrderBy(r => r.Id).Select(r => new { r.Id, r.RowVersion, r.ModifiedAt }).ToListAsync();
            var states = await db.ApprovalStates.AsNoTracking().Where(a => a.DocumentId == document)
                .OrderBy(a => a.Id).Select(a => new { a.Id, a.Status, a.RowVersion }).ToListAsync();
            var journal = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.CellChange WHERE DocumentId = {document}").SingleAsync();
            return System.Text.Json.JsonSerializer.Serialize(new { rows, states, journal });
        }
    }

    /// <summary>A person who may write into the project and manage its sources.</summary>
    private static async Task<int> AdministratorAsync(Stand stand)
    {
        var db = stand.Db;
        var role = new Role(EcrCode.Create($"RAB{Guid.NewGuid():N}"[..16]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Remove and bind" }));
        var person = new User($"rab_{Guid.NewGuid():N}"[..20], "Remove and bind", AuthProvider.Local);
        person.SetPassword("not-a-real-hash"); // CK_User_Provider: a local user has a hash.
        db.Roles.Add(role);
        db.Users.Add(person);
        await db.SaveChangesAsync();
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, stand.Chain.ProjectId, GrantLevel.Manage));
        db.RolePermissions.AddRange(
            new RolePermission(role.Id, "Document.View"), new RolePermission(role.Id, DeleteEntityFieldMapHandler.Permission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, person.Id, principalSid: null));
        await db.SaveChangesAsync();
        return person.Id;
    }

    /// <summary>One request of the person, in its own scope.</summary>
    private static async Task AsPersonAsync(ServiceProvider provider, int person, Func<IServiceProvider, Task> request)
    {
        await using var scope = provider.CreateAsyncScope();
        using var author = scope.ServiceProvider.GetRequiredService<JobActorScope>()
            .Enter(new JobActor(person, "person", "en", [], Guid.NewGuid().ToString("N")));
        await request(scope.ServiceProvider);
    }
}
