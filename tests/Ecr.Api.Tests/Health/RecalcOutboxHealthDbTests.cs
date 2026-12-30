using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// integ-recalc-self-heal: the administrator sees recalculations that could not be queued, since when and why; others see everything but
/// the error. The outbox is shared by the collection: every test starts with an empty one and leaves an empty one.
/// </summary>
[Collection("SqlServer")]
public sealed class RecalcOutboxHealthDbTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Error = "Cannot open the queue; Password=Synthetic1;\n   at Some.Stack()";

    private static readonly DateTime Now = new(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc);

    public Task InitializeAsync() => ClearAsync();

    public Task DisposeAsync() => ClearAsync();

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_intents_are_reported_with_age_and_cause_until_they_are_dispatched()
    {
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(administrator: true)).Status);
        await AddAsync("new", createdMinutesAgo: 1, availableInMinutes: 0, attempts: 0, error: null);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(administrator: true)).Status);

        await AddAsync("doc1:202601", createdMinutesAgo: 90, availableInMinutes: 8, attempts: 7, Error);
        await AddAsync("doc2:202601", createdMinutesAgo: 30, availableInMinutes: 1, attempts: 1, "Another error");
        var card = await CheckAsync(administrator: true);
        Assert.Equal(HealthStatus.Degraded, card.Status);
        Assert.Equal((2, 90), ((int)card.Data["waiting"], (int)card.Data["oldestMinutes"]));
        Assert.Contains("doc1:202601): Cannot open the queue; Password=***;", card.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic1", card.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("Some.Stack", card.Description, StringComparison.Ordinal);

        var plain = await CheckAsync(administrator: false);
        Assert.Equal((HealthStatus.Degraded, 2), (plain.Status, (int)plain.Data["waiting"]));
        Assert.DoesNotContain("Cannot open the queue", plain.Description, StringComparison.Ordinal);

        await ExecuteAsync($"UPDATE itg.RecalcOutbox SET DispatchedAt = {Now} WHERE Attempts > 0");
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(administrator: true)).Status);
    }

    /// <summary>
    /// The key and the error name a document only to a reader who may open it; the rest of the card stays, with the number of the intent.
    /// One question about all documents of the key.
    /// </summary>
    [Theory]
    [InlineData("doc61:202601", true)]
    [InlineData("doc61:202601", false)]
    [InlineData("project5:41=202601;61=202601,202602", true)]
    [InlineData("project5:41=202601;61=202601,202602", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Document_of_the_intent_is_named_only_to_a_reader_who_may_open_it(string key, bool mayOpen)
    {
        await AddAsync(key, createdMinutesAgo: 90, availableInMinutes: 8, attempts: 7, "Lock doc61 is taken; code 1610");
        var access = Substitute.For<IAccessDecisionService>();

        var card = await CheckAsync(administrator: true, access, closed: mayOpen ? null : 61);

        Assert.Equal(HealthStatus.Degraded, card.Status);
        Assert.Contains(
            mayOpen ? $", {key}): Lock doc61 is taken; code 1610" : ", \u2014): Lock doc\u2014 is taken; code 1610", card.Description, StringComparison.Ordinal);
        await access.Received(1).CanReadDocumentsAsync(
            Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The card says which documents and months wait, when the next attempt is and what a person can do; a document the reader may not open
    /// is only counted.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Card_names_the_documents_and_months_that_wait()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var (open, hidden) = (await builder.BuildAsync(209501), await builder.BuildAsync(209501));
        string name;
        await using (var db = sql.CreateContext())
        {
            name = await db.Documents.Where(d => d.Id == open.DocumentId).Select(d => d.BusinessKey).SingleAsync();
        }

        await AddAsync($"project{open.ProjectId}:sha:AB", createdMinutesAgo: 90, availableInMinutes: 80, attempts: 10, "The process ended before the recalculation did.");
        var payload = $$"""
            {"projectId":{{open.ProjectId}},"documents":[{"documentId":{{open.DocumentId}},"periodKeys":[209501,209503]},{"documentId":{{hidden.DocumentId}},"periodKeys":[209501]}]}
            """;
        await ExecuteAsync($"UPDATE itg.RecalcOutbox SET PayloadJson = {payload}");

        var card = await CheckAsync(administrator: true, closed: hidden.DocumentId);

        Assert.Contains($"{name} (", card.Description, StringComparison.Ordinal);
        Assert.Contains("2095-01, 2095-03; +1", card.Description, StringComparison.Ordinal);
        Assert.Contains("2026-05-04 11:20 UTC", card.Description, StringComparison.Ordinal);
        Assert.Contains("restart the ECR service", card.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(name, (await CheckAsync(administrator: false)).Description, StringComparison.Ordinal);
    }

    /// <summary>Nobody takes the due ones: the dispatcher does not run. While others are dispatched, the line moves.</summary>
    [Theory]
    [InlineData(-16, null, true)]
    [InlineData(-14, null, false)]
    [InlineData(-16, -20, true)]
    [InlineData(-16, -5, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Due_intent_nobody_takes_is_reported(int availableInMinutes, int? otherDispatchedInMinutes, bool reported)
    {
        await AddAsync("due", createdMinutesAgo: 20, availableInMinutes, attempts: 0, error: null);
        if (otherDispatchedInMinutes is { } minutes)
        {
            await AddAsync("other", createdMinutesAgo: 40, availableInMinutes: -40, attempts: 1, error: null);
            await ExecuteAsync($"UPDATE itg.RecalcOutbox SET DispatchedAt = {Now.AddMinutes(minutes)} WHERE DedupKey = N'other'");
        }

        var card = await CheckAsync(administrator: true);

        Assert.Equal(reported ? HealthStatus.Degraded : HealthStatus.Healthy, card.Status);
        Assert.Equal(reported, card.Data.ContainsKey("oldestMinutes"));
    }

    /// <summary>A large publish waits, and one part of it fails: it is found, and the count does not pretend to be exact.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Failed_intent_is_found_among_thousands_that_wait()
    {
        await ExecuteAsync(
            $"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            SELECT 'HealthTest', CONCAT(N'many', n.N), N'null', {Now}, {Now}, 0
              FROM (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                      FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
            """);
        await AddAsync("failed", createdMinutesAgo: 5, availableInMinutes: 2, attempts: 3, "One error");

        var card = await CheckAsync(administrator: true);

        Assert.Equal((HealthStatus.Degraded, 1), (card.Status, (int)card.Data["waiting"]));
        Assert.Contains(": 1+;", card.Description, StringComparison.Ordinal);
    }

    private Task AddAsync(string key, int createdMinutesAgo, int availableInMinutes, int attempts, string? error)
        => ExecuteAsync(
            $"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, LastError)
            VALUES ('HealthTest', {key}, N'null', {Now.AddMinutes(-createdMinutesAgo)}, {Now.AddMinutes(availableInMinutes)}, {attempts}, {error})
            """);

    private Task ClearAsync() => ExecuteAsync($"DELETE FROM itg.RecalcOutbox");

    private async Task ExecuteAsync(FormattableString text)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(text);
    }

    private async Task<HealthCheckResult> CheckAsync(bool administrator, IAccessDecisionService? access = null, long? closed = null)
    {
        await using var db = sql.CreateContext();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(5);
        access ??= Substitute.For<IAccessDecisionService>();
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(1).ToDictionary(
                id => id, id => id == closed ? EditDecision.Deny(EditDenyReason.NoGrant) : EditDecision.Allow()));
        var profile = new AccessBuilder { UserId = 5 }.Permission("Document.View");
        access.BuildProfileAsync(5, Arg.Any<CancellationToken>())
            .Returns((administrator ? profile.Permission("System.ViewHealth") : profile).Build());
        return await new RecalcOutboxHealthCheck(db, new TestClock(Now), Substitute.For<IUiStringCatalog>(), user, access)
            .CheckHealthAsync(
                new HealthCheckContext
                {
                    Registration = new HealthCheckRegistration("recalcoutbox", Substitute.For<IHealthCheck>(), null, null),
                },
                CancellationToken.None);
    }
}
