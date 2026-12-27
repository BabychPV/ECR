// tests/Ecr.Api.Tests/ProjectUnarchiveApiTests.ReturnJob.cs
using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// H14: the long return of a project is a job. The long part marks the numbers people typed, and it is held or broken here by a store that calls the
/// real one; everything else is real: HTTP, the job runner, the database.
/// </summary>
public sealed partial class ProjectUnarchiveApiTests
{
    private const int LastMonth = 202612;

    /// <summary>How long a press may take: far more than a request needs, far less than the return that is held.</summary>
    private static readonly TimeSpan PressLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The person gets an answer while the numbers are still being marked. After a reload of the page, and for another manager who cannot return projects,
    /// the state says how far it is, in words. A second person who presses gets the return that is running; the project is opened once, with one mark.
    /// </summary>
    /// <param name="queue">Where the jobs wait: in memory or in the database.</param>
    /// <remarks>Mutations: mark in the request; start a job for every press; report the progress in the transaction of the return.</remarks>
    [Theory]
    [InlineData("Quartz")]
    [InlineData("Database")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task A_long_return_answers_at_once_shows_its_progress_to_all_and_runs_once(string queue)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await UnfinishedReturnAsync(builder);
        var firstName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        var secondName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        var managerName = await ArrangeUserAsync([doc.ProjectId], "Project.Manage", "Document.View");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marking = new MarkingSteps
        {
            Before = async (to, ct) =>
            {
                if (to == LastMonth)
                {
                    reached.TrySetResult();
                    await held.Task.WaitAsync(TimeSpan.FromSeconds(120), ct);
                }
            },
        };
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, marking, queue);
        using var first = await SignInAsync(app, baseApp, firstName);
        using var second = await SignInAsync(app, baseApp, secondName);
        using var manager = await SignInAsync(app, baseApp, managerName);
        try
        {
            var jobId = await PressAsync(baseApp, first, doc.ProjectId);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));

            var seen = await ReturnAsync(baseApp, manager, doc.ProjectId, r => r.GetProperty("percent").GetInt32() > 0);
            Assert.Equal("Running", seen.GetProperty("state").GetString());
            Assert.Equal(jobId, seen.GetProperty("jobId").GetString());
            Assert.InRange(seen.GetProperty("percent").GetInt32(), 1, 99);
            var message = seen.GetProperty("message").GetString();
            Assert.Contains("12", message, StringComparison.Ordinal);
            Assert.DoesNotContain("jobs.", message, StringComparison.Ordinal);
            Assert.DoesNotContain("2026", message, StringComparison.Ordinal);

            Assert.Equal(jobId, await PressAsync(baseApp, second, doc.ProjectId));
            Assert.Equal("Archived", (await ProjectAsync(doc.ProjectId)).Status);
            Assert.Equal(0, await MarksAsync(builder, doc));

            held.TrySetResult();
            await WaitActiveAsync(baseApp, doc.ProjectId);
            Assert.Equal(1, await MarksAsync(builder, doc));
            Assert.Equal(1, marking.Reached(LastMonth));
            await AssertProblemAsync(
                baseApp, first.PostAsJsonAsync(Url(doc.ProjectId), Press), HttpStatusCode.Conflict, "err.ECR-PRD-0409.unarchiveNotArchived");
            Assert.Equal(1, await CountAsync(
                $"SELECT COUNT(*) FROM itg.JobProgress WHERE CONCAT(JobId, N' ', TargetKey) LIKE N'%~project{doc.ProjectId}-unarchive%'"));
        }
        finally
        {
            held.TrySetResult();
            await ForgetReturnAsync(doc.ProjectId);
        }
    }

    /// <summary>
    /// The marking fails when most of it is done. Nothing of it stays: the project is in the archive, no number is marked, and the page says so with the
    /// reason. Pressing again starts a new return, and that one opens the project.
    /// </summary>
    /// <remarks>Mutations: commit the marks month by month; keep the failure away from the state; take the failed job for one that runs.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task A_return_that_fails_in_the_middle_leaves_the_project_in_the_archive_and_says_why()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await UnfinishedReturnAsync(builder);
        var userName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        var failing = true;
        var marking = new MarkingSteps
        {
            After = to => to == LastMonth && Volatile.Read(ref failing)
                ? throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid, "test",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.unarchiveWindowTooShort", ["minDate"] = "2031-01-01" })
                : Task.CompletedTask,
        };
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, marking);
        using var client = await SignInAsync(app, baseApp, userName);
        try
        {
            var jobId = await PressAsync(baseApp, client, doc.ProjectId);
            var seen = await ReturnAsync(baseApp, client, doc.ProjectId, r => r.GetProperty("state").GetString() == "Failed");
            Assert.Equal(jobId, seen.GetProperty("jobId").GetString());
            Assert.Contains("2031", seen.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Equal("Archived", (await ProjectAsync(doc.ProjectId)).Status);
            Assert.Equal(0, await MarksAsync(builder, doc));

            Volatile.Write(ref failing, false);
            _ = await PressAsync(baseApp, client, doc.ProjectId);
            await WaitActiveAsync(baseApp, doc.ProjectId);
            Assert.Equal(1, await MarksAsync(builder, doc));
        }
        finally
        {
            await ForgetReturnAsync(doc.ProjectId);
        }
    }

    /// <summary>
    /// The person stops the job while it marks the last month. Nothing stays, the page says that it was stopped, and pressing again opens the project.
    /// </summary>
    /// <remarks>Mutations: do not pass the token of the job to the marking; hide a stopped return from the state.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task A_return_that_is_stopped_in_the_middle_leaves_the_project_in_the_archive_and_can_be_pressed_again()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await UnfinishedReturnAsync(builder);
        var userName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marking = new MarkingSteps
        {
            Before = async (to, ct) =>
            {
                if (to == LastMonth)
                {
                    reached.TrySetResult();
                    await held.Task.WaitAsync(TimeSpan.FromSeconds(120), ct);
                }
            },
        };
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, marking);
        using var client = await SignInAsync(app, baseApp, userName);
        try
        {
            var jobId = await PressAsync(baseApp, client, doc.ProjectId);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using (var stop = await client.PostAsync(
                       new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}/cancel", UriKind.Relative), content: null))
            {
                Assert.True(stop.IsSuccessStatusCode, $"{stop.StatusCode}: {await stop.Content.ReadAsStringAsync()}\n{baseApp.ErrorsText}");
            }

            _ = await ReturnAsync(baseApp, client, doc.ProjectId, r => r.GetProperty("state").GetString() == "Cancelled");
            Assert.Equal("Archived", (await ProjectAsync(doc.ProjectId)).Status);
            Assert.Equal(0, await MarksAsync(builder, doc));

            held.TrySetResult();
            _ = await PressAsync(baseApp, client, doc.ProjectId);
            await WaitActiveAsync(baseApp, doc.ProjectId);
            Assert.Equal(1, await MarksAsync(builder, doc));
        }
        finally
        {
            held.TrySetResult();
            await ForgetReturnAsync(doc.ProjectId);
        }
    }

    /// <summary>A project of five documents is returned with as many commands as a project of one; each document gets its mark.</summary>
    /// <remarks>Mutation: mark document by document.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "H14")]
    public async Task The_commands_of_a_return_do_not_grow_with_the_documents_of_the_project()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        TestDocument[] projects =
        [
            await UnfinishedReturnAsync(builder), // the first one fills what the process keeps
            await UnfinishedReturnAsync(builder),
            await UnfinishedReturnAsync(builder, moreDocuments: 4),
        ];
        var userName = await ArrangeUserAsync(Array.ConvertAll(projects, p => p.ProjectId), "Project.Unarchive", "Project.Manage", "Document.View");
        var marking = new MarkingSteps();
        using var baseApp = new EcrApiFactory(sql);
        using var app = HotYearApp(baseApp, marking);
        using var client = await SignInAsync(app, baseApp, userName);
        try
        {
            List<int> commands = [];
            List<int> marks = [];
            foreach (var project in projects)
            {
                var jobId = await PressAsync(baseApp, client, project.ProjectId);
                await WaitActiveAsync(baseApp, project.ProjectId);
                await WaitEndAsync(baseApp, jobId);
                commands.Add(marking.CommandsOfLastReturn);
                marks.Add(await MarksAsync(builder, project));
            }

            Assert.Equal([1, 1, 5], marks);
            Assert.True(commands[1] > 0, "the commands of the return were not seen");
            Assert.True(commands[1] == commands[2], $"one document: {commands[1]} commands, five documents: {commands[2]}");
        }
        finally
        {
            foreach (var project in projects)
            {
                await ForgetReturnAsync(project.ProjectId);
            }
        }
    }

    private static object Press => new { reason = "again", windowOffsetDays = LongOffset };

    /// <summary>A project whose year is hot, with a typed and a collected number in each document, after a return that gave up before the marks.</summary>
    private async Task<TestDocument> UnfinishedReturnAsync(TestDocumentBuilder builder, int moreDocuments = 0)
    {
        var doc = await ArchivedDocumentAsync(builder);
        await using var db = builder.CreateContext();
        var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await TypedAndCollectedAsync(db, doc, author);
        for (var n = 0; n < moreDocuments; n++)
        {
            await AddTypedDocumentAsync(db, doc, author);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT itg.ArchiveTransferRequest (Year, Direction, ProjectId, RequestedBy, Reason, Status, CreatedAt, Attempts, Error)
            VALUES (2026, N'Restore', {doc.ProjectId}, {author}, N'test', N'Failed', SYSUTCDATETIME(), 3, N'TimeoutException');
            """);
        return doc;
    }

    /// <summary>One more document of the project with the first row of the table and a number a person typed there.</summary>
    private async Task AddTypedDocumentAsync(EcrDbContext db, TestDocument doc, int author)
    {
        var now = DateTime.UtcNow;
        var column = doc.ColumnDefIds[1];
        var first = doc.RowIds[0];
        var rowKey = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.Id == first).Select(r => r.RowKeyValue).SingleAsync();
        var document = new Document(doc.ProjectId, $"MORE{Guid.NewGuid():N}"[..16], author, now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(doc.PeriodKey, instanceId, document.Id, doc.TableDefId, now));
        db.TableRows.Add(new TableRow(doc.PeriodKey, rowId, instanceId, RowKey.Create(rowKey), 1, now));
        await db.SaveChangesAsync();
        db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, rowId, column), doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({now}, {doc.PeriodKey.Value}, {document.Id}, {rowId}, {rowKey}, {column}, NULL, N'5', {author}, N'UserEdit', 0, 0)
            """);
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> HotYearApp(
        EcrApiFactory baseApp, MarkingSteps marking, string queue = "Quartz")
    {
        var archived = Substitute.For<IArchivedYearCheck>();
        archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<int>>([]));
        return baseApp.WithWebHostBuilder(b => b.UseSetting("Jobs:Queue:Mode", queue).ConfigureTestServices(services =>
        {
            services.AddScoped(_ => archived);
            services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(marking));
            services.AddScoped(sp => marking.Around(
                ActivatorUtilities.CreateInstance<FieldMapConversionStore>(sp), sp.GetRequiredService<EcrDbContext>()));
        }));
    }

    /// <summary>Presses, and expects an answer that names the job while the return may still be held.</summary>
    private static async Task<string> PressAsync(EcrApiFactory app, HttpClient client, int projectId)
    {
        using var limit = new CancellationTokenSource(PressLimit);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync(Url(projectId), Press, limit.Token);
        }
        catch (OperationCanceledException)
        {
            throw new Xunit.Sdk.XunitException(
                $"the press got no answer in {PressLimit.TotalSeconds} s: the return runs inside the request\n{app.ErrorsText}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
            using var answer = JsonDocument.Parse(body);
            Assert.Equal("Returning", answer.RootElement.GetProperty("state").GetString());
            return answer.RootElement.GetProperty("jobId").GetString()!;
        }
    }

    /// <summary>The return as the page reads it, once it is what the test waits for.</summary>
    private static async Task<JsonElement> ReturnAsync(EcrApiFactory app, HttpClient client, int projectId, Func<JsonElement, bool> wanted)
    {
        var last = "nothing";
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync(Url(projectId));
            var state = await JsonAsync(app, response);
            last = state.GetRawText();
            if (state.TryGetProperty("return", out var running) && running.ValueKind == JsonValueKind.Object && wanted(running))
            {
                return running;
            }

            await Task.Delay(200);
        }

        throw new Xunit.Sdk.XunitException($"the state of the return did not come, last: {last}\n{app.ErrorsText}");
    }

    private async Task WaitActiveAsync(EcrApiFactory app, int projectId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((await ProjectAsync(projectId)).Status != "Active")
        {
            Assert.True(DateTime.UtcNow < deadline, $"project {projectId} was not opened\n{app.ErrorsText}");
            await Task.Delay(200);
        }
    }

    /// <summary>Waits until the job has ended well; read in the database, because only its author may ask for it.</summary>
    private async Task WaitEndAsync(EcrApiFactory app, string jobId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        while (true)
        {
            var state = await db.JobProgresses.AsNoTracking().Where(p => p.JobId == jobId).Select(p => p.State).SingleOrDefaultAsync();
            if (state == "Succeeded")
            {
                return;
            }

            Assert.True(state is "Queued" or "Running" && DateTime.UtcNow < deadline, $"{jobId}: {state}\n{app.ErrorsText}");
            await Task.Delay(100);
        }
    }

    private static async Task<int> MarksAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var column = doc.ColumnDefIds[1];
        return await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == column);
    }

    private Task ForgetReturnAsync(int projectId) => ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId = {projectId}");

    /// <summary>Stands around the marks of a returned year, and counts the commands of the context that sets them.</summary>
    private sealed class MarkingSteps : DbCommandInterceptor
    {
        private readonly ConcurrentDictionary<Guid, int> _commands = new();
        private readonly ConcurrentDictionary<int, int> _reached = new();
        private Guid _last;

        /// <summary>Before the marks of a range that ends with the given month.</summary>
        public Func<int, CancellationToken, Task>? Before { get; init; }

        /// <summary>After them, in the same transaction.</summary>
        public Func<int, Task>? After { get; init; }

        /// <summary>All commands of the scope that has returned the last project.</summary>
        public int CommandsOfLastReturn => _commands.GetValueOrDefault(_last);

        public int Reached(int to) => _reached.GetValueOrDefault(to);

        public IFieldMapConversionStore Around(FieldMapConversionStore real, EcrDbContext db)
        {
            var store = Substitute.For<IFieldMapConversionStore>();
            store.KeepHumanCellsOfReturnedMonthsAsync(
                    Arg.Any<int?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(call => MarkAsync(
                    real, db, call.ArgAt<int?>(0), call.ArgAt<int>(1), call.ArgAt<int>(2), call.ArgAt<DateTime>(3), call.ArgAt<CancellationToken>(4)));
            return store;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count(eventData);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(eventData);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private async Task MarkAsync(
            FieldMapConversionStore real, EcrDbContext db, int? projectId, int from, int to, DateTime at, CancellationToken ct)
        {
            _last = db.ContextId.InstanceId;
            _reached.AddOrUpdate(to, 1, (_, times) => times + 1);
            if (Before is { } before)
            {
                await before(to, ct);
            }

            await real.KeepHumanCellsOfReturnedMonthsAsync(projectId, from, to, at, ct);
            if (After is { } after)
            {
                await after(to);
            }
        }

        private void Count(CommandEventData eventData)
        {
            if (eventData.Context is { } context)
            {
                _commands.AddOrUpdate(context.ContextId.InstanceId, 1, (_, count) => count + 1);
            }
        }
    }
}
