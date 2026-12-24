// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.Reports.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    /// <summary>
    /// An approved month does not change by itself, in a report either: the view of the table and the view of all cells give the numbers the
    /// page of the month shows, live and from the archive. A row added after the approval is in none of them.
    /// </summary>
    [Theory]
    [InlineData("table", false)]
    [InlineData("table", true)]
    [InlineData("all cells", false)]
    [InlineData("all cells", true)]
    public async Task A_report_of_an_approved_first_month_does_not_give_a_later_row(string view, bool archived)
    {
        var name = string.Empty;
        await WithApprovedJanuaryAsync(
            async (_, doc) => name = await PublishViewAsync(doc).ConfigureAwait(true),
            async january =>
            {
                if (archived)
                {
                    await january.AddLateRowAsync().ConfigureAwait(true);
                    await january.ArchiveAsync().ConfigureAwait(true);
                }
                else
                {
                    Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
                    await january.AddLateRowAsync().ConfigureAwait(true);
                }

                var page = (await ShownAsync(january.Doc, january.UserName, January, allVersions: true).ConfigureAwait(true)).Page;
                Assert.Contains("1111.25", page, StringComparison.Ordinal);
                Assert.DoesNotContain("3333.25", page, StringComparison.Ordinal);

                // The second number is the status the view gives with the row: 2 - approved.
                Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
            }).ConfigureAwait(true);
    }

    /// <summary>Publishes the version, makes its views and gives the name of the one of the table.</summary>
    private async Task<string> PublishViewAsync(TestDocument doc)
    {
        await using var db = sql.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
        version.Publish(publishedByUserId: 1, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await new ReportViewGenerator(db).GenerateAsync(doc.TemplateVersionId, CancellationToken.None).ConfigureAwait(false);
        var template = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var table = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        return NotIdentifier().Replace($"v_{template}_{doc.SheetCode}_{table}", "_");
    }

    /// <summary>The numbers of January in the second column, each with the status given next to it, in order.</summary>
    private async Task<List<(decimal Value, int Status)>> InReportAsync(TestDocument doc, string view, string name)
    {
        await using var db = sql.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = string.Equals(view, "table", StringComparison.Ordinal)
            ? $"SELECT [{column}], _Status FROM rpt.[{name}] WHERE _DocumentId = @doc AND _PeriodKey = @period AND [{column}] IS NOT NULL ORDER BY 1"
            : "SELECT ValueNumeric, Status FROM rpt.v_DocumentCells WHERE DocumentId = @doc AND PeriodKey = @period AND ColumnCode = @column ORDER BY 1";
        command.Parameters.AddWithValue("@doc", doc.DocumentId);
        command.Parameters.AddWithValue("@period", January);
        command.Parameters.AddWithValue("@column", column);
        var rows = new List<(decimal, int)>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            rows.Add((reader.GetDecimal(0), Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex NotIdentifier();
}
