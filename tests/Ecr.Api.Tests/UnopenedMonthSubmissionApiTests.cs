// tests/Ecr.Api.Tests/UnopenedMonthSubmissionApiTests.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A document of a year keeps its common columns, and tables kept once a year, under January. A later month whose own tables were never
/// opened is submitted, checked and approved by the same rules as January: an empty list of tables is not "nothing wrong".
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-submit-unopened-month")]
public sealed class UnopenedMonthSubmissionApiTests(SqlServerFixture sql)
{
    private const string Password = "Unopened-Month-2026!";
    private const int Jan = 202601;
    private const int Oct = 202610;
    private const int Nov = 202611;

    private static readonly DateTime Now = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>What November has.</summary>
    public enum November
    {
        /// <summary>No tables of its own.</summary>
        NeverOpened,

        /// <summary>Its own part of the table.</summary>
        Opened,

        /// <summary>Its own part of a table without faults; the faulty table is kept once a year.</summary>
        FaultInTableOfTheYear,
    }

    [Theory]
    [InlineData(November.NeverOpened, Jan)]
    [InlineData(November.Opened, Jan)]
    [InlineData(November.FaultInTableOfTheYear, Jan)]
    [InlineData(November.NeverOpened, Oct)] // the project begins in October: the common columns lie there
    [InlineData(November.FaultInTableOfTheYear, Oct)]
    public async Task November_is_submitted_by_the_rules_of_the_first_month(November state, int first)
    {
        var s = await ArrangeAsync(state, first: first).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, s.Doc, GrantLevel.Submit).ConfigureAwait(true);

        await SameAsJanuaryAsync(s, HttpStatusCode.UnprocessableEntity, month => PostAsync(
            author, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = month, acknowledgeWarnings = true })).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(November.NeverOpened)]
    [InlineData(November.Opened)]
    [InlineData(November.FaultInTableOfTheYear)]
    public async Task November_is_checked_by_the_rules_of_January(November state)
    {
        var s = await ArrangeAsync(state).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, s.Doc, GrantLevel.Submit).ConfigureAwait(true);

        await SameAsJanuaryAsync(s, HttpStatusCode.OK, month => PostAsync(author, s, "validate", new { periodKey = month })).ConfigureAwait(true);
    }

    /// <summary>A sheet that lies submitted with the faults, as one submitted before this check does.</summary>
    [Theory]
    [InlineData(November.NeverOpened)]
    [InlineData(November.Opened)]
    [InlineData(November.FaultInTableOfTheYear)]
    public async Task November_is_approved_by_the_rules_of_January(November state)
    {
        var s = await ArrangeAsync(state).ConfigureAwait(true);
        await using (var db = Context())
        {
            foreach (var month in new[] { Jan, Nov })
            {
                var submitted = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, month);
                submitted.Submit(1, Now);
                db.ApprovalStates.Add(submitted);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var approver = await SignInAsync(app, s.Doc, GrantLevel.Approve).ConfigureAwait(true);
        async Task<(HttpStatusCode Status, string Body)> ApproveAsync(int month) => await PostAsync(
            approver, s, "approve", new { sheetDefId = s.Doc.SheetDefId, periodKey = month, approved = true, reason = (string?)null }).ConfigureAwait(false);

        var january = await ApproveAsync(Jan).ConfigureAwait(true);
        var november = await ApproveAsync(Nov).ConfigureAwait(true);

        Assert.True(january.Status == november.Status, $"{state}: January {Text(january)}; November {Text(november)}");
    }

    /// <summary>What a submission keeps is what the month shows: reports and the comparison after a reopening read it.</summary>
    [Theory]
    [InlineData(November.NeverOpened)]
    [InlineData(November.Opened)]
    [InlineData(November.FaultInTableOfTheYear)]
    public async Task The_submission_of_November_keeps_the_values_of_the_year(November state)
    {
        var s = await ArrangeAsync(state, faults: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, s.Doc, GrantLevel.Submit).ConfigureAwait(true);
        var kept = new Dictionary<int, SortedDictionary<int, string?>>();
        foreach (var month in new[] { Jan, Nov })
        {
            var answer = await PostAsync(
                author, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = month, acknowledgeWarnings = true }).ConfigureAwait(true);
            Assert.True(answer.Status == HttpStatusCode.NoContent, $"{month} {Text(answer)}");
            await using var db = Context();
            var payload = await db.SubmissionSnapshots.Where(x => x.DocumentId == s.Doc.DocumentId && x.PeriodKey == month)
                .Select(x => x.PayloadJson).SingleAsync().ConfigureAwait(true);
            kept[month] = new(SubmissionPayload.Read(payload)
                .Where(c => s.OfTheYear.Contains(c.Column)).ToDictionary(c => c.Column, c => c.Value));
        }

        Assert.Equal(2, kept[Jan].Count);
        Assert.Equal(kept[Jan], kept[Nov]);
    }

    /// <summary>
    /// Two people submit two sheets of a month nobody opened at the same moment: both open it, one of them loses the race for the
    /// tables, and both submissions go through and keep the values of the year.
    /// </summary>
    [Fact]
    public async Task Two_sheets_of_a_month_never_opened_are_submitted_at_once()
    {
        var s = await ArrangeAsync(November.NeverOpened, faults: false).ConfigureAwait(true);
        var sheets = new List<int> { s.Doc.SheetDefId };
        sheets.AddRange(await AddSheetsAsync(s.Doc, 11).ConfigureAwait(true));
        using var app = new EcrApiFactory(sql);
        using var first = await SignInAsync(app, s.Doc, GrantLevel.Submit).ConfigureAwait(true);
        using var second = await SignInAsync(app, s.Doc, GrantLevel.Submit).ConfigureAwait(true);

        var answers = await Task.WhenAll(
            TimedAsync(first, s, sheets[0], Nov), TimedAsync(second, s, sheets[1], Nov)).ConfigureAwait(true);

        Assert.All(answers, a => Assert.True(a.Answer.Status == HttpStatusCode.NoContent, Text(a.Answer)));
        await using var db = Context();
        Assert.Equal(sheets.Count, await db.TableInstances.CountAsync(
            t => t.DocumentId == s.Doc.DocumentId && t.PeriodKeyValue == Nov).ConfigureAwait(true));
        var kept = await db.SubmissionSnapshots.Where(x => x.DocumentId == s.Doc.DocumentId && x.PeriodKey == Nov)
            .Select(x => x.PayloadJson).ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, kept.Count);
        Assert.All(kept, payload => Assert.Equal(
            s.OfTheYear.Order(), SubmissionPayload.Read(payload).Select(c => c.Column).Where(s.OfTheYear.Contains).Order()));
    }

    /// <summary>
    /// The first submission opens the month, and a sheet that prints its own name is then calculated. While that runs the person is told to
    /// wait and submit again, nothing else, and that is enough.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_sheet_that_prints_its_name_is_submitted_after_waiting()
    {
        var s = await ArrangeAsync(November.NeverOpened, faults: false).ConfigureAwait(true);
        int column;
        await using (var db = Context())
        {
            // A column of November: one of the whole year is calculated in January, not by opening November.
            column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.MonthNumber == Nov % 100)
                .Select(c => c.Id).SingleAsync().ConfigureAwait(true);
            await db.ColumnDefs.Where(c => c.Id == column)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.DataType, CellDataType.Formula)).ConfigureAwait(true);
            var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "SHEETNAME()", ExpressionDialect.Template);
            formula.AssignColumn(column);
            formula.SetEvaluationOrder(1);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var sheet = new { sheetDefId = s.Doc.SheetDefId, periodKey = Nov, acknowledgeWarnings = true };

        // Without the worker: it may finish the calculation inside the very request that asked for it, and then there is nothing to wait for.
        var queue = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" };
        using (var idle = new EcrApiFactory(sql)
        {
            Settings = queue,
            ExtraServices = services => services.Remove(services.Single(
                d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobWorker))),
        })
        {
            using var early = await SignInAsync(idle, s.Doc, GrantLevel.Submit).ConfigureAwait(true);
            var first = await PostAsync(early, s, "submit", sheet).ConfigureAwait(true);
            Assert.Contains(SourceCascadePendingCheck.OwnRecalculationMessageKey, first.Body, StringComparison.Ordinal);
        }

        using var app = new EcrApiFactory(sql) { Settings = queue };
        using var author = await SignInAsync(app, s.Doc, GrantLevel.Submit).ConfigureAwait(true);
        var until = DateTime.UtcNow.AddMinutes(1);
        while (true)
        {
            var (status, body) = await PostAsync(author, s, "submit", sheet).ConfigureAwait(true);
            if (status == HttpStatusCode.NoContent)
            {
                break;
            }

            Assert.Contains(SourceCascadePendingCheck.OwnRecalculationMessageKey, body, StringComparison.Ordinal);
            Assert.True(DateTime.UtcNow < until, $"{body} {app.ErrorsText}");
            await Task.Delay(100).ConfigureAwait(true);
        }

        // Submitted with the name in it, not before it was printed.
        await using var after = Context();
        var kept = await after.SubmissionSnapshots.Where(x => x.DocumentId == s.Doc.DocumentId && x.PeriodKey == Nov)
            .Select(x => x.PayloadJson).SingleAsync().ConfigureAwait(true);
        Assert.Contains(SubmissionPayload.Read(kept), c => c.Column == column && !string.IsNullOrEmpty(c.Value));
    }

    private static async Task<((HttpStatusCode Status, string Body) Answer, long Ms)> TimedAsync(
        HttpClient client, Scenario s, int sheetDefId, int month)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var answer = await PostAsync(client, s, "submit", new { sheetDefId, periodKey = month, acknowledgeWarnings = true }).ConfigureAwait(false);
        return (answer, watch.ElapsedMilliseconds);
    }

    /// <summary>More sheets, each with a table of month columns opened in January.</summary>
    private async Task<IReadOnlyList<int>> AddSheetsAsync(TestDocument doc, int count, int tables = 1, int rows = 1)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = Context();
        var added = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"S{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name($"Sheet {i}"), 100 + i);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, sheet.Id));
            await db.SaveChangesAsync().ConfigureAwait(false);
            for (var t = 0; t < tables; t++)
            {
                await builder.AddTableAsync(
                    doc with { SheetDefId = sheet.Id }, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: 3, rowCount: rows).ConfigureAwait(false);
            }

            added.Add(sheet.Id);
        }

        return added;
    }

    private static async Task SameAsJanuaryAsync(
        Scenario s, HttpStatusCode expected, Func<int, Task<(HttpStatusCode Status, string Body)>> ask)
    {
        var january = await ask(s.Doc.PeriodKey.Value).ConfigureAwait(false);
        var november = await ask(Nov).ConfigureAwait(false);

        // January first: the faults are really there, both of them.
        Assert.True(january.Status == expected, $"January {Text(january)}");
        Assert.Contains(s.RuleCode, january.Body, StringComparison.Ordinal);
        Assert.Contains(s.RequiredColumn, january.Body, StringComparison.Ordinal);
        Assert.True(
            november.Status == expected
            && november.Body.Contains(s.RuleCode, StringComparison.Ordinal)
            && november.Body.Contains(s.RequiredColumn, StringComparison.Ordinal),
            $"November {Text(november)}");
    }

    private static string Text((HttpStatusCode Status, string Body) answer) => $"{(int)answer.Status} {answer.Body}";

    private sealed record Scenario(TestDocument Doc, string RuleCode, string RequiredColumn, IReadOnlyList<int> OfTheYear);

    private async Task<Scenario> ArrangeAsync(November state, bool faults = true, int first = Jan)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: first, columnCount: 3, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        var faulty = state == November.FaultInTableOfTheYear
            ? await builder.AddTableAsync(doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 3, rowCount: 1).ConfigureAwait(false)
            : doc;
        await builder.AddPeriodAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);
        if (state != November.NeverOpened)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);
        }

        var ruleCode = $"RULE{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        await using var db = Context();
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);
        var required = await db.ColumnDefs.SingleAsync(c => c.Id == faulty.ColumnDefIds[1]).ConfigureAwait(false);
        await db.ColumnDefs.Where(c => c.Id == required.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.IsRequired, true)).ConfigureAwait(false);
        var ruled = await db.ColumnDefs.SingleAsync(c => c.Id == faulty.ColumnDefIds[2]).ConfigureAwait(false);
        db.ValidationRules.Add(new ValidationRule(
            faulty.TableDefId, EcrCode.Create(ruleCode), ValidationSeverity.Error, scope: 1, $"[{ruled.Code}] >= 0",
            Name("The value is negative")));
        db.CellValues.Add(new CellValue(
            new CellAddress(faulty.PeriodKey, faulty.RowIds[0], ruled.Id), faulty.TableDefId, new CellValueData { ValueNumeric = faults ? -5m : 5m }));
        if (!faults)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(faulty.PeriodKey, faulty.RowIds[0], required.Id), faulty.TableDefId, new CellValueData { ValueNumeric = 7m }));
        }

        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Scenario(doc, ruleCode, required.Code, [required.Id, ruled.Id]);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient client, Scenario s, string action, object body)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/{action}", UriKind.Relative), body).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private async Task<HttpClient> SignInAsync(EcrApiFactory app, TestDocument doc, GrantLevel level)
    {
        var name = $"unop_{Guid.NewGuid():N}"[..20];
        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Name("Unopened month"));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
