using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>F326: a move gave the table of a year sheet another code. A data set by either code counts every value once.</summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// The project moves to version 2 (a year sheet, table T2) from January or from July; the project beside it stays on version 1 (table T, of a
    /// year or of a month each). Both have 11 shared in January and 5 in September. The stable view of either code has the rows of both tables of
    /// the moved project, so the data set has to know the year rows under both codes; the project beside it is only in the one of its code.
    /// </summary>
    [Theory]
    [InlineData(1, 1, "T", 1, 1)]
    [InlineData(1, 1, "T2", 1, 0)]
    [InlineData(0, 1, "T", 1, 12)]
    [InlineData(0, 1, "T2", 1, 0)]
    [InlineData(1, 7, "T", 1, 1)]
    [InlineData(1, 7, "T2", 1, 0)]
    [InlineData(0, 7, "T", 7, 12)]
    [InlineData(0, 7, "T2", 7, 0)]
    [Trait("Requirement", "F326")]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_data_set_counts_a_year_sheet_once_under_both_codes_of_its_table(
        int layoutBefore, int movedFrom, string asked, int rowsMoved, int rowsBeside)
    {
        try
        {
            var (tpl, moved, beside) = await RenamedTableAsync(layoutBefore, movedFrom, columnsToo: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09", table: asked);

            Assert.Equal(
                ($"{rowsMoved} rows, 11, 5", rowsBeside == 0 ? "0 rows, -, -" : $"{rowsBeside} rows, 11, 5"),
                (await YearSumsAsync(view, moved), await YearSumsAsync(view, beside)));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>"A month is a row" has a rule of its own in the view: each value in its own month, under both codes.</summary>
    [Theory]
    [InlineData("T")]
    [InlineData("T2")]
    [Trait("Requirement", "F326")]
    public async Task Month_rows_count_a_year_sheet_once_under_both_codes_of_its_table(string asked)
    {
        try
        {
            var (tpl, moved, _) = await RenamedTableAsync(layoutBefore: 1, movedFrom: 7, columnsToo: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.MonthRows, "N", table: asked);

            Assert.EndsWith(" rows, 11, 5", await YearSumsAsync(view, moved), StringComparison.Ordinal);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The columns have other codes too, and the source ends in August: the value of September is outside of it, whichever code the column is asked
    /// by. The version before is one of a month each, so only the new codes stand in a year sheet. The shared column is entered, or it is a total of
    /// the year, which a part of the year does not have.
    /// </summary>
    [Theory]
    [InlineData("T", "SHARED", "N_M09", false)]
    [InlineData("T", "SHARED2", "N2_M09", false)]
    [InlineData("T2", "SHARED", "N_M09", false)]
    [InlineData("T2", "SHARED2", "N2_M09", false)]
    [InlineData("T", "SHARED", "N_M09", true)]
    [InlineData("T", "SHARED2", "N2_M09", true)]
    [InlineData("T2", "SHARED", "N_M09", true)]
    [InlineData("T2", "SHARED2", "N2_M09", true)]
    [Trait("Requirement", "F326")]
    public async Task Bounds_of_a_source_hold_for_a_month_column_under_both_of_its_codes(string asked, string shared, string september, bool total)
    {
        try
        {
            var (tpl, moved, _) = await RenamedTableAsync(layoutBefore: 0, movedFrom: 1, columnsToo: true, sharedEntered: !total);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, september, shared, from: 209901, to: 209908, table: asked);

            Assert.Equal(total ? "1 rows, -, -" : "1 rows, 11, -", await YearSumsAsync(view, moved));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// Table T2 is known to the source of T by a rename of this project only. The next version gave the month column another code by a rename for
    /// everybody: that one counts in T2 as well, so the value of September stays outside of a source that ends in August.
    /// </summary>
    [Theory]
    [InlineData("T", "N_M09")]
    [InlineData("T2", "N_M09")]
    [InlineData("T2", "N3_M09")]
    [Trait("Requirement", "F326")]
    public async Task Bounds_of_a_source_know_a_column_renamed_for_everybody_in_a_table_renamed_for_one_project(string asked, string september)
    {
        try
        {
            var (tpl, moved, _) = await RenamedTableAsync(layoutBefore: 0, movedFrom: 1, columnsToo: false, sharedEntered: true, oneMore: true);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, september, "SHARED", from: 209901, to: 209908, table: asked);

            Assert.Equal("1 rows, 11, -", await YearSumsAsync(view, moved));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private async Task<string> YearSumsAsync(string view, long document)
    {
        var sums = Assert.Single(await QueryAsync(
            $"SELECT COUNT(*), SUM([Shared]), SUM([September]) FROM rpt.[{view}] WHERE _DocumentId = {document} AND _RowKey = N'R1'"));
        return $"{sums[0]} rows, {Shown((decimal?)sums[1])}, {Shown((decimal?)sums[2])}";
    }

    /// <summary>Two projects of one template: one moved from version 1 (table T) to version 2 (table T2) from a month on, one that stays.</summary>
    private async Task<(string Template, long Moved, long Beside)> RenamedTableAsync(
        int layoutBefore, int movedFrom, bool columnsToo, bool sharedEntered = false, bool oneMore = false)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var before = await AddMixedVersionAsync(templateId);
        var after = await AddMixedVersionAsync(templateId, number: "2");
        await SetLayoutAsync(before.VersionId, layoutBefore);
        // oneMore: the project goes on to version 3, where a rename for everybody gave the month column another code. Version 2 has a table for each
        // month then: a year sheet that still has the old code would tell the month of that name by itself.
        await SetLayoutAsync(after.VersionId, oneMore ? 0 : 1);
        var last = oneMore ? await AddMixedVersionAsync(templateId, number: "3") : after;
        await SetLayoutAsync(last.VersionId, 1);
        var moved = await NewDocumentAsync(last.VersionId, PeriodKind.Monthly);
        var beside = await NewDocumentAsync(before.VersionId, PeriodKind.Monthly);
        int projectId;
        await using (var db = _sql.CreateContext())
        {
            projectId = await db.Documents.Where(d => d.Id == moved).Select(d => d.ProjectId).FirstAsync();
            if (movedFrom > 1)
            {
                db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(projectId, templateId, 209901, before.VersionId));
            }

            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(projectId, templateId, 209900 + movedFrom, last.VersionId));
            await db.SaveChangesAsync();
        }

        // What a move with a renamed table keeps: a pair for every column of it, for this project only.
        var columnCodes = columnsToo
            ? $"UPDATE cfg.ColumnDef SET Code = N'SHARED2' WHERE Id = {after.Cols["SHARED"]}; UPDATE cfg.ColumnDef SET Code = N'N2_M09' WHERE Id = {after.Cols["N_M09"]};"
            : string.Empty;
        if (sharedEntered)
        {
            columnCodes += $" UPDATE cfg.FormulaDef SET IsDeleted = 1 WHERE ColumnDefId = {after.Cols["SHARED"]};";
        }

        var pairs = string.Join('\n', before.Cols.Select(c =>
            $"INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({c.Value}, {after.Cols[c.Key]}, 0); "
            + $"INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES ({c.Value}, {after.Cols[c.Key]}, {projectId});"));
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {after.VersionId};  -- a published version does not change its codes
            UPDATE cfg.TableDef SET Code = N'T2' WHERE Id = {after.TableId};
            {columnCodes}
            UPDATE cfg.TemplateVersion SET Status = 1 WHERE Id = {after.VersionId};
            {pairs}
            """);
        if (oneMore)
        {
            await ExecuteAsync($"""
                UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {last.VersionId};
                UPDATE cfg.TableDef SET Code = N'T2' WHERE Id = {last.TableId};
                UPDATE cfg.ColumnDef SET Code = N'N3_M09' WHERE Id = {last.Cols["N_M09"]};
                UPDATE cfg.FormulaDef SET IsDeleted = 1 WHERE ColumnDefId = {last.Cols["SHARED"]};
                UPDATE cfg.TemplateVersion SET Status = 1 WHERE Id = {last.VersionId};
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({after.Cols["N_M09"]}, {last.Cols["N_M09"]}, 1);
                """);
        }

        foreach (var (doc, from) in new[] { (moved, movedFrom), (beside, 13) })
        {
            for (var month = 1; month <= 12; month++)
            {
                var v = month < from ? before : last;
                var row = (await InstanceAsync(doc, 209900 + month, v.TableId)).R1;
                if (month is 1 or 9)
                {
                    await ExecuteAsync($"""
                        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                        VALUES ({209900 + month}, {row}, {v.Cols[month == 1 ? "SHARED" : "N_M09"]}, {v.TableId}, {(month == 1 ? 11 : 5)}, 0)
                        """);
                }
            }
        }

        await GenerateAsync(before.VersionId, routing: false);
        await GenerateAsync(after.VersionId, routing: false);
        if (oneMore)
        {
            await GenerateAsync(last.VersionId, routing: false);
        }

        return (tpl, moved, beside);
    }
}
