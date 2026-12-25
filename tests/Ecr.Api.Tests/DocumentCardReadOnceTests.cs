// tests/Ecr.Api.Tests/DocumentCardReadOnceTests.cs
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Ecr.Api.Tests.PagedOpenLoadKit;

namespace Ecr.Api.Tests;

/// <summary>
/// perf-opening-reads-card-once: the card of a document is read by its own request. What is asked beside it (the history, the frames of the
/// changed cells, the list of the approval) only needs to know whether the person sees the document, and refuses exactly when the card does.
/// </summary>
[Collection("SqlServer")]
public sealed class DocumentCardReadOnceTests(SqlServerFixture sql)
{
    private const string History = "history";
    private const string Frames = "cells-changed-since-submission";
    private const string List = "changes-since-submission";

    private static readonly DateTime Submitted = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(History)]
    [InlineData(Frames)]
    [InlineData(List)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-opening-reads-card-once")]
    public async Task What_is_asked_beside_the_card_does_not_read_the_card_again(string what)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await SubmittedDocumentAsync(builder, rows: 10, changes: 10).ConfigureAwait(true);
        var user = Assert.Single(await NewUsersAsync(builder, [document], 1).ConfigureAwait(true));
        using var app = NewHost(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var ofTheCard = (await CommandsAsync(app, client, Card(document)).ConfigureAwait(true)).Where(IsTheCard).ToHashSet(StringComparer.Ordinal);
        var asked = await CommandsAsync(app, client, Url(document, what)).ConfigureAwait(true);

        // Without the statement of the card itself there is nothing to compare with.
        Assert.NotEmpty(ofTheCard);
        var again = asked.Count(ofTheCard.Contains);
        Assert.True(again == 0, $"The document card was read again by {what}: {again} of its {asked.Count} commands is the statement of the card.");
    }

    /// <summary>
    /// The first page after ten changes and after ten thousand: the same number of commands, a page of the same size at most, and a list that
    /// was cut says so (the screen words it: at least this many, only the newest are counted, load more).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-opening-reads-card-once")]
    public async Task The_first_page_costs_the_same_commands_after_ten_changes_and_after_ten_thousand()
    {
        const int page = 50;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var few = await SubmittedDocumentAsync(builder, rows: 100, changes: 10).ConfigureAwait(true);
        var many = await SubmittedDocumentAsync(builder, rows: 100, changes: 10_000).ConfigureAwait(true);
        var user = Assert.Single(await NewUsersAsync(builder, [few, many], 1).ConfigureAwait(true));
        using var app = NewHost(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var (whole, cut) = (await PageAsync(few).ConfigureAwait(true), await PageAsync(many).ConfigureAwait(true));
        Assert.Equal((10, false, false), (whole.Items, whole.MoreCells, whole.HasNext));
        Assert.Equal((page, true, true), (cut.Items, cut.MoreCells, cut.HasNext));

        var ofFew = await CommandsAsync(app, client, Url(few, List)).ConfigureAwait(true);
        var ofMany = await CommandsAsync(app, client, Url(many, List)).ConfigureAwait(true);
        Assert.Equal(ofFew.Count, ofMany.Count);

        async Task<(int Items, bool MoreCells, bool HasNext)> PageAsync(TestDocument document)
        {
            using var answer = JsonDocument.Parse(await GetAsync(app, client, Url(document, List)).ConfigureAwait(true));
            var root = answer.RootElement;
            return (
                root.GetProperty("items").GetArrayLength(), root.GetProperty("totals").GetProperty("moreCells").GetBoolean(),
                root.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String);
        }
    }

    /// <summary>The right to view must be in the project of the document itself: one from another project opens nothing here.</summary>
    [Theory]
    [InlineData(Reader.OfTheProject, HttpStatusCode.OK)]
    [InlineData(Reader.OfAnotherProject, HttpStatusCode.NotFound)]
    [InlineData(Reader.WithTheRightInAnotherProject, HttpStatusCode.NotFound)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-opening-reads-card-once")]
    public async Task What_is_asked_beside_the_card_refuses_exactly_when_the_card_does(Reader reader, HttpStatusCode expected)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await SubmittedDocumentAsync(builder, rows: 2, changes: 2).ConfigureAwait(true);
        var another = await SeedDocumentAsync(builder, rows: 2, columns: 2).ConfigureAwait(true);
        var user = await AddUserAsync(
            builder,
            reader switch
            {
                Reader.OfTheProject => [(document.ProjectId, true)],
                Reader.OfAnotherProject => [(another.ProjectId, true)],
                _ => [(another.ProjectId, true), (document.ProjectId, false)],
            }).ConfigureAwait(true);
        using var app = NewHost(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        foreach (var url in new[] { Card(document), Url(document, History), Url(document, Frames), Url(document, List) })
        {
            using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(true);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.StatusCode == expected, $"{reader}, {url}: {response.StatusCode}\n{body}\n{app.ErrorsText}");
            if (expected == HttpStatusCode.NotFound)
            {
                Assert.Contains("ECR-DOC-0404", body, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>Whose rights the request has.</summary>
    public enum Reader
    {
        /// <summary>A grant and the right to view, both in the project of the document.</summary>
        OfTheProject,

        /// <summary>Both in another project.</summary>
        OfAnotherProject,

        /// <summary>A grant in both projects, the right to view only in the other one.</summary>
        WithTheRightInAnotherProject,
    }

    private static string Card(TestDocument document)
        => string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{document.DocumentId}?periodKey={document.PeriodKey.Value}");

    private static string Url(TestDocument document, string what)
        => what == History
            ? string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{document.DocumentId}/workflow/history?periodKey={document.PeriodKey.Value}")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"/api/v1/documents/{document.DocumentId}/sheets/{document.SheetDefId}/{what}?periodKey={document.PeriodKey.Value}");

    /// <summary>The statement of the card, told by two columns nothing else in these requests selects together.</summary>
    private static bool IsTheCard(string command)
        => command.Contains("[BusinessKey]", StringComparison.Ordinal) && command.Contains("[WorkflowMode]", StringComparison.Ordinal);

    /// <summary>The commands of the second of two equal requests: the structure and the rights are in memory by then.</summary>
    private static async Task<List<string>> CommandsAsync(EcrApiFactory app, HttpClient client, string url)
    {
        await GetAsync(app, client, url).ConfigureAwait(false);
        var commands = new List<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(Key(command));
            }

            return true;
        });
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            await GetAsync(app, client, url).ConfigureAwait(false);
        }
        finally
        {
            Measuring.Value = null;
        }

        counter.AssertObserved();
        return commands;
    }

    private static string Key(DbCommand command)
        => string.Join(' ', command.CommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
           + " | " + string.Join("; ", command.Parameters.Cast<DbParameter>().Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.ParameterName}={p.Value}")));

    /// <summary>A submitted sheet and the changes after its submission: every row in turn, each value one more than the last.</summary>
    private static async Task<TestDocument> SubmittedDocumentAsync(TestDocumentBuilder builder, int rows, int changes)
    {
        var document = await SeedDocumentAsync(builder, rows, columns: 2).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
        state.Submit(1, Submitted);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var ids = JsonSerializer.Serialize(document.RowIds);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(second, 1 + n.N, {Submitted}), {document.PeriodKey.Value}, {document.DocumentId}, CAST(r.[value] AS bigint),
                   CONCAT(N'R', r.[key]), {document.ColumnDefIds[1]}, CONCAT(N'', n.N / {rows}), CONCAT(N'', 1 + n.N / {rows}), 1, N'Integration'
              FROM (SELECT TOP ({changes}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) - 1 AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              JOIN OPENJSON({ids}) AS r ON CAST(r.[key] AS int) = n.N % {rows}
            """).ConfigureAwait(false);
        return document;
    }

    /// <summary>A user with one role for each project, valid only there: a grant to read, and the right to view when it says so.</summary>
    private static async Task<string> AddUserAsync(TestDocumentBuilder builder, IReadOnlyList<(int ProjectId, bool MayView)> projects)
    {
        var name = $"card_{Guid.NewGuid():N}"[..20];
        await using var db = builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var (projectId, mayView) in projects)
        {
            var role = new Role(
                EcrCode.Create($"CRD{Guid.NewGuid():N}"[..14]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Card read once" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.Add(new RolePermission(role.Id, mayView ? "Document.View" : "Document.Export"));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Read));
            var assignment = new RoleAssignment(role.Id, user.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create([projectId]));
            db.RoleAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return name;
    }
}
