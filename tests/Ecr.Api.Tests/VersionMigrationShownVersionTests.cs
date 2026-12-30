using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

/// <summary>
/// F381: a page that stayed open while the project was moved to another version shows the former columns. The move keeps the table
/// instance, and a cell is named by the code of its column, so a number typed under the former title was saved under the column
/// that has this code now. A save says which version the page shows; another one is refused as a whole, and nothing is written.
/// </summary>
[Collection("SqlServer")]
public sealed class VersionMigrationShownVersionTests(SqlServerFixture sql)
{
    private readonly DocumentVersionMigrationTests moves = new(sql);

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

    /// <summary>
    /// A row of the template gets a new row version from the move. Without the check of the shown version the answer is the conflict of
    /// values, and «Keep mine» there writes under the new column.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Row_of_the_template_answers_that_the_structure_changed_and_not_that_the_value_did()
    {
        // The rows of this scenario have their row definitions, as in a real table of the template.
        var s = await ArrangeShownAsync(Target.DropsRow2).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var rowKey = $"R1_{s.Tag}";
        var before = await RowVersionAsync(client, s, rowKey).ConfigureAwait(true);

        await MoveAsync(client, s).ConfigureAwait(true);

        Assert.NotEqual(before, await RowVersionAsync(client, s, rowKey).ConfigureAwait(true));
        using var saved = await SaveCellAsync(client, s, rowKey, before, 7m, s.Doc.TemplateVersionId).ConfigureAwait(true);
        await AssertStructureChangedAsync(saved).ConfigureAwait(true);
        Assert.Equal(42m, await StoredC2Async(s, s.Doc.RowIds[0]).ConfigureAwait(true));
    }

    /// <summary>
    /// The slice says of which version its columns are, and with that version the same number is saved. A client that says nothing is
    /// served as before.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Page_read_anew_saves_and_so_does_a_client_that_does_not_say_its_version(bool says)
    {
        var s = await ArrangeShownAsync(Target.KeepsMixedMode).ConfigureAwait(true);
        var rowId = await AddUserRowAsync(s, "ADDED", 5m).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(s.Doc.TemplateVersionId, await ShownVersionAsync(client, SliceOf(s, "")).ConfigureAwait(true));
        var row = await RowVersionAsync(client, s, "ADDED").ConfigureAwait(true);

        await MoveAsync(client, s).ConfigureAwait(true);

        var shown = await ShownVersionAsync(client, SliceOf(s, "")).ConfigureAwait(true);
        Assert.Equal(s.TargetVersionId, shown);
        using var saved = await SaveCellAsync(client, s, "ADDED", row, 7m, says ? shown : null).ConfigureAwait(true);
        Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(7m, await StoredC2Async(s, rowId).ConfigureAwait(true));
    }

    /// <summary>Everything else the page sends about its tables and its header: refused as a whole from the former version, taken from the new one.</summary>
    [Theory]
    [InlineData("new row with a value")]
    [InlineData("add row")]
    [InlineData("delete row")]
    [InlineData("colour")]
    [InlineData("header")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Other_change_from_a_former_page_is_refused_and_writes_nothing(string change)
    {
        var s = await ArrangeShownAsync(Target.KeepsMixedMode).ConfigureAwait(true);
        await AddUserRowAsync(s, "ADDED", 5m).ConfigureAwait(true);
        await AddHeaderNoteAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var header = Address(s, "header");
        var headerVersion = await TextAsync(client, header, "version").ConfigureAwait(true);
        Assert.Equal(s.Doc.TemplateVersionId, await ShownVersionAsync(client, header).ConfigureAwait(true));

        await MoveAsync(client, s).ConfigureAwait(true);

        // An empty header has the same version of its values before and after: that check says nothing here.
        Assert.Equal(headerVersion, await TextAsync(client, header, "version").ConfigureAwait(true));
        Assert.Equal(s.TargetVersionId, await ShownVersionAsync(client, header).ConfigureAwait(true));
        var untouched = await WrittenAsync(s).ConfigureAwait(true);

        using var refused = await SendAsync(client, s, change, headerVersion, s.Doc.TemplateVersionId).ConfigureAwait(true);
        await AssertStructureChangedAsync(refused).ConfigureAwait(true);
        Assert.Equal(untouched, await WrittenAsync(s).ConfigureAwait(true));

        using var taken = await SendAsync(client, s, change, headerVersion, s.TargetVersionId).ConfigureAwait(true);
        Assert.True(taken.IsSuccessStatusCode, $"{taken.StatusCode}: {await taken.Content.ReadAsStringAsync().ConfigureAwait(true)}");
        Assert.NotEqual(untouched, await WrittenAsync(s).ConfigureAwait(true));
    }

    /// <summary>Months of one document may be on different versions: a page on a month the move did not touch goes on saving.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Month_before_the_move_saves_with_its_own_version()
    {
        var s = await ArrangeShownAsync(Target.KeepsMixedMode).ConfigureAwait(true);
        await AddUserRowAsync(s, "ADDED", 5m).ConfigureAwait(true);
        var next = new DateOnly(s.Doc.PeriodKey.Value / 100, s.Doc.PeriodKey.Value % 100, 1).AddMonths(1);
        var later = Assert.Single(await moves.AddMonthsAsync(s, (next.Year * 100) + next.Month).ConfigureAwait(true));
        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var row = await RowVersionAsync(client, s, "ADDED").ConfigureAwait(true);

        await MigrateFromAsync(app, s, later.PeriodKey.Value, renames: null).ConfigureAwait(true);
        await WaitReadableAsync(client, s).ConfigureAwait(true);

        using var kept = await SaveCellAsync(client, s, "ADDED", row, 7m, s.Doc.TemplateVersionId).ConfigureAwait(true);
        Assert.True(kept.StatusCode == HttpStatusCode.OK, await kept.Content.ReadAsStringAsync().ConfigureAwait(true));

        var moved = s with { Doc = s.Doc with { PeriodKey = later.PeriodKey, TableInstanceId = later.TableInstanceId } };
        using var refused = await SaveCellAsync(client, moved, "ADDED", row, 7m, s.Doc.TemplateVersionId).ConfigureAwait(true);
        await AssertStructureChangedAsync(refused).ConfigureAwait(true);
    }

    /// <summary>
    /// The versions are compared at the start, and the move ends after that: the save waits for the lock of the structure, and the check
    /// under it refuses.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Move_that_ends_between_the_first_comparison_and_the_write_is_still_refused()
    {
        var s = await ArrangeShownAsync(Target.KeepsMixedMode).ConfigureAwait(true);
        var rowId = await AddUserRowAsync(s, "ADDED", 5m).ConfigureAwait(true);
        var pause = new ApplyPause();
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<IDocumentVersionMigrationStore>(sp => new PausingMigrationStore(
                new DocumentVersionMigrationStore(sp.GetRequiredService<EcrDbContext>()), pause))));
        using var migrator = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(true);
        using var editor = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(true);
        var row = await RowVersionAsync(editor, s, "ADDED").ConfigureAwait(true);

        var migration = PostAsync(migrator, s, "Safe", dryRun: false);
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(true);
        var save = SaveCellAsync(editor, s, "ADDED", row, 7m, s.Doc.TemplateVersionId);
        // It waits for the lock: the first comparison is behind it, and it found the versions equal.
        var waited = await moves.WaitUntilBlockedOrDoneAsync(save).ConfigureAwait(true);
        pause.Release.TrySetResult();

        using var moved = await migration.ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(true));
        using var refused = await save.ConfigureAwait(true);
        await AssertStructureChangedAsync(refused).ConfigureAwait(true);
        Assert.True(waited, "The save did not wait for the lock of the structure.");
        Assert.Equal(5m, await StoredC2Async(s, rowId).ConfigureAwait(true));
    }

    private static Uri Address(Scenario s, string of)
        => new($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/{of}", UriKind.Relative);

    private static Uri SliceOf(Scenario s, string part)
        => Address(s, $"tables/{s.Doc.TableInstanceId.ToString(CultureInfo.InvariantCulture)}{part}");

    private static async Task<int> ShownVersionAsync(HttpClient client, Uri address)
        => (await client.GetFromJsonAsync<JsonElement>(address).ConfigureAwait(false)).GetProperty("templateVersionId").GetInt32();

    private static async Task<string> TextAsync(HttpClient client, Uri address, string property)
        => (await client.GetFromJsonAsync<JsonElement>(address).ConfigureAwait(false)).GetProperty(property).GetString()!;

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Scenario s, string change, string headerVersion, int shown)
    {
        switch (change)
        {
            case "new row with a value":
                return await SaveCellAsync(client, s, "TYPED", null, 7m, shown).ConfigureAwait(false);
            case "add row":
                return await client.PostAsJsonAsync(
                    Address(s, "rows"), new { tableInstanceId = s.Doc.TableInstanceId, rowKey = "BUTTON", templateVersionId = shown }).ConfigureAwait(false);
            case "delete row":
                return await client.DeleteAsync(
                    SliceOf(s, $"/rows/ADDED?templateVersionId={shown.ToString(CultureInfo.InvariantCulture)}")).ConfigureAwait(false);
            case "colour":
                return await client.PatchAsJsonAsync(SliceOf(s, "/cell-styles"), new
                {
                    periodKey = s.Doc.PeriodKey.Value,
                    items = new object[] { new { rowKey = "ADDED", columnCode = $"C2_{s.Tag}", backgroundHex = "#ffee00" } },
                    templateVersionId = shown,
                }).ConfigureAwait(false);
            default:
                return await client.PatchAsJsonAsync(Address(s, "header"), new
                {
                    fields = new object[] { new { code = "NOTE", value = "typed" } },
                    baseVersion = headerVersion,
                    templateVersionId = shown,
                }).ConfigureAwait(false);
        }
    }

    /// <summary>A header field with the same code in both versions, without a value.</summary>
    private async Task AddHeaderNoteAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var version in new[] { s.Doc.TemplateVersionId, s.TargetVersionId })
        {
            db.HeaderFieldDefs.Add(new HeaderFieldDef(version, EcrCode.Create("NOTE"), Name("Note"), 0, CellDataType.String));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>What a refused change must leave as it was: rows, values, colours and the header.</summary>
    private async Task<string> WrittenAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (document, instance, period) = (s.Doc.DocumentId, s.Doc.TableInstanceId, s.Doc.PeriodKey.Value);
        return await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(
                (SELECT STRING_AGG(CONCAT(r.RowKey, N':', r.IsDeleted), N',') WITHIN GROUP (ORDER BY r.Id)
                 FROM doc.TableRow r WHERE r.PeriodKey = {period} AND r.TableInstanceId = {instance}), N'|',
                (SELECT STRING_AGG(CONCAT(c.TableRowId, N':', c.ColumnDefId, N':', c.ValueNumeric), N',') WITHIN GROUP (ORDER BY c.TableRowId, c.ColumnDefId)
                 FROM doc.CellValue c JOIN doc.TableRow r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE c.PeriodKey = {period} AND r.TableInstanceId = {instance}), N'|',
                (SELECT COUNT(*) FROM doc.CellStyle cs JOIN doc.TableRow r ON r.PeriodKey = cs.PeriodKey AND r.Id = cs.TableRowId
                 WHERE cs.PeriodKey = {period} AND r.TableInstanceId = {instance}), N'|',
                (SELECT STRING_AGG(h.ValueString, N',') FROM doc.DocumentHeaderValue h WHERE h.DocumentId = {document})) AS Value
            """).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>The month of the site: another one is closed by its date, and the rights would refuse before the version does.</summary>
    private async Task<Scenario> ArrangeShownAsync(Target target)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, AtyrauZone));
        var s = await moves.ArrangeAsync(target, extraPermission: "Document.View", periodKey: (today.Year * 100) + today.Month).ConfigureAwait(false);
        await moves.OpenForEditingAsync(s).ConfigureAwait(false);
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

        await WaitReadableAsync(client, s).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the document can be read after a move: the set of the projects being moved is refreshed every two seconds
    /// (<c>MigratingProjectsRefresher</c>), so a request right after the move may still be refused as «being changed».
    /// </summary>
    private static async Task WaitReadableAsync(HttpClient client, Scenario s)
    {
        var header = Address(s, "header");
        for (var left = 50; ; left--)
        {
            using var read = await client.GetAsync(header).ConfigureAwait(false);
            if (read.StatusCode != HttpStatusCode.Conflict)
            {
                return;
            }

            Assert.True(left > 0, $"Still refused after the move: {await read.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            await Task.Delay(200).ConfigureAwait(false);
        }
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
