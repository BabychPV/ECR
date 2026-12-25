// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.OneWriter.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// one-writer-of-a-cell: below the person exactly one machine writes a cell - a formula, else a binding, else a mapping. The tests of the
/// faults that were only found by reading: green at the first run means that there is no such fault.
/// </summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// A mapping with collected data in a year table: it can not be removed, so the conversion is the only way to a binding. The number a
    /// person typed stays and is marked.
    /// </summary>
    /// <param name="monthColumn">A column of January; otherwise one number for the whole year, written from March.</param>
    /// <remarks>
    /// Suspected red: nothing is converted (<c>bindingRoutedTable</c> for a column of a month, <c>bindingNotMonthColumn</c> for the other).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "convert-mapping-of-year-table")]
    public async Task A_mapping_of_a_year_table_with_collected_data_can_be_converted_to_a_binding(bool monthColumn)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var (db, chain) = (stand.Db, stand.Chain);
        var (column, month) = monthColumn ? (stand.Month(1), 1) : (chain.ColumnDefIds[1], 3);
        var from = Local2026.AddMonths(month - 1);
        var field = await stand.LegacyMapAsync(column);
        var map = await db.EntityFieldMaps.AsNoTracking()
            .Where(m => m.SourceEntityId == stand.EntityId && m.SourceField == field).Select(m => m.Id).SingleAsync();
        await stand.PointsAsync(from, 31 * 24, _ => 1m, field);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, month);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        await TypeOverAsync(stand, chain.TableInstanceId, column, bindingId: null, 5m);
        var person = await AdministratorAsync(stand);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => AsPersonAsync(
            provider, person, services => services.GetRequiredService<DeleteEntityFieldMapHandler>().HandleAsync(map, CancellationToken.None)));
        Assert.Equal("err.ECR-INT-0409.mappingHasCollectedData", refused.Details!["messageKey"]);

        ConvertLegacyMapsResult? result = null;
        await AsPersonAsync(provider, person, async services => result = await services.GetRequiredService<ConvertLegacyMapsHandler>().HandleAsync(
            new ConvertLegacyMapsCommand(null, chain.TableDefId, null, [map], DryRun: false), CancellationToken.None));

        var row = Assert.Single(result!.Rows);
        Assert.True(
            (result.Converted, result.ManualCellsKept) == (1, 1),
            $"Converted: {result.Converted}, numbers of people kept: {result.ManualCellsKept}, reason: {row.MessageKey}.");

        await stand.PointsAsync(from.AddDays(6).AddMinutes(30), 10, _ => 1m, field);
        await RunMonthAsync(provider, stand, month);
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(754m, (await stand.SourceValuesAsync(chain.TableInstanceId))[row.BindingId!.Value].Value);
    }

    /// <summary>
    /// The source takes the points of March back, the row is only in January. The number goes from January and March gets no row: an empty row
    /// there is one more line on the page of March and in the export.
    /// </summary>
    /// <remarks>Suspected red: the clearing is written from March, and the row is created there for it.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_taken_back_creates_no_row_in_March()
    {
        var (stand, _) = await TakenBackAsync();
        await using var cleanup = stand;
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.All(await NumbersAsync(stand), n => Assert.Null(n.Value));
        Assert.Equal(0, await RowsOfMarchAsync(stand));
    }

    /// <summary>March is approved: the number it shows is not taken back, wherever it is kept, and March gets no row.</summary>
    /// <remarks>A guard for the repair: a clearing sent to January is judged by the state of March all the same. Expected green.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_of_an_approved_March_is_not_taken_back_from_January()
    {
        var (stand, column) = await TakenBackAsync();
        await using var cleanup = stand;
        var march = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, 202603);
        march.Submit(userId: 1, AfterAll);
        march.Approve(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(march);
        await stand.Db.SaveChangesAsync();
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        Assert.Equal(0, await RowsOfMarchAsync(stand));
    }

    /// <summary>A second machine is refused where it is set up: the person who does it can still choose another cell.</summary>
    /// <param name="writer">What fills the cell already.</param>
    /// <remarks>Suspected red in all four cases: the mapping is saved.</remarks>
    [Theory]
    [InlineData("formula")]
    [InlineData("binding")]
    [InlineData("mapping")]
    [InlineData("mapping of another source")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_mapping_is_refused_on_a_cell_that_something_else_fills(string writer)
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        var (db, column) = (stand.Db, stand.Month(1));
        switch (writer)
        {
            case "formula":
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Formula} WHERE Id = {column}");
                break;
            case "binding":
                await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
                break;
            case "mapping":
                await stand.LegacyMapAsync(column);
                break;
            default:
                await MapOfAnotherSourceAsync(stand, column);
                break;
        }

        var person = await AdministratorAsync(stand);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, stand.Chain, 0);
        await using var provider = BuildProvider();
        Exception? refusal;
        await db.SourceEntities.Where(e => e.Id == stand.EntityId).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        try
        {
            refusal = await Record.ExceptionAsync(() => AsPersonAsync(
                provider, person, services => services.GetRequiredService<CreateEntityFieldMapHandler>().HandleAsync(
                    stand.EntityId,
                    new CreateEntityFieldMapCommand("Second", FieldTargetKind.Column, column, null, null, null, rowKey, AggregationKind.Sum),
                    CancellationToken.None)));
        }
        finally
        {
            await db.SourceEntities.Where(e => e.Id == stand.EntityId).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        }

        Assert.True(
            refusal is BusinessRuleException { ErrorCode: "ECR-INT-0409" },
            $"The cell has a {writer} already; the new mapping: {refusal?.ToString() ?? "saved"}.");
        Assert.Equal(0, await db.EntityFieldMaps.CountAsync(m => m.SourceEntityId == stand.EntityId && m.SourceField == "Second"));
    }

    /// <summary>
    /// A cell that got a mapping beside its binding before that was refused: the binding goes first. The second run of the same points
    /// changes nothing, so the history does not grow.
    /// </summary>
    /// <remarks>Suspected red: 30, because the mappings are written after the bindings of the same job.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_cell_with_a_binding_and_a_mapping_keeps_the_number_of_the_binding()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var field = await stand.LegacyMapAsync(stand.Month(1));
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await stand.PointsAsync(Local2026, 10, _ => 3m, field);
        await using var provider = BuildProvider();

        await RunInScopeAsync(provider, stand);
        await RunInScopeAsync(provider, stand);

        Assert.Equal((744m, 1), (await stand.CellAsync(stand.Month(1)), await stand.AuditCountAsync()));
    }

    /// <summary>
    /// Two sources map one cell, set up before that was refused. The number is that of the mapping with the higher number, as for two
    /// mappings of one source, whichever job ran last.
    /// </summary>
    /// <remarks>Suspected red: 744, the number of the job that ran last.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task The_number_of_a_cell_with_two_sources_does_not_depend_on_which_job_ran_last()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        var field = await stand.LegacyMapAsync(stand.Month(1));
        var (entity, otherField) = await MapOfAnotherSourceAsync(stand, stand.Month(1));
        try
        {
            await stand.PointsAsync(Local2026, 31 * 24, _ => 1m, field);
            var store = new CollectionStore(stand.Db, new TestClock(AfterAll));
            var run = await store.StartRunAsync(entity, Local2026, Local2026.AddHours(10), false, null, CancellationToken.None);
            await store.UpsertRawPointsAsync(
                run, entity,
                [.. Enumerable.Range(0, 10).Select(h => new SourceDataPoint(otherField, Local2026.AddHours(h), 3m, null, null, "Good"))],
                CancellationToken.None);
            await using var provider = BuildProvider();

            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
                    new MaterializeTask(
                        entity, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                        stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31)),
                    Substitute.For<IJobProgress>(),
                    CancellationToken.None);
            }

            Assert.Equal(30m, await stand.CellAsync(stand.Month(1)));
            await RunInScopeAsync(provider, stand);
            Assert.Equal(30m, await stand.CellAsync(stand.Month(1)));
        }
        finally
        {
            await stand.Db.RawDataPoints.Where(p => p.SourceEntityId == entity).ExecuteDeleteAsync();
        }
    }

    /// <summary>A bound number of the row of March, kept in January; March has lost the row, and the source has taken its points back.</summary>
    private async Task<(Stand Stand, int Column)> TakenBackAsync()
    {
        var stand = await RowOfMarchAsync();
        var column = stand.Chain.ColumnDefIds[1];
        await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var march = Local2026.AddMonths(2);
        await stand.PointsAsync(march, 31 * 24, _ => 1m);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.Db.TableRows.Where(r => r.PeriodKeyValue == 202603
                && stand.Db.TableInstances.Any(i => i.PeriodKeyValue == 202603 && i.Id == r.TableInstanceId && i.DocumentId == stand.Chain.DocumentId))
            .ExecuteDeleteAsync();
        _ = await new CollectionStore(stand.Db, new TestClock(AfterAll)).DeleteMissingRawPointsAsync(
            stand.EntityId, stand.Field, march, march.AddDays(31), [], CancellationToken.None);
        return (stand, column);
    }

    private static Task<int> RowsOfMarchAsync(Stand stand)
        => stand.Db.TableRows.AsNoTracking().CountAsync(r => r.PeriodKeyValue == 202603 && !r.IsDeleted
            && stand.Db.TableInstances.Any(i => i.PeriodKeyValue == 202603 && i.Id == r.TableInstanceId && i.DocumentId == stand.Chain.DocumentId));

    /// <summary>A mapping of an entity of its own on the row of the stand; written later than every mapping of the stand.</summary>
    private static async Task<(int EntityId, string Field)> MapOfAnotherSourceAsync(Stand stand, int column)
    {
        var id = await CellSourceBindingTestKit.RawFieldMapAsync(stand.Db, column);
        var map = await stand.Db.EntityFieldMaps.SingleAsync(m => m.Id == id);
        map.SetMaterialization(await CellSourceBindingTestKit.RowKeyAsync(stand.Db, stand.Chain, 0), AggregationKind.Sum);
        await stand.Db.SaveChangesAsync();
        return (map.SourceEntityId, map.SourceField);
    }
}
