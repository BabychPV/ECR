using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>rpt-shared-value-once: a template that changed its version within the year, and many projects behind one data set.</summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// The months to June stand on version 1, those from July on version 2. Both versions are of a year: the rows of both are one row of the
    /// year, the shared value kept in January is counted once and the value of September comes from the table of the second version. Version 1
    /// of a month each: its six rows stay as they are, the year row begins in July, and every value is still counted once.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, 7)]
    [Trait("Requirement", "rpt-shared-value-once")]
    [Trait("AC", "AC-U")]
    public async Task A_version_changed_within_the_year_counts_a_value_once(int layoutBefore, int rowsExpected)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var before = await AddMixedVersionAsync(templateId);
            var after = await AddMixedVersionAsync(templateId, number: "2");
            await SetLayoutAsync(before.VersionId, layoutBefore);
            await SetLayoutAsync(after.VersionId, 1);
            var doc = await NewDocumentAsync(after.VersionId, PeriodKind.Monthly);
            await using (var db = _sql.CreateContext())
            {
                var projectId = await db.Documents.Where(d => d.Id == doc).Select(d => d.ProjectId).FirstAsync();
                db.ProjectTemplateVersions.AddRange(
                    new ProjectTemplateVersion(projectId, templateId, 209901, before.VersionId),
                    new ProjectTemplateVersion(projectId, templateId, 209907, after.VersionId));
                await db.SaveChangesAsync();
            }

            await SeedVersionsAsync(doc, before, after);
            await GenerateAsync(before.VersionId, routing: false);
            await GenerateAsync(after.VersionId, routing: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var sums = Assert.Single(await QueryAsync(
                $"SELECT COUNT(*), SUM([Shared]), SUM([September]) FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((rowsExpected, 11m, 5m), ((int)sums[0]!, (decimal?)sums[1], (decimal?)sums[2]));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A report asks for a document and names no project: it gets the year row of that document and nothing of the others.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    [Trait("AC", "AC-U")]
    public async Task A_document_among_many_projects_gives_its_own_row_once()
    {
        try
        {
            var (tpl, documents) = await ProjectsAsync(4);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            foreach (var (doc, i) in documents.Select((d, i) => (d, i)))
            {
                var row = Assert.Single(await QueryAsync(
                    $"SELECT _PeriodKey, [Shared], [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));
                Assert.Equal((209901, 100m + i, 200m + i), ((int)row[0]!, (decimal)row[1]!, (decimal)row[2]!));
            }

            var all = Assert.Single(await QueryAsync($"SELECT COUNT(*), SUM([Shared]), SUM([September]) FROM rpt.[{view}] WHERE _RowKey = N'R1'"));
            Assert.Equal((4, 406m, 806m), ((int)all[0]!, (decimal)all[1]!, (decimal)all[2]!));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>The first six months on one version (11 shared in January), the last six on the other (5 in September).</summary>
    private async Task SeedVersionsAsync(long doc, Version before, Version after)
    {
        for (var period = 209901; period <= 209912; period++)
        {
            var v = period < 209907 ? before : after;
            var row = (await InstanceAsync(doc, period, v.TableId)).R1;
            if (period is 209901 or 209909)
            {
                await ExecuteAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    VALUES ({period}, {row}, {v.Cols[period == 209901 ? "SHARED" : "N_M09"]}, {v.TableId}, {(period == 209901 ? 11 : 5)}, 0)
                    """);
            }
        }
    }

    /// <summary>Projects with one document each: 100 + i shared, 200 + i in September, the same row keys everywhere.</summary>
    private async Task<(string Template, IReadOnlyList<long> Documents)> ProjectsAsync(int count)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddMixedVersionAsync(templateId);
        await SetLayoutAsync(v.VersionId, 1);
        var documents = new List<long>();
        for (var i = 0; i < count; i++)
        {
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            documents.Add(doc);
            foreach (var month in new[] { 1, 2, 9 })
            {
                var row = (await InstanceAsync(doc, 209900 + month, v.TableId)).R1;
                if (month != 2)
                {
                    await ExecuteAsync($"""
                        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                        VALUES ({209900 + month}, {row}, {v.Cols[month == 1 ? "SHARED" : "N_M09"]}, {v.TableId}, {(month == 1 ? 100 : 200) + i}, 0)
                        """);
                }
            }
        }

        await GenerateAsync(v.VersionId, routing: false);
        return (tpl, documents);
    }

    /// <summary>
    /// The price of one document's rows does not follow the number of the other projects: with 200 rows a document in 24 projects it costs a
    /// small part of reading them all.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    [Trait("AC", "AC-P")]
    public async Task A_report_for_one_document_does_not_read_the_other_projects()
    {
        try
        {
            var (tpl, documents) = await ProjectsAsync(24);
            await ExecuteAsync($"""
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                SELECT ti.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, ti.Id, CONCAT(N'L', n.N), 10 + n.N, SYSUTCDATETIME()
                  FROM doc.TableInstance AS ti
                 CROSS JOIN (SELECT TOP (200) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns) AS n
                 WHERE ti.DocumentId IN ({string.Join(',', documents)});
                UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance;
                """);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var (rows, all) = await PagesAsync($"SELECT COUNT(*), MIN([Shared]) FROM rpt.[{view}]");
            var (own, pages) = await PagesAsync($"SELECT COUNT(*), MIN([Shared]) FROM rpt.[{view}] WHERE _DocumentId = {documents[5]}");

            Assert.Equal((24 * 202, 202), (rows, own));
            Assert.True(pages < all * 0.25, $"one document {pages} pages, all 24 projects {all}");
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
