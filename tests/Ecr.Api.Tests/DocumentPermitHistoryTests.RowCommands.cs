// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.RowCommands.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>fx-row-permit-undo-approved-months, cost: the approved months of the document are asked for once.</summary>
public sealed partial class DocumentPermitHistoryTests
{
    private const int ManyRows = 300;

    /// <summary>
    /// A permit of a row added, undone and refused both ways: the same number of SQL commands in a document with one row and one approved
    /// month and in one with 301 rows and five approved months.
    /// </summary>
    /// <remarks>MUTATION: the states of the months read one by one in <c>EnsureNoApprovedMonthAsync</c> - the refusals and the undo are red.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task A_permit_of_a_row_costs_the_same_commands_for_many_rows_and_approved_months()
    {
        var small = await ArrangeWithMarchAsync().ConfigureAwait(true);
        var large = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await AddRowsAsync(large, 202601).ConfigureAwait(true);
        await AddRowsAsync(large, March).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in new[] { February, 202604, 202605, 202606 })
        {
            await builder.AddPeriodInstanceAsync(large.Document!, new PeriodKey(month)).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);
        var one = await CommandsAsync(app, small, [March]).ConfigureAwait(true);
        var many = await CommandsAsync(app, large, [February, March, 202604, 202605, 202606]).ConfigureAwait(true);

        foreach (var (action, commands) in one)
        {
            Assert.True(
                commands.Total == many[action].Total,
                $"{action}: {commands.Total} commands for one row and one approved month, {many[action].Total} for {ManyRows + 1} rows and five.\n"
                + $"One:\n{commands.Format()}\nMany:\n{many[action].Format()}");
        }
    }

    /// <summary>The second one of each request: the first fills the caches.</summary>
    private async Task<Dictionary<string, CommandTallySnapshot>> CommandsAsync(EcrApiFactory app, Scenario s, int[] approved)
    {
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
        using (var first = await AddRowAsync(client, s, s.FebId, "2026-02-01").ConfigureAwait(false))
        {
            Assert.True(first.IsSuccessStatusCode, $"{await first.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
        }

        foreach (var month in approved)
        {
            await ApproveAsync(s, month).ConfigureAwait(false);
        }

        var result = new Dictionary<string, CommandTallySnapshot>();
        for (var round = 0; round < 2; round++)
        {
            result["add"] = await OneAsync("rows", Added("2026-07-01"), HttpStatusCode.OK).ConfigureAwait(false);
            result["undo"] = await OneAsync("rows/undo", Undone(), HttpStatusCode.OK).ConfigureAwait(false);
            result["refused add"] = await OneAsync("rows", Added("2026-03-15"), HttpStatusCode.Forbidden).ConfigureAwait(false);
            result["refused undo"] = await OneAsync("rows/undo", Undone(), HttpStatusCode.Forbidden).ConfigureAwait(false);
        }

        Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(false));
        return result;

        object Added(string validFrom) => new
        {
            tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode, registryEntryId = s.MidJanId, validFrom,
        };
        object Undone() => new { tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode };

        async Task<CommandTallySnapshot> OneAsync(string path, object body, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{Base(s)}/{path}", UriKind.Relative)) { Content = JsonContent.Create(body) };
            var (commands, answer) = await RequestCommands.OfAsync(client, request, expected, () => app.ErrorsText).ConfigureAwait(false);
            answer.Dispose();
            return commands;
        }
    }

    /// <summary>More rows with the same permit and a value, as the first one.</summary>
    private async Task AddRowsAsync(Scenario s, int period)
    {
        var firstId = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", ManyRows, CancellationToken.None).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var instance = await db.TableInstances.AsNoTracking().Where(t => t.DocumentId == s.DocumentId && t.PeriodKeyValue == period)
            .Select(t => t.Id).SingleAsync().ConfigureAwait(false);
        var cells = await db.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == 202601 && c.TableRowId == s.RowId).ToListAsync().ConfigureAwait(false);
        for (var i = 0; i < ManyRows; i++)
        {
            db.TableRows.Add(new TableRow(new PeriodKey(period), firstId + i, instance, RowKey.Create($"MORE{i}"), 100 + i, DateTime.UtcNow));
            db.CellValues.AddRange(cells.Select(c => new CellValue(
                new CellAddress(new PeriodKey(period), firstId + i, c.ColumnDefId), c.TableDefId, c.ToData())));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
