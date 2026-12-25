// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.OctoberOpened.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private const int October = 205610;
    private const int November = 205611;

    /// <summary>
    /// A person enters the number of November on the page of November; the page of October keeps an old copy. Whoever opens October sees one
    /// number of November everywhere: in the grid, in the export and in the reports, before the year goes to the archive and after.
    /// </summary>
    [Theory]
    [InlineData(TableLayoutKind.MonthsInColumns)]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    public async Task The_grid_the_export_and_the_reports_of_October_show_the_number_entered_in_November(TableLayoutKind kind)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(October, columnCount: 2, rowCount: 1, layoutKind: kind, monthColumns: 12).ConfigureAwait(true);
        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(November)).ConfigureAwait(true);
        var userName = await UserAsync(builder, doc).ConfigureAwait(true);
        var columnId = doc.MonthColumnDefIds[10];
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({October}, {doc.RowIds[0]}, {columnId}, {doc.TableDefId}, 2222.25, 0, 0);
            """).ConfigureAwait(true);
        var archived = false;
        try
        {
            await UnderPermitAsync(doc).ConfigureAwait(true);
            var view = await PublishViewAsync(doc).ConfigureAwait(true);
            await OpenPeriodsAsync(builder, doc).ConfigureAwait(true);
            var column = await EnterAsync(doc, november, columnId, userName, "1111.25").ConfigureAwait(true);

            var live = await EverywhereAsync().ConfigureAwait(true);
            await ArchiveAsync(doc).ConfigureAwait(true);
            archived = true;
            var fromArchive = await EverywhereAsync().ConfigureAwait(true);

            Assert.True(
                live.Concat(fromArchive).All(x => x.Number == "1111.25"),
                $"{kind}: the person entered 1111.25 in November, the old copy of October is 2222.25. October opened shows"
                + $" before the archive: {Lines(live)}; from the archive: {Lines(fromArchive)}");

            async Task<List<(string Where, string Number)>> EverywhereAsync()
            {
                var shown = await ShownAsync(doc, userName, October).ConfigureAwait(false);
                return
                [
                    ("grid", NumberIn(shown.Page)),
                    ("export", NumberIn(shown.Export)),
                    ("report of the table", await InOctoberAsync($"SELECT [{column}] FROM rpt.[{view}] WHERE _DocumentId = @doc AND _PeriodKey = @period").ConfigureAwait(false)),
                    ("report of all cells", await InOctoberAsync(CellsOf("v_DocumentCells")).ConfigureAwait(false)),
                    ("report by permit", await InOctoberAsync(CellsOf("v_DocumentCellsByPermit")).ConfigureAwait(false)),
                ];
            }

            string CellsOf(string name)
                => $"SELECT SUM(ValueNumeric) FROM rpt.{name} WHERE DocumentId = @doc AND ColumnCode = N'{column}'";   // once over the whole year

            async Task<string> InOctoberAsync(string query)
            {
                await using var connection = new SqlConnection(sql.ConnectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The names come from the test itself.
                command.CommandText = query;
#pragma warning restore CA2100
                command.Parameters.AddWithValue("@doc", doc.DocumentId);
                command.Parameters.AddWithValue("@period", October);
                return await command.ExecuteScalarAsync().ConfigureAwait(false) is decimal number
                    ? number.ToString("0.####", CultureInfo.InvariantCulture)
                    : "nothing";
            }
        }
        finally
        {
            if (archived)
            {
                await RestoreAsync(doc).ConfigureAwait(true);
            }

            await using var db = sql.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    private static string Lines(IEnumerable<(string Where, string Number)> shown)
        => string.Join(", ", shown.Select(x => $"{x.Where} {x.Number}"));

    private static string NumberIn(string text)
        => (text.Contains("1111.25", StringComparison.Ordinal), text.Contains("2222.25", StringComparison.Ordinal)) switch
        {
            (true, true) => "1111.25 and 2222.25",
            (true, false) => "1111.25",
            (false, true) => "2222.25",
            _ => "nothing",
        };

    private static async Task OpenPeriodsAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.SingleAsync(p => p.Id == doc.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.SingleAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            period.RecomputeBoundaries(policy, SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo());
            period.AdvanceTo(PeriodState.Open, now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The person types the number on the page of the month; gives the code of the column.</summary>
    private async Task<string> EnterAsync(TestDocument doc, TestPeriodInstance month, int columnId, string userName, string value)
    {
        await using var db = sql.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.Id == columnId).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        var page = await client.GetFromJsonAsync<JsonElement>(new Uri(
            $"/api/v1/documents/{doc.DocumentId}/tables/{month.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false);
        var row = page.GetProperty("rows").EnumerateArray().Single();
        using var saved = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = month.TableInstanceId,
                periodKey = month.PeriodKey.Value,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = row.GetProperty("rowKey").GetString(),
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new[] { new { columnCode = column, value } },
                    },
                },
            }).ConfigureAwait(false);
        Assert.True(
            saved.IsSuccessStatusCode,
            $"{(int)saved.StatusCode}: {await saved.Content.ReadAsStringAsync().ConfigureAwait(false)} {app.ErrorsText}");
        return column;
    }
}
