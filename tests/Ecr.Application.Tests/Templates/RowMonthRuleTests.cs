using Ecr.Application.Errors;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>The month of a row in the editor and in a package: 1-12, in a table a year sheet keeps once; the refusal says what to do.</summary>
[Trait("Requirement", "fx-month-rows-two-numbers")]
public sealed class RowMonthRuleTests
{
    [Theory]
    [InlineData(TableLayoutKind.PerPeriodInstance, (byte)12, "err.ECR-TMPL-0422.rowMonthNotYet")] // null again with lane fx-month-rows-two-numbers
    [InlineData(TableLayoutKind.PerPeriodInstance, (byte)13, "err.ECR-TMPL-0422.rowMonthInvalid")]
    [InlineData(TableLayoutKind.MonthsInColumns, (byte)3, "err.ECR-TMPL-0422.rowMonthLayout")]
    [InlineData(TableLayoutKind.Static, (byte)3, "err.ECR-TMPL-0422.rowMonthLayout")]
    [InlineData(TableLayoutKind.Static, (byte)0, null)]
    [InlineData(TableLayoutKind.MonthsInColumns, null, null)]
    public void Month_is_checked(TableLayoutKind layout, byte? month, string? refusal)
    {
        var table = new TableDef(
            1, EcrCode.Create("T1"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Table" }), 1, layout, TableRowMode.Fixed);

        var thrown = Record.Exception(() => RowExportRules.ValidateMonth(table, "R1", month));

        Assert.Equal(refusal, (thrown as BusinessRuleException)?.Details?["messageKey"]);
    }
}
