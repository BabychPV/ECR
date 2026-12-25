// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.ClearedNumber.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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
