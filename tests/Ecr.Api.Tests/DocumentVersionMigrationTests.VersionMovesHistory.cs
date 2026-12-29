// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.VersionMovesHistory.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F191: the history of a document says that it was moved to another version of the template, and which typed numbers the next load may replace.
/// Before that only the person who started the move and those who may open the audit trail could learn it.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// Four real moves; the last one names a column. A reader sees who, when, from what to what, and the column. One who may not read the column
    /// sees the move and does not learn the name; one without a grant on the project gets the answer of a document that does not exist.
    /// </summary>
    /// <remarks>Mutations: return the names without asking the limits of the reader - the second reader is red; do not write the record - no moves.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F191")]
    public async Task The_history_of_the_document_names_its_moves_and_the_typed_numbers_at_risk()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        var (version, renamed, underTheOldCode) = await ThirdVersionAsync(db, s, renamedAgain: false).ConfigureAwait(true);
        var third = s with { TargetVersionId = version };
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId };

        // With the path of the project kept (F187) the number is found and none is at risk: here a server of the version before made the moves up to the last.
        var server = new PathlessAuditWriter.Server(isOld: true);
        using var app = new EcrApiFactory(sql) { ExtraServices = server.Install };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(client, third, dryRun: false, renames: null).ConfigureAwait(true);
        await TypedAsync(db, s, underTheOldCode).ConfigureAwait(true);
        await ReportAsync(client, back, dryRun: false, renames: null).ConfigureAwait(true);
        await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        server.IsOld = false;
        await ReportAsync(client, third, dryRun: true, renames: null).ConfigureAwait(true);
        await ReportAsync(client, third, dryRun: false, renames: null).ConfigureAwait(true);

        var seen = await MovesAsync(client, s).ConfigureAwait(true);
        Assert.True(seen.Status == HttpStatusCode.OK, $"{seen.Status}: {seen.Body} {app.ErrorsText}");
        var answer = JsonDocument.Parse(seen.Body).RootElement;
        Assert.False(answer.GetProperty("olderOmitted").GetBoolean());
        var moves = answer.GetProperty("moves").EnumerateArray().ToList();
        Assert.Equal(4, moves.Count);
        Assert.Equal([$"3.0.0.{s.Tag}", $"2.0.0.{s.Tag}"], moves.Take(2).Select(m => m.GetProperty("toVersion").GetString()));
        var last = moves[0];
        Assert.Equal($"2.0.0.{s.Tag}", last.GetProperty("fromVersion").GetString());
        Assert.Equal(s.UserName, last.GetProperty("byDisplayName").GetString());
        Assert.EndsWith("Z", last.GetProperty("at").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, last.GetProperty("fromPeriodKey").ValueKind);
        Assert.Equal($"{s.Doc.SheetCode}.{s.TargetTableCode}.C2X_{s.Tag}", Assert.Single(last.GetProperty("typedColumns").EnumerateArray()).GetString());
        Assert.False(last.GetProperty("typedColumnsOmitted").GetBoolean());
        Assert.All(moves.Skip(1), m => Assert.Empty(m.GetProperty("typedColumns").EnumerateArray()));

        using var narrow = await SignedInAsync(app, await InputBlindReaderAsync(s, renamed).ConfigureAwait(true)).ConfigureAwait(true);
        var hidden = await MovesAsync(narrow, s).ConfigureAwait(true);
        Assert.True(hidden.Status == HttpStatusCode.OK, $"{hidden.Status}: {hidden.Body} {app.ErrorsText}");
        Assert.Equal(4, JsonDocument.Parse(hidden.Body).RootElement.GetProperty("moves").GetArrayLength());
        Assert.DoesNotContain($"C2X_{s.Tag}", hidden.Body, StringComparison.Ordinal);

        var other = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, other.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, (await MovesAsync(stranger, s).ConfigureAwait(true)).Status);
    }

    /// <summary>A document created after the move was never moved: its history has no move, and nobody is asked to type its numbers again.</summary>
    /// <remarks>Mutation: do not compare the moment of the move with that of the document.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F191")]
    public async Task The_history_of_a_document_created_after_the_move_has_no_move()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        var later = new Document(s.Doc.ProjectId, $"LATER-{s.Tag}", s.UserId, DateTime.UtcNow.AddSeconds(1));
        db.Documents.Add(later);
        await db.SaveChangesAsync().ConfigureAwait(true);

        var moved = await CountAsync(s.Doc.DocumentId).ConfigureAwait(true);
        var created = await CountAsync(later.Id).ConfigureAwait(true);
        Assert.True((moved, created) == (1, 0), $"Moves in the history of the moved document: {moved} (1 expected), of the one created later: {created} (0 expected).");

        async Task<int> CountAsync(long document)
        {
            var (status, body) = await MovesAsync(client, document, s.Doc.PeriodKey.Value).ConfigureAwait(false);
            Assert.True(status == HttpStatusCode.OK, $"{status}: {body} {app.ErrorsText}");
            return JsonDocument.Parse(body).RootElement.GetProperty("moves").GetArrayLength();
        }
    }

    /// <summary>
    /// Old months of the journal go to the archive, and the history reads only what is not there. A move of the document that is there now is not listed, and the
    /// answer says that there were earlier ones; one from before the document says nothing about it.
    /// </summary>
    /// <param name="live">Another move is still in the journal; otherwise the list is empty, and that must not look like "never moved".</param>
    /// <param name="sinceDocument">The archived move came after the document was created.</param>
    /// <remarks>Mutations: ask the archive only when the list is not empty; do not compare with the moment of the document.</remarks>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B18")]
    public async Task A_move_whose_record_went_to_the_archive_is_said_to_be_missing(bool live, bool sinceDocument)
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        if (live)
        {
            await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        }

        var created = await db.Documents.Where(d => d.Id == s.Doc.DocumentId).Select(d => d.CreatedAt).SingleAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO arc.AuditStructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId)
            VALUES ({created.AddSeconds(sinceDocument ? 1 : -1)}, 0, N'Project.VersionMove', {s.Doc.ProjectId}, 0, N'VersionMoved', N'[]', {s.UserId})
            """).ConfigureAwait(true);

        var (status, body) = await MovesAsync(client, s).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.OK, $"{status}: {body} {app.ErrorsText}");
        var answer = JsonDocument.Parse(body).RootElement;
        Assert.Equal((live ? 1 : 0, sinceDocument), (answer.GetProperty("moves").GetArrayLength(), answer.GetProperty("olderOmitted").GetBoolean()));
    }

    /// <summary>The record is a part of the move: when the move fails after the record was written, neither is left.</summary>
    /// <remarks>Mutation: write the record on a connection of its own, or after the transaction.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F191")]
    public async Task The_record_of_a_move_that_fails_is_taken_back_with_the_move()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);

        using (var failing = new EcrApiFactory(sql)
               {
                   ExtraServices = services => services.AddScoped<IAuditWriter>(
                       sp => new FailsAfterTheMoveRecord(ActivatorUtilities.CreateInstance<AuditWriter>(sp))),
               })
        using (var client = await SignedInAsync(failing, s.UserName).ConfigureAwait(true))
        {
            using var response = await PostWithRenamesAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.InternalServerError, $"the move did not fail: {response.StatusCode}");
            Assert.Contains(FailsAfterTheMoveRecord.Marker, failing.ErrorsText, StringComparison.Ordinal);
        }

        Assert.Equal(0, await RecordsAsync().ConfigureAwait(true));

        // The same move once more, with nothing in its way: exactly one record.
        using var app = new EcrApiFactory(sql);
        using var again = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(again, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        Assert.Equal(1, await RecordsAsync().ConfigureAwait(true));

        Task<int> RecordsAsync() => db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.StructureChange WHERE EntityType = N'Project.VersionMove' AND EntityId = {s.Doc.ProjectId}")
            .SingleAsync();
    }

    private static Task<(HttpStatusCode Status, string Body)> MovesAsync(HttpClient client, Scenario s)
        => MovesAsync(client, s.Doc.DocumentId, s.Doc.PeriodKey.Value);

    /// <remarks>
    /// Which projects are moving is read every two seconds (<c>MigratingProjectsRefresher</c>): right after a move the document may still be refused as one that
    /// is being moved, and the text says to try again in a moment. So does this.
    /// </remarks>
    private static async Task<(HttpStatusCode Status, string Body)> MovesAsync(HttpClient client, long documentId, int periodKey)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var response = await client.GetAsync(new Uri(
                string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{documentId}/version-moves?periodKey={periodKey}"),
                UriKind.Relative)).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (attempt == 60 || response.StatusCode != HttpStatusCode.Conflict || !body.Contains("structureChanging", StringComparison.Ordinal))
            {
                return (response.StatusCode, body);
            }

            await Task.Delay(500).ConfigureAwait(false);
        }
    }

    /// <summary>The real writer: the record of the move is written, then the move fails.</summary>
    private sealed class FailsAfterTheMoveRecord(IAuditWriter inner) : IAuditWriter
    {
        public const string Marker = "the move fails after its record (test F191)";

        public Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct) => inner.WriteCellChangesAsync(changes, ct);

        public async Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct)
        {
            await inner.WriteStructureChangeAsync(change, ct).ConfigureAwait(false);
            if (change.EntityType == "Project.VersionMove")
            {
                throw new InvalidOperationException(Marker);
            }
        }

        public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct) => inner.WriteSecurityEventAsync(evt, ct);

        public Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct) => inner.WriteSecurityEventsAsync(events, ct);

        public Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct)
            => inner.WriteIndependentSecurityEventAsync(evt, ct);

        public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct) => inner.WritePublicationEventAsync(evt, ct);
    }
}
