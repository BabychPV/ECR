// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.OneWriter.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>one-writer-of-a-cell: below the person exactly one machine writes a cell; a second one is refused where it is set up.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>A second machine is refused where it is set up: the person who does it can still choose another cell.</summary>
    /// <param name="writer">What fills the cell already.</param>
    /// <remarks>Known red by reading, in every case: the mapping is saved.</remarks>
    [Theory]
    [InlineData("formula")]
    [InlineData("formula of the cell")]
    [InlineData("formula of the row")]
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
            case "formula of the cell":
                await FormulaOfRowAsync(stand, column);
                break;
            case "formula of the row":
                await FormulaOfRowAsync(stand, column: null);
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

    /// <summary>The same for a binding: a formula of the row makes the number of this cell.</summary>
    /// <remarks>Known red by reading: the binding is saved, only a formula of the whole column was looked at.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_binding_is_refused_on_a_cell_with_a_formula_of_its_own()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        var (db, column, entity) = (stand.Db, stand.Month(1), stand.EntityId);
        await FormulaOfRowAsync(stand, column);
        var person = await AdministratorAsync(stand);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, stand.Chain, 0);
        await using var provider = BuildProvider();
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        Exception? refusal;
        try
        {
            refusal = await Record.ExceptionAsync(() => AsPersonAsync(
                provider, person, services => services.GetRequiredService<CreateCellBindingsHandler>().HandleAsync(
                    new CreateCellBindingsCommand(
                        rowKey, [column], entity, stand.Field, AggregationKind.Sum, IsStep: false, Window: null, AllowManualOverride: true, DryRun: false),
                    CancellationToken.None)));
        }
        finally
        {
            await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        }

        Assert.True(refusal is BusinessRuleException { ErrorCode: "ECR-INT-0409" }, $"The new binding: {refusal?.ToString() ?? "saved"}.");
        Assert.Equal(0, await db.CellSourceBindings.CountAsync(b => b.ColumnDefId == column));
    }

    /// <summary>The other way round: a source fills the cell, and a formula of the row is set on it.</summary>
    /// <param name="bound">A binding fills it; otherwise a mapping.</param>
    /// <remarks>Known red by reading: the formula is saved.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_formula_is_refused_on_a_cell_that_a_source_fills(bool bound)
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        var (db, column, tableDefId) = (stand.Db, stand.Month(1), stand.Chain.TableDefId);
        _ = bound
            ? (await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth)).Id.ToString(CultureInfo.InvariantCulture)
            : await stand.LegacyMapAsync(column);
        var person = await AdministratorAsync(stand);
        var role = await db.RoleAssignments.Where(a => a.UserId == person).Select(a => a.RoleId).SingleAsync();
        db.RolePermissions.Add(new RolePermission(role, SaveFormulaDefHandler.Permission));
        await db.SaveChangesAsync();
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, stand.Chain, 0);
        var version = await db.TableDefs.Where(t => t.Id == tableDefId)
            .Join(db.SheetDefs, t => t.SheetDefId, s => s.Id, (_, s) => s.TemplateVersionId).SingleAsync();
        await using var provider = BuildProvider();

        var refusal = await Record.ExceptionAsync(() => AsPersonAsync(
            provider, person, services => services.GetRequiredService<SaveFormulaDefHandler>().HandleAsync(
                version, tableDefId, FormulaScope.Cell, rowKey, new SaveFormulaDefCommand(ExpressionDialect.Template, "1 + 1"),
                CancellationToken.None, column.ToString(CultureInfo.InvariantCulture))));

        Assert.True(refusal is BusinessRuleException { ErrorCode: "ECR-INT-0409" }, $"The new formula: {refusal?.ToString() ?? "saved"}.");
        Assert.Equal(0, await db.FormulaDefs.CountAsync(f => f.TableDefId == tableDefId));
    }

    /// <summary>Pairs from before the check go on; a run of the source names them in one line of the log.</summary>
    /// <remarks>Known red by reading: the run writes no line.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_run_names_the_cells_that_two_machines_fill_in_one_line()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        var (db, entity) = (stand.Db, stand.EntityId);
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.LegacyMapAsync(stand.Month(2));
        var log = new RecordingLogger<CollectionJob>();
        await using var provider = BuildProvider(services =>
        {
            services.AddSingleton<ILogger<CollectionJob>>(log);
            services.AddScoped(_ => Substitute.For<ICollectionRunner>());
            // The run of a source needs what the host gives it: a configuration, here an empty one, and a sender of mail.
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton(Substitute.For<INotificationSender>());
        });
        await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, true));
        try
        {
            await CollectAsync();
            Assert.Empty(log.OfLevel(LogLevel.Warning));

            await stand.LegacyMapAsync(stand.Month(1));
            await FormulaOfRowAsync(stand, stand.Month(2));
            await CollectAsync();
        }
        finally
        {
            await db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false));
        }

        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, stand.Chain, 0);
        var (first, second) = (stand.Month(1), stand.Month(2));
        var codes = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == first || c.Id == second).ToDictionaryAsync(c => c.Id, c => c.Code);
        var line = Assert.Single(log.OfLevel(LogLevel.Warning)).Message;
        Assert.Contains("2 cells", line, StringComparison.Ordinal);
        Assert.Contains($"{codes[first]}/{rowKey} (Binding, Mapping)", line, StringComparison.Ordinal);
        Assert.Contains($"{codes[second]}/{rowKey} (Formula, Mapping)", line, StringComparison.Ordinal);

        async Task CollectAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICollectionJob>().ExecuteAsync(
                new CollectionJobRequest(entity, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)),
                Substitute.For<IJobProgress>(), CancellationToken.None);
        }
    }

    /// <summary>A formula of the first row; without a column it fills every number of the row.</summary>
    private static async Task FormulaOfRowAsync(Stand stand, int? column)
    {
        var (db, tableDefId) = (stand.Db, stand.Chain.TableDefId);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, stand.Chain, 0);
        var row = await db.RowDefs.Where(r => r.TableDefId == tableDefId && r.RowKeyValue == rowKey).Select(r => r.Id).SingleAsync();
        var formula = new FormulaDef(tableDefId, column is null ? FormulaScope.Row : FormulaScope.Cell, "1 + 1", ExpressionDialect.Template);
        if (column is { } id)
        {
            formula.AssignCell(row, id);
        }
        else
        {
            formula.AssignRow(row);
        }

        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
    }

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
