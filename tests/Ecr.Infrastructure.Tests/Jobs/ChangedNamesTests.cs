// tests/Ecr.Infrastructure.Tests/Jobs/ChangedNamesTests.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What a change of month columns means to a script that reads their table by name.</summary>
public sealed class ChangedNamesTests
{
    /// <summary>
    /// The same code is January in one version of the template and February in the next one, and both changed. The script takes one month by the name: it is
    /// out of date, whichever of the two it is. Mutation: the month kept by the code of the column, the last one wins - one month of each case is lost.
    /// </summary>
    /// <param name="first">Month of the version that is added first.</param>
    /// <param name="second">Month of the other one.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void A_code_that_is_another_month_in_another_version_keeps_both_months(int first, int second)
    {
        var changed = new ChangedNames();
        foreach (var month in new[] { first, second })
        {
            var (snapshot, column) = Version((byte)month);
            changed.AddMonth(snapshot, column, byTable: false);
        }

        Assert.True(IsRead(changed, taken: 1));
        Assert.True(IsRead(changed, taken: 2));
        Assert.False(IsRead(changed, taken: 3));
    }

    /// <summary>
    /// The text is not known to name all it takes. A row that was there before is asked by the names and their months; a new row, and a text that cannot be
    /// read, stand for any column. Mutation: <c>named</c> not asked - the first case is red; <c>newRow</c> not asked - the third.
    /// </summary>
    /// <param name="named">Name in the text; <c>null</c> - the text cannot be read.</param>
    /// <param name="taken">Month it is taken for; January changed.</param>
    /// <param name="newRow">The table got a row.</param>
    /// <param name="expected">The month is out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("QTY", 3, false, false)]
    [InlineData("QTY", 1, false, true)]
    [InlineData("QTY", 3, true, true)]
    [InlineData("OTHER", 1, false, false)]
    [InlineData(null, 3, false, true)]
    public void A_table_read_whole_is_asked_by_the_names_of_the_text(string? named, int taken, bool newRow, bool expected)
    {
        var changed = new ChangedNames();
        var (snapshot, column) = Version(1);
        changed.AddMonth(snapshot, column, byTable: false);

        Assert.Equal(
            expected,
            changed.IsReadFromIn(
                "T", read: null, named is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { named },
                _ => new MonthIndexes(new HashSet<int> { taken }, new HashSet<int>(), Unknown: false), month: 3, newRow));
    }

    /// <summary>Whether March is out of date for a script that takes <c>T.QTY[taken]</c>.</summary>
    private static bool IsRead(ChangedNames changed, int taken)
        => changed.IsReadFromIn(
            "T", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "QTY" }, named: null,
            _ => new MonthIndexes(new HashSet<int> { taken }, new HashSet<int>(), Unknown: false), month: 3, newRow: false);

    /// <summary>A version whose column <c>V</c> is the given month of <c>QTY</c>.</summary>
    private static (TemplateVersionSnapshot Snapshot, ColumnDef Column) Version(byte month)
    {
        var sheet = new SheetDef(month, EcrCode.Create("S"), Text("Sheet"), 1);
        SetId(sheet, month);
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Text("Table"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        SetId(table, 10 + month);
        var column = new ColumnDef(table.Id, EcrCode.Create("V"), Text("Value"), 1, CellDataType.Decimal);
        SetId(column, 20 + month);
        column.SetMonth(true, month);
        table.AddColumn(column);
        sheet.AddTable(table);
        var snapshot = new TemplateVersionSnapshot(
            month, 1, [sheet], new Dictionary<int, ColumnDef> { [column.Id] = column }, new Dictionary<(int TableDefId, string RowKey), RowDef>())
        {
            MonthInputAliases = new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>
            {
                [(table.Id, month)] = [new MonthInputAlias(table.Id, "QTY", month, column.Id)],
            },
        };
        return (snapshot, column);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static void SetId(Entity<int> entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
