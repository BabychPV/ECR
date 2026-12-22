using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// fx-binding-change-marks-months: which columns take their numbers from other bindings after a move to another template version.
/// </summary>
public sealed class VersionMigrationBindingsTests
{
    private const int Source = 100;
    private const int Target = 200;

    [Theory]
    [InlineData("A:M1:X", "A:M1:X", "")]
    [InlineData("A:M1:X", "A:M1:x", "")]
    [InlineData("A:M1:X:K=5", "A:M1:X:K=5", "")]
    [InlineData("A:M1:X:K=5", "A:M1:X:K=6", "S.T.A")]
    [InlineData("A:M1:X", "A:M2:X", "S.T.A")]
    [InlineData("A:M1:X", "A:M1:Y", "S.T.A")]
    [InlineData("A:M1:X", "", "S.T.A")]
    [InlineData("", "A:M1:X", "S.T.A")]
    [InlineData("A:M1:X A:M2:X", "A:M2:X A:M1:X", "S.T.A")]
    [InlineData("", "NEW:M1:X", "")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public void Columns_whose_bindings_differ_are_named(string before, string after, string paths)
    {
        var (from, to) = (Version(1, Source), Version(2, Target, "NEW"));

        Assert.Equal(paths, Paths(from, to, before, after));
    }

    /// <summary>The month columns show every methodology bound to the table, also through a column that the source version does not have.</summary>
    [Theory]
    [InlineData("A:M1:X", "A:M1:X NEW:M1:Y", "")]
    [InlineData("A:M1:X", "A:M1:X NEW:M2:Y", "S.T")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public void Table_with_month_columns_also_compares_its_methodologies(string before, string after, string paths)
    {
        var (from, to) = (MonthVersion(1, Source, "JAN"), MonthVersion(2, Target, "JAN", "NEW"));

        Assert.Equal(paths, Paths(from, to, before, after));
    }

    /// <summary>A column that becomes month columns: each of them must have the bindings of the one.</summary>
    [Theory]
    [InlineData("A_M01:M1:X A_M02:M1:X", "")]
    [InlineData("A_M01:M1:X", "S.T.A")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public void Column_split_into_months_is_compared_with_each_of_them(string after, string paths)
    {
        var from = Version(1, Source);
        var to = Version(2, Target, "A_M01", "A_M02");
        var plan = Plan(from, to);
        plan = plan with
        {
            Columns = [.. plan.Columns.Where(c => c.SourceColumnDefId != Id(from, "A"))],
            MonthColumns =
            [
                new VersionMigrationMonthColumn(Id(from, "A"), 1, Id(to, "A_M01"), Target),
                new VersionMigrationMonthColumn(Id(from, "A"), 2, Id(to, "A_M02"), Target),
            ],
        };

        Assert.Equal(paths, Join(VersionMigrationBindings.Find(from, to, plan, Bindings(from, "A:M1:X"), Bindings(to, after))));
    }

    /// <summary>The line says what was bound and what will be, with the codes of the columns.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public void Line_names_the_bindings_before_and_after()
    {
        var (from, to) = (Version(1, Source), Version(2, Target));

        var item = Assert.Single(VersionMigrationBindings.Find(
            from, to, Plan(from, to), Bindings(from, "A:M1:X"), Bindings(to, "A:M1:X A:M2:Y:K=5"))).Item;

        Assert.Equal(("M1: X", "M1: X; M2: Y (K = 5)"), (item.OldValue, item.NewValue));
        Assert.Equal(VersionMigrationBindings.ItemKind, item.Kind);
    }

    private static string Paths(TemplateVersionSnapshot from, TemplateVersionSnapshot to, string before, string after)
        => Join(VersionMigrationBindings.Find(from, to, Plan(from, to), Bindings(from, before), Bindings(to, after)));

    private static string Join(IReadOnlyList<VersionMigrationBindingDifference> found) => string.Join(' ', found.Select(d => d.Item.Path));

    private static VersionMigrationPlan Plan(TemplateVersionSnapshot from, TemplateVersionSnapshot to)
        => VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>());

    private static int Id(TemplateVersionSnapshot version, string code) => version.ColumnsById.Values.Single(c => c.Code.ToString() == code).Id;

    /// <summary>"COLUMN:METHODOLOGY:OUTPUT[:COLUMN=VALUE]" separated by spaces.</summary>
    private static List<ActiveColumnBinding> Bindings(TemplateVersionSnapshot version, string text)
        => [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t =>
        {
            var parts = t.Split(':');
            var match = parts.Length < 4 ? "{}" : $$"""{"{{Id(version, parts[3].Split('=')[0])}}":"{{parts[3].Split('=')[1]}}"}""";
            return new ActiveColumnBinding(Id(version, parts[0]), "T", parts[0], parts[1], parts[2], match);
        })];

    private static TemplateVersionSnapshot Version(int versionId, int firstId, params string[] extra)
        => MonthVersion(versionId, firstId, null, extra);

    private static TemplateVersionSnapshot MonthVersion(int versionId, int firstId, string? monthColumn, params string[] extra)
    {
        var sheet = new SheetDef(versionId, EcrCode.Create("S"), Name("S"), 1);
        SetId(sheet, versionId * 10);
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, firstId);
        var id = firstId;
        string[] codes = ["K", "A", .. extra, .. monthColumn is null ? Array.Empty<string>() : [monthColumn]];
        foreach (var code in codes)
        {
            var column = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), ++id, CellDataType.Decimal);
            SetId(column, id);
            if (code == monthColumn)
            {
                column.SetMonth(true, 1);
            }

            table.AddColumn(column);
        }

        sheet.AddTable(table);
        return new TemplateVersionSnapshot(
            versionId, PresentationRevision: 0, Sheets: [sheet], ColumnsById: table.Columns.ToDictionary(c => c.Id),
            RowsByKey: new Dictionary<(int, string), RowDef>());
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
