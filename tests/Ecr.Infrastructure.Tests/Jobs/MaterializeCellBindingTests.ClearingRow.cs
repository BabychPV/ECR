// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.ClearingRow.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F110: a clearing creates no row. It is written from March, but the number, and nothing else, lies in January.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// The source takes the points of March back, the row is only in January. The number goes from January and March gets no row: an empty row
    /// there is one more line on the page of March and in the export. The number is of March, so an approved January does not hold it.
    /// </summary>
    /// <param name="januaryApproved">The month that keeps the number is approved.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_taken_back_creates_no_row_in_March(bool januaryApproved)
    {
        var (stand, _) = await TakenBackAsync();
        await using var cleanup = stand;
        if (januaryApproved)
        {
            await ApproveMonthAsync(stand, 202601);
        }

        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        var left = string.Join(", ", (await NumbersAsync(stand)).Where(n => n.Value is not null).Select(n => $"{n.Value:0} in {n.Period}"));
        var rows = await RowsOfMarchAsync(stand);
        Assert.True(left.Length == 0 && rows == 0, $"Numbers left: [{left}], rows March has got: {rows}.");
    }

    /// <summary>March is approved: the number it shows is not taken back, wherever it is kept, and March gets no row.</summary>
    /// <remarks>A guard: a clearing sent to January is judged by the state of March all the same.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_of_an_approved_March_is_not_taken_back_from_January()
    {
        var (stand, column) = await TakenBackAsync();
        await using var cleanup = stand;
        await ApproveMonthAsync(stand, 202603);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        Assert.Equal(0, await RowsOfMarchAsync(stand));
    }

    /// <summary>
    /// One number for the whole year, shown by an approved February. It is written from March only while January is closed. March has no such
    /// row, so the rules of an existing cell are not asked; the number of February stays all the same.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_an_approved_February_shows_is_not_taken_back_through_March()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = await TakeBackAsync(stand);
        await ApproveMonthAsync(stand, 202602);
        await stand.SetStateAsync(202601, PeriodState.Closed);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        Assert.Equal(0, await RowsOfMarchAsync(stand));
    }

    /// <summary>March is submitted: it takes the values of a source, and a clearing adds no row to it, so it is not held back for one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_of_a_submitted_March_without_its_row_is_taken_back()
    {
        var (stand, _) = await TakenBackAsync();
        await using var cleanup = stand;
        var march = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, 202603);
        march.Submit(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(march);
        await stand.Db.SaveChangesAsync();
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.DoesNotContain(await NumbersAsync(stand), n => n.Value is not null);
        Assert.Equal(0, await RowsOfMarchAsync(stand));
    }

    /// <summary>
    /// The number was split between two permits. The parts go with the number, also when its month has no row: parts left behind would be
    /// taken for the split of the next number and stand in the report by permit instead of it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "clearing-creates-no-row")]
    public async Task A_number_taken_back_takes_its_permit_parts_with_it()
    {
        var (stand, column) = await TakenBackAsync();
        await using var cleanup = stand;
        await SplitBetweenPermitsAsync(stand, column);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.DoesNotContain(await NumbersAsync(stand), n => n.Value is not null);
        Assert.Equal(0, await RowsOfMarchAsync(stand));
        Assert.Equal(0, await stand.Db.CellPermitParts.AsNoTracking().CountAsync(p => p.DocumentId == stand.Chain.DocumentId));
    }

    /// <summary>A permit in the header of the document, changed in the middle of March, and the number of March in two parts.</summary>
    private static async Task SplitBetweenPermitsAsync(Stand stand, int column)
    {
        var db = stand.Db;
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Permit" });
        var registry = new RegistryDef(EcrCode.Create($"PRM_CR{tag}"), name, isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var type = new PermitTypeDef(EcrCode.Create($"CR{tag}"), name, PermitCategory.Air, registry.Id);
        type.Publish(null, AfterAll);
        db.PermitTypeDefs.Add(type);
        var first = new RegistryEntry(registry.Id, EcrCode.Create("P1"), name);
        var second = new RegistryEntry(registry.Id, EcrCode.Create("P2"), name);
        db.RegistryEntries.AddRange(first, second);
        var field = new HeaderFieldDef(stand.Chain.TemplateVersionId, EcrCode.Create("PermitRef"), name, 1, CellDataType.Lookup);
        field.SetLookup(registry.Id);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync();

        var (document, table, row) = (stand.Chain.DocumentId, stand.Chain.TableDefId, stand.Chain.RowIds[0]);
        var rowKey = await db.TableRows.Where(r => r.Id == row).Select(r => r.RowKeyValue).SingleAsync();
        db.DocumentHeaderValues.Add(new DocumentHeaderValue(document, field.Id, new DocumentHeaderValueData { ValueRegistryEntryId = first.Id }));
        db.PermitSegments.Add(PermitSegment.ForHeader(
            document, field.Id, new DateOnly(2026, 3, 16), second.Id, await CellSourceBindingTestKit.AnyUserIdAsync(db), AfterAll));
        db.CellPermitParts.Add(new CellPermitPart(
            202603, document, table, null, rowKey, column, 1, first.Id, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 15), 360m));
        db.CellPermitParts.Add(new CellPermitPart(
            202603, document, table, null, rowKey, column, 2, second.Id, new DateOnly(2026, 3, 16), new DateOnly(2026, 3, 31), 384m));
        await db.SaveChangesAsync();
    }

    private async Task<(Stand Stand, int Column)> TakenBackAsync()
    {
        var stand = await RowOfMarchAsync();
        return (stand, await TakeBackAsync(stand));
    }

    /// <summary>A bound number written from March and kept in January; March has lost the row, and the source has taken its points back.</summary>
    private async Task<int> TakeBackAsync(Stand stand)
    {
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
        return column;
    }

    private static async Task ApproveMonthAsync(Stand stand, int month)
    {
        var state = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, month);
        state.Submit(userId: 1, AfterAll);
        state.Approve(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(state);
        await stand.Db.SaveChangesAsync();
    }

    private static Task<int> RowsOfMarchAsync(Stand stand)
        => stand.Db.TableRows.AsNoTracking().CountAsync(r => r.PeriodKeyValue == 202603 && !r.IsDeleted
            && stand.Db.TableInstances.Any(i => i.PeriodKeyValue == 202603 && i.Id == r.TableInstanceId && i.DocumentId == stand.Chain.DocumentId));
}
