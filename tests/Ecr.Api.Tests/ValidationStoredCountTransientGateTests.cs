using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// lane/fx-validation-stored-count-transient (coordinator answer on #1455): the document row's <c>errorCount</c>
/// (<c>GET /documents</c>, <c>DocumentStore</c>), the list summary's <c>withIssues</c> (<c>GET /documents/summary</c>,
/// <c>DocumentListSummaryStore</c>) and Issues (<c>GET /documents/{id}/validation</c>) give the same number of errors, while a
/// formula job of the document is live and after it ends.
/// </summary>
/// <remarks>
/// <para>
/// "Check" runs during the job, so its saved result carries the transient gate <c>ownRecalculationPending</c>. Issues recounts
/// that gate live (shown while the job runs, gone after it); it is a submit block, not a finding about the data, so the
/// compared Issues count leaves transient gates out (<see cref="SheetMonthState.IsTransientGate"/>). Before the fix the stored
/// <c>ErrorCount</c> counted the gate: row and summary said 2 errors, Issues 1 — during the job and after it.
/// </para>
/// <para>
/// The job is a synthetic <c>itg.JobProgress</c> row (the job code of <c>IFormulaRecalculationJob</c>, no lane): the test host
/// queue is Quartz, so no executor takes it, and the gate reads only its state (as <c>SubmitApproveCascadePendingHttpTests</c>).
/// The template, document, its period, rule and user are created in the test (two cases: AC-U).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ValidationStoredCountTransientGateTests(SqlServerFixture sql)
{
    private const string Password = "Stored-Count-Gate-2026!";

    // AC-U: each case builds its own template; two periods of different years and two row modes.
    [Theory]
    [InlineData(202601, TableRowMode.Fixed)]
    [InlineData(202512, TableRowMode.Mixed)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Рядок_переліку_смуга_й_Issues_дають_однакову_кількість_помилок_під_час_і_після_задачі_формул(
        int periodKey, TableRowMode rowMode)
    {
        var s = await ArrangeAsync(periodKey, rowMode).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var jobId = $"stored-count-{Guid.NewGuid():N}";
        await InsertFormulaJobAsync(jobId, s.DocumentId).ConfigureAwait(true);

        // "Check" while the formula job is live: the answer carries the gate and the rule's error.
        using (var validate = await client.PostAsJsonAsync(
                   new Uri($"/api/v1/documents/{Num(s.DocumentId)}/validate", UriKind.Relative), new { periodKey = s.PeriodKey })
               .ConfigureAwait(true))
        {
            var posted = await JsonAsync(validate, app).ConfigureAwait(true);
            Assert.Contains(
                posted.GetProperty("messages").EnumerateArray(),
                m => Key(m) == SourceCascadePendingCheck.OwnRecalculationMessageKey);
        }

        await AssertParityAsync(app, client, s, gateShown: true, "during the job").ConfigureAwait(true);

        await FinishJobAsync(jobId).ConfigureAwait(true);

        await AssertParityAsync(app, client, s, gateShown: false, "after the job").ConfigureAwait(true);
    }

    private static async Task AssertParityAsync(EcrApiFactory app, HttpClient client, Scenario s, bool gateShown, string when)
    {
        var issues = (await JsonAsync(
                await client.GetAsync(new Uri(
                    $"/api/v1/documents/{Num(s.DocumentId)}/validation?periodKey={Num(s.PeriodKey)}", UriKind.Relative)).ConfigureAwait(false),
                app).ConfigureAwait(false))
            .GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(gateShown, issues.Exists(m => Key(m) == SourceCascadePendingCheck.OwnRecalculationMessageKey));
        var issueErrors = issues.Count(m => m.GetProperty("severity").GetString() == "Error" && !IsTransientGate(m));

        var rows = (await JsonAsync(
                await client.GetAsync(new Uri($"/api/v1/documents?limit=200&periodKey={Num(s.PeriodKey)}", UriKind.Relative))
                    .ConfigureAwait(false),
                app).ConfigureAwait(false))
            .GetProperty("items").EnumerateArray().ToList();
        var rowErrors = rows.Single(d => d.GetProperty("id").GetInt64() == s.DocumentId).GetProperty("errorCount").GetInt32();

        var withIssues = (await JsonAsync(
                await client.GetAsync(new Uri(
                    $"/api/v1/documents/summary?periodKey={Num(s.PeriodKey)}&projectId={Num(s.ProjectId)}", UriKind.Relative))
                    .ConfigureAwait(false),
                app).ConfigureAwait(false))
            .GetProperty("withIssues").GetInt32();

        Assert.Equal(1, issueErrors);
        Assert.True(rowErrors == issueErrors, $"{when}: row errorCount {rowErrors}, Issues errors {issueErrors}");
        Assert.True(withIssues == (rowErrors > 0 ? 1 : 0), $"{when}: summary withIssues {withIssues}, row errorCount {rowErrors}");
    }

    private static bool IsTransientGate(JsonElement message)
        => Key(message) is { } key && SheetMonthState.TransientGateKeys.Contains(key);

    private static string? Key(JsonElement message)
        => message.TryGetProperty("messageKey", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>A live formula job of the document (state only; nobody executes it in the test host).</summary>
    private async Task InsertFormulaJobAsync(string jobId, long documentId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO itg.JobProgress
                (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId)
            VALUES (@id, @code, N'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), @doc);
            """;
        command.Parameters.AddWithValue("@id", jobId);
        command.Parameters.AddWithValue("@code", typeof(Ecr.Application.Ports.IFormulaRecalculationJob).FullName!);
        command.Parameters.AddWithValue("@doc", documentId);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task FinishJobAsync(string jobId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE itg.JobProgress SET [State] = N'Succeeded', UpdatedAt = SYSUTCDATETIME() WHERE JobId = @id;";
        command.Parameters.AddWithValue("@id", jobId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
    }

    /// <summary>A document in an open period with one table rule that always fails, and a reader with a project grant.</summary>
    private async Task<Scenario> ArrangeAsync(int periodKey, TableRowMode rowMode)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey, columnCount: 1, rowCount: 1, rowMode: rowMode).ConfigureAwait(false);
        await builder.OpenPeriodAsync(document).ConfigureAwait(false);

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        // `FALSE` never holds: one Error finding about the data, whatever the cells are.
        db.ValidationRules.Add(new ValidationRule(
            document.TableDefId, EcrCode.Create($"SC_{tag}"), ValidationSeverity.Error, scope: 2, "FALSE", Text("always fails")));
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));

        var userName = $"scount_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"SCOUNT_{Guid.NewGuid():N}"), Text("Stored count reader"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Scenario(document.DocumentId, document.ProjectId, document.PeriodKey.Value, userName);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Scenario(long DocumentId, int ProjectId, int PeriodKey, string UserName);
}
