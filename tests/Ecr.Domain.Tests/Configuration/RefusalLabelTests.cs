// tests/Ecr.Domain.Tests/Configuration/RefusalLabelTests.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Configuration;

/// <summary>
/// fx-names-in-config-refusals: who configures a template reads the name of a thing with its code in brackets, in the language of
/// the name; a thing without a name leaves the code to the sentence.
/// </summary>
public sealed class RefusalLabelTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void The_label_is_the_name_with_the_code_in_every_language()
    {
        var label = Text(("en", "Volume"), ("ru", "Объем"), ("kz", " ")).Labelled("VOL");

        Assert.Equal(["en", "ru"], label.Values.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Volume (VOL)", label.Get("en"));
        Assert.Equal("Объем (VOL)", label.Get("ru"));
        Assert.Equal("VOL", Text(("en", "VOL")).Labelled("VOL").Get("en"));
        Assert.Empty(new LocalizedText().Labelled("VOL").Values);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void A_refused_column_setting_names_the_column()
    {
        var column = new ColumnDef(1, EcrCode.Create("VOL"), Text(("en", "Volume")), 1, CellDataType.Decimal);

        var refusal = Assert.Throws<DomainException>(() => column.SetNumericFormat(precision: 2, scale: 5));

        Assert.Equal("Volume (VOL)", Name(refusal, "columnName"));
        Assert.Equal("VOL", refusal.Details!["columnCode"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void A_taken_code_names_both_the_table_and_the_column()
    {
        var table = new TableDef(1, EcrCode.Create("T1"), Text(("en", "Emissions")), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        table.AddColumn(new ColumnDef(1, EcrCode.Create("VOL"), Text(("en", "Volume")), 1, CellDataType.Decimal));

        var refusal = Assert.Throws<DomainException>(
            () => table.AddColumn(new ColumnDef(1, EcrCode.Create("VOL"), Text(("en", "Volume again")), 2, CellDataType.Decimal)));

        Assert.Equal("Emissions (T1)", Name(refusal, "tableName"));
        Assert.Equal("Volume again (VOL)", Name(refusal, "columnName"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void A_refused_row_window_names_the_target_column()
    {
        var target = new ColumnDef(1, EcrCode.Create("NOTE"), Text(("en", "Remark"), ("ru", "Примечание")), 1, CellDataType.String);
        var start = new ColumnDef(1, EcrCode.Create("START_AT"), Text(("en", "Start")), 2, CellDataType.Date);
        var end = new ColumnDef(1, EcrCode.Create("END_AT"), Text(("en", "End")), 3, CellDataType.Date);

        var refusal = Assert.Throws<DomainException>(
            () => RowWindowMap.Create(target, start, end, null, RowWindowSummaryKind.Total, isStep: false, targetUnitId: 1));

        Assert.Equal("Remark (NOTE)", Name(refusal, "targetColumnName"));
        Assert.Equal("Примечание (NOTE)", Assert.IsType<LocalizedText>(refusal.Details!["targetColumnName"]).Get("ru"));
        Assert.Equal("NOTE", refusal.Details!["targetColumn"]);
    }

    private static LocalizedText Text(params (string Language, string Value)[] values)
        => new(values.ToDictionary(v => v.Language, v => v.Value));

    private static string? Name(DomainException refusal, string key)
        => Assert.IsType<LocalizedText>(refusal.Details![key]).Get("en");
}
