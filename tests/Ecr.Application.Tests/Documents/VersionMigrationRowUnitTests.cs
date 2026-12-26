using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>F82: a document moves to a version whose rows got a unit; another unit instead of one makes the same numbers other numbers.</summary>
[Trait("Requirement", "F82")]
public sealed class VersionMigrationRowUnitTests
{
    private const int Percent = 11;
    private const int Density = 12;

    [Theory]
    [InlineData(null, Percent, "UnitRelabeled", ChangeClass.Safe)]
    [InlineData(Percent, Density, "Modified", ChangeClass.Guarded)]
    [InlineData(Percent, null, "Modified", ChangeClass.Guarded)]
    public void A_first_unit_is_safe_another_one_is_guarded(int? before, int? after, string kind, ChangeClass expected)
    {
        var plan = PlanOf(before, after);

        var item = Assert.Single(plan.Items);
        Assert.Equal((kind, expected, 8L, "UnitId"), (item.Kind, item.ChangeClass, item.Values, item.Field));
        Assert.Equal(expected == ChangeClass.Guarded, plan.RefusalsFor(VersionMigrationMode.Safe).Contains("guardedWithData"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Percent)]
    public void The_same_unit_is_no_change(int? unit) => Assert.Empty(PlanOf(unit, unit).Items);

    private static VersionMigrationPlan PlanOf(int? before, int? after)
    {
        var (from, columnId, rowId) = Version(1, 100, before);
        var (to, _, _) = Version(2, 200, after);
        return VersionMigrationPlanner.Plan(
            from, to, [new VersionMigrationCellUsage(columnId, rowId, 8)], new Dictionary<int, long>(), renames: null);
    }

    private static (Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot Snapshot, int ColumnId, int RowId) Version(int id, int firstId, int? unit)
    {
        var builder = new TemplateBuilder { TemplateVersionId = id, NextId = firstId };
        var table = builder.Table(builder.Sheet("Lab"), "Gas", layout: TableLayoutKind.PerPeriodInstance);
        var column = builder.Column(table, "Value");
        var row = builder.Row(table, "METHANE");
        row.SetUnit(unit);
        return (builder.Build(), column.Id, row.Id);
    }
}
