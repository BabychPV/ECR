// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.ConvertYearTable.cs
using Ecr.Application.Errors;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>convert-mapping-of-year-table: a table kept once a year whose cells are filled by mappings gets to bindings by the conversion.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// A mapping with collected data in a year table: it can not be removed, so the conversion is the only way to a binding. The number a
    /// person typed stays and is marked.
    /// </summary>
    /// <param name="monthColumn">A column of January; otherwise one number for the whole year, written from March.</param>
    /// <remarks>
    /// Known red by reading: nothing is converted (<c>bindingRoutedTable</c> for a column of a month, <c>bindingNotMonthColumn</c> for the other).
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
}
