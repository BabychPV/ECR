// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.ShownVersion.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F381: a page that stayed open while the project was moved to another version shows the former columns. The move keeps the table
/// instance, and a cell is named by the code of its column, so a number typed under the former title was saved under the column
/// that has this code now. A save says which version the page shows; another one is refused as a whole, and nothing is written.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// A row a user added has no row of the template behind it: the move maps its columns and leaves the row version as it was, so the
    /// check of the row version says nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Number_typed_under_a_former_column_of_an_added_row_is_not_saved_under_the_new_one()
    {
        var s = await ArrangeShownAsync(Target.KeepsMixedMode).ConfigureAwait(true);
        var rowId = await AddUserRowAsync(s, "ADDED", 5m).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var before = await RowVersionAsync(client, s, "ADDED").ConfigureAwait(true);

        await MoveAsync(client, s).ConfigureAwait(true);

        var after = await RowVersionAsync(client, s, "ADDED").ConfigureAwait(true);
        Assert.True(before == after, "The move changed the version of the added row: the hole this test is about is not there.");

        using var saved = await SaveCellAsync(client, s, "ADDED", before, 7m, s.Doc.TemplateVersionId).ConfigureAwait(true);
        var stored = await StoredC2Async(s, rowId).ConfigureAwait(true);
        Assert.True(
            saved.StatusCode == HttpStatusCode.Conflict,
            $"Saved under the column of the new version: {saved.StatusCode}, stored {stored}.");
        await AssertStructureChangedAsync(saved).ConfigureAwait(true);
        Assert.Equal(5m, stored);
    }

    /// <summary>The month of the site: another one is closed by its date, and the rights would refuse before the version does.</summary>
    private async Task<Scenario> ArrangeShownAsync(Target target)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, AtyrauZone));
        var s = await ArrangeAsync(target, extraPermission: "Document.View", periodKey: (today.Year * 100) + today.Month).ConfigureAwait(false);
        await OpenForEditingAsync(s).ConfigureAwait(false);
        return s;
    }

    private async Task<long> AddUserRowAsync(Scenario s, string rowKey, decimal value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var rowId = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, default).ConfigureAwait(false);
        db.TableRows.Add(new TableRow(s.Doc.PeriodKey, rowId, s.Doc.TableInstanceId, RowKey.Create(rowKey), 3, DateTime.UtcNow));
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CellValues.Add(new CellValue(
            new CellAddress(s.Doc.PeriodKey, rowId, s.Doc.ColumnDefIds[1]), s.Doc.TableDefId, new CellValueData { ValueNumeric = value }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return rowId;
    }

    private static async Task MoveAsync(HttpClient client, Scenario s)
    {
        using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(false);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"Move: {moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(false)}");
    }

    /// <summary>The save of C2 as the page sends it; without <paramref name="shown"/> — as a client that knows nothing about versions.</summary>
    private static Task<HttpResponseMessage> SaveCellAsync(
        HttpClient client, Scenario s, string rowKey, string? baseVersion, decimal value, int? shown)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = s.Doc.PeriodKey.Value,
                origin = "UserEdit",
                rows = new object[] { new { rowKey, baseVersion, cells = new object[] { new { columnCode = $"C2_{s.Tag}", value } } } },
                templateVersionId = shown,
            });

    private async Task<decimal?> StoredC2Async(Scenario s, long rowId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (period, column) = (s.Doc.PeriodKey.Value, s.TargetColumns["C2"]);
        return await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == period && c.TableRowId == rowId && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private static async Task AssertStructureChangedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-DOC-4091", problem.GetProperty("errorCode").GetString());
        Assert.Equal(DocumentStructure.StructureChangedKey, problem.GetProperty("messageKey").GetString());
    }
}
