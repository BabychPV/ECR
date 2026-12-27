// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.ClearedNumber.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F145: a person empties a cell that a field mapping fills. The next load brings the number of the source again.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>The cell is kept in January and loaded from March; the journal says either "no value" or "empty text" for the emptied cell.</summary>
    /// <param name="yearLayout">A year table, so that the journal of the whole year is asked; otherwise an ordinary one.</param>
    /// <param name="journalled">What the journal holds as the new value.</param>
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_mapped_cell_a_person_emptied_gets_the_number_of_the_source_again(bool yearLayout, string? journalled)
    {
        var stand = await YearLayoutStandAsync(yearLayout, documents: 1, months: 3);
        await using var cleanup = stand;
        var (column, month) = (stand.Chain.ColumnDefIds[1], yearLayout ? 3 : 1);
        var field = await stand.LegacyMapAsync(column);
        await stand.PointsAsync(Local2026.AddMonths(month - 1), 31 * 24, _ => 1m, field);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, month);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await EmptyAsync(stand, column, journalled);
        await RunMonthAsync(provider, stand, month);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        Assert.Equal("Integration", await stand.LastOriginAsync(column));
    }

    /// <summary>The emptied cell belongs to an approved month: it stays as it was approved.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task An_emptied_mapped_cell_of_an_approved_month_stays_empty()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var field = await stand.LegacyMapAsync(column);
        await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 1m, field);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);
        await EmptyAsync(stand, column, string.Empty);
        var january = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, 202601);
        january.Submit(userId: 1, AfterAll);
        january.Approve(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(january);
        await stand.Db.SaveChangesAsync();

        await RunMonthAsync(provider, stand, 3);
        Assert.All(await NumbersAsync(stand), n => Assert.Null(n.Value));
    }

    /// <summary>F145f: nobody asks a source that is switched off, by itself or with its connection; the page of the cell has to know it.</summary>
    /// <param name="bound">The cell has a binding; otherwise a field mapping.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_source_of_a_cell_says_whether_it_is_switched_off(bool bound)
    {
        await using var stand = await MonthlyStandAsync(PeriodState.Open);
        var column = bound ? stand.Month(1) : stand.Chain.ColumnDefIds[1];
        if (bound)
        {
            await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        }
        else
        {
            await stand.LegacyMapAsync(column);
        }

        var entity = stand.EntityId;
        var source = await stand.Db.SourceEntities.Where(e => e.Id == entity).Select(e => e.DataSourceId).SingleAsync();
        var connectionWasOn = await stand.Db.DataSources.Where(s => s.Id == source).Select(s => s.IsActive).SingleAsync();
        try
        {
            await SwitchAsync(stand, source, entityOn: true, connectionOn: true);
            Assert.True(await IsOnAsync(stand, bound, column));

            await SwitchAsync(stand, source, entityOn: false, connectionOn: true);
            Assert.False(await IsOnAsync(stand, bound, column));

            await SwitchAsync(stand, source, entityOn: true, connectionOn: false);
            Assert.False(await IsOnAsync(stand, bound, column));
        }
        finally
        {
            await SwitchAsync(stand, source, entityOn: false, connectionWasOn);
        }
    }

    private static async Task SwitchAsync(Stand stand, int source, bool entityOn, bool connectionOn)
    {
        var entity = stand.EntityId;
        await stand.Db.SourceEntities.Where(e => e.Id == entity).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, entityOn));
        await stand.Db.DataSources.Where(s => s.Id == source).ExecuteUpdateAsync(s => s.SetProperty(d => d.IsActive, connectionOn));
    }

    /// <summary>By the name of the property: the test compiles on the code before the repair as well, where nothing says it.</summary>
    private static async Task<bool?> IsOnAsync(Stand stand, bool bound, int column)
    {
        var store = new CellSourceStore(stand.Db, Substitute.For<IUnitCatalog>());
        var row = await KeyAsync(stand);
        var map = bound
            ? (await store.BindingAsync(
                stand.Chain.TableInstanceId, stand.Chain.PeriodKey.Value, stand.Chain.TableDefId, column, row, CancellationToken.None))?.Map
            : Assert.Single(await store.MapsAsync(column, row, 5, CancellationToken.None));
        Assert.NotNull(map);
        return (bool?)map.GetType().GetProperty("SourceIsActive")?.GetValue(map);
    }

    /// <summary>What the page of January leaves behind when a person empties the cell.</summary>
    private static async Task EmptyAsync(Stand stand, int column, string? journalled)
    {
        var (period, row) = (stand.Chain.PeriodKey.Value, stand.Chain.RowIds[0]);
        await stand.Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {period} AND Id = {row};
            UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE PeriodKey = {period} AND TableRowId = {row} AND ColumnDefId = {column};
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT SYSUTCDATETIME(), {period}, {stand.Chain.DocumentId}, Id, RowKey, {column}, N'744', {journalled}, 1, {CellChangeOrigins.UserEdit}, 0
              FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {row};
            """);
    }
}
