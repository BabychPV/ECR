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
/// D17: how many commands the requests of a page send. The first opening of a document (the template is known, the document is not) and the
/// next one are counted apart, because short caches hide a part of the price of the first.
/// </summary>
[Collection("SqlServer")]
public sealed partial class PageOpenCommandsTests(SqlServerFixture sql)
{
    private const string Password = "Page-Open-Commands-17!";
    private const int Period = 202601;

    /// <summary>The requests of the pages, one after another; a route this version of the server does not have is named, not counted.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D17")]
    public async Task Measurement_of_the_commands_of_the_pages(int documents)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var report = new StringBuilder();
        foreach (var approved in new[] { false, true })
        {
            var (first, others) = await SeedAsync(builder, documents, approved).ConfigureAwait(true);
            using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(30));
            using var client = await SignInAsync(app, first.ProjectId).ConfigureAwait(true);
            var methodology = await ApprovedMethodologyAsync().ConfigureAwait(true);

            // The template, the rights and the texts are read by the first document; the others are opened by somebody for the first time.
            foreach (var (_, url) in Requests(first, first.DocumentId, first.TableInstanceId, methodology))
            {
                await OfAsync(client, url).ConfigureAwait(true);
            }

            var (document, instance) = others[0];
            foreach (var pass in new[] { "first", "again" })
            {
                foreach (var (page, url) in Requests(first, document, instance, methodology))
                {
                    var (status, commands) = await OfAsync(client, url).ConfigureAwait(true);
                    var name = Ids().Replace(url, "#");
                    report.AppendLine(CultureInfo.InvariantCulture, $"@@{documents}|{(approved ? "approved" : "open")}|{pass}|{page}|{name}|{(int)status}|{commands.Count}");
                    foreach (var command in commands)
                    {
                        report.AppendLine(CultureInfo.InvariantCulture, $"@c{documents}|{(approved ? "approved" : "open")}|{pass}|{name}|{Short(command)}");
                    }
                }
            }
        }

        Assert.Fail("Measurement, no bound:\n" + report);
    }

    private static IEnumerable<(string Page, string Url)> Requests(TestDocument first, long document, long instance, int methodology)
    {
        var (d, sheet, t) = ($"/api/v1/documents/{document}", $"/api/v1/documents/{document}/sheets/{first.SheetDefId}", $"/api/v1/documents/{document}/tables/{instance}");
        return
        [
            ("shell", "/api/v1/me"),
            ("shell", "/api/v1/me/preferences"),
            ("shell", "/api/v1/ui-strings/en"),
            ("shell", "/api/v1/jobs?mine=true&hideRoutine=true&hideChildren=true&limit=21"),
            ("start", "/api/v1/me/approval-queue"),
            ("start", "/api/v1/me/returned-sheets"),
            ("start", "/api/v1/me/project-tasks"),
            ("start", "/api/v1/me/table-discussion-mentions?limit=20"),
            ("list", $"/api/v1/documents?limit=50&projectId={first.ProjectId}&periodKey={Period}"),
            ("list", $"/api/v1/documents/summary?periodKey={Period}&projectId={first.ProjectId}"),
            ("list", $"/api/v1/documents/template-versions?projectId={first.ProjectId}"),
            ("list", $"/api/v1/documents/owners?projectId={first.ProjectId}"),
            ("list", "/api/v1/documents/years"),
            ("list", "/api/v1/projects"),
            ("document", d),
            ("document", $"/api/v1/projects/{first.ProjectId}/periods"),
            ("document", $"{d}?periodKey={Period}"),
            ("document", $"{d}/tables?periodKey={Period}"),
            ("document", $"{d}/tables/status?periodKey={Period}"),
            ("document", $"{d}/header"),
            ("document", $"{d}/validation?periodKey={Period}"),
            ("document", $"{d}/calc-status?periodKey={Period}"),
            ("document", $"{d}/calculation-run?periodKey={Period}"),
            ("document", $"{d}/workflow/history?periodKey={Period}"),
            ("document", $"{d}/submission-targets/compact?periodKey={Period}"),
            ("document", $"{d}/recall?sheetDefId={first.SheetDefId}&periodKey={Period}"),
            ("document", $"{d}/approver-edit?sheetDefId={first.SheetDefId}&periodKey={Period}"),
            ("document", $"{d}/row-locks?periodKey={Period}"),
            ("document", $"{d}/period-reopen?periodKey={Period}"),
            ("document", $"{d}/discussions/summary"),
            ("document", $"{d}/edit-assignments"),
            ("document", $"{d}/required-inputs?periodKey={Period}"),
            ("document", $"{t}/compact?rows=100"),
            ("document", $"{t}/required-inputs"),
            ("document", $"{sheet}/activity?periodKey={Period}"),
            ("document", $"{sheet}/changes?periodKey={Period}"),
            ("document", $"{sheet}/changes-since-submission?periodKey={Period}"),
            ("document", $"{sheet}/cells-changed-since-submission?periodKey={Period}"),
            ("long table", $"{t}/totals"),
            ("long table", $"{t}/rows/lost-references"),
            ("menu", $"{d}/source-refresh?sheetDefId={first.SheetDefId}&periodKey={Period}"),
            ("issues", $"{d}/calculation-issues?periodKey={Period}"),
            ("issues", $"{d}/calculation-issues?periodKey={Period}&year=true"),
            ("issues", $"{d}/retired-field-reads?periodKey={Period}&year=false"),
            ("results", $"{d}/calculation-results?periodKey={Period}"),
            ("results", $"{d}/calculation-results/changed-registries?periodKey={Period}"),
            ("methodologies", "/api/v1/methodologies"),
            ("methodologies", $"/api/v1/methodologies/{methodology}/versions"),
            ("methodologies", $"/api/v1/methodologies/{methodology}/publications"),
            ("methodologies", $"/api/v1/methodologies/{methodology}/bindings/summary"),
            ("methodologies", $"/api/v1/methodologies/{methodology}/bindings/page?limit=50"),
            ("methodologies", $"/api/v1/methodologies/{methodology}/trace-steps"),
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
        foreach (var permission in new[] { "Document.View", "Methodology.View", "Registry.View" })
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

    [GeneratedRegex(@"\d{4,}|(?<=/)\d+")]
    private static partial Regex Ids();

    [GeneratedRegex(@"\[?\b(doc|cfg|wf|calc|sec|itg|arc|aud|ref|ext|reg|ntf|rpt|dbo)\]?\.\[?([A-Za-z]\w+)")]
    private static partial Regex Tables();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
