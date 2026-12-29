using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// Q-17: the issue lists of a document (calculation issues, validation results, the refusals of submit and approval) follow the
/// column rule of the table slice. October document of a months-in-columns table; M10 is owned by October, M11 by November. What is
/// refused does not depend on the reader: only the texts do. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "Q-17")]
public sealed class IssueListsOwnerColumnsApiTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Issue-Owner-Columns-Q17!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const string HiddenIssues = "err.ECR-SUB-4221.hiddenIssues";
    private const int Oct = 202610;
    private const int Nov = 202611;
    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    public enum Reader
    {
        /// <summary>October only, months routed to their owners.</summary>
        October,

        /// <summary>October and November, months routed to their owners.</summary>
        BothMonths,

        /// <summary>October only, routing off: every month column lies in the October document.</summary>
        RoutingOff,
    }

    [Theory]
    [InlineData(Reader.October, false)]
    [InlineData(Reader.BothMonths, true)]
    [InlineData(Reader.RoutingOff, true)]
    public async Task Calculation_issues_follow_the_owner_month(Reader reader, bool november)
    {
        var s = await ArrangeAsync(ValidationSeverity.Error, formulaErrors: true).ConfigureAwait(true);
        await using var session = await OpenAsync(s, reader).ConfigureAwait(true);
        using var answer = await session.GetAsync($"calculation-issues?periodKey={Oct}").ConfigureAwait(true);
        var text = answer.RootElement.GetRawText();

        // Two of row 1 (M10, M11) and one of row 2: M10, calculated from M10 and M11.
        Assert.Equal(november ? 3 : 2, answer.RootElement.GetProperty("formulaErrors").GetArrayLength());
        Assert.Contains("8800010", text, StringComparison.Ordinal);
        Assert.Equal(november, text.Contains("8800011", StringComparison.Ordinal));
        Assert.Equal(november, text.Contains($"\"{s.M11}\"", StringComparison.Ordinal));
    }

    /// <summary>An input or a cause that lies in another period is seen by a reader of THAT period, with routing off as well.</summary>
    [Theory]
    [InlineData(Reader.October, false)]
    [InlineData(Reader.BothMonths, true)]
    [InlineData(Reader.RoutingOff, false)]
    public async Task Formula_error_inputs_of_another_period_follow_the_limits_of_that_period(Reader reader, bool november)
    {
        var s = await ArrangeAsync(severity: null, formulaErrors: false, nextPeriodErrors: 1).ConfigureAwait(true);
        await using var session = await OpenAsync(s, reader).ConfigureAwait(true);
        using var answer = await session.GetAsync($"calculation-issues?periodKey={Oct}").ConfigureAwait(true);
        var errors = answer.RootElement.GetProperty("formulaErrors").EnumerateArray().ToList();

        Assert.Equal(2, errors.Count);
        Assert.Contains("8800010", answer.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(november, answer.RootElement.GetRawText().Contains("8800011", StringComparison.Ordinal));
        var blocked = errors.Single(e => e.GetProperty("kind").GetString() == FormulaError.BlockedKind);
        Assert.Equal(november, blocked.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object);
    }

    /// <summary>The limits are asked once per request: ten times as many messages, the same SQL commands.</summary>
    [Fact]
    public async Task Commands_do_not_grow_with_the_number_of_messages()
    {
        async Task<List<CommandTallySnapshot>> OfAsync(int rows)
        {
            var s = await ArrangeAsync(ValidationSeverity.Error, formulaErrors: false, nextPeriodErrors: rows - 1, rows: rows).ConfigureAwait(true);
            await using var session = await OpenAsync(s, Reader.October).ConfigureAwait(true);
            var counts = new List<CommandTallySnapshot>();
            foreach (var (expected, path, body) in new (HttpStatusCode, string, object?)[]
                     {
                         (HttpStatusCode.OK, $"calculation-issues?periodKey={Oct}", null),
                         (HttpStatusCode.OK, "validate", new { periodKey = Oct }),
                         (HttpStatusCode.OK, $"validation?periodKey={Oct}", null),
                         (HttpStatusCode.UnprocessableEntity, "submit", Submit(s)),
                     })
            {
                await session.CommandsAsync(expected, path, body).ConfigureAwait(true);
                counts.Add(await session.CommandsAsync(expected, path, body).ConfigureAwait(true));
            }

            return counts;
        }

        var few = await OfAsync(2).ConfigureAwait(true);
        var many = await OfAsync(20).ConfigureAwait(true);
        output.WriteLine($"SQL commands for 2 and 20 rows with messages: {Totals(few)} and {Totals(many)}");
        for (var i = 0; i < few.Count; i++)
        {
            Assert.True(few[i].Total == many[i].Total, $"Request {i}, 2 rows:\n{few[i].Format()}\n20 rows:\n{many[i].Format()}");
        }

        static string Totals(List<CommandTallySnapshot> counts) => string.Join(", ", counts.Select(c => c.Total));
    }

    [Theory]
    [InlineData(Reader.October, false)]
    [InlineData(Reader.BothMonths, true)]
    [InlineData(Reader.RoutingOff, true)]
    public async Task Validation_results_follow_the_owner_month(Reader reader, bool november)
    {
        var s = await ArrangeAsync(ValidationSeverity.Error, formulaErrors: false).ConfigureAwait(true);
        await using var session = await OpenAsync(s, reader).ConfigureAwait(true);
        using var run = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = Oct }).ConfigureAwait(true);
        AssertFindings(s, run.RootElement, november);
        using var stored = await session.GetAsync($"validation?periodKey={Oct}").ConfigureAwait(true);
        AssertFindings(s, stored.RootElement, november);
    }

    /// <summary>A finding of a row, a table or the whole sheet names no column: whoever reads the table reads it.</summary>
    [Fact]
    public async Task Findings_without_a_column_stay_visible_when_a_month_is_closed()
    {
        var s = await ArrangeAsync(ValidationSeverity.Error, formulaErrors: false).ConfigureAwait(true);
        var table = s.Doc.TableDefId;
        ValidationMessage Finding(string rule, string? row, string? column)
            => new(ValidationSeverity.Error, rule, $"text-{rule}", table, row, column, BlocksSave: false);
        var sheet = Finding("OF-SHEET", null, null) with
        {
            Params = new Dictionary<string, string> { [HiddenValidationIssues.SheetTablesParam] = $"{table}" },
        };
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db.ValidationResults.Add(new ValidationResult(
                s.Doc.DocumentId, Oct, DateTime.UtcNow, 4, 0, 0, JsonSerializer.Serialize(
                    new[] { Finding("OF-ROW", "any-row", null), Finding("OF-TABLE", null, null), sheet, Finding("OF-M11", "any-row", s.M11) })));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await using var session = await OpenAsync(s, Reader.October).ConfigureAwait(true);
        using var stored = await session.GetAsync($"validation?periodKey={Oct}").ConfigureAwait(true);
        var messages = stored.RootElement.GetProperty("messages");
        var rules = messages.EnumerateArray().Select(m => m.GetProperty("ruleCode").GetString()).ToList();

        Assert.Contains("OF-ROW", rules);
        Assert.Contains("OF-TABLE", rules);
        Assert.Contains("OF-SHEET", rules);
        Assert.DoesNotContain("OF-M11", rules);
        Assert.Equal(1, HiddenNotes(messages));
    }

    [Fact]
    public async Task A_stored_check_of_a_reader_of_both_months_is_masked_for_a_reader_of_one()
    {
        var s = await ArrangeAsync(ValidationSeverity.Error, formulaErrors: false).ConfigureAwait(true);
        await using (var both = await OpenAsync(s, Reader.BothMonths).ConfigureAwait(true))
        {
            using var run = await both.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = Oct }).ConfigureAwait(true);
            AssertFindings(s, run.RootElement, november: true);
        }

        await using var october = await OpenAsync(s, Reader.October).ConfigureAwait(true);
        using var stored = await october.GetAsync($"validation?periodKey={Oct}").ConfigureAwait(true);
        AssertFindings(s, stored.RootElement, november: false);
    }

    [Theory]
    [InlineData(Reader.October, false)]
    [InlineData(Reader.BothMonths, true)]
    [InlineData(Reader.RoutingOff, true)]
    public async Task A_refused_submit_is_refused_for_every_reader_and_names_only_what_he_sees(Reader reader, bool november)
    {
        var s = await ArrangeAsync(ValidationSeverity.Error, formulaErrors: false).ConfigureAwait(true);
        await using var session = await OpenAsync(s, reader).ConfigureAwait(true);
        using var refusal = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Submit(s)).ConfigureAwait(true);
        AssertFindings(s, refusal.RootElement, november);
        Assert.Equal("err.ECR-SUB-4221.validationBlocked", refusal.RootElement.GetProperty("messageKey").GetString());
    }

    /// <summary>A warning the submitter may not read still asks for his confirmation: before the mask it did, too.</summary>
    [Theory]
    [InlineData(Reader.October, false)]
    [InlineData(Reader.BothMonths, true)]
    [InlineData(Reader.RoutingOff, true)]
    public async Task A_warning_still_asks_for_confirmation_from_every_reader(Reader reader, bool november)
    {
        var s = await ArrangeAsync(ValidationSeverity.Warning, formulaErrors: false).ConfigureAwait(true);
        await using var session = await OpenAsync(s, reader).ConfigureAwait(true);
        using (var refusal = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Submit(s)).ConfigureAwait(true))
        {
            var body = refusal.RootElement;
            Assert.Equal("err.ECR-SUB-4221.warningsNeedConfirmation", body.GetProperty("messageKey").GetString());
            Assert.Equal("2", body.GetProperty("messageCount").GetString());
            AssertTexts(s, body.GetRawText(), november);
            var anonymous = body.GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("columnCode").ValueKind == JsonValueKind.Null).ToList();
            Assert.Equal(november ? 0 : 1, anonymous.Count);
            Assert.All(anonymous, m => Assert.Contains("cannot see", m.GetProperty("message").GetString(), StringComparison.Ordinal));
        }

        if (!november)
        {
            using var russian = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Submit(s), "ru").ConfigureAwait(true);
            Assert.Contains("не видны", russian.RootElement.GetProperty("messages").EnumerateArray()
                .Single(m => m.GetProperty("columnCode").ValueKind == JsonValueKind.Null).GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        using var accepted = await session.PostAsync(HttpStatusCode.NoContent, "submit", Submit(s, acknowledge: true)).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(Reader.October, false)]
    [InlineData(Reader.BothMonths, true)]
    [InlineData(Reader.RoutingOff, true)]
    public async Task A_refused_approval_is_refused_for_every_reader_and_names_only_what_he_sees(Reader reader, bool november)
    {
        var s = await ArrangeAsync(severity: null, formulaErrors: true, submitted: true).ConfigureAwait(true);
        await using var session = await OpenAsync(s, reader).ConfigureAwait(true);
        await session.SnapshotAsync(sql, s.Doc).ConfigureAwait(true);
        using var refusal = await session.PostAsync(
            HttpStatusCode.UnprocessableEntity, "approve",
            new { sheetDefId = s.Doc.SheetDefId, periodKey = Oct, approved = true, reason = (string?)null }).ConfigureAwait(true);
        var messages = refusal.RootElement.GetProperty("messages");
        Assert.Equal(november, messages.GetRawText().Contains($"\"{s.M11}\"", StringComparison.Ordinal));
        Assert.Contains($"\"{s.M10}\"", messages.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(november ? 0 : 1, HiddenNotes(messages));
    }

    private static object Submit(Scenario s, bool acknowledge = false)
        => new { sheetDefId = s.Doc.SheetDefId, periodKey = Oct, acknowledgeWarnings = acknowledge };

    /// <summary>October is always named; November is named, or stands as one note without an address.</summary>
    private static void AssertFindings(Scenario s, JsonElement body, bool november)
    {
        AssertTexts(s, body.GetRawText(), november);
        Assert.Equal(november ? 0 : 1, HiddenNotes(body.GetProperty("messages")));
    }

    private static void AssertTexts(Scenario s, string text, bool november)
    {
        Assert.Contains("8800010", text, StringComparison.Ordinal);
        Assert.Equal(november, text.Contains("8800011", StringComparison.Ordinal));
        Assert.Equal(november, text.Contains(s.M11, StringComparison.Ordinal));
    }

    private static int HiddenNotes(JsonElement messages)
        => messages.EnumerateArray().Count(m => m.TryGetProperty("messageKey", out var key) && key.GetString() == HiddenIssues);

    private async Task<Session> OpenAsync(Scenario s, Reader reader)
    {
        Environment.SetEnvironmentVariable(FlagVariable, reader == Reader.RoutingOff ? null : "true");
        var app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);
        var client = app.CreateClient();
        var session = new Session(app, client, s.Doc.DocumentId);
        var user = reader == Reader.BothMonths ? s.OctoberNovember : s.OctoberOnly;
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = user, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{user}: {login.StatusCode}: {app.ErrorsText}");
        return session;
    }

    private sealed class Session(EcrApiFactory app, HttpClient client, long documentId) : IAsyncDisposable
    {
        /// <summary>The submitted content of the sheet: unchanged since, so approval does not recalculate the stored errors away.</summary>
        public async Task SnapshotAsync(SqlServerFixture sql, TestDocument doc)
        {
            using var scope = app.Services.CreateScope();
            var slices = await scope.ServiceProvider.GetRequiredService<ICellStore>()
                .ReadSlicesAsync([doc.TableInstanceId], new PeriodKey(Oct), CancellationToken.None).ConfigureAwait(false);
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var user = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
            db.SubmissionSnapshots.Add(new SubmissionSnapshot(
                doc.DocumentId, doc.SheetDefId, Oct, doc.TemplateVersionId, "[]", null, null,
                SubmissionPayload.Write(slices.Values.SelectMany(x => x)), new byte[32], Now, user));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task<JsonDocument> GetAsync(string path)
        {
            using var response = await client.GetAsync(Address(path)).ConfigureAwait(false);
            return await ReadAsync(response, HttpStatusCode.OK).ConfigureAwait(false);
        }

        public async Task<JsonDocument> PostAsync(HttpStatusCode expected, string path, object body, string language = "en")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Address(path)) { Content = JsonContent.Create(body, body.GetType()) };
            request.Headers.AcceptLanguage.ParseAdd(language);
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            return await ReadAsync(response, expected).ConfigureAwait(false);
        }

        /// <summary>SQL commands of one request; with a body - a POST.</summary>
        public async Task<CommandTallySnapshot> CommandsAsync(HttpStatusCode expected, string path, object? body)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, Address(path));
            request.Content = body is null ? null : JsonContent.Create(body, body.GetType());
            var (commands, answer) = await RequestCommands.OfAsync(client, request, expected, () => app.ErrorsText).ConfigureAwait(false);
            answer.Dispose();
            return commands;
        }

        public async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
            client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }

        private Uri Address(string path) => new($"/api/v1/documents/{documentId}/{path}", UriKind.Relative);

        private async Task<JsonDocument> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
            return JsonDocument.Parse(body.Length == 0 ? "{}" : body);
        }
    }

    private sealed record Scenario(TestDocument Doc, string M10, string M11, string OctoberOnly, string OctoberNovember);

    /// <param name="severity">Level of two Checks that compare M10 and M11 with a limit of October in another table and fail: the text holds the
    /// value of the month. <c>null</c> - no Checks.</param>
    /// <param name="formulaErrors">Stored formula errors of M10 and M11 of row 1 and of M10 of row 2, with their inputs.</param>
    /// <param name="nextPeriodErrors">First rows (fewer than <paramref name="rows"/>) with an error of M10 that reads November; M10 of the
    /// row after them is not updated because of an error in November.</param>
    /// <param name="rows">Rows of the table.</param>
    /// <param name="submitted">The October sheet waits for approval.</param>
    private async Task<Scenario> ArrangeAsync(ValidationSeverity? severity, bool formulaErrors, bool submitted = false, int nextPeriodErrors = 0, int rows = 2)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Oct, columnCount: 2, rowCount: rows, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        for (var m = 1; m <= 12; m++)
        {
            var key = (2026 * 100) + m;
            var period = key == Oct
                ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Oct).ConfigureAwait(false)
                : db.Periods.Add(new Period(
                    doc.ProjectId, new PeriodKey(key), (byte)m,
                    new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);

        var (m10, m11) = (doc.MonthColumnDefIds[9], doc.MonthColumnDefIds[10]);
        var codes = await db.ColumnDefs.Where(c => c.Id == m10 || c.Id == m11).ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);
        var rowKeys = await db.TableRows.Where(r => r.PeriodKeyValue == Oct && r.TableInstanceId == doc.TableInstanceId)
            .ToDictionaryAsync(r => r.Id, r => r.RowKeyValue).ConfigureAwait(false);

        // November's number lies with its owner, and also in October: there it is read when months are not routed.
        void Cell(int period, long rowId, int columnId, decimal value)
            => db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), rowId, columnId), doc.TableDefId, new CellValueData { ValueNumeric = value }));
        foreach (var rowId in doc.RowIds.Take(rows - 1))
        {
            Cell(Oct, rowId, m10, 8_800_010m);
            Cell(Oct, rowId, m11, 8_800_011m);
            Cell(Nov, november.RowIds[november.RowKeys.ToList().IndexOf(rowKeys[rowId])], m11, 8_800_011m);
        }


        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        if (severity is { } level)
        {
            // The limit is a number of October, so October answers for both comparisons. Against a limit without a month the one of M11 would be
            // left to November (F334), and October would have no finding to hide.
            var limit = await builder.AddTableAsync(doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: 2, rowCount: 1)
                .ConfigureAwait(false);
            var limitId = limit.MonthColumnDefIds[9];
            var limitCode = await db.ColumnDefs.Where(c => c.Id == limitId).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(Oct), limit.RowIds[0], limitId), limit.TableDefId, new CellValueData { ValueNumeric = 1m }));
            foreach (var (name, column) in new[] { ("A", m10), ("B", m11) })
            {
                var check = new TableRelationDef(
                    EcrCode.Create($"CH{name}{tag}"), doc.TableDefId, limit.TableDefId, TableRelationKind.Check, "{}");
                check.Update(
                    doc.TableDefId, limit.TableDefId, TableRelationKind.Check, "{}",
                    $$"""{"left":"{{codes[column]}}","right":"{{limitCode}}","tolerance":"0","severity":"{{(level == ValidationSeverity.Error ? "Block" : "Warn")}}"}""",
                    0, true);
                db.TableRelations.Add(check);
            }
        }

        if (formulaErrors || nextPeriodErrors > 0)
        {
            var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1 / 0", ExpressionDialect.Template);
            formula.AssignColumn(doc.ColumnDefIds[1]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);

            string Input(int offset, params int[] columns) => JsonSerializer.Serialize(columns.Select(c => new
            {
                tableDefId = doc.TableDefId, tableCode = "T", rowKey = rowKeys[doc.RowIds[0]], columnDefId = c, columnCode = codes[c],
                periodOffset = c == m11 ? offset : 0, value = (c == m10 ? 8_800_010 : 8_800_011).ToString(CultureInfo.InvariantCulture),
            }));
            void Error(long rowId, int columnId, string inputs) => db.FormulaErrors.Add(new FormulaError(
                doc.DocumentId, Oct, doc.TableInstanceId, doc.TableDefId, null, rowId, rowKeys[rowId], columnId, formula.Id,
                FormulaError.ErrorKind, "DIV0", inputs, null, null, null, null, Now));
            if (formulaErrors)
            {
                Error(doc.RowIds[0], m10, Input(0, m10));
                Error(doc.RowIds[0], m11, Input(0, m11));
                Error(doc.RowIds[1], m10, Input(0, m10, m11));
            }

            foreach (var rowId in doc.RowIds.Take(nextPeriodErrors))
            {
                Error(rowId, m10, Input(1, m10, m11));
            }

            if (nextPeriodErrors > 0)
            {
                db.FormulaErrors.Add(new FormulaError(
                    doc.DocumentId, Oct, doc.TableInstanceId, doc.TableDefId, null, doc.RowIds[nextPeriodErrors],
                    rowKeys[doc.RowIds[nextPeriodErrors]], m10,
                    formula.Id, FormulaError.BlockedKind, "DIV0", null, Nov, doc.TableDefId, rowKeys[doc.RowIds[0]], m11, Now));
            }
        }

        if (submitted)
        {
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, Oct, null);
            state.Submit(await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false), Now);
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Scenario(
            doc, codes[m10], codes[m11],
            await UserAsync(builder, doc, Oct, Oct).ConfigureAwait(false), await UserAsync(builder, doc, Oct, Nov).ConfigureAwait(false));
    }

    private static async Task<string> UserAsync(TestDocumentBuilder builder, TestDocument doc, int from, int to)
    {
        var name = $"ioc_{Guid.NewGuid():N}"[..20];
        await using var db = builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"IOC{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("Issue owner columns"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Approve));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
