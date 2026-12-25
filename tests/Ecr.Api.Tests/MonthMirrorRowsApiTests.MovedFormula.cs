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
                },
                beforeStart: async s => (target, user) = await NextVersionAsync(s, "PLAIN", "500", "600", 500m).ConfigureAwait(false)).ConfigureAwait(true);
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

    /// <summary>A column of the year with the source * 2, on request with a factor that reads a registry and is always 1.</summary>
    private static async Task AddYearFormulaAsync(Scenario s, string code, bool readsRegistry, bool monthFormula, string source = "PLAIN")
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"LR{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        var column = new ColumnDef(s.Doc.TableDefId, EcrCode.Create(code), Name(code), 90, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var factor = readsRegistry ? $" * IFERROR(REGCOUNT('{registry.Code}', 1 = 1) * 0 + 1, 1)" : string.Empty;
        var formula = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes[source]}] * 2{factor}", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds[source], filterJson: null, periodOffset: null, sortOrder: 0));
        if (monthFormula)
        {
            var ofMonth = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
            ofMonth.AssignColumn(s.ColumnIds["M12"]);
            db.FormulaDefs.Add(ofMonth);
        }

        if (readsRegistry)
        {
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<JsonElement> RowOnPageAsync(HttpClient client, YearlyPage page, string rowKey)
        => JsonDocument.Parse(await ReadAsync(
                client, $"/api/v1/documents/{page.S.Doc.DocumentId}/tables/{page.TableInstanceId}?periodKey={Jan}").ConfigureAwait(false))
            .RootElement.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == rowKey);

    /// <summary>The jobs and the errors of the document, for the message of a failure.</summary>
    private static async Task<string> StateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var id = s.Doc.DocumentId;
        var jobs = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(JobCode, ' ', State, ' ', TargetKey, ' ', Message, ' ', Error, ' ', LEFT(Payload, 600)) AS Value
              FROM itg.JobProgress WHERE DocumentId = {id} OR TargetKey LIKE CONCAT('%doc', {id}, '-%')
            """).ToListAsync().ConfigureAwait(false);
        var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == id)
            .Select(e => $"{e.RowKey} {e.Kind} {e.ErrorCode}").ToListAsync().ConfigureAwait(false);
        return $"jobs: {string.Join("\n      ", jobs)}\nerrors: {string.Join("; ", errors)}";
    }

    /// <summary>Waits for what another job brings; the check after it says what is missing.</summary>
    private static async Task UntilAsync(Func<Task<bool>> there)
    {
        for (var i = 0; i < 100 && !await there().ConfigureAwait(false); i++)
        {
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    /// <summary>What the list of issues of January says about a column: row and code.</summary>
    private static async Task<List<(string? Row, string? Code)>> EntriesAsync(HttpClient client, Scenario s, string column)
    {
        using var issues = JsonDocument.Parse(await ReadAsync(
            client, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={Jan}").ConfigureAwait(false));
        var errors = issues.RootElement.GetProperty("formulaErrors");
        return errors.ValueKind == JsonValueKind.Null ? [] : [.. errors.EnumerateArray()
            .Where(e => e.GetProperty("columnCode").GetString() == s.ColumnCodes.GetValueOrDefault(column, column))
            .Select(e => (e.GetProperty("rowKey").GetString(), e.GetProperty("errorCode").GetString()))];
    }

    /// <summary>Whether the card says for January that it was calculated again after the decision.</summary>
    private static async Task<bool> MarkedAsync(HttpClient client, Scenario s)
    {
        using var card = JsonDocument.Parse(
            await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={Jan}").ConfigureAwait(false));
        var sheet = Assert.Single(card.RootElement.GetProperty("sheets").EnumerateArray());
        return sheet.GetProperty("recalculatedAfterSubmission").GetBoolean() || sheet.GetProperty("recalculatedAfterInputClosed").GetBoolean();
    }

    private static async Task<bool> NothingRunsAsync(Scenario s)
    {
        var id = s.Doc.DocumentId;
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM itg.JobProgress
             WHERE (DocumentId = {id} OR TargetKey LIKE CONCAT('%doc', {id}, '-%')) AND State IN ('Queued', 'Running')
            """).ToListAsync().ConfigureAwait(false)).Single() == 0;
    }
}
