// tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetMonthFamilyCoverageTests.cs
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// months-by-data: a dataset reads <c>Volume</c> from a "month is a row" view; the new template version has month columns instead of
/// the column <c>Volume</c>. Whether the value is still there is told by the template, read from the database, not by codes.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ReportDatasetMonthFamilyCoverageTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The value is still there: no warning that the column is gone. The view gives a column with the usual code under the name in the
    /// code, also when the template links it to another name; a column with any other code - under the name the template links it to.
    /// </summary>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Volume_M01", null)]
    [InlineData("Volume_M01", "Volume")]
    [InlineData("Volume_M01", "Density")]
    [InlineData("Jan", "Volume")]
    [InlineData("M1", "Volume")]
    public async Task Month_columns_of_the_value_are_not_reported_as_a_missing_column(string january, string? link)
        => Assert.DoesNotContain("rds.coverage.columnGone", await EvaluateAsync(january, month: 1, link));

    /// <summary>
    /// The code looks like a month of the value, but the column is no month column, or it holds another month and has no link: the view
    /// does not give it as <c>Volume</c>, the dataset comes empty and a person must be warned.
    /// </summary>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Density", null)]
    [InlineData("Volume_M01", null)]
    [InlineData("Volume_M05", (byte)1)]
    public async Task A_code_that_only_looks_like_a_month_does_not_hide_a_missing_column(string code, byte? month)
        => Assert.Contains("rds.coverage.columnGone", await EvaluateAsync(code, month, link: null));

    private async Task<List<string>> EvaluateAsync(string code, byte? month, string? link)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1);
        await using var db = sql.CreateContext();
        db.ColumnDefs.Add(new ColumnDef(doc.TableDefId, EcrCode.Create("Volume"), Text("Volume"), 100, CellDataType.Decimal));
        await db.SaveChangesAsync();
        var first = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
        first.Publish(publishedByUserId: 1, Now);
        await db.SaveChangesAsync();

        var tableCode = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var second = new TemplateVersion(doc.TemplateId, $"9.{Random.Shared.Next(100_000, 999_999)}.0", 1, Now);
        db.TemplateVersions.Add(second);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(second.Id, EcrCode.Create(doc.SheetCode), Text("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create(tableCode), Text("Table"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create(code), Text(code), 1, CellDataType.Decimal);
        if (month is not null)
        {
            column.SetMonth(true, month);
        }

        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        if (link is not null)
        {
            db.MonthInputAliases.Add(new MonthInputAlias(table.Id, link, month!.Value, column.Id));
        }

        second.Publish(publishedByUserId: 1, Now.AddDays(1));
        await db.SaveChangesAsync();

        var template = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync();
        var histories = await new ReportDatasetStore(db).TableHistoriesAsync(
            [new DatasetTableKey(template, doc.SheetCode, tableCode)], null, CancellationToken.None);
        Assert.Equal(2, Assert.Single(histories).Versions.Count(v => v.HasTable));

        var source = new DatasetSourceSpec(
            null, template, doc.SheetCode, tableCode, ReportDatasetSourceShape.MonthRows, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec> { ["Value"] = new(ReportDatasetMapKind.Column, Column: "Volume") });
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, "MonthFamily", new Dictionary<string, string> { ["en"] = "Month family" }, null, null,
            [new("Value", ReportDatasetColumnKind.Number)], [source]);
        return [.. ReportDatasetCoverageRules.Evaluate(spec, histories).Select(d => d.MessageKey)];
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
