using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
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
    /// A number typed in May when each month had its own table. The move to the year layout copies it to January, where the whole-year number is
    /// kept, and writes nothing into the journal there (<c>DocumentVersionMigrationStore</c>, the step of the first month). The cell is bound, or its
    /// mapping converted: the number stays, and the trial says so.
    /// </summary>
    /// <param name="convert">The mapping is converted; otherwise the cell is bound.</param>
    /// <remarks>Known red: 744. The history was looked for in the row of January alone, and the mark was set in May.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "remove-mapping-and-bind")]
    public async Task A_number_the_move_to_a_year_layout_copied_to_January_stays_when_PI_fills_the_cell(bool convert)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 5);
        await using var cleanup = stand;
        var (db, column) = (stand.Db, stand.Chain.ColumnDefIds[1]);
        var field = convert ? await stand.LegacyMapAsync(column) : stand.Field;
        await EnterAsync(stand, column, 5m, month: 5);
        await CopyToJanuaryAsync(stand, column, fromMonth: 5);
        await using var provider = await YearProviderAsync();

        var (trial, kept) = await FilledFromPiAsync(stand, provider, column, field, convert);

        await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 1m, field);
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 5m), (202605, column, 5m)], await NumbersAsync(stand));
        Assert.Equal((1, 1), (trial, kept));
        Assert.Equal([202601], await db.CellFormulaOverrides.Where(o => o.ColumnDefId == column).Select(o => o.PeriodKeyValue).ToListAsync());
    }

    /// <summary>January holds a number of the source, May still an older one a person typed: it counts nowhere, nothing stays.</summary>
    /// <remarks>Known red: 1 stays, the mark is set in May.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "remove-mapping-and-bind")]
    public async Task An_older_number_left_in_another_month_is_not_told_as_kept()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 5);
        await using var cleanup = stand;
        var (db, column) = (stand.Db, stand.Chain.ColumnDefIds[1]);
        await EnterAsync(stand, column, 8m, month: 5, minutesAgo: 60);
        await EnterAsync(stand, column, 7m, CellChangeOrigins.Integration);
        await using var provider = await YearProviderAsync();

        Assert.Equal((0, 0), await FilledFromPiAsync(stand, provider, column, stand.Field, convert: false));

        Assert.Equal(0, await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == column));
    }

    /// <summary>The cell was bound before, the binding was removed and its mark is still there: the number stays, so it is counted.</summary>
    /// <remarks>Known red: 0 numbers stay.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "remove-mapping-and-bind")]
    public async Task A_number_that_is_marked_already_is_told_as_kept_when_the_cell_is_bound_again()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var (db, column) = (stand.Db, stand.Chain.ColumnDefIds[1]);
        await EnterAsync(stand, column, 5m);
        await using var provider = await YearProviderAsync();
        Assert.Equal((1, 1), await FilledFromPiAsync(stand, provider, column, stand.Field, convert: false));
        await db.CellSourceBindings.Where(b => b.ColumnDefId == column).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsActive, false));

        Assert.Equal((1, 1), await FilledFromPiAsync(stand, provider, column, stand.Field, convert: false));

        Assert.Equal(1, await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == column));
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
    }

    /// <summary>
    /// A person saves a number; before the save is committed an administrator binds the cell. Neither knows of the other: the binding does not see
    /// the number, the save does not know of the binding, so the number has no mark. The first number of PI does not replace it.
    /// </summary>
    /// <remarks>
    /// The binding runs inside the first call the save makes in its own transaction, after its plan. Mutation: take the look at the journal out of
    /// <c>MaterializeCollectedDataJob.SyncCellsSql</c> - 744.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F123")]
    public async Task A_number_saved_while_its_cell_was_being_bound_stays()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var (db, chain, column) = (stand.Db, stand.Chain, stand.Chain.ColumnDefIds[1]);
        var meanwhile = new Meanwhile();
        await using var provider = await YearProviderAsync(s => Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile));
        var person = await AdministratorAsync(stand);
        var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
        var told = (Trial: -1, Kept: -1);
        meanwhile.Next = async () => told = await FilledFromPiAsync(stand, provider, column, stand.Field, convert: false);

        await AsPersonAsync(provider, person, async services =>
        {
            var row = Assert.Single(await services.GetRequiredService<IRowStore>()
                .GetRowsAsync(chain.TableInstanceId, chain.PeriodKey, CancellationToken.None));
            await services.GetRequiredService<PatchCellsHandler>().HandleAsync(
                new PatchCellsRequest(
                    chain.TableInstanceId, chain.PeriodKey.Value, CellChangeOrigins.UserEdit,
                    [new PatchRow(row.RowKey, row.RowVersion, [new PatchCell(code, 5m, Expected: new ExpectedCellValue(null))])]),
                CancellationToken.None);
        });
        Assert.Equal((1, (0, 0)), (meanwhile.Ran, told));
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));

        await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 1m);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(1, await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == column));
    }

    /// <summary>
    /// A year is in the archive when one of its cells is bound: the numbers people typed are not in the working tables, so none gets a mark. The
    /// year comes back and its month is opened again; the first number of PI does not replace the typed one.
    /// </summary>
    /// <remarks>
    /// September 2028 is used by no other test: the transfer takes the whole partition, and its borders are made here. Mutation: as in
    /// <see cref="A_number_saved_while_its_cell_was_being_bound_stays"/>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F123")]
    public async Task A_number_of_an_archived_year_stays_when_its_cell_is_bound_meanwhile()
    {
        const int period = 202809;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(period, columnCount: 2, rowCount: 1, monthColumns: 12);
        var stand = await StandAsync(builder, chain, builder.CreateContext(), PeriodState.Open);
        await using var cleanup = stand;
        var (db, project, column) = (stand.Db, chain.ProjectId, stand.Month(9));
        db.Database.SetCommandTimeout(300);
        await EnterAsync(stand, column, 5m, month: period - 202600);
        await using var provider = await YearProviderAsync(s => s.AddSingleton<IClock>(new TestClock(new DateTime(2028, 12, 1, 9, 0, 0, DateTimeKind.Utc))));

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT ProjectId FROM doc.Period WHERE PeriodKey = {period});
            EXEC arc.usp_ArchiveYear @ProjectId = {project}, @FromPeriodKey = {period}, @ToPeriodKey = {period};
            """);
        Assert.Empty(await NumbersAsync(stand));
        Assert.Equal((0, 0), await FilledFromPiAsync(stand, provider, column, stand.Field, convert: false));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC arc.usp_RestoreYear @ProjectId = {project}, @FromPeriodKey = {period}, @ToPeriodKey = {period};
            UPDATE doc.Project SET Status = 1, ClosedAt = NULL WHERE Id = {project};
            """);
        Assert.Equal([(period, column, 5m)], await NumbersAsync(stand));

        var september = new DateTime(2028, 8, 31, 19, 0, 0, DateTimeKind.Utc);
        await stand.PointsAsync(september, 30 * 24, _ => 1m);
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
                new MaterializeTask(
                    stand.EntityId, project, chain.DocumentId, chain.TableInstanceId, period, september, september.AddDays(30)),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
        }

        Assert.Equal(720m, Assert.Single(await stand.SourceValuesAsync(chain.TableInstanceId)).Value.Value);
        Assert.Equal([(period, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(1, await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == column));
    }

    /// <summary>Binds the cell or converts its mapping, the trial first.</summary>
    /// <returns>How many numbers of people the trial and then the real request say will stay.</returns>
    private static async Task<(int Trial, int Kept)> FilledFromPiAsync(
        Stand stand, ServiceProvider provider, int column, string field, bool convert)
    {
        var (db, entity) = (stand.Db, stand.EntityId);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, stand.Chain, 0);
        var map = await db.EntityFieldMaps.Where(m => m.SourceEntityId == entity && m.SourceField == field).Select(m => m.Id).SingleAsync();
        var person = await AdministratorAsync(stand);
        var told = new List<int>();
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        try
        {
            foreach (var dryRun in new[] { true, false })
            {
                await AsPersonAsync(provider, person, async services => told.Add(convert
                    ? (await services.GetRequiredService<ConvertLegacyMapsHandler>().HandleAsync(
                        new ConvertLegacyMapsCommand(null, stand.Chain.TableDefId, null, [map], dryRun), CancellationToken.None)).ManualCellsKept
                    : (await services.GetRequiredService<CreateCellBindingsHandler>().HandleAsync(
                        new CreateCellBindingsCommand(
                            rowKey, [column], entity, field, AggregationKind.Sum, IsStep: false, Window: null, AllowManualOverride: true, dryRun),
                        CancellationToken.None)).ManualCells));
            }
        }
        finally
        {
            await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        }

        return (told[0], told[1]);
    }

    /// <summary>What the move to a year layout does with a whole-year number of a later month: the value alone, no entry in the journal.</summary>
    private static async Task CopyToJanuaryAsync(Stand stand, int column, int fromMonth)
    {
        var (document, from) = (stand.Chain.DocumentId, 202600 + fromMonth);
        Assert.Equal(1, await stand.Db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT a.PeriodKey, a.Id, v.ColumnDefId, v.TableDefId, v.ValueNumeric, 0, 0
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = {column}
              JOIN doc.TableInstance AS j ON j.PeriodKey = 202601 AND j.DocumentId = i.DocumentId AND j.TableDefId = i.TableDefId
              JOIN doc.TableRow AS a ON a.PeriodKey = j.PeriodKey AND a.TableInstanceId = j.Id AND a.RowKey = r.RowKey
             WHERE i.PeriodKey = {from} AND i.DocumentId = {document};
            """));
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
