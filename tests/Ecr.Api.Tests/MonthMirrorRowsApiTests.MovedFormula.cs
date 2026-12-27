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
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected const string MovedColumn = "SUMX";
}

/// <summary>
/// fx-migration-changes-approved-month: the document moves from one year template to its next version, which changes only the formula of
/// a shared column. The recalculation after the move writes that number while any month is open, so an approved January is no reason to
/// let the move pass: the number is in January itself and every month shows it.
/// </summary>
[Collection("SqlServer")]
public sealed partial class MonthMirrorMovedFormulaTests(SqlServerFixture sql, ITestOutputHelper output) : MonthMirrorTestsBase(sql, output)
{
    /// <summary>The approved months keep 500: the move is refused and names them, or the number stays.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 3 })]
    [InlineData(new[] { 2 })]
    public Task A_formula_changed_by_the_new_version_does_not_change_an_approved_month(int[] approved)
        => KeepsNumberAsync(approved, 500m, s => NextVersionAsync(s, "PLAIN", "500", "600", 500m));

    /// <summary>
    /// A formula that reads a month is no total yet: only a value made of several months, and of nothing else, may be another number in an approved
    /// month. The others are held like a shared number: a formula of one month, a choice by a total, a total times a shared factor, a sum with a
    /// condition on a shared column.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData("one month", new[] { 1, 2, 3 }, 10)]
    [InlineData("one month", new[] { 2 }, 10)]
    [InlineData("one month", new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, 10)]
    [InlineData("a factor beside a total", new[] { 1, 2, 3 }, 500)]
    [InlineData("a factor beside a total", new[] { 2 }, 500)]
    [InlineData("a shared factor beside a total", new[] { 1, 2, 3 }, 40)]
    [InlineData("a shared factor beside a total", new[] { 2 }, 40)]
    [InlineData("a shared column by a condition", new[] { 1, 2, 3 }, 8)]
    [InlineData("a shared column by a condition", new[] { 2 }, 8)]
    public Task A_formula_that_is_no_sum_of_the_months_does_not_change_an_approved_month(string formula, int[] approved, int number)
        => KeepsNumberAsync(approved, number, async s =>
        {
            var october = $"[{s.ColumnCodes["M10"]}]";
            switch (formula)
            {
                case "one month":
                    await PutAsync(s, Oct, s.RowKey, "M10", 5m).ConfigureAwait(false);
                    return await NextVersionAsync(s, "M10", $"{october} * 2", $"{october} * 3", number).ConfigureAwait(false);
                case "a factor beside a total":
                    await PutAsync(s, Jan, s.RowKey, "M1", 5m).ConfigureAwait(false);
                    await PutAsync(s, Oct, s.RowKey, "M10", 5m).ConfigureAwait(false);
                    await AddTotalAsync(s, "TOTX").ConfigureAwait(false);
                    return await NextVersionAsync(
                        s, [new FormulaRead("TOTX")], "IF([TOTX] > 0, 500, 0)", "IF([TOTX] > 0, 600, 0)", number).ConfigureAwait(false);
                case "a shared factor beside a total":
                    await PutAsync(s, Jan, s.RowKey, "M1", 5m).ConfigureAwait(false);
                    await PutAsync(s, Oct, s.RowKey, "M10", 5m).ConfigureAwait(false);
                    await PutAsync(s, Jan, s.RowKey, "PLAIN", 4m).ConfigureAwait(false);
                    await AddTotalAsync(s, "TOTX").ConfigureAwait(false);
                    var product = $"[TOTX] * [{s.ColumnCodes["PLAIN"]}]";
                    return await NextVersionAsync(s, [new FormulaRead("TOTX"), new FormulaRead("PLAIN")], product, $"{product} * 2", number).ConfigureAwait(false);
                default:
                    await PutAsync(s, Jan, s.RowKey, "PLAIN", 4m).ConfigureAwait(false);
                    var condition = $"[{s.ColumnCodes["PLAIN"]}] > 0";
                    var sum = $"SUM([{await TableCodeAsync(s).ConfigureAwait(false)}].[WHERE {condition}].[{s.ColumnCodes["PLAIN"]}])";
                    return await NextVersionAsync(
                        s, [new FormulaRead("PLAIN", $$"""{"where":"{{condition}}"}""")], $"{sum} * 2", $"{sum} * 3", number).ConfigureAwait(false);
            }
        });

    private async Task KeepsNumberAsync(int[] approved, decimal number, Func<Scenario, Task<(int Version, string UserName)>> next)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                approved,
                async (s, app, client, page) =>
                {
                    Assert.Equal(number, await ShownInJanuaryAsync(client, page).ConfigureAwait(true));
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
                        shown == number,
                        $"Approved months {string.Join(", ", approved)} showed {number} and show {shown} after the move; the move answered "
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
                beforeStart: async s => (target, user) = await next(s).ConfigureAwait(false)).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The number is a total of the months: it may change (owner, 22.12), and the person reads that before the move, also when January is
    /// one of the approved months. The number that stays has a mark; this one does not stay, so it has none.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(new[] { 1, 2, 3 })]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 3 })]
    [InlineData(new[] { 2 })]
    public async Task A_total_with_another_formula_is_named_before_the_move_and_follows_it(int[] approved)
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

                    var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(true);
                    var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(true);
                    Assert.True(status == HttpStatusCode.OK && shown == 15m, $"{(int)status}, {shown}: {answer} {app.ErrorsText}");
                    Assert.Empty(await EntriesAsync(client, s, MovedColumn).ConfigureAwait(true));
                    if (approved.Contains(1))
                    {
                        Assert.False(await MarkedAsync(client, s).ConfigureAwait(true));
                    }
                },
                beforeStart: async s =>
                {
                    await PutAsync(s, Jan, s.RowKey, "M1", 5m).ConfigureAwait(false);
                    await PutAsync(s, Oct, s.RowKey, "M10", 5m).ConfigureAwait(false);
                    var sum = $"[{s.ColumnCodes["M1"]}] + [{s.ColumnCodes["M10"]}]";
                    (target, user) = await NextVersionAsync(s, [new FormulaRead("M1"), new FormulaRead("M10")], sum, $"{sum} + [{s.ColumnCodes["M1"]}]", 10m)
                        .ConfigureAwait(false);
                }).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>The administrator of the template moves the document.</summary>
    private protected static async Task<HttpResponseMessage> MoveToAsync(EcrApiFactory app, string userName, Scenario s, int targetVersionId, bool dryRun)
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
    private protected static async Task AfterTheMoveAsync(HttpClient client, YearlyPage page)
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

    private protected static async Task<decimal?> ShownInJanuaryAsync(HttpClient client, YearlyPage page)
        => (await RowOnPageAsync(client, page, page.S.RowKey).ConfigureAwait(false)).GetProperty("cells").TryGetProperty(MovedColumn, out var cell)
           && cell.GetString() is { Length: > 0 } text
            ? decimal.Parse(text, CultureInfo.InvariantCulture)
            : null;

    /// <summary>A column a formula reads; with a condition it is read in the rows that fulfil it.</summary>
    private protected sealed record FormulaRead(string Column, string? Filter = null);

    private protected static Task<(int Version, string UserName)> NextVersionAsync(Scenario s, string source, string before, string after, decimal number)
    {
        FormulaRead[] reads = before.Contains('[', StringComparison.Ordinal) ? [new FormulaRead(source)] : [];
        return NextVersionAsync(s, reads, before, after, number);
    }

    /// <summary>The shared column with its number in January, and the next version of the template, where only its formula is another.</summary>
    /// <param name="s">Scenario.</param>
    /// <param name="reads">What the formula reads, in both versions.</param>
    /// <param name="before">Formula of the present version.</param>
    /// <param name="after">Formula of the next version.</param>
    /// <param name="number">The number January shows.</param>
    /// <param name="both">What else both versions have; the next one is not published yet.</param>
    /// <returns>The next version, and a user who may move the document to it.</returns>
    private protected static async Task<(int Version, string UserName)> NextVersionAsync(
        Scenario s, FormulaRead[] reads, string before, string after, decimal number, Func<EcrDbContext, int, Task>? both = null)
    {
        await AddYearFormulaAsync(s, MovedColumn, readsRegistry: false, monthFormula: false).ConfigureAwait(false);
        var january = (await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false)).Id;
        await using var db = s.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == MovedColumn)
            .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        await SetFormulaAsync(db, s, s.Doc.TemplateVersionId, MovedColumn, before, reads).ConfigureAwait(false);
        if (both is not null)
        {
            await both(db, s.Doc.TemplateVersionId).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            VALUES ({Jan}, {january}, {column}, {s.Doc.TableDefId}, {number}, 1)
            """).ConfigureAwait(false);

        var next = await new TemplateVersionStore(db).CloneAsync(
            s.Doc.TemplateVersionId, $"7.{Guid.NewGuid().GetHashCode() & 0xFFF}.0.1", 1, Now, CancellationToken.None).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        await SetFormulaAsync(db, s, next, MovedColumn, after, reads).ConfigureAwait(false);
        if (reads.Any(r => r.Column == "TOTX"))
        {
            await SetFormulaAsync(db, s, next, "TOTX", expression: null, [new("M1"), new("M10")]).ConfigureAwait(false);
        }

        if (both is not null)
        {
            await both(db, next).ConfigureAwait(false);
        }

        var version = await db.TemplateVersions.SingleAsync(v => v.Id == next).ConfigureAwait(false);
        Assert.Equal(TemplateLayout.YearWithMonthColumns, version.Layout);
        version.Publish(1, Now);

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

    /// <summary>
    /// The formula of a column and what it reads. Publishing by the screen writes what a formula reads; a test only changes the state of the version,
    /// and a copy of a version has none of it.
    /// </summary>
    /// <param name="db">Database.</param>
    /// <param name="s">Scenario; its versions have the same codes.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="code">Column with the formula.</param>
    /// <param name="expression">Formula; <c>null</c> - it stays.</param>
    /// <param name="reads">Columns it reads, by alias of the scenario or by code.</param>
    private protected static async Task SetFormulaAsync(
        EcrDbContext db, Scenario s, int versionId, string code, string? expression, IReadOnlyList<FormulaRead> reads)
    {
        var table = await TableCodeAsync(s).ConfigureAwait(false);
        var columns = await (
            from c in db.ColumnDefs
            join t in db.TableDefs on c.TableDefId equals t.Id
            join x in db.SheetDefs on t.SheetDefId equals x.Id
            where x.TemplateVersionId == versionId && x.Code == s.Doc.SheetCode && t.Code == table
            select new { c.Id, c.Code, c.TableDefId }).ToDictionaryAsync(c => c.Code).ConfigureAwait(false);
        var target = columns[code];
        var formula = await db.FormulaDefs.Where(f => f.ColumnDefId == target.Id).Select(f => f.Id).SingleAsync().ConfigureAwait(false);
        if (expression is not null)
        {
            await db.FormulaDefs.Where(f => f.Id == formula)
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.Expression, expression)).ConfigureAwait(false);
        }

        await db.FormulaDependencies.Where(d => d.FormulaDefId == formula).ExecuteDeleteAsync().ConfigureAwait(false);
        db.FormulaDependencies.AddRange(reads.Select((read, i) => FormulaDependency.ForFormula(
            formula, dependsOnKind: 0, target.TableDefId, rowKey: null, columns[s.ColumnCodes.GetValueOrDefault(read.Column, read.Column)].Id,
            read.Filter, periodOffset: null, sortOrder: i)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A shared column that sums January and October.</summary>
    private protected static async Task AddTotalAsync(Scenario s, string code)
    {
        await AddYearFormulaAsync(s, code, readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        await SetFormulaAsync(
            db, s, s.Doc.TemplateVersionId, code, $"[{s.ColumnCodes["M1"]}] + [{s.ColumnCodes["M10"]}]", [new("M1"), new("M10")]).ConfigureAwait(false);
    }

    private protected static async Task<string> TableCodeAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>The page forgets only its own version; a yearly version left behind would change the hosts of the next tests.</summary>
    private protected async Task ForgetYearAsync(int versionId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await YearLayoutCleanup.ResetAsync(db, [versionId]).ConfigureAwait(false);
    }
}
