// tests/Ecr.Api.Tests/DocumentHeaderPatchTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// <c>PATCH /api/v1/documents/{id}/header</c> справжнім HTTP: стан документа,
/// аудит і конкурентність (enterprise-аудит коректності, <c>C2</c>).
/// </summary>
/// <remarks>
/// ⛔ Доти обробник перевіряв лише грант <c>Write</c>: шапку поданого чи
/// затвердженого документа правили з <c>200</c>, у журналі не лишалося
/// нічого, а дві правки з однієї версії мовчки затирали одна одну.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentHeaderPatchTests(SqlServerFixture sql)
{
    private const string Password = "Api-Doc-Header-2026!";
    private const string AreaCode = "AREA";

    [Theory]
    [InlineData(DocumentStatus.Submitted)]
    [InlineData(DocumentStatus.Approved)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Шапка_поданого_чи_затвердженого_документа_не_змінюється(DocumentStatus status)
    {
        var s = await ArrangeAsync(sheetStatus: status).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var version = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);
        var response = await PatchAsync(client, s.DocumentId, "Tengiz", version).ConfigureAwait(true);

        // ⚠ Той самий код, що й для комірок поданого аркуша (`ECR-ACCS-0403`,
        // `reason` = причина з `EditRules`), — відрізняє лише ключ тексту.
        var problem = await ProblemAsync(response, HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("ECR-ACCS-0403", problem.GetProperty("errorCode").GetString());
        Assert.Equal(
            status == DocumentStatus.Approved ? "err.ECR-ACCS-0403.headerApprovedMonths" : "err.ECR-ACCS-0403.headerLocked",
            problem.GetProperty("messageKey").GetString());
        if (status == DocumentStatus.Approved)
        {
            // The sheet and the month to reopen: the person must not search for them.
            Assert.Matches(@"^\S+: \d\d\.\d{4}$", problem.GetProperty("sheets").GetString());
        }

        Assert.Equal($"Document{status}", problem.GetProperty("reason").GetString());

        Assert.Null(await StoredAreaAsync(s).ConfigureAwait(true));
        Assert.Equal(0, await HeaderEventsAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// The header belongs to every month: one approved month refuses it, also when it is a later one and the first month is open. The shared
    /// numbers of a year rely on it (<see cref="Ecr.Application.Ports.ISharedReadChanges"/> says nothing about the header).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-read-changes")]
    public async Task One_later_approved_month_holds_the_header()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var sheet = await db.TableInstances.Where(t => t.DocumentId == s.DocumentId)
                .Join(db.TableDefs, t => t.TableDefId, d => d.Id, (_, d) => d.SheetDefId).SingleAsync().ConfigureAwait(true);
            var at = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
            var state = new ApprovalState(s.DocumentId, sheet, s.PeriodKey + 8);
            state.Submit(1, at);
            state.Approve(1, at.AddMinutes(1));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await PatchAsync(client, s.DocumentId, "Tengiz", await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true))
            .ConfigureAwait(true);

        var problem = await ProblemAsync(response, HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-ACCS-0403.headerApprovedMonths", problem.GetProperty("messageKey").GetString());
        Assert.Null(await StoredAreaAsync(s).ConfigureAwait(true));
    }

    /// <summary>Two later months are approved and a second role closes the sheet in one: the refusal names the other one and says that there are more.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task A_refused_header_says_that_there_are_more_approved_months()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var (named, left) = (s.PeriodKey + 7, s.PeriodKey + 8);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var sheet = await db.TableInstances.Where(t => t.DocumentId == s.DocumentId)
                .Join(db.TableDefs, t => t.TableDefId, d => d.Id, (_, d) => d.SheetDefId).SingleAsync().ConfigureAwait(true);
            var at = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
            foreach (var month in new[] { named, left })
            {
                var state = new ApprovalState(s.DocumentId, sheet, month);
                state.Submit(1, at);
                state.Approve(1, at.AddMinutes(1));
                db.ApprovalStates.Add(state);
            }

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "One month closed" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(true);

            var projectId = await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.ProjectId).SingleAsync().ConfigureAwait(true);
            db.Periods.Add(new Period(projectId, new PeriodKey(left), (byte)(left % 100), new DateOnly(left / 100, left % 100, 1), new DateOnly(left / 100, left % 100, 28)));
            var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var assignment = new RoleAssignment(role.Id, userId, null);
            assignment.SetScope(RoleAssignmentScope.Create([projectId], periodFrom: new PeriodKey(left), periodTo: new PeriodKey(left)));
            db.RoleAssignments.Add(assignment);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Sheet, sheet, GrantLevel.None, isDeny: true));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await PatchAsync(client, s.DocumentId, "Tengiz", await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true))
            .ConfigureAwait(true);

        var problem = await ProblemAsync(response, HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-ACCS-0403.headerApprovedMonthsAndHidden", problem.GetProperty("messageKey").GetString());
        Assert.EndsWith($": {named % 100:00}.{named / 100}", problem.GetProperty("sheets").GetString(), StringComparison.Ordinal);
        Assert.Null(await StoredAreaAsync(s).ConfigureAwait(true));
    }

    /// <summary>A template version without submission and approval: an old state of a sheet doesn't hold the header.</summary>
    [Theory]
    [InlineData(DocumentStatus.Submitted)]
    [InlineData(DocumentStatus.Approved)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task An_old_state_of_a_version_without_approval_does_not_hold_the_header(DocumentStatus status)
    {
        var s = await ArrangeAsync(sheetStatus: status).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var version = await db.HeaderFieldDefs.Where(f => f.Id == s.AreaFieldId).Select(f => f.TemplateVersionId).SingleAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)WorkflowMode.None} WHERE Id = {version}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await PatchAsync(client, s.DocumentId, "Tengiz", await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true))
            .ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal("Tengiz", await StoredAreaAsync(s).ConfigureAwait(true));
    }

    /// <summary>Clearing a field that has no value changes nothing: there is nothing to refuse.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-header-entry-approved-month")]
    public async Task Clearing_an_empty_field_of_an_approved_document_is_not_refused()
    {
        var s = await ArrangeAsync(sheetStatus: DocumentStatus.Approved).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await PatchAsync(client, s.DocumentId, null, await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true))
            .ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(0, await HeaderEventsAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Шапка_документа_з_усіма_закритими_періодами_не_змінюється()
    {
        var s = await ArrangeAsync(closeAllPeriods: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var version = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);
        var response = await PatchAsync(client, s.DocumentId, "Tengiz", version).ConfigureAwait(true);

        var problem = await ProblemAsync(response, HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("ECR-ACCS-0403", problem.GetProperty("errorCode").GetString());
        Assert.Equal(nameof(EditDenyReason.PeriodClosed), problem.GetProperty("reason").GetString());
        Assert.Null(await StoredAreaAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Зміна_шапки_лягає_в_журнал_зі_старим_і_новим_значенням()
    {
        var s = await ArrangeAsync(initialArea: "Nordfield").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var version = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);
        var response = await PatchAsync(client, s.DocumentId, "Tengiz", version).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");

        // ⚠ Відповідь несе НОВУ версію: наступна правка з неї проходить, зі
        // старої — ні (див. тести конкурентності нижче).
        var newVersion = JsonDocument.Parse(body).RootElement.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(newVersion));
        Assert.NotEqual(version, newVersion);

        Assert.Equal("Tengiz", await StoredAreaAsync(s).ConfigureAwait(true));

        var details = JsonDocument.Parse(Assert.Single(await HeaderEventDetailsAsync(s).ConfigureAwait(true))).RootElement;
        Assert.Equal(s.DocumentId, details.GetProperty("documentId").GetInt64());
        var field = Assert.Single(details.GetProperty("fields").EnumerateArray());
        Assert.Equal(AreaCode, field.GetProperty("code").GetString());
        Assert.Equal("Nordfield", field.GetProperty("oldValue").GetString());
        Assert.Equal("Tengiz", field.GetProperty("newValue").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Друга_правка_з_тієї_самої_версії_дає_409_і_не_затирає_першу()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var version = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);

        var first = await PatchAsync(client, s.DocumentId, "Nordfield", version).ConfigureAwait(true);
        Assert.True(first.StatusCode == HttpStatusCode.OK, $"{first.StatusCode}: {app.ErrorsText}");

        var second = await PatchAsync(client, s.DocumentId, "Tengiz", version).ConfigureAwait(true);

        var problem = await ProblemAsync(second, HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("ECR-DOC-0409", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-DOC-0409.headerStale", problem.GetProperty("messageKey").GetString());

        Assert.Equal("Nordfield", await StoredAreaAsync(s).ConfigureAwait(true));
        Assert.Equal(1, await HeaderEventsAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// Штатний optimistic-lock шапки: клієнт бере <c>version</c> з відповіді ПОПЕРЕДНЬОГО PATCH, а не з GET. Повторний PATCH
    /// того самого значення з актуальною версією - <c>200</c>, версія не змінюється, у журналі нова подія не з'являється; зі
    /// старою версією (з GET до першого PATCH) - <c>409 headerStale</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Повторний_PATCH_того_самого_значення_з_актуальною_версією_200_без_зміни_версії_а_зі_старою_409()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var initial = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);

        var first = await PatchAsync(client, s.DocumentId, "Nordfield", initial).ConfigureAwait(true);
        var firstBody = await first.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(first.StatusCode == HttpStatusCode.OK, $"{first.StatusCode}: {firstBody}\n{app.ErrorsText}");
        var current = JsonDocument.Parse(firstBody).RootElement.GetProperty("version").GetString()!;
        Assert.NotEqual(initial, current);

        // Те саме значення з версією з відповіді попереднього PATCH: 200 і та сама версія.
        var again = await PatchAsync(client, s.DocumentId, "Nordfield", current).ConfigureAwait(true);
        var againBody = await again.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(again.StatusCode == HttpStatusCode.OK, $"{again.StatusCode}: {againBody}\n{app.ErrorsText}");
        Assert.Equal(current, JsonDocument.Parse(againBody).RootElement.GetProperty("version").GetString());
        Assert.Equal(1, await HeaderEventsAsync(s).ConfigureAwait(true));

        // Те саме значення зі СТАРОЮ версією (взятою з GET до першого PATCH): 409 headerStale.
        var stale = await PatchAsync(client, s.DocumentId, "Nordfield", initial).ConfigureAwait(true);
        var problem = await ProblemAsync(stale, HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-DOC-0409.headerStale", problem.GetProperty("messageKey").GetString());
        Assert.Equal(1, await HeaderEventsAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// Дві правки з однієї версії ОДНОЧАСНО: рівно одна проходить.
    /// </summary>
    /// <remarks>
    /// ⛔ Послідовний тест вище зелений і для перевірки «прочитав — порівняв —
    /// записав» без блокування: там друга правка стартує вже після коміту
    /// першої. Цей ловить саме вікно між порівнянням і записом.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Дві_одночасні_правки_з_однієї_версії_проходить_рівно_одна()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var version = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);

        var responses = await Task.WhenAll(
            PatchAsync(client, s.DocumentId, "Nordfield", version),
            PatchAsync(client, s.DocumentId, "Tengiz", version)).ConfigureAwait(true);

        var statuses = responses.Select(r => r.StatusCode).OrderBy(c => (int)c).ToArray();
        Assert.True(
            statuses.SequenceEqual([HttpStatusCode.OK, HttpStatusCode.Conflict]),
            $"{string.Join(", ", statuses)}\n{app.ErrorsText}");

        Assert.Equal(1, await HeaderEventsAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Правка_без_версії_відхиляється_422()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await client.PatchAsJsonAsync(
            HeaderUri(s.DocumentId),
            new { fields = new[] { new { code = AreaCode, value = (object?)"Tengiz", isEmpty = false } } })
            .ConfigureAwait(true);

        await ProblemAsync(response, HttpStatusCode.UnprocessableEntity, app).ConfigureAwait(true);
        Assert.Null(await StoredAreaAsync(s).ConfigureAwait(true));
    }

    /// <remarks>
    /// D-12: неіснуючий запис довідника в полі шапки типу Lookup раніше падав сирим порушенням
    /// <c>FK_DocumentHeaderValue_Entry</c> (<c>500</c>); тепер — <c>422 ECR-HDR-0422</c> і нічого не збережено.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Неіснуючий_запис_довідника_у_шапці_дає_422_а_не_500()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var registry = new RegistryDef(
                EcrCode.Create($"HDRLK_{Guid.NewGuid():N}"[..20]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Lookup" }), isTemporal: false);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync().ConfigureAwait(true);

            var areaField = await db.HeaderFieldDefs.SingleAsync(f => f.Id == s.AreaFieldId).ConfigureAwait(true);
            var lookup = new HeaderFieldDef(
                areaField.TemplateVersionId, EcrCode.Create("LK"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Lookup" }), 1, CellDataType.Lookup);
            lookup.SetLookup(registry.Id);
            db.HeaderFieldDefs.Add(lookup);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var baseVersion = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);

        var response = await client.PatchAsJsonAsync(
            HeaderUri(s.DocumentId),
            new { fields = new[] { new { code = "LK", value = (object?)"999999999", isEmpty = false } }, baseVersion })
            .ConfigureAwait(true);

        var problem = await ProblemAsync(response, HttpStatusCode.UnprocessableEntity, app).ConfigureAwait(true);
        Assert.Equal("ECR-HDR-0422", problem.GetProperty("errorCode").GetString());
    }

    /// <summary>
    /// B35 W-2: відповідь <c>PATCH</c> справжнім HTTP несе поставлені задачі перерахунку з періодами (серед них —
    /// відкритий період документа), а повтор того самого значення — порожній перелік; <c>GET</c> — <c>null</c>.
    /// </summary>
    /// <remarks>Доти поле в контракті було відсутнє, і клієнт не знав, коли перечитати формули над <c>HDR.*</c>.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task B35_PATCH_шапки_повертає_поставлені_задачі_перерахунку()
    {
        var s = await ArrangeAsync(openPeriods: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var initial = await VersionAsync(client, app, s.DocumentId).ConfigureAwait(true);
        var first = await PatchAsync(client, s.DocumentId, "Tengiz", initial).ConfigureAwait(true);
        var firstBody = await first.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(first.StatusCode == HttpStatusCode.OK, $"{first.StatusCode}: {firstBody}\n{app.ErrorsText}");

        var root = JsonDocument.Parse(firstBody).RootElement;
        var jobs = root.GetProperty("recalculationJobs").EnumerateArray().ToList();
        Assert.NotEmpty(jobs);
        Assert.All(jobs, job => Assert.False(string.IsNullOrWhiteSpace(job.GetProperty("jobId").GetString())));
        var periods = jobs.Select(job => job.GetProperty("periodKey").GetInt32()).ToList();
        Assert.Equal(periods.Count, periods.Distinct().Count());
        Assert.Contains(s.PeriodKey, periods);

        // Те саме значення ще раз — нічого не змінилося, нічого не поставлено: порожній перелік, не null.
        var again = await PatchAsync(client, s.DocumentId, "Tengiz", root.GetProperty("version").GetString())
            .ConfigureAwait(true);
        var againBody = await again.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(again.StatusCode == HttpStatusCode.OK, $"{again.StatusCode}: {againBody}\n{app.ErrorsText}");
        Assert.Empty(JsonDocument.Parse(againBody).RootElement.GetProperty("recalculationJobs").EnumerateArray());

        var get = await client.GetAsync(HeaderUri(s.DocumentId)).ConfigureAwait(true);
        var getBody = await get.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(
            !JsonDocument.Parse(getBody).RootElement.TryGetProperty("recalculationJobs", out var onGet)
            || onGet.ValueKind == JsonValueKind.Null,
            $"GET не ставить задач: {getBody}");
    }

    private static Uri HeaderUri(long documentId)
        => new($"/api/v1/documents/{documentId.ToString(CultureInfo.InvariantCulture)}/header", UriKind.Relative);

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, long documentId, string? area, string? baseVersion)
        => client.PatchAsJsonAsync(
            HeaderUri(documentId),
            new
            {
                fields = new[] { new { code = AreaCode, value = (object?)area, isEmpty = area is null } },
                baseVersion,
            });

    /// <summary>Версія шапки з <c>GET</c> — те, з чого клієнт починає правку.</summary>
    private static async Task<string?> VersionAsync(HttpClient client, EcrApiFactory app, long documentId)
    {
        var response = await client.GetAsync(HeaderUri(documentId)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET header: {response.StatusCode}: {body}\n{app.ErrorsText}");

        return JsonDocument.Parse(body).RootElement.TryGetProperty("version", out var version)
            ? version.GetString()
            : null;
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<string?> StoredAreaAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.DocumentHeaderValues.AsNoTracking()
            .Where(v => v.DocumentId == s.DocumentId && v.HeaderFieldDefId == s.AreaFieldId)
            .Select(v => v.ValueString)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private async Task<List<string>> HeaderEventDetailsAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Database
            .SqlQuery<string>($"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType = N'DocumentHeaderChanged' AND ChangedByUserId = {s.UserId}")
            .ToListAsync().ConfigureAwait(false);
    }

    private async Task<int> HeaderEventsAsync(Scenario s)
        => (await HeaderEventDetailsAsync(s).ConfigureAwait(false)).Count;

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Документ із полем шапки <c>AREA</c>, користувач із <c>Document.View</c> і грантом Write.</summary>
    private async Task<Scenario> ArrangeAsync(
        DocumentStatus? sheetStatus = null, bool closeAllPeriods = false, string? initialArea = null, bool openPeriods = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(columnCount: 1, rowCount: 1).ConfigureAwait(false);
        var at = new DateTime(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

        await using var db = builder.CreateContext();

        var area = new HeaderFieldDef(
            document.TemplateVersionId, EcrCode.Create(AreaCode),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Area" }), 0, CellDataType.String);
        db.HeaderFieldDefs.Add(area);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (initialArea is not null)
        {
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(
                document.DocumentId, area.Id, new DocumentHeaderValueData { ValueString = initialArea }));
        }

        if (sheetStatus is { } status)
        {
            var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
            state.Submit(1, at);
            if (status == DocumentStatus.Approved)
            {
                state.Approve(1, at.AddMinutes(1));
            }

            db.ApprovalStates.Add(state);
        }

        if (closeAllPeriods)
        {
            foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync().ConfigureAwait(false))
            {
                period.AdvanceTo(PeriodState.Closed, at);
            }
        }

        // B35: перерахунок не ставиться на запланований (Scheduled) період — для перевірки задач період відкрито.
        if (openPeriods)
        {
            foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync().ConfigureAwait(false))
            {
                period.AdvanceTo(PeriodState.Open, at);
            }
        }

        var userName = $"hdr_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(
            EcrCode.Create($"HDR_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Doc header" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));

        db.RolePermissions.Add(new RolePermission(role.Id, "Registry.View")); // 25.10: вибір запису Lookup потребує Registry.View
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Scenario(document.DocumentId, area.Id, userName, user.Id, document.PeriodKey.Value);
    }

    private sealed record Scenario(long DocumentId, int AreaFieldId, string UserName, int UserId, int PeriodKey);
}
