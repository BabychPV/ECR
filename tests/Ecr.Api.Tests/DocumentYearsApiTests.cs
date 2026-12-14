// tests/Ecr.Api.Tests/DocumentYearsApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ b27 documents-years: <c>GET /api/v1/documents/years</c> — роки фільтра «Year» переліку документів одним запитом, лише з
/// проєктів, які читач бачить. Рік, у якому є періоди лише невидимого проєкту, не називається.
/// </summary>
/// <remarks>
/// Мутаційний доказ (локально, не в коміті): у <c>ListDocumentYearsHandler</c> замінити <c>visibleProjects</c> на всі проєкти
/// (напр. передати у сховище всі <c>doc.Project</c>) → червоніє <c>Рік_лише_невидимого_проєкту_не_називається</c>.
/// ✎ b27: у <c>DocumentStore.ListYearsAsync</c> замінити <c>VisibleDocuments(...)</c> на проєкти <c>visibleProjectIds</c>
/// → червоніє <c>Власник_документа_в_режимі_власника_бачить_рік_свого_документа_і_лише_його</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentYearsApiTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Password = "Api-Document-Years-2026!";

    private int maxProjectIdBefore;

    /// <summary>✎ b31: режим власника — ознака всієї спільної бази; знімок, щоб прибрати за собою (<see cref="OwnerModeTestCleanup"/>).</summary>
    public async Task InitializeAsync()
        => maxProjectIdBefore = await OwnerModeTestCleanup.CaptureAsync(sql.ConnectionString).ConfigureAwait(false);

    /// <summary>Повертає в <c>Legacy</c> усі проєкти, які цей тест перевів у режим власника.</summary>
    public async Task DisposeAsync()
        => await OwnerModeTestCleanup.ResetSinceAsync(sql.ConnectionString, maxProjectIdBefore).ConfigureAwait(false);

    private const string Permission = "Document.View";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Роки_видимих_проєктів_від_новішого_без_року_невидимого()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);

        // Allow: грант на A (2026) і B (2027) — обидва роки, від новішого; 2031 проєкту C читачеві закритий.
        var two = await NewUserAsync(Permission, s.ProjectA, s.ProjectB).ConfigureAwait(true);
        using var twoClient = await SignedInAsync(app, two).ConfigureAwait(true);
        Assert.Equal([2027, 2026], await YearsAsync(app, twoClient).ConfigureAwait(true));

        // Контроль сценарію: з грантом на C той самий запит бачить 2031.
        var all = await NewUserAsync(Permission, s.ProjectA, s.ProjectB, s.ProjectC).ConfigureAwait(true);
        using var allClient = await SignedInAsync(app, all).ConfigureAwait(true);
        var years = await YearsAsync(app, allClient).ConfigureAwait(true);
        Assert.Contains(2031, years);
        Assert.Equal(years.OrderByDescending(y => y), years);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Рік_лише_невидимого_проєкту_не_називається()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);

        // Deny: грант лише на A — ні 2027 (B), ні 2031 (C).
        var one = await NewUserAsync(Permission, s.ProjectA).ConfigureAwait(true);
        using var client = await SignedInAsync(app, one).ConfigureAwait(true);

        Assert.Equal([2026], await YearsAsync(app, client).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Без_права_Document_View_відмова()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);

        var denied = await NewUserAsync("Template.View", s.ProjectA, s.ProjectB, s.ProjectC).ConfigureAwait(true);
        using var client = await SignedInAsync(app, denied).ConfigureAwait(true);

        using var response = await client.GetAsync(new Uri("/api/v1/documents/years", UriKind.Relative)).ConfigureAwait(true);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
        Assert.DoesNotContain("2031", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Власник_документа_в_режимі_власника_бачить_рік_свого_документа_і_лише_його()
    {
        // ✎ b27: рік — той самий, що дає перелік: власник документа проєкту режиму власника (без Document.ViewAll) бачить
        // свій документ у переліку, тож і його рік; раніше межею були лише проєкти з «повним» грантом — порожньо.
        var s = await ArrangeAsync().ConfigureAwait(true);
        var owner = await NewUserAsync(Permission, s.ProjectB).ConfigureAwait(true);
        var stranger = await NewUserAsync(Permission, s.ProjectB).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var ownerId = await db.Users.Where(u => u.UserName == owner).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {s.ProjectB}").ConfigureAwait(true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Document SET CreatedByUserId = {ownerId} WHERE ProjectId = {s.ProjectB}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);

        // Allow: власник — рік свого документа; ні 2026 (A), ні 2031 (C) — проєкти без гранту не називаються.
        using var ownerClient = await SignedInAsync(app, owner).ConfigureAwait(true);
        Assert.Equal([2027], await YearsAsync(app, ownerClient).ConfigureAwait(true));

        // Deny: та сама роль у тому самому проєкті, але жодного власного документа — жодного року.
        using var strangerClient = await SignedInAsync(app, stranger).ConfigureAwait(true);
        Assert.Empty(await YearsAsync(app, strangerClient).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Рік_проєкту_без_документів_називається_а_невидимого_проєкту_без_документів_ні()
    {
        // ✎ fx-e2e-documents-years: проєкт наступного року після переходу — чернетка без документів; його рік у списку є
        // (правило: рік із проєктом показується незалежно від того, як проєкт створено).
        var s = await ArrangeAsync().ConfigureAwait(true);
        int bare;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var source = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == s.ProjectB).ConfigureAwait(true);
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var project = new Ecr.Domain.Entities.Documents.Project(
                EcrCode.Create($"YRSBARE{tag}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Project without documents" }),
                new DateOnly(2029, 1, 1), new DateOnly(2029, 12, 31),
                source.TemplateVersionId, PeriodKind.Monthly, source.PeriodPolicyId, source.TimeZoneId);
            db.Projects.Add(project);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.Periods.Add(new Ecr.Domain.Entities.Documents.Period(
                project.Id, new PeriodKey(202901), 1, new DateOnly(2029, 1, 1), new DateOnly(2029, 1, 31)));
            await db.SaveChangesAsync().ConfigureAwait(true);
            bare = project.Id;
        }

        using var app = new EcrApiFactory(sql);

        // Allow: грант на A і на проєкт без документів — його рік 2029 названо.
        var both = await NewUserAsync(Permission, s.ProjectA, bare).ConfigureAwait(true);
        using var bothClient = await SignedInAsync(app, both).ConfigureAwait(true);
        Assert.Equal([2029, 2026], await YearsAsync(app, bothClient).ConfigureAwait(true));

        // Deny: грант лише на A — рік проєкту без гранту (2029) не називається.
        var one = await NewUserAsync(Permission, s.ProjectA).ConfigureAwait(true);
        using var oneClient = await SignedInAsync(app, one).ConfigureAwait(true);
        Assert.Equal([2026], await YearsAsync(app, oneClient).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Власник_без_ViewAll_не_бачить_року_проєкту_режиму_власника_без_документів()
    {
        // ✎ fx-doc-years-scope (огляд #1226, MED 1): «повний» грант для року без документів — лише ReadableProjects; проєкт
        // режиму власника без Document.ViewAll до нього не входить, тож його порожній рік не називається.
        var s = await ArrangeAsync().ConfigureAwait(true);
        var bare = await CreateBareProjectAsync(s.ProjectB, 2029, ownerScoped: true).ConfigureAwait(true);
        var owner = await NewUserAsync(Permission, s.ProjectB, bare).ConfigureAwait(true);
        await MakeOwnerScopedAsync(s.ProjectB, owner).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, owner).ConfigureAwait(true);

        // Allow: рік власного документа (2027). Deny: рік проєкту режиму власника без документів (2029) із грантом.
        Assert.Equal([2027], await YearsAsync(app, client).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-documents-years")]
    public async Task Звужений_заступник_не_бачить_року_проєкту_без_документів_у_своїй_області()
    {
        // ✎ fx-doc-years-scope (огляд #1226, MED 2): заступник на аркуш і місяць бачить документи в області, але проєкт без
        // документів (ProjectsSeenWithinScope) не робить «повним» — його рік не називається.
        var s = await ArrangeAsync().ConfigureAwait(true);
        var bare = await CreateBareProjectAsync(s.ProjectB, 2029, ownerScoped: true).ConfigureAwait(true);
        var deputyName = $"yrsd_{Guid.NewGuid():N}"[..20];
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {s.ProjectB}").ConfigureAwait(true);
            db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(s.DocumentB.DocumentId, s.DocumentB.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
            var user = new User(deputyName, deputyName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var deputyRole = await db.Roles.Where(r => r.Code == EcrCode.Create("DocumentDeputy")).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
            var assignment = new RoleAssignment(deputyRole, user.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create([s.ProjectB, bare], [s.DocumentB.SheetCode], null, null));
            db.RoleAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, deputyName).ConfigureAwait(true);

        // Allow: рік документа в області (2027). Deny: рік проєкту області без документів (2029).
        Assert.Equal([2027], await YearsAsync(app, client).ConfigureAwait(true));
    }

    private async Task MakeOwnerScopedAsync(int projectId, string ownerUserName)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var ownerId = await db.Users.Where(u => u.UserName == ownerUserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {projectId}").ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {ownerId} WHERE ProjectId = {projectId}").ConfigureAwait(true);
    }

    /// <summary>Проєкт без документів з одним періодом січня року <paramref name="year"/> (режим власника — за потреби).</summary>
    private async Task<int> CreateBareProjectAsync(int sourceProjectId, int year, bool ownerScoped)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var source = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == sourceProjectId).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var project = new Ecr.Domain.Entities.Documents.Project(
            EcrCode.Create($"YRSBARE{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Project without documents" }),
            new DateOnly(year, 1, 1), new DateOnly(year, 12, 31),
            source.TemplateVersionId, PeriodKind.Monthly, source.PeriodPolicyId, source.TimeZoneId);
        db.Projects.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(true);
        db.Periods.Add(new Ecr.Domain.Entities.Documents.Period(
            project.Id, new PeriodKey((year * 100) + 1), 1, new DateOnly(year, 1, 1), new DateOnly(year, 1, 31)));
        await db.SaveChangesAsync().ConfigureAwait(true);
        if (ownerScoped)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {project.Id}").ConfigureAwait(true);
        }

        return project.Id;
    }

    private static async Task<List<int>> YearsAsync(EcrApiFactory app, HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/api/v1/documents/years", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("years").EnumerateArray().Select(e => e.GetInt32())];
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Користувач з окремою роллю (одне право) і грантами Read на перелічені проєкти.</summary>
    private async Task<string> NewUserAsync(string permission, params int[] projectIds)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var userName = $"yrs_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(
            EcrCode.Create($"YRS_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Document years test" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, permission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        foreach (var projectId in projectIds)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Read));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    /// <summary>Три проєкти з періодами в РІЗНІ роки: A — 2026, B — 2027, C — 2031 (такі роки інші тести колекції не створюють).</summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(periodKey: 202601, columnCount: 1, rowCount: 1).ConfigureAwait(false);
        var b = await builder.BuildAsync(periodKey: 202701, columnCount: 1, rowCount: 1).ConfigureAwait(false);
        var c = await builder.BuildAsync(periodKey: 203101, columnCount: 1, rowCount: 1).ConfigureAwait(false);
        return new Scenario(a.ProjectId, b.ProjectId, c.ProjectId, b);
    }

    private sealed record Scenario(int ProjectA, int ProjectB, int ProjectC, TestDocument DocumentB);
}
