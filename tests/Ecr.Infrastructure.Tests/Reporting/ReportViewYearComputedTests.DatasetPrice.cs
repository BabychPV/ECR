using System.Globalization;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>F326: a data set over a year sheet finds how its tables are read once, not for every row of every document.</summary>
public sealed partial class ReportViewYearComputedTests
{
    private const int PricedRows = 42;

    /// <summary>
    /// The pages one more document costs, those a function with a body reads included (SET STATISTICS IO leaves them out). The table is asked by the
    /// code the documents have, or by the one the next version of the template gave it for everybody.
    /// </summary>
    /// <remarks>
    /// SQL Server 2019, pages of one more document: 1,249 ("T") and 1,256 ("T2"); with the views before F326 1,312 and 1,356. That difference is too
    /// small for a limit. The limit is for a search that comes back with every row (126 rows of a document, 3 pages each), and for a price that grows with the
    /// number of documents.
    /// </remarks>
    [Theory]
    [InlineData("T")]
    [InlineData("T2")]
    [Trait("Requirement", "F326")]
    [Trait("AC", "AC-P")]
    public async Task One_more_document_in_a_data_set_over_a_year_sheet_costs_its_own_pages_only(string asked)
    {
        try
        {
            const int limit = 1_560;
            var prices = new List<(int Documents, long Pages)>();
            foreach (var count in new[] { 1, 11, 41 })
            {
                var view = await PricedDatasetAsync(count, asked);
                var (rows, pages) = await PriceAsync($"SELECT COUNT(*), MIN([Shared]), MIN([September]) FROM rpt.[{view}]");
                Assert.Equal(count * PricedRows, rows);
                prices.Add((count, pages));
            }

            var told = string.Join("; ", prices.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Documents} documents: {p.Pages} pages")));
            var first = (prices[1].Pages - prices[0].Pages) / 10;
            var next = (prices[2].Pages - prices[1].Pages) / 30;
            Assert.True(first <= limit && next <= limit, $"{asked}: more than {limit} pages for one more document: {first}, {next}. {told}");
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A template of its own with so many documents, 42 rows a month in three months each, and the data set over them.</summary>
    private async Task<string> PricedDatasetAsync(int documents, string asked)
    {
        var (tpl, ids) = await ProjectsAsync(documents);
        if (asked == "T2")
        {
            var version = _versions[^1];
            var templateId = (int)Assert.Single(await QueryAsync($"SELECT TemplateId FROM cfg.TemplateVersion WHERE Id = {version}"))[0]!;
            var next = await AddMixedVersionAsync(templateId, number: "2");
            await SetLayoutAsync(next.VersionId, 1);
            await ExecuteAsync($"""
                UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {next.VersionId};  -- a published version does not change its codes
                UPDATE cfg.TableDef SET Code = N'T2' WHERE Id = {next.TableId};
                UPDATE cfg.TemplateVersion SET Status = 1 WHERE Id = {next.VersionId};
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal)
                SELECT f.Id, n.Id, 1
                  FROM cfg.ColumnDef AS n
                  JOIN cfg.TableDef AS t ON t.Code = N'T'
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId AND s.TemplateVersionId = {version}
                  JOIN cfg.ColumnDef AS f ON f.TableDefId = t.Id AND f.Code = n.Code
                 WHERE n.TableDefId = {next.TableId};
                """);
            await GenerateAsync(version, routing: false);
            await GenerateAsync(next.VersionId, routing: false);
        }

        await ExecuteAsync($"""
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT ti.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, ti.Id, CONCAT(N'L', n.N), 10 + n.N, SYSUTCDATETIME()
              FROM doc.TableInstance AS ti
             CROSS JOIN (SELECT TOP ({PricedRows - 2}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns) AS n
             WHERE ti.DocumentId IN ({string.Join(',', ids)});
            UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance;
            """);
        return await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09", table: asked);
    }

    /// <summary>What the question reads, without the compilation.</summary>
    private async Task<(int Rows, long Pages)> PriceAsync(string query)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var ask = connection.CreateCommand();
        ask.CommandTimeout = 300;
        ask.CommandText = query;
        var (pages, rows) = await PagesOf.SmallestAsync(connection, async () => (int)(await ask.ExecuteScalarAsync())!);
        return (rows, pages);
    }
}
