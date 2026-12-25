// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.MovedFormula.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Permits.Validity;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-migration-changes-approved-month: the document moves from one year template to its next version, which changes only the formula of
/// a shared column. The recalculation after the move writes that number while any month is open, so an approved January is no reason to
/// let the move pass: the number is in January itself and every month shows it.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    private const string MovedColumn = "SUMX";

    /// <summary>The approved months keep 500: the move is refused and names them, or the number stays.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 3 })]
    [InlineData(new[] { 2 })]
    public async Task A_formula_changed_by_the_new_version_does_not_change_an_approved_month(int[] approved)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                approved,
                async (s, app, client, page) =>
                {
                    Assert.Equal(500m, await ShownInJanuaryAsync(client, page).ConfigureAwait(true));
                    using var dry = await MoveToAsync(app, user, s, target, dryRun: true).ConfigureAwait(true);
                    var seenBefore = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);
                    using var move = await MoveToAsync(app, user, s, target, dryRun: false).ConfigureAwait(true);
                    var answer = await move.Content.ReadAsStringAsync().ConfigureAwait(true);
                    if (move.StatusCode == HttpStatusCode.OK)
                    {
                        await AfterTheMoveAsync(client, page).ConfigureAwait(true);
                    }

                    var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(true);
                    var marked = await MarkedAsync(client, s).ConfigureAwait(true);
                    var entries = await EntriesAsync(client, s, MovedColumn).ConfigureAwait(true);
                    Assert.True(
                        shown == 500m,
                        $"Approved months {string.Join(", ", approved)} showed 500 and show {shown} after the move; the move answered "
                        + $"{(int)move.StatusCode}, January is marked: {marked}, its issues: [{string.Join(", ", entries)}]. {await StateAsync(s).ConfigureAwait(true)}");

                    Assert.True(move.StatusCode == HttpStatusCode.Conflict, $"{(int)move.StatusCode}: {answer} {app.ErrorsText}");
                    var problem = JsonDocument.Parse(answer).RootElement;
                    Assert.EndsWith("." + MovedColumn, problem.GetProperty("columns").GetString(), StringComparison.Ordinal);
                    Assert.Equal(
                        $"{s.Doc.SheetCode}: {PermitMonthCoverage.DescribePeriods([.. approved.Select(m => 202600 + m)])}",
                        problem.GetProperty("months").GetString());

                    // The dry run says the same before anything is tried.
                    var report = JsonDocument.Parse(seenBefore).RootElement;
                    Assert.False(report.GetProperty("canApply").GetBoolean(), seenBefore);
                    Assert.Contains("lockedMonthsChange", report.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));
                    Assert.Contains(
                        report.GetProperty("items").EnumerateArray(),
                        i => i.GetProperty("path").GetString()!.EndsWith("." + MovedColumn, StringComparison.Ordinal)
                             && i.GetProperty("kind").GetString() == "LockedMonthValue");
                    Assert.Equal(
                        approved.Select(m => 202600 + m),
                        report.GetProperty("lockedSheetItems").EnumerateArray().Where(i => i.GetProperty("affected").GetBoolean())
                            .Select(i => i.GetProperty("periodKey").GetInt32()).Order());
                },
                beforeStart: async s => (target, user) = await NextVersionAsync(s, "PLAIN", "500", "600", 500m).ConfigureAwait(false)).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The number is a total of the months: it may change (owner, 22.12), and the person reads that before the move, also when January is
    /// one of the approved months.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 3 })]
    [InlineData(new[] { 2 })]
    public async Task A_total_with_another_formula_is_named_before_the_move(int[] approved)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                approved,
                async (s, app, client, page) =>
                {
                    using var dry = await MoveToAsync(app, user, s, target, dryRun: true).ConfigureAwait(true);
                    var text = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);
                    Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{(int)dry.StatusCode}: {text} {app.ErrorsText}");
                    var report = JsonDocument.Parse(text).RootElement;
                    Assert.True(report.GetProperty("canApply").GetBoolean(), text);
                    var months = report.GetProperty("items").EnumerateArray()
                        .Where(i => i.GetProperty("kind").GetString() == "YearTotalFormula")
                        .Select(i => i.GetProperty("newValue").GetString()).ToList();
                    Assert.Equal([PermitMonthCoverage.DescribePeriods([.. approved.Select(m => 202600 + m)])], months);
                },
                beforeStart: async s =>
                    (target, user) = await NextVersionAsync(s, "M10", $"[{s.ColumnCodes["M10"]}] * 2", $"[{s.ColumnCodes["M10"]}] * 3", 10m)
                        .ConfigureAwait(false)).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>The administrator of the template moves the document.</summary>
    private static async Task<HttpResponseMessage> MoveToAsync(EcrApiFactory app, string userName, Scenario s, int targetVersionId, bool dryRun)
    {
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/migrate-version", UriKind.Relative), new { targetVersionId, mode = "Safe", dryRun })
            .ConfigureAwait(false);
        await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
        return response;
    }

    /// <summary>The jobs of the move have ended, so a number and a mark they write are there, and the page opens again.</summary>
    private static async Task AfterTheMoveAsync(HttpClient client, YearlyPage page)
    {
        await UntilAsync(() => NothingRunsAsync(page.S)).ConfigureAwait(false);
        await UntilAsync(async () =>
        {
            using var answer = await client.GetAsync(new Uri(
                $"/api/v1/documents/{page.S.Doc.DocumentId}/tables/{page.TableInstanceId}?periodKey={Jan}", UriKind.Relative)).ConfigureAwait(false);
            return answer.StatusCode != HttpStatusCode.Conflict;
        }).ConfigureAwait(false);
        await UntilAsync(() => NothingRunsAsync(page.S)).ConfigureAwait(false);
    }

    private static async Task<decimal?> ShownInJanuaryAsync(HttpClient client, YearlyPage page)
        => (await RowOnPageAsync(client, page, page.S.RowKey).ConfigureAwait(false)).GetProperty("cells").TryGetProperty(MovedColumn, out var cell)
           && cell.GetString() is { Length: > 0 } text
            ? decimal.Parse(text, CultureInfo.InvariantCulture)
            : null;

    /// <summary>The shared column with its number in January, and the next version of the template, where only its formula is another.</summary>
    /// <returns>The next version, and a user who may move the document to it.</returns>
    private static async Task<(int Version, string UserName)> NextVersionAsync(Scenario s, string source, string before, string after, decimal number)
    {
        await AddYearFormulaAsync(s, MovedColumn, readsRegistry: false, monthFormula: false, source).ConfigureAwait(false);
        var january = (await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false)).Id;
        await using var db = s.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == MovedColumn)
            .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        await db.FormulaDefs.Where(f => f.ColumnDefId == column)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Expression, before)).ConfigureAwait(false);
        if (!before.Contains('[', StringComparison.Ordinal))
        {
            await db.FormulaDependencies.Where(d => db.FormulaDefs.Any(f => f.Id == d.FormulaDefId && f.ColumnDefId == column))
                .ExecuteDeleteAsync().ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            VALUES ({Jan}, {january}, {column}, {s.Doc.TableDefId}, {number}, 1)
            """).ConfigureAwait(false);

        var next = await new TemplateVersionStore(db).CloneAsync(
            s.Doc.TemplateVersionId, $"7.{Guid.NewGuid().GetHashCode() & 0xFFF}.0.1", 1, Now, CancellationToken.None).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var moved = await (
            from c in db.ColumnDefs
            join t in db.TableDefs on c.TableDefId equals t.Id
            join x in db.SheetDefs on t.SheetDefId equals x.Id
            where x.TemplateVersionId == next && c.Code == MovedColumn
            select c.Id).SingleAsync().ConfigureAwait(false);
        await db.FormulaDefs.Where(f => f.ColumnDefId == moved)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Expression, after)).ConfigureAwait(false);
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == next).ConfigureAwait(false);
        Assert.Equal(TemplateLayout.YearWithMonthColumns, version.Layout);
        version.Publish(1, Now);

        if (after.Contains('[', StringComparison.Ordinal))
        {
            // Publishing by the screen writes what the formula reads; here only the state of the version changes.
            var formula = await db.FormulaDefs.Where(f => f.ColumnDefId == moved).Select(f => new { f.Id, f.TableDefId }).SingleAsync().ConfigureAwait(false);
            var code = s.ColumnCodes[source];
            var read = await db.ColumnDefs.Where(c => c.TableDefId == formula.TableDefId && c.Code == code)
                .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, formula.TableDefId, rowKey: null, read, filterJson: null, periodOffset: null, sortOrder: 0));
        }

        var userName = $"mv_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        var role = new Role(
            EcrCode.Create($"MV{Guid.NewGuid():N}"[..14]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Moves documents" }));
        db.AddRange(user, role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(
            new RolePermission(role.Id, MigrateDocumentVersionHandler.Permission), new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (next, userName);
    }

    /// <summary>The page forgets only its own version; a yearly version left behind would change the hosts of the next tests.</summary>
    private async Task ForgetYearAsync(int versionId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await YearLayoutCleanup.ResetAsync(db, [versionId]).ConfigureAwait(false);
    }
}
