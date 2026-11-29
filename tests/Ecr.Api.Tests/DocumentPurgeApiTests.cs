using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ 29.11 (document-purge): <c>GET /api/v1/documents/{id}/deletion-preview</c> і <c>POST /api/v1/documents/{id}/purge</c> —
/// видалення документа будь-якого стану з усіма даними, лише <c>Project.DeleteWithData</c>.
/// </summary>
/// <remarks>
/// <para>
/// Наскрізно, справжнім HTTP: 403/404/409/422 дає <c>ExceptionHandlingMiddleware</c>, модульний тест їх не бачить.
/// </para>
/// <para>
/// ⛔ Перелік таблиць НЕ записаний у тесті: рядки документа рахуються по КОЖНІЙ таблиці схем doc/calc/wf/ext/cfg/itg/rpt
/// зі стовпцем <c>DocumentId</c> (з <c>sys.columns</c>, крім історії темпоральних і журналу задач), плюс рядки й комірки
/// через екземпляр. Сусідній документ того самого проєкту має лишитися рівно таким, яким був.
/// </para>
/// <para>
/// Мутаційні докази (локально, не в коміті): (1) у <c>DocumentPurgeStore.PurgeCoreAsync</c> видаляти події погодження
/// всього проєкту (<c>e.DocumentId == documentId</c> → <c>true</c>) — червоніє перевірка сусіда; (2) у
/// <c>PurgeDocumentHandler.BlockerKey</c> прибрати <c>ArchivedPeriodKeys.Count &gt; 0</c> — червоніє
/// <see cref="Архівний_період_B69_блокує_перегляд_і_видалення"/> (204 замість 409).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentPurgeApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Doc-Purge-2026!";
    private static readonly DateTime At = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Погоджений_документ_видаляється_з_даними_а_сусід_у_проєкті_цілий()
    {
        var s = await ArrangeAsync(PurgeDocumentHandler.Permission).ConfigureAwait(true);
        var sibling = await AddSiblingAsync(s.Document).ConfigureAwait(true);

        var beforeTarget = await RowCountsAsync(s.Document.DocumentId).ConfigureAwait(true);
        var beforeSibling = await RowCountsAsync(sibling).ConfigureAwait(true);
        foreach (var table in new[] { "doc.Document", "doc.CellValue", "doc.TableRow", "wf.ApprovalState", "wf.ApprovalEvent", "calc.SubmissionSnapshot", "calc.CalculationRun" })
        {
            Assert.True(beforeTarget.GetValueOrDefault(table) > 0, $"{table}: наповнення не дійшло");
        }

        Assert.True(beforeSibling["doc.CellValue"] > 0, "сусід без комірок нічого не доводить");

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        // Перегляд: кількості й місяці — з бази; блоку немає.
        var preview = await client.GetAsync(Uri(s.Document.DocumentId, "deletion-preview")).ConfigureAwait(true);
        var previewBody = await preview.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(preview.StatusCode == HttpStatusCode.OK, $"{preview.StatusCode}: {previewBody}\n{app.ErrorsText}");
        var json = JsonDocument.Parse(previewBody).RootElement;
        Assert.Equal(s.BusinessKey, json.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("blocker").ValueKind);
        var counts = json.GetProperty("counts");
        Assert.Equal(2, counts.GetProperty("cells").GetInt64());
        Assert.Equal(1, counts.GetProperty("approvalEvents").GetInt64());
        Assert.Equal(1, counts.GetProperty("approvalStates").GetInt64());
        Assert.Equal(1, counts.GetProperty("submissionSnapshots").GetInt64());
        Assert.Equal(1, counts.GetProperty("calculationRuns").GetInt64());
        Assert.Equal(s.Document.PeriodKey.Value, Assert.Single(json.GetProperty("dataMonths").EnumerateArray()).GetInt32());
        Assert.Equal(s.Document.PeriodKey.Value, Assert.Single(json.GetProperty("approvedMonths").EnumerateArray()).GetInt32());

        var response = await PurgeAsync(client, s.Document.DocumentId, s.BusinessKey, "test b12 flow").ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        var afterTarget = await RowCountsAsync(s.Document.DocumentId).ConfigureAwait(true);
        Assert.All(afterTarget, pair => Assert.True(pair.Value == 0, $"{pair.Key}: лишилось {pair.Value} рядків видаленого документа"));
        Assert.Equal(beforeSibling, await RowCountsAsync(sibling).ConfigureAwait(true));

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.True(await db.Projects.AnyAsync(p => p.Id == s.Document.ProjectId).ConfigureAwait(true), "проєкт мав лишитися");
        Assert.True(await db.Periods.AnyAsync(p => p.ProjectId == s.Document.ProjectId).ConfigureAwait(true), "періоди проєкту мали лишитися");

        var events = await db.Database
            .SqlQuery<string>($"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType = N'DocumentDeletedWithData' AND ChangedByUserId = {s.UserId}")
            .ToListAsync().ConfigureAwait(true);
        var details = JsonDocument.Parse(Assert.Single(events)).RootElement;
        Assert.Equal(s.Document.DocumentId, details.GetProperty("documentId").GetInt64());
        Assert.Equal("test b12 flow", details.GetProperty("reason").GetString());
        Assert.Equal(2, details.GetProperty("cells").GetInt64());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Невірний_ключ_або_порожня_причина_422_і_документ_цілий()
    {
        var s = await ArrangeAsync(PurgeDocumentHandler.Permission).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        // ⚠ Регістр має значення: ключ у нижньому регістрі — не той самий ключ.
        var wrongCode = await PurgeAsync(client, s.Document.DocumentId, s.BusinessKey.ToLowerInvariant(), "reason").ConfigureAwait(true);
        var body = await wrongCode.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(wrongCode.StatusCode == HttpStatusCode.UnprocessableEntity, $"{wrongCode.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("ECR-DOC-0422", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());

        var noReason = await PurgeAsync(client, s.Document.DocumentId, s.BusinessKey, "  ").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.True(await db.Documents.AnyAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(true));
        Assert.Equal(2, await db.CellValues.CountAsync(c => s.Document.RowIds.Contains(c.TableRowId)).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_права_Project_DeleteWithData_403_навіть_з_Document_Delete()
    {
        var s = await ArrangeAsync(DeleteDocumentHandler.Permission).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Uri(s.Document.DocumentId, "deletion-preview")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PurgeAsync(client, s.Document.DocumentId, s.BusinessKey, "reason").ConfigureAwait(true)).StatusCode);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.True(await db.Documents.AnyAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Невидимий_документ_404_як_неіснуючий()
    {
        var s = await ArrangeAsync(PurgeDocumentHandler.Permission, grant: false).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Uri(s.Document.DocumentId, "deletion-preview")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PurgeAsync(client, s.Document.DocumentId, s.BusinessKey, "reason").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Uri(long.MaxValue - 11, "deletion-preview")).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Архівний_період_B69_блокує_перегляд_і_видалення()
    {
        var s = await ArrangeAsync(PurgeDocumentHandler.Permission).ConfigureAwait(true);

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // ⚠ Рядок архіву — сирим SQL: предмет тесту — лише те, що дані документа є в arc.* (B69).
            var archivedId = await new BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                VALUES (202512, {archivedId}, {s.Document.DocumentId}, {s.Document.TableDefId}, {At}, {At}, NULL)
                """).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var preview = JsonDocument.Parse(
            await client.GetStringAsync(Uri(s.Document.DocumentId, "deletion-preview")).ConfigureAwait(true)).RootElement;
        Assert.Equal(PurgeDocumentHandler.ArchivedKey, preview.GetProperty("blocker").GetString());
        Assert.Equal(202512, Assert.Single(preview.GetProperty("archivedPeriodKeys").EnumerateArray()).GetInt32());

        var response = await PurgeAsync(client, s.Document.DocumentId, s.BusinessKey, "reason").ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-DOC-0409", problem.GetProperty("errorCode").GetString());
        Assert.Equal(PurgeDocumentHandler.ArchivedKey, problem.GetProperty("messageKey").GetString());

        await using var check = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.True(await check.Documents.AnyAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(true));
    }

    private static Uri Uri(long documentId, string action)
        => new($"/api/v1/documents/{documentId.ToString(CultureInfo.InvariantCulture)}/{action}", UriKind.Relative);

    private static Task<HttpResponseMessage> PurgeAsync(HttpClient client, long documentId, string code, string reason)
        => client.PostAsJsonAsync(Uri(documentId, "purge"), new { code, reason });

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Погоджений документ із двома комірками, подією, зрізом і прогоном; користувач зі своєю роллю.</summary>
    /// <param name="permission">Єдине функціональне право ролі.</param>
    /// <param name="grant">Грант Read на проєкт документа (видимість).</param>
    private async Task<Scenario> ArrangeAsync(string permission, bool grant = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(columnCount: 1, rowCount: 2).ConfigureAwait(false);

        await using var db = builder.CreateContext();

        foreach (var rowId in document.RowIds)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(document.PeriodKey, rowId, document.ColumnDefIds[0]),
                document.TableDefId,
                new CellValueData { ValueString = "x" }));
        }

        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));

        var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
        state.Submit(1, At);
        state.Approve(1, At.AddHours(1));
        db.ApprovalStates.Add(state);
        db.ApprovalEvents.Add(new ApprovalEvent(
            document.DocumentId, document.SheetDefId, document.PeriodKey.Value, DocumentStatus.Submitted, DocumentStatus.Approved,
            ApprovalAction.Approve, byUserId: null, At.AddHours(1)));
        db.SubmissionSnapshots.Add(new SubmissionSnapshot(
            document.DocumentId, document.SheetDefId, document.PeriodKey.Value, document.TemplateVersionId, "[]", null, null,
            "{\"out\":1}", new byte[32], At, 1));
        db.CalculationRuns.Add(new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, At, document.DocumentId));

        var userName = $"docpurge_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(
            EcrCode.Create($"DOCPURGE_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Doc purge" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, permission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        if (grant)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Read));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        var businessKey = await db.Documents.Where(d => d.Id == document.DocumentId).Select(d => d.BusinessKey).SingleAsync().ConfigureAwait(false);
        return new Scenario(document, businessKey, userName, user.Id);
    }

    /// <summary>Другий документ у ТОМУ САМОМУ проєкті з екземпляром, рядком, коміркою, станом і подією погодження.</summary>
    private async Task<long> AddSiblingAsync(TestDocument target)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var sibling = new Document(target.ProjectId, $"SIB{Guid.NewGuid().ToString("N")[..8]}", 1, At);
        db.Documents.Add(sibling);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(target.PeriodKey, instanceId, sibling.Id, target.TableDefId, At));
        db.TableRows.Add(new TableRow(target.PeriodKey, rowId, instanceId, RowKey.Create("R1_SIB"), 1, At));
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.CellValues.Add(new CellValue(
            new CellAddress(target.PeriodKey, rowId, target.ColumnDefIds[0]), target.TableDefId, new CellValueData { ValueString = "keep" }));
        db.DocumentSheets.Add(new DocumentSheet(sibling.Id, target.SheetDefId));
        var state = new ApprovalState(sibling.Id, target.SheetDefId, target.PeriodKey.Value);
        state.Submit(1, At);
        db.ApprovalStates.Add(state);
        db.ApprovalEvents.Add(new ApprovalEvent(
            sibling.Id, target.SheetDefId, target.PeriodKey.Value, DocumentStatus.Draft, DocumentStatus.Submitted,
            ApprovalAction.Submit, byUserId: null, At));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return sibling.Id;
    }

    /// <summary>Рядки документа в кожній таблиці зі стовпцем <c>DocumentId</c> — перелік із каталогу бази.</summary>
    private async Task<Dictionary<string, long>> RowCountsAsync(long documentId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tables = await db.Database.SqlQuery<string>($"""
            SELECT s.name + N'.' + t.name AS Value
              FROM sys.columns AS c
              JOIN sys.tables AS t ON t.object_id = c.object_id
              JOIN sys.schemas AS s ON s.schema_id = t.schema_id
             WHERE c.name = N'DocumentId'
               AND s.name IN (N'doc', N'calc', N'wf', N'ext', N'cfg', N'itg', N'rpt')
               AND t.temporal_type <> 1
               AND NOT (s.name = N'itg' AND t.name = N'JobProgress')
            """).ToListAsync().ConfigureAwait(false);

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables.Order(StringComparer.Ordinal))
        {
#pragma warning disable EF1002 // ⚠ Ім'я таблиці — з sys.tables, не з вводу.
            counts[table] = await db.Database.SqlQueryRaw<long>(
                $"SELECT COUNT_BIG(*) AS Value FROM {table} AS x WHERE x.DocumentId = {documentId.ToString(CultureInfo.InvariantCulture)}").SingleAsync().ConfigureAwait(false);
#pragma warning restore EF1002
        }

        counts["doc.TableRow"] = await db.Database.SqlQuery<long>($"""
            SELECT COUNT_BIG(*) AS Value FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {documentId}
            """).SingleAsync().ConfigureAwait(false);
        counts["doc.CellValue"] = await db.Database.SqlQuery<long>($"""
            SELECT COUNT_BIG(*) AS Value FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {documentId}
            """).SingleAsync().ConfigureAwait(false);
        counts["doc.Document"] = await db.Documents.LongCountAsync(d => d.Id == documentId).ConfigureAwait(false);
        return counts;
    }

    private sealed record Scenario(TestDocument Document, string BusinessKey, string UserName, int UserId);
}
