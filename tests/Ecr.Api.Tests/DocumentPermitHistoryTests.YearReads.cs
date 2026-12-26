using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Lists, counts and the import of a year layout follow the month a column belongs to. Synthetic data only.</summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>The lists of empty required inputs, of one table and of the document, follow the same rule.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, true)]
    [InlineData(HistoryReader.January, false)]
    public async Task Lists_of_empty_inputs_name_the_columns_the_reader_sees(HistoryReader reader, bool named)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            _ = await RequireSeptemberAsync(s, RequiredInputSeverity.Warn).ConfigureAwait(true);
            using var app = YearApp(sql);
            using var client = await SignedInAsync(app, await HistoryReaderAsync(s, reader).ConfigureAwait(true)).ConfigureAwait(true);

            var document = string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.DocumentId}");
            foreach (var path in new[]
                     {
                         string.Create(CultureInfo.InvariantCulture, $"{document}/tables/{s.AnchorInstanceId}/required-inputs"),
                         string.Create(CultureInfo.InvariantCulture, $"{document}/required-inputs?periodKey={YearAnchor}"),
                     })
            {
                var body = await SentAsync(app, client.GetAsync(new Uri(path, UriKind.Relative))).ConfigureAwait(true);
                Assert.Equal(named, body.Contains(s.SepColumnCode, StringComparison.Ordinal));
                Assert.Contains(named ? "\"total\":1" : "\"total\":0", body, StringComparison.Ordinal);
            }
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The reads that follow the month of a column ask for it once per request, whatever the table holds.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Reads_that_follow_the_month_of_a_column_send_a_fixed_number_of_commands()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            _ = await RequireSeptemberAsync(s, RequiredInputSeverity.Warn).ConfigureAwait(true);
            using var app = YearApp(sql, RequestCommands.TemplateWindow);
            var name = await HistoryReaderAsync(s, HistoryReader.January).ConfigureAwait(true);
            await AddRightAsync(name, "Calculation.View").ConfigureAwait(true);
            using var client = await SignedInAsync(app, name).ConfigureAwait(true);

            var sent = new List<int>();
            foreach (var path in new[]
                     {
                         string.Create(CultureInfo.InvariantCulture, $"tables/{s.AnchorInstanceId}/required-inputs"),
                         string.Create(CultureInfo.InvariantCulture, $"required-inputs?periodKey={YearAnchor}"),
                         string.Create(CultureInfo.InvariantCulture, $"tables/status?periodKey={YearAnchor}"),
                         string.Create(
                             CultureInfo.InvariantCulture,
                             $"calculation-row-status?periodKey={YearAnchor}&tableInstanceId={s.AnchorInstanceId}&rowKey={s.RowKey}"),
                     })
            {
                for (var pass = 0; pass < 2; pass++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(
                        string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.DocumentId}/{path}"), UriKind.Relative));
                    var (commands, body) = await RequestCommands
                        .OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(true);
                    body.Dispose();
                    if (pass == 1)
                    {
                        sent.Add(commands.Total);
                    }
                }
            }

            Assert.True(
                sent.Zip(ReadCommands).All(c => c.First <= c.Second), $"SQL commands: {string.Join(", ", sent)}; allowed {string.Join(", ", ReadCommands)}.");
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>17, 17, 14 and 12 were sent before; two more may be asked for: the document in the period and the months of its year.</summary>
    /// <remarks>
    /// The lists of required inputs ask for one more: the rows added after the approval of the month (<c>GetLateRowIdsAsync</c>). It is
    /// needed on a repeated read as well: the stored list knows nothing of approvals, and no other read of the request brings them. It is
    /// one command for all tables of the document, whatever they hold.
    /// The lists of required inputs ask for one more since the columns added after the approval (<c>LateColumnReader.OfInstancesAsync</c>, which
    /// begins with <c>IF NOT EXISTS (SELECT 1 FROM wf.ApprovedLateColumn)</c>): a month is not asked for a column its approval does not have. As
    /// with the rows it is one command per request for all tables, and it is sent although no approval has such a column. The filled cells
    /// (<c>tables/status</c>) learn from the read of the row counts whether there is one.
    /// </remarks>
    private static readonly int[] ReadCommands = [21, 21, 16, 14];

    /// <summary>A second role without a period: a role limited to months does not open the page of calculation statuses.</summary>
    private async Task AddRightAsync(string userName, string permission)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = new Role(EcrCode.Create($"PHR{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Text("Right without a period"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, permission));
        db.RoleAssignments.Add(new RoleAssignment(
            role.Id, await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync().ConfigureAwait(false), null));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A workbook with a number in September, the same as the stored one: a reader of September is told nothing has changed, for the
    /// others the column is closed whatever the number is.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, 12, false)]
    [InlineData(HistoryReader.January, 12, true)]
    [InlineData(HistoryReader.January, 13, true)]
    [InlineData(HistoryReader.ColumnDenied, 12, true)]
    public async Task An_import_compares_only_the_columns_the_reader_sees(HistoryReader reader, int september, bool closed)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            using var app = YearApp(sql);
            using (var writer = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
            {
                await WriteSeptemberAsync(app, writer, s).ConfigureAwait(true);
            }

            using var client = await SignedInAsync(
                app, await HistoryReaderAsync(s, reader, "Document.Import").ConfigureAwait(true)).ConfigureAwait(true);
            var preview = await PreviewBookAsync(
                app, client, (s.DocumentId, s.AnchorInstanceId, YearAnchor, s.RowKey), null, [(s.SepColumnCode, september)]).ConfigureAwait(true);

            Assert.Empty(preview.GetProperty("changes").EnumerateArray());
            Assert.Equal(
                closed ? [s.SepColumnCode] : [],
                preview.GetProperty("rejected").EnumerateArray().Select(c => c.GetProperty("columnCode").GetString()));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>"Filled N of M" of a table counts the cells the reader sees: September is filled, eleven months are not January.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Filled_cells_of_a_table_are_counted_over_the_columns_the_reader_sees()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            using var app = YearApp(sql);
            using var writer = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await WriteSeptemberAsync(app, writer, s).ConfigureAwait(true);
            using var january = await SignedInAsync(app, await HistoryReaderAsync(s, HistoryReader.January).ConfigureAwait(true)).ConfigureAwait(true);

            var all = await FilledAsync(app, writer, s).ConfigureAwait(true);
            var own = await FilledAsync(app, january, s).ConfigureAwait(true);

            Assert.Equal((all.Filled - 1, all.Input - 11), own);
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    private static async Task<(int Filled, int Input)> FilledAsync(EcrApiFactory app, HttpClient client, YearScenario s)
    {
        var body = await SentAsync(app, client.GetAsync(new Uri(
            string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.DocumentId}/tables/status?periodKey={YearAnchor}"),
            UriKind.Relative))).ConfigureAwait(false);
        var table = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray());
        return (table.GetProperty("filledCells").GetInt32(), table.GetProperty("inputCells").GetInt32());
    }
}
