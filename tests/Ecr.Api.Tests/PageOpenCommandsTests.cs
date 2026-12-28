// tests/Ecr.Api.Tests/PageOpenCommandsTests.cs
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Documents;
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
/// D17: how many commands the requests of a page send when a document is opened for the first time (its template is known, the document is
/// not). Every command is a round trip, and a page sends some thirty requests.
/// </summary>
/// <remarks>A database of its own: one document of another test whose results wait for a calculation costs the summary a command more.</remarks>
[Collection(SqlServerOwnCollection.Name)]
public sealed partial class PageOpenCommandsTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    private const string Password = "Page-Open-Commands-17!";
    private const int Period = 202601;

    /// <summary>
    /// The requests of the pages one after another: each answers, none costs more than its ceiling, and a request costs the same with one
    /// document in the project and with ten. A new command on a page is a decision: raise the ceiling with the reason, or merge the command.
    /// </summary>
    /// <remarks>
    /// ⛔ The registry of layouts is pinned: the real one reads the shared database of the tests, so a template of the year layout left by another
    /// test added a command to nine requests, and the result depended on the order of the tests. What such a template costs a document that is
    /// not on it is a case of its own (<see cref="AsksForTheLayout"/>).
    /// </remarks>
    /// <param name="documents">Documents of the project beside the first one.</param>
    /// <param name="approved">Their month is approved.</param>
    /// <param name="yearTemplateExists">The database holds a template of the year layout; no document of the test is on it.</param>
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(10, false, false)]
    [InlineData(1, true, false)]
    [InlineData(10, true, false)]
    [InlineData(1, false, true)]
    [InlineData(10, true, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D17")]
    public async Task The_requests_of_a_page_cost_no_more_commands_than_their_ceiling(int documents, bool approved, bool yearTemplateExists)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var (first, others) = await SeedAsync(builder, documents, approved).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(30))
        {
            LayoutRegistry = yearTemplateExists ? OtherYearTemplateRegistry.Instance : EmptyLayoutRegistry.Instance,
        };
        using var client = await SignInAsync(app, first.ProjectId).ConfigureAwait(true);
        var methodology = await ApprovedMethodologyAsync().ConfigureAwait(true);

        // The template, the rights and the texts are read by the first document; the other one is opened by somebody for the first time.
        foreach (var (url, _) in Requests(first, first.DocumentId, first.TableInstanceId, methodology))
        {
            await OfAsync(client, url).ConfigureAwait(true);
        }

        var (document, instance) = others[0];
        var wrong = new StringBuilder();
        foreach (var (url, ceiling) in Requests(first, document, instance, methodology))
        {
            // The catalogue of texts looks for a new revision every few seconds, whatever the factory says; a slow run may meet that moment here.
            if (url.Contains("/ui-strings/", StringComparison.Ordinal))
            {
                await OfAsync(client, url).ConfigureAwait(true);
            }

            var (status, commands) = await OfAsync(client, url).ConfigureAwait(true);

            // The rows of an approved month are compared with the approved bindings: one command more where the inputs of a table are asked for.
            // The state of the calculation: one more where a sheet is approved, on which versions the approved sheets stand. The formulas of a version
            // are kept in memory; the versions of a document change with an approval or a move, so they are asked, by the key of the document.
            // A template of the year layout somewhere: one more, which version the document has in the month.
            var allowed = ceiling + (approved && (AsksForApprovedBindings(url) || url.Contains("/calc-status", StringComparison.Ordinal)) ? 1 : 0)
                + (yearTemplateExists && AsksForTheLayout(url) ? 1 : 0);
            if (status != HttpStatusCode.OK || commands.Count > allowed)
            {
                wrong.AppendLine(CultureInfo.InvariantCulture, $"{url}: {(int)status}, {commands.Count} commands, ceiling {allowed}");
                commands.ForEach(c => wrong.Append("    ").AppendLine(Short(c)));
            }
        }

        Assert.True(wrong.Length == 0, wrong.ToString());
    }

    private static bool AsksForApprovedBindings(string url)
        => url.Contains("/required-inputs", StringComparison.Ordinal) || url.Contains("/compact?rows", StringComparison.Ordinal);

    /// <summary>
    /// The requests that ask which version the document has in the month as soon as any template of the database is of the year layout. The answer changes
    /// when the document is moved to another version, so it is not kept between requests.
    /// </summary>
    private static bool AsksForTheLayout(string url)
        => url.Contains("/tables/status", StringComparison.Ordinal) || url.Contains("/calc-status", StringComparison.Ordinal)
           || url.Contains("/compact?rows", StringComparison.Ordinal) || url.Contains("/activity", StringComparison.Ordinal)
           || url.Contains("changes-since-submission", StringComparison.Ordinal) || url.Contains("cells-changed-since-submission", StringComparison.Ordinal)
           || url.Contains("/opening", StringComparison.Ordinal) || url.Contains("/lost-references", StringComparison.Ordinal) || url.Contains("/calculation-issues", StringComparison.Ordinal);

    /// <summary>The requests as the pages send them, each with the most commands it may cost at the first opening.</summary>
    private static IEnumerable<(string Url, int Ceiling)> Requests(TestDocument first, long document, long instance, int methodology)
    {
        var (d, sheet, t) = ($"/api/v1/documents/{document}", $"/api/v1/documents/{document}/sheets/{first.SheetDefId}", $"/api/v1/documents/{document}/tables/{instance}");
        return
        [
            // Every page.
            ("/api/v1/me", 1),
            ("/api/v1/me/preferences", 1),
            ("/api/v1/ui-strings/en", 0),
            ("/api/v1/jobs?mine=true&hideRoutine=true&hideChildren=true&limit=21", 2),

            // Start page: the tasks of the person.
            ("/api/v1/me/approval-queue", 4), // nothing is waiting here: no route of approval is read, whoever has made one
            ("/api/v1/me/returned-sheets", 3),
            ("/api/v1/me/project-tasks", 2),
            ("/api/v1/me/table-discussion-mentions?limit=20", 2),

            // List of documents.
            ($"/api/v1/documents?limit=50&projectId={first.ProjectId}&periodKey={Period}", 8),
            ($"/api/v1/documents/summary?periodKey={Period}&projectId={first.ProjectId}", 6),
            ($"/api/v1/documents/template-versions?projectId={first.ProjectId}", 4),
            ($"/api/v1/documents/owners?projectId={first.ProjectId}", 2),
            ("/api/v1/documents/years", 2),
            ("/api/v1/projects", 2),

            // Page of a document. The first line is C06: what a link without a month opens on; the next four, 25 commands, together gave the same.
            ($"{d}/opening", 18),
            (d, 5),
            ($"/api/v1/projects/{first.ProjectId}/periods", 6),
            ($"{d}?periodKey={Period}", 7),
            ($"{d}/tables?periodKey={Period}", 7),
            ($"{d}/tables/status?periodKey={Period}", 8),
            ($"{d}/header", 8),
            ($"{d}/validation?periodKey={Period}", 3),
            ($"{d}/calc-status?periodKey={Period}", 11), // F199: the last one asks the gate whether a calculation is owed
            ($"{d}/calculation-run?periodKey={Period}", 3),
            ($"{d}/workflow/history?periodKey={Period}", 3),
            ($"{d}/submission-targets/compact?periodKey={Period}", 2),
            ($"{d}/recall?sheetDefId={first.SheetDefId}&periodKey={Period}", 3),
            ($"{d}/approver-edit?sheetDefId={first.SheetDefId}&periodKey={Period}", 5),
            ($"{d}/row-locks?periodKey={Period}", 4),
            ($"{d}/period-reopen?periodKey={Period}", 4),
            ($"{d}/discussions/summary", 6),
            ($"{d}/required-inputs?periodKey={Period}", 5),
            ($"{t}/compact?rows=100", 17),
            ($"{t}/required-inputs", 5),
            ($"{sheet}/activity?periodKey={Period}", 13),
            ($"{sheet}/changes?periodKey={Period}", 5),
            ($"{sheet}/changes-since-submission?periodKey={Period}", 5),
            ($"{sheet}/cells-changed-since-submission?periodKey={Period}", 5),

            // A table longer than one page.
            ($"{t}/totals", 9),
            ($"{t}/rows/lost-references", 11),

            // Issues.
            ($"{d}/calculation-issues?periodKey={Period}", 9),
            ($"{d}/calculation-issues?periodKey={Period}&year=true", 9),
            ($"{d}/retired-field-reads?periodKey={Period}&year=false", 3),

            // Results.
            ($"{d}/calculation-results?periodKey={Period}", 3),
            ($"{d}/calculation-results/changed-registries?periodKey={Period}", 3),

            // Methodologies.
            ("/api/v1/methodologies", 2),
            ($"/api/v1/methodologies/{methodology}/versions", 3),
            ($"/api/v1/methodologies/{methodology}/publications", 2),
            ($"/api/v1/methodologies/{methodology}/bindings/summary", 3),
            ($"/api/v1/methodologies/{methodology}/bindings/page?limit=50", 3),
            ($"/api/v1/methodologies/{methodology}/trace-steps", 2),
        ];
    }

    /// <summary>One document of the builder and <paramref name="count"/> more of the same template with a row and its values each.</summary>
    private async Task<(TestDocument First, List<(long Document, long Instance)> Others)> SeedAsync(
        TestDocumentBuilder builder, int count, bool approved)
    {
        var first = await builder.BuildAsync(Period, columnCount: 4, rowCount: 5, rowMode: TableRowMode.Mixed).ConfigureAwait(false);
        var now = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        var others = new List<(long Document, long Instance)>();
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Published}, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {first.TemplateVersionId}")
            .ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.Project SET CurrentPeriodId = (SELECT Id FROM doc.Period WHERE ProjectId = {first.ProjectId} AND PeriodKey = {Period})
             WHERE Id = {first.ProjectId}
            """).ConfigureAwait(false);
        for (var i = 0; i < count; i++)
        {
            var document = new Document(first.ProjectId, $"D17-{Guid.NewGuid():N}"[..20], 1, now);
            db.Documents.Add(document);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
            db.TableInstances.Add(new TableInstance(new PeriodKey(Period), id, document.Id, first.TableDefId, now));
            await db.SaveChangesAsync().ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                SELECT PeriodKey, NEXT VALUE FOR doc.TableRowSeq, {id}, RowKey, RowDefId, Ordinal, SYSUTCDATETIME()
                  FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {first.TableInstanceId}
                """).ConfigureAwait(false);
            others.Add((document.Id, id));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, CASE WHEN c.DataType = 0 THEN NULL ELSE r.Ordinal END, CASE WHEN c.DataType = 0 THEN N'x' END
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId
             WHERE r.PeriodKey = {Period} AND i.TableDefId = {first.TableDefId}
               AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS v WHERE v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = c.Id)
            """).ConfigureAwait(false);
        if (approved)
        {
            foreach (var document in others.Select(o => o.Document).Prepend(first.DocumentId))
            {
                await ApprovedMonths.ApproveAsync(sql, document, first.SheetDefId, new PeriodKey(Period)).ConfigureAwait(false);
            }
        }

        return (first, others);
    }

    private async Task<int> ApprovedMethodologyAsync()
    {
        await using var db = sql.CreateContext();
        return await ApprovedMonths.MethodologyIdAsync(db).ConfigureAwait(false);
    }

    private async Task<HttpClient> SignInAsync(EcrApiFactory app, int project)
    {
        await using var db = sql.CreateContext();
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Page open" }));
        db.Roles.Add(role);
        var name = $"pg_{Guid.NewGuid():N}"[..18];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var permission in new[] { "Document.View", "Calculation.View", "Registry.View" })
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, project, GrantLevel.Read));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>The commands sent under the trace of one request; work of the background is not among them.</summary>
    private static async Task<(HttpStatusCode Status, List<string> Commands)> OfAsync(HttpClient client, string url)
    {
        var trace = ActivityTraceId.CreateRandom();
        var commands = new List<string>();
        bool Mine(DbCommand command)
        {
            if (Activity.Current?.TraceId != trace)
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(command.CommandText);
            }

            return true;
        }

        using var counter = new SqlClientCommandCounter(new CommandTally(), Mine);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.Equal(0, counter.UnreadablePayloads);
        lock (commands)
        {
            return (response.StatusCode, [.. commands]);
        }
    }

    /// <summary>The tables of a statement in their order: names it well enough to compare two versions of the program.</summary>
    private static string Short(string command)
    {
        var tables = Tables().Matches(command).Select(m => $"{m.Groups[1].Value}.{m.Groups[2].Value}").Distinct(StringComparer.Ordinal).Take(6).ToList();
        var text = Spaces().Replace(command, " ").Trim();
        return $"{string.Join(' ', tables)} ~ {(text.Length > 110 ? text[..110] : text)}";
    }

    [GeneratedRegex(@"\[?\b(doc|cfg|wf|calc|sec|itg|arc|aud|ref|ext|reg|ntf|rpt|dbo)\]?\.\[?([A-Za-z]\w+)")]
    private static partial Regex Tables();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
