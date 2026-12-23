using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-ms-script-rules, AC-P: the rules of a script are derived when it is published and only read afterwards. A recalculation of a
/// version with forty derived rules takes exactly the commands of one without any, and writes the same results.
/// </summary>
/// <remarks>Fails if the run derives the rules itself (a look-up per registry entry) or reads them one by one.</remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-ms-script-rules")]
    public async Task Derived_rules_add_no_command_to_a_recalculation()
    {
        var f = await ArrangeAsync(209908);
        await InsertValuesAsync(f, ("gas", 10m), ("gas", 5m), ("oil", 7m));
        var (_, versionId) = await PublishScriptAsync(
            f, "D", $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput Y: kg = row.{f.C2} * 2;", [("Y", f.OutAColumnId)]);

        _ = await MeasureJobAsync(f);   // the first run has nothing to replace
        var (_, without) = await MeasureJobAsync(f);
        var before = await ShapeAsync(f);

        await using (var db = f.Builder.CreateContext())
        {
            var columnId = f.Document.ColumnDefIds[0];
            await new MethodologyStore(db).ReplaceDerivedRulesAsync(
                versionId,
                [
                    MethodologyRule.Derived(versionId, 1, $"{{\"{columnId}\":\"gas\"}}", $"row.{f.C1} == \"gas\""),
                    .. Enumerable.Range(2, 39).Select(i => MethodologyRule.Derived(versionId, i, $"{{\"{columnId}\":\"k{i}\"}}", $"row.{f.C1} == \"k{i}\"")),
                ],
                null, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        _ = await MeasureJobAsync(f);
        var (_, with) = await MeasureJobAsync(f);

        Assert.Equal(["Y|10", "Y|20"], before);
        Assert.Equal(before, await ShapeAsync(f));
        Assert.True(with == without, $"commands of a run: {without} without derived rules, {with} with 40");
    }
}
