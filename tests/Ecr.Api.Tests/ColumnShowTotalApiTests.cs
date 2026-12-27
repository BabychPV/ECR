using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F193: the total under a column can be switched off in the template, in a draft and in a published version at once. Only what the page
/// shows changes: no number of a document, no approval and no calculation. Read through HTTP, with the answers as JSON. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F193")]
public sealed class ColumnShowTotalApiTests(SqlServerFixture sql)
{
    private const string Property = "showTotal";
    private static readonly DateTime Now = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Languages = ["en", "kz", "ru"];

    [Fact]
    public async Task Every_column_shows_its_total_until_somebody_switches_it_off()
    {
        var doc = await ArrangeAsync(status: 1);
        using var app = new EcrApiFactory(sql);
        using var client = await EditorAsync(app);

        Assert.All(await StructureAsync(client, doc), c => Assert.True(c.ShowTotal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_total_is_switched_off_and_on_with_a_revision_and_an_entry_in_the_journal(int status)
    {
        var doc = await ArrangeAsync(status);
        using var app = new EcrApiFactory(sql);
        using var client = await EditorAsync(app);
        var before = await RevisionAsync(doc);

        await OkAsync(await PatchAsync(client, doc, "0"));

        var columns = await StructureAsync(client, doc);
        Assert.False(columns.Single(c => c.Id == doc.ColumnDefIds[1]).ShowTotal);
        Assert.All(columns.Where(c => c.Id != doc.ColumnDefIds[1]), c => Assert.True(c.ShowTotal));
        Assert.Equal(before + 1, await RevisionAsync(doc));
        Assert.Equal(["0"], await JournalAsync(doc));

        await OkAsync(await PatchAsync(client, doc, "1"));
        Assert.All(await StructureAsync(client, doc), c => Assert.True(c.ShowTotal));
        Assert.Equal(before + 2, await RevisionAsync(doc));
        Assert.Equal(["0", "1"], await JournalAsync(doc));
    }

    /// <summary>A withdrawn version stays as it was left; the refusal says what to do instead.</summary>
    [Fact]
    public async Task A_withdrawn_version_refuses_the_change()
    {
        var doc = await ArrangeAsync(status: 2);
        using var app = new EcrApiFactory(sql);
        using var client = await EditorAsync(app);
        var before = await RevisionAsync(doc);

        using var response = await PatchAsync(client, doc, "0");

        await RefusedAsync(response, HttpStatusCode.Conflict, "err.ECR-TMPL-0409.showTotalWithdrawn");
        Assert.All(await StructureAsync(client, doc), c => Assert.True(c.ShowTotal));
        Assert.Equal(before, await RevisionAsync(doc));
        Assert.Empty(await JournalAsync(doc));
    }

    [Fact]
    public async Task Without_the_right_to_edit_templates_nothing_changes()
    {
        var doc = await ArrangeAsync(status: 1);
        using var app = new EcrApiFactory(sql);
        using var reader = await SystemHealthControllerTests.SignedInAsync(sql, app, "Template.View");

        using var response = await PatchAsync(reader, doc, "0");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.All(await StructureAsync(reader, doc), c => Assert.True(c.ShowTotal));
        Assert.Empty(await JournalAsync(doc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("2")]
    public async Task A_value_that_is_neither_on_nor_off_is_refused(string? value)
    {
        var doc = await ArrangeAsync(status: 1);
        using var app = new EcrApiFactory(sql);
        using var client = await EditorAsync(app);

        using var response = await PatchAsync(client, doc, value);

        await RefusedAsync(response, HttpStatusCode.UnprocessableEntity, "err.ECR-TMPL-0422.presentationValueInvalid");
    }

    /// <summary>The form of a draft sends the setting; a client that does not know it leaves it as it is.</summary>
    [Fact]
    public async Task A_draft_keeps_the_setting_and_an_older_client_does_not_lose_it()
    {
        var doc = await ArrangeAsync(status: 0);
        using var app = new EcrApiFactory(sql);
        using var client = await EditorAsync(app);
        var code = (await StructureAsync(client, doc)).Single(c => c.Id == doc.ColumnDefIds[1]).Code;
        var url = Url($"template-versions/{doc.TemplateVersionId}/tables/{doc.TableDefId}/columns/{code}");

        await OkAsync(await client.PutAsJsonAsync(url, Column(new() { [Property] = false })));
        Assert.False((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty(Property).GetBoolean());

        await OkAsync(await client.PutAsJsonAsync(url, Column([])));
        Assert.False((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty(Property).GetBoolean());

        await OkAsync(await client.PutAsJsonAsync(url, Column(new() { [Property] = true })));
        Assert.True((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty(Property).GetBoolean());
    }

    [Fact]
    public async Task A_new_version_takes_the_setting_along_and_the_comparison_names_a_difference()
    {
        var doc = await ArrangeAsync(status: 1);
        using var app = new EcrApiFactory(sql);
        using var client = await EditorAsync(app);
        await OkAsync(await PatchAsync(client, doc, "0"));

        await OkAsync(await client.PostAsJsonAsync(
            Url($"template-versions/{doc.TemplateVersionId}/clone"), new { newVersion = "9.0.0.0" }));
        var clone = await ScalarAsync<int>(
            $"SELECT MAX(Id) FROM cfg.TemplateVersion WHERE ClonedFromVersionId = {doc.TemplateVersionId}");
        var copied = await StructureAsync(client, clone);
        var column = Assert.Single(copied, c => !c.ShowTotal);
        Assert.Equal((await StructureAsync(client, doc)).Single(c => c.Id == doc.ColumnDefIds[1]).Code, column.Code);
        Assert.Empty(await PresentationChangesAsync(client, doc.TemplateVersionId, clone, column.Code));

        await OkAsync(await PatchAsync(client, clone, column.Id, "1"));

        Assert.Single(await PresentationChangesAsync(client, doc.TemplateVersionId, clone, column.Code));
    }

    /// <summary>
    /// The page learns from the table itself which totals to leave out. The sums of the server stay complete: the sum of a selected column
    /// of a long table is taken from them. The approval, the numbers and the queue of calculations are the same rows as before.
    /// </summary>
    [Fact]
    public async Task An_approved_month_keeps_every_number_and_its_approval()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, rowCount: 4, yearly: false);
        await PublishAsync(doc);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
            state.Submit(1, Now);
            state.Approve(1, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false);
        using var app = new EcrApiFactory(sql);
        using var editor = await EditorAsync(app);
        using var reader = await TableRowsPagingApiTests.SignInAsync(app, user);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        using var slice = await TableRowsPagingApiTests.GetAsync(reader, table);
        using var totals = await TableRowsPagingApiTests.GetAsync(reader, $"{table}/totals");
        var stored = await StoredAsync(doc);

        await OkAsync(await PatchAsync(editor, doc, "0"));

        using var sliceAfter = await TableRowsPagingApiTests.GetAsync(reader, table);
        using var totalsAfter = await TableRowsPagingApiTests.GetAsync(reader, $"{table}/totals");
        Assert.Equal(
            doc.ColumnDefIds.Select(id => (id, id != doc.ColumnDefIds[1])),
            sliceAfter.RootElement.GetProperty("columns").EnumerateArray()
                .Select(c => (c.GetProperty("id").GetInt32(), c.GetProperty(Property).GetBoolean())).OrderBy(c => c.Item1));
        Assert.Equal(slice.RootElement.GetProperty("rows").GetRawText(), sliceAfter.RootElement.GetProperty("rows").GetRawText());
        Assert.Equal(totals.RootElement.GetProperty("columns").GetRawText(), totalsAfter.RootElement.GetProperty("columns").GetRawText());
        Assert.Equal(stored, await StoredAsync(doc));
    }

    [Theory]
    [InlineData("columns.showTotal")]
    [InlineData("columns.showTotalHint")]
    [InlineData("columns.noTotal")]
    [InlineData("grid.totalSwitchedOff")]
    [InlineData("err.ECR-TMPL-0409.showTotalWithdrawn")]
    public async Task Each_text_is_there_in_three_languages(string key)
        => Assert.Equal(string.Join(',', Languages), await ScalarAsync<string>(
            $"SELECT ISNULL(STRING_AGG(LanguageCode, ',') WITHIN GROUP (ORDER BY LanguageCode), '') FROM sys_ecr.UiString WHERE [Key] = '{key}'"));

    private static Dictionary<string, object?> Column(Dictionary<string, object?> more)
        => new(more)
        {
            ["headerL10n"] = new Dictionary<string, string> { ["en"] = "Density" },
            ["dataType"] = "Decimal",
            ["isRequired"] = false,
            ["isReadOnly"] = false,
            ["isHidden"] = false,
        };

    private async Task<TestDocument> ArrangeAsync(int status)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 3, rowCount: 3);
        if (status > 0)
        {
            await PublishAsync(doc);
        }

        if (status == 2)
        {
            _ = await ScalarAsync<int>(
                $"UPDATE cfg.TemplateVersion SET Status = 2, DeprecatedAt = SYSUTCDATETIME(), DeprecatedByUserId = 1 WHERE Id = {doc.TemplateVersionId}; SELECT 1");
        }

        return doc;
    }

    private Task<int> PublishAsync(TestDocument doc)
        => ScalarAsync<int>(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {doc.TemplateVersionId}; SELECT 1");

    private Task<HttpClient> EditorAsync(EcrApiFactory app)
        => SystemHealthControllerTests.SignedInAsync(sql, app, "Template.View", "Template.Edit");

    private static Uri Url(string path) => new($"/api/v1/{path}", UriKind.Relative);

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, TestDocument doc, string? value)
        => PatchAsync(client, doc.TemplateVersionId, doc.ColumnDefIds[1], value);

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, int versionId, int columnId, string? value)
        => client.PatchAsJsonAsync(
            Url($"template-versions/{versionId}/presentation"),
            new[] { new { entityType = "ColumnDef", entityId = columnId, field = "ShowTotal", value } });

    private static async Task OkAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    private static async Task RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string messageKey)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {text}");
        using var problem = JsonDocument.Parse(text);
        Assert.Equal(messageKey, problem.RootElement.GetProperty("messageKey").GetString());
    }

    private static Task<List<(int Id, string Code, bool ShowTotal)>> StructureAsync(HttpClient client, TestDocument doc)
        => StructureAsync(client, doc.TemplateVersionId);

    private static async Task<List<(int Id, string Code, bool ShowTotal)>> StructureAsync(HttpClient client, int versionId)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(Url($"template-versions/{versionId}/structure"));
        return [.. body.GetProperty("sheets")[0].GetProperty("tables")[0].GetProperty("columns").EnumerateArray()
            .Select(c => (c.GetProperty("id").GetInt32(), c.GetProperty("code").GetString()!, c.GetProperty(Property).GetBoolean()))];
    }

    private static async Task<List<string>> PresentationChangesAsync(HttpClient client, int from, int to, string columnCode)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(Url($"template-versions/{from}/diff/{to}"));
        return [.. body.GetProperty("changes").EnumerateArray().Select(c => c.GetRawText())
            .Where(c => c.Contains(columnCode, StringComparison.Ordinal))];
    }

    private Task<int> RevisionAsync(TestDocument doc)
        => ScalarAsync<int>($"SELECT PresentationRevision FROM cfg.TemplateVersion WHERE Id = {doc.TemplateVersionId}");

    private async Task<string[]> JournalAsync(TestDocument doc)
        => (await ScalarAsync<string>(
                $"SELECT ISNULL(STRING_AGG(NewJson, ',') WITHIN GROUP (ORDER BY ChangedAt, Id), '') FROM aud.StructureChange WHERE TemplateVersionId = {doc.TemplateVersionId} AND EntityType = N'ColumnDef' AND EntityId = {doc.ColumnDefIds[1]}"))
            .Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>What the database holds of the document: cells, results, the approval, asked calculations.</summary>
    private Task<string> StoredAsync(TestDocument doc)
        => ScalarAsync<string>($"""
            SELECT CONCAT(
                (SELECT COUNT(*) FROM doc.TableRow r JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id WHERE r.TableInstanceId = {doc.TableInstanceId}), '|',
                (SELECT CHECKSUM_AGG(CHECKSUM(c.TableRowId, c.ColumnDefId, c.ValueNumeric, c.ValueString, c.IsEmpty)) FROM doc.TableRow r JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id WHERE r.TableInstanceId = {doc.TableInstanceId}), '|',
                (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}), '|',
                (SELECT COUNT(*) FROM calc.CalculationRun WHERE DocumentId = {doc.DocumentId} OR ProjectId = {doc.ProjectId}))
            """);

    private async Task<T> ScalarAsync<T>(FormattableString query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query.ToString(CultureInfo.InvariantCulture);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
