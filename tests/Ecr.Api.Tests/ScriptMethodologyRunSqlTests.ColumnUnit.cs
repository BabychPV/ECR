// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.ColumnUnit.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A result of a methodology and its column in different units: the page shows the unit of the column, so the stored number must be in it.
/// </summary>
public sealed partial class ScriptMethodologyRunSqlTests
{
    /// <summary>20 t: 20 000 in a column in kg; a column of another dimension or without a unit gets the number as it was calculated.</summary>
    [Theory]
    [InlineData("kg", 20000, "kg")]
    [InlineData("t", 20, "t")]
    [InlineData("m3", 20, "t")]
    [InlineData(null, 20, "t")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_result_is_stored_in_the_unit_of_its_column(string? columnUnit, int expected, string expectedUnit)
    {
        var f = await ArrangeAsync(209907);
        await InsertValuesAsync(f, ("gas", 10m));
        await SetColumnUnitAsync(f, f.OutAColumnId, columnUnit);
        var (_, versionId) = await PublishScriptAsync(
            f, "U", $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput Y: t = row.{f.C2} * 2;", [("Y", f.OutAColumnId)]);
        await SetOutputUnitAsync(f, versionId, "t");

        await RunJobAsync(f.Document, sheetDefId: null);

        Assert.Equal([$"Y|{expected}|{expectedUnit}"], await ShapeWithUnitsAsync(f));
    }

    /// <summary>One result goes to two tables, and only the column of the first is in kg.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Each_table_gets_the_result_in_the_unit_of_its_own_column()
    {
        var f = await ArrangeAsync(209908);
        await InsertValuesAsync(f, ("gas", 10m));
        var third = await CreateThirdTableAsync(f);
        await SetColumnUnitAsync(f, f.OutAColumnId, "kg");
        await SetColumnUnitAsync(f, third.OutColumnId, "t");
        var (methodologyId, versionId) = await PublishScriptAsync(
            f, "V", $"rows from {f.TableCode}, {third.TableCode};\noutput Y: t = row.{f.C2} * 2;", [("Y", f.OutAColumnId)]);
        await SetOutputUnitAsync(f, versionId, "t");
        await using (var db = f.Builder.CreateContext())
        {
            db.CalculationBindings.Add(new CalculationBinding(third.TableDefId, third.OutColumnId, methodologyId, "Y", "{}"));
            await db.SaveChangesAsync();
        }

        await RunJobAsync(f.Document, sheetDefId: null);

        Assert.Equal(["Y|14|t", "Y|20000|kg"], await ShapeWithUnitsAsync(f));
    }

    /// <summary>
    /// Bindings from before the check: one result goes to a column in t and to one in kg of the same table. The column in the unit of the result showed the
    /// right number, and a conversion for the other column must not take it away.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_column_in_the_unit_of_the_result_keeps_its_number_when_another_column_has_another_unit()
    {
        var f = await ArrangeAsync(209911);
        await InsertValuesAsync(f, ("gas", 10m));
        var second = await AddCalculatedColumnAsync(f, $"OUT2_{f.Tag}", ordinal: 12);
        await SetColumnUnitAsync(f, f.OutAColumnId, "t");
        await SetColumnUnitAsync(f, second, "kg");
        var (methodologyId, versionId) = await PublishScriptAsync(
            f, "W", $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput Y: t = row.{f.C2} * 2;", [("Y", f.OutAColumnId)]);
        await SetOutputUnitAsync(f, versionId, "t");
        await using (var db = f.Builder.CreateContext())
        {
            db.CalculationBindings.Add(new CalculationBinding(f.Document.TableDefId, second, methodologyId, "Y", "{}"));
            await db.SaveChangesAsync();
        }

        await RunJobAsync(f.Document, sheetDefId: null);

        Assert.Equal(["Y|20|t"], await ShapeWithUnitsAsync(f));
    }

    private static async Task SetColumnUnitAsync(Fixture f, int columnId, string? unitCode)
    {
        if (unitCode is null)
        {
            return;
        }

        await using var db = f.Builder.CreateContext();
        var unitId = await db.Units.Where(u => u.Code == unitCode).Select(u => u.Id).SingleAsync();
        (await db.ColumnDefs.SingleAsync(c => c.Id == columnId)).SetUnit(unitId);
        await db.SaveChangesAsync();
    }

    private static async Task SetOutputUnitAsync(Fixture f, int versionId, string unitCode)
    {
        await using var db = f.Builder.CreateContext();
        var unitId = await db.Units.Where(u => u.Code == unitCode).Select(u => u.Id).SingleAsync();
        await db.MethodologyOutputs.Where(o => o.MethodologyVersionId == versionId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.UnitId, unitId));
    }

    private async Task<List<string>> ShapeWithUnitsAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var units = await db.Units.ToDictionaryAsync(u => u.Id, u => u.Code);
        var rows = await new Ecr.Infrastructure.Persistence.CalculationResultStore(db, new TestClock(Now))
            .ReadCurrentAsync(f.Document.DocumentId, f.Document.PeriodKey.Value, default);
        return
        [
            .. rows.Select(r => FormattableString.Invariant($"{r.OutputCode}|{r.Value:0.####}|{units[r.UnitId]}")).Order(StringComparer.Ordinal),
        ];
    }
}
