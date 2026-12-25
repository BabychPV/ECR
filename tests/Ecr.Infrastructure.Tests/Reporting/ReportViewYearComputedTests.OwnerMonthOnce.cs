// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.OwnerMonthOnce.cs
using System.Globalization;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// area-f-owner-month-once: every view of a year table shows the values of all months in every month, so a report that adds them up must get each
/// value once, and an emptied value must stay empty whatever an older copy in another month holds.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// A data set with bounds inside a year was published while each month showed only its own values. Then the table became a year table. Its
    /// report goes on adding up the rows of the months: September's value must not come once for each month inside the bounds.
    /// </summary>
    [Theory]
    [Trait("Requirement", "area-f-owner-month-once")]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.MonthsInColumns)]
    public async Task A_data_set_with_bounds_inside_a_year_goes_on_counting_a_value_once(TableLayoutKind layoutKind)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId, layoutKind: layoutKind);
            await SetLayoutAsync(v.VersionId, 0);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            for (var period = 209901; period <= 209912; period++)
            {
                await InstanceAsync(doc, period, v.TableId);
            }

            await AddCellAsync(doc, v.TableId, 209909, v.Cols["PLAIN_M09"], 5, calculated: false);
            await GenerateAsync(v.VersionId, routing: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "PLAIN_M09", from: 209904, to: 209912);
            var sum = $"SELECT SUM([September]) FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'";
            Assert.Equal(5m, Assert.Single(await QueryAsync(sum))[0]);

            await SetLayoutAsync(v.VersionId, 1);
            await GenerateAsync(v.VersionId, routing: false);
            string answer;
            await using (var db = _sql.CreateContext())
            {
                var made = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(null, default), r => r.ViewName == view);
                answer = $"{made.Action} {made.Warning}";
            }

            var after = (decimal?)Assert.Single(await QueryAsync(sum))[0];
            Assert.True(after == 5m, string.Create(CultureInfo.InvariantCulture, $"September holds 5 once, its sum is {after:0.##} ({answer})"));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>"Fact by permit" has a row for each stored value. An old copy of September in October's table is not one more value of September.</summary>
    [Fact]
    [Trait("Requirement", "area-f-owner-month-once")]
    public async Task The_fact_by_permit_has_a_value_once_also_with_an_old_copy_in_another_month()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await InstanceAsync(doc, 209909, v.TableId);
            await InstanceAsync(doc, 209910, v.TableId);
            await AddHeaderPermitAsync(v.VersionId, doc); // without a permit the view has no row at all
            await AddCellAsync(doc, v.TableId, 209909, v.Cols["PLAIN_M09"], 5, calculated: false);
            await AddCellAsync(doc, v.TableId, 209910, v.Cols["PLAIN_M09"], 2222, calculated: false);
            await GenerateAsync(v.VersionId, routing: false);
            await ExecuteAsync($"DECLARE @action nvarchar(16); EXEC rpt.usp_GeneratePermitFactView N'{tpl}', N'S', N'T', @action OUTPUT;");

            var rows = await QueryAsync(
                $"SELECT _PeriodKey, [Value] FROM rpt.[{Sanitize($"v_{tpl}_S_T")}_p] WHERE _DocumentId = {doc} AND ColumnCode = N'PLAIN_M09' ORDER BY 1");
            Assert.Equal("209909 5", string.Join("; ", rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {(decimal?)r[1]:0.##}"))));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A published permit type with one permit, which the header of the document names.</summary>
    private async Task AddHeaderPermitAsync(int versionId, long documentId)
    {
        await using var db = _sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"PRM_YO{tag}"), Name("Year permits"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var type = new PermitTypeDef(EcrCode.Create($"YO{tag}"), Name("Year permits"), PermitCategory.Air, registry.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        type.Publish(1, Now);
        var permit = new RegistryEntry(registry.Id, EcrCode.Create($"A{tag}"), Name("A"), 1, Now);
        db.RegistryEntries.Add(permit);
        var field = new HeaderFieldDef(versionId, EcrCode.Create("PERMIT_H"), Name("Permit"), 1, CellDataType.Lookup);
        field.SetLookup(registry.Id);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync();
        db.DocumentHeaderValues.Add(new DocumentHeaderValue(documentId, field.Id, new DocumentHeaderValueData { ValueRegistryEntryId = permit.Id }));
        await db.SaveChangesAsync();
    }

    /// <summary>A year table whose rows are months and which has no month column: its rows stand in every month, its values were entered once.</summary>
    [Theory]
    [Trait("Requirement", "area-f-owner-month-once")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sum_over_a_data_set_counts_a_value_of_a_table_with_months_in_rows_once(bool rowMonths)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddRowMonthVersionAsync(templateId, rowMonths);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            foreach (var period in new[] { 209901, 209903, 209909 })
            {
                await InstanceAsync(doc, period, v.TableId);
            }

            await AddCellAsync(doc, v.TableId, 209901, v.Cols["TYPED"], 3, calculated: false);
            await GenerateAsync(v.VersionId, routing: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "CALC", shared: "TYPED");

            Assert.Equal(3m, Assert.Single(await QueryAsync($"SELECT SUM([Shared]) FROM rpt.[{view}] WHERE _DocumentId = {doc}"))[0]);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// September is empty while October holds an old number for it: emptied by a person, never filled, or its table was never opened. The table
    /// views show what the page shows, whichever month is opened.
    /// </summary>
    [Theory]
    [Trait("Requirement", "area-f-owner-month-once")]
    [InlineData("emptied", TableLayoutKind.MonthsInColumns)]
    [InlineData("emptied", TableLayoutKind.PerPeriodInstance)]
    [InlineData("never filled", TableLayoutKind.MonthsInColumns)]
    [InlineData("never filled", TableLayoutKind.PerPeriodInstance)]
    [InlineData("no table", TableLayoutKind.MonthsInColumns)]
    [InlineData("no table", TableLayoutKind.PerPeriodInstance)]
    public async Task An_empty_month_shows_no_older_copy_of_another_month(string september, TableLayoutKind layoutKind)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId, layoutKind: layoutKind);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            if (september != "no table")
            {
                await InstanceAsync(doc, 209909, v.TableId);
            }

            var october = await InstanceAsync(doc, 209910, v.TableId);
            await AddCellAsync(doc, v.TableId, 209910, v.Cols["PLAIN_M09"], 2222, calculated: false);
            if (september == "emptied")
            {
                await AddCellAsync(doc, v.TableId, 209909, v.Cols["PLAIN_M09"], 1, calculated: false);
                await ExecuteAsync($"UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE TableDefId = {v.TableId} AND PeriodKey = 209909");
            }

            await GenerateAsync(v.VersionId, routing: false);

            var page = (await ScreenAsync(v.VersionId, october.Instance, 209910))
                .SingleOrDefault(c => c.Address.TableRowId == october.R1 && c.Address.ColumnDefId == v.Cols["PLAIN_M09"])?.Value.ValueNumeric;
            var wrong = new List<string>();
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                wrong.AddRange((await QueryAsync($"SELECT _PeriodKey, [PLAIN_M09] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' ORDER BY 1"))
                    .Where(r => (decimal?)r[1] != page)
                    .Select(r => string.Create(CultureInfo.InvariantCulture, $"{view} opened in {r[0]}: '{r[1]}', the page of October shows '{page}'")));
            }

            Assert.True(wrong.Count == 0, string.Join("; ", wrong));
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
