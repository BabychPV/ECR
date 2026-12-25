using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-source-refresh-button-and-hold: a person asks for the newest values of the sources of a submitted sheet. The real queue and worker, a
/// source that answers when the test lets it.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-source-refresh")]
public sealed partial class SourceRefreshTests(SourceRefreshTests.OwnDatabase database, Xunit.Abstractions.ITestOutputHelper output)
    : IClassFixture<SourceRefreshTests.OwnDatabase>
{
    private const string Password = "Source-Refresh-1!";
    private const int PeriodKeyValue = 202601;
    private static readonly DateTime MonthStart = new(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(150);
    private readonly SqlServerFixture sql = database.Sql;

    /// <summary>A database of its own: jobs of other classes would be waited for here.</summary>
    public sealed class OwnDatabase : IAsyncLifetime
    {
        public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_srcrefresh");

        public Task InitializeAsync() => Sql.InitializeAsync();

        public Task DisposeAsync() => Sql.DisposeAsync();
    }

    /// <summary>The new value is in the submitted sheet, which stays submitted; approval waits from the press to the end and then works.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-2")]
    public async Task Approval_waits_until_the_newest_value_is_in_the_sheet(bool monthsInColumns)
    {
        var w = await WorldAsync(monthsInColumns);
        var source = new Source { Value = 7m };
        source.Hold();
        using var app = Host(source);
        using var approver = await SignInAsync(app, w.Approver);

        var started = await PostAsync(approver, w, HttpStatusCode.Accepted);
        Assert.False(started.GetProperty("joined").GetBoolean());
        await UntilAsync(() => Task.FromResult(source.Reads.Count == 1));

        var again = await PostAsync(approver, w, HttpStatusCode.Accepted);
        Assert.True(again.GetProperty("joined").GetBoolean());
        Assert.Equal(started.GetProperty("jobId").GetString(), again.GetProperty("jobId").GetString());
        using (var refused = await ApproveAsync(approver, w))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Contains("err.ECR-SUB-4221.sourceRefreshPending", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        await UntilAsync(async () => (await StateAsync(approver, w)) is { } s && s.GetProperty("state").GetString() == "Reading");
        Assert.Equal(w.SourceName, (await StateAsync(approver, w))!.Value.GetProperty("sources").GetString());
        await using var db = Context();
        Assert.Equal(5m, await NumberAsync(db, w));

        source.Release();
        await EndedAsync(db, w);

        Assert.Null(await StateAsync(approver, w));
        Assert.Equal(7m, await NumberAsync(db, w));
        Assert.Equal(1, await db.CellValues.CountAsync(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == w.Doc.RowIds[0] && c.ColumnDefId == w.ColumnId));
        Assert.Single(source.Reads);
        Assert.Equal(DocumentStatus.Submitted, await db.ApprovalStates.Where(a => a.DocumentId == w.Doc.DocumentId).Select(a => a.Status).SingleAsync());
        var line = Assert.Single(await db.ApprovalEvents.AsNoTracking()
            .Where(e => e.DocumentId == w.Doc.DocumentId && e.Reason == "refreshRequested=1").ToListAsync());
        Assert.Equal(await db.Users.Where(u => u.UserName == w.Approver).Select(u => (int?)u.Id).SingleAsync(), line.ByUserId);
        await UntilAsync(async () =>
        {
            using var approved = await ApproveAsync(approver, w);
            return approved.StatusCode == HttpStatusCode.NoContent;
        });
    }

    /// <summary>The source does not answer: the sheet keeps its value, the person learns which source it was, and approval is possible again.</summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Source_that_does_not_answer_opens_the_approval_and_is_named()
    {
        var w = await WorldAsync(monthsInColumns: false);
        using var app = Host(new Source { Refuses = true });
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await using var db = Context();
        await EndedAsync(db, w);

        var state = await StateAsync(approver, w);
        Assert.Equal(("Failed", w.SourceName), (state!.Value.GetProperty("state").GetString(), state.Value.GetProperty("sources").GetString()));
        Assert.Equal(5m, await NumberAsync(db, w));
        using var approved = await ApproveAsync(approver, w);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The process dies while the source is read: another one takes the jobs over when their lease has run out and brings the value; when they have
    /// killed it too often, they end as failed. Either way the sheet can be approved.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-2")]
    public async Task Process_that_dies_while_reading_leaves_a_sheet_that_can_be_approved(bool tooOften)
    {
        var w = await WorldAsync(monthsInColumns: false);
        await using var db = Context();
        var source = new Source { Value = 7m };
        source.Hold();
        using (var dying = Host(source))
        using (var client = await SignInAsync(dying, w.Approver))
        {
            await PostAsync(client, w, HttpStatusCode.Accepted);
            await UntilAsync(() => Task.FromResult(!source.Reads.IsEmpty));
        }

        // What a killed process leaves: running jobs that nobody runs, with a lease that is over.
        var reclaims = tooOften ? JobQueueLimits.MaxReclaims : 0;
        var refresh = FormattableString.Invariant($"ISourceRefreshJob~doc{w.Doc.DocumentId}-%");
        var collection = FormattableString.Invariant($"ICollectionJob~refresh-e{w.SourceId}-%");
        Assert.Equal(2, await db.Database.ExecuteSqlAsync($"""
            UPDATE itg.JobProgress
            SET [State] = 'Running', ClaimToken = NEWID(), LeaseUntil = DATEADD(SECOND, -5, SYSUTCDATETIME()), ReclaimCount = {reclaims}
            WHERE TargetKey LIKE {refresh} OR TargetKey LIKE {collection}
            """));

        source.Release();
        using var app = Host(source);
        using var approver = await SignInAsync(app, w.Approver);
        await UntilAsync(async () =>
        {
            using var approved = await ApproveAsync(approver, w);
            var text = await approved.Content.ReadAsStringAsync();

            // 422 - the refresh still holds the sheet. 409 with this key - the value of the source was written while this very request was being
            // decided: the server reads the state of the numbers when a request begins, so the next one is about the new number.
            var cameMeanwhile = approved.StatusCode == HttpStatusCode.Conflict
                && text.Contains("\"err.ECR-DOC-0409.changedSinceSeen\"", StringComparison.Ordinal);
            Assert.True(cameMeanwhile || approved.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.UnprocessableEntity, text);
            return approved.StatusCode == HttpStatusCode.NoContent;
        });
        Assert.Equal(tooOften ? 5m : 7m, await NumberAsync(db, w));
    }

    /// <summary>The source is read longer than allowed: the person learns it and the sheet can be approved, though the reading goes on.</summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Reading_longer_than_the_limit_opens_the_approval()
    {
        var w = await WorldAsync(monthsInColumns: false);
        var source = new Source { Value = 7m };
        source.Hold();
        using var app = Host(source);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await UntilAsync(() => Task.FromResult(!source.Reads.IsEmpty));
        await using var db = Context();
        var collection = FormattableString.Invariant($"ICollectionJob~refresh-e{w.SourceId}-%");
        async Task StartedAsync(int minutesAgo) => Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.JobProgress SET StartedAt = DATEADD(MINUTE, -{minutesAgo}, SYSUTCDATETIME()) WHERE [State] = 'Running' AND TargetKey LIKE {collection}"));

        await StartedAsync(28);
        await Task.Delay(TimeSpan.FromSeconds(8));
        using (var early = await ApproveAsync(approver, w))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
        }

        await StartedAsync(31);
        await EndedAsync(db, w);
        Assert.Equal(w.SourceName, (await StateAsync(approver, w))!.Value.GetProperty("sources").GetString());
        using var approved = await ApproveAsync(approver, w);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());

        // What comes later does not get into the approved sheet.
        source.Release();
        await UntilAsync(async () => !await db.JobProgresses.AsNoTracking().AnyAsync(j => j.State == "Queued" || j.State == "Running"));
        Assert.Equal(5m, await NumberAsync(db, w));
    }

    /// <summary>No worker runs at all: after the limit nobody waits for the refresh, neither the gate nor the line on the screen.</summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Refresh_that_nobody_runs_holds_only_until_the_limit()
    {
        var w = await WorldAsync(monthsInColumns: false);
        using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        using (var early = await ApproveAsync(approver, w))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
        }

        await using var db = Context();
        var refresh = FormattableString.Invariant($"ISourceRefreshJob~doc{w.Doc.DocumentId}-%");
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.JobProgress SET CreatedAt = DATEADD(MINUTE, -121, SYSUTCDATETIME()) WHERE TargetKey LIKE {refresh}"));

        Assert.Null(await StateAsync(approver, w));
        using var approved = await ApproveAsync(approver, w);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
        await db.JobProgresses.Where(j => j.DocumentId == w.Doc.DocumentId).ExecuteDeleteAsync();
    }

    /// <summary>
    /// The rows of the sheet are events of a source, or ask the source for a value of their own time window: the person presses the same button and
    /// sees the new numbers, or the name of the source that did not answer.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [Trait("AC", "AC-U")]
    public async Task Events_and_row_windows_come_by_the_same_button(bool events, bool refuses)
    {
        var w = await RowsWorldAsync(events);
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalDataSource>();
                services.AddSingleton<IExternalDataSource>(new RowsSource(w.SourceName, refuses));
            },
        };
        using var editor = await SignInAsync(app, w.Approver);
        await PostAsync(editor, w, HttpStatusCode.Accepted);
        await using var db = Context();
        await EndedAsync(db, w);

        var numbers = await (
                from r in db.TableRows.AsNoTracking()
                where r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == w.Doc.TableInstanceId && !r.IsDeleted
                join c in db.CellValues.AsNoTracking() on new { r.PeriodKeyValue, r.Id } equals new { c.PeriodKeyValue, Id = c.TableRowId }
                where c.ColumnDefId == w.ColumnId && c.ValueNumeric != null
                orderby c.ValueNumeric
                select c.ValueNumeric!.Value)
            .ToListAsync();
        var state = await StateAsync(editor, w);
        output.WriteLine($"{string.Join("; ", numbers)}; {state}");
        if (refuses)
        {
            Assert.Empty(numbers);
            Assert.Equal(("Failed", w.SourceName), (state!.Value.GetProperty("state").GetString(), state.Value.GetProperty("sources").GetString()));
        }
        else
        {
            Assert.Null(state);
            decimal[] expected = events ? [3m, 4m] : [8m];
            Assert.Equal(expected, numbers);
        }
    }

    /// <summary>Many people, several documents: the source is asked once for the month, and every document gets the value.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Many_presses_on_several_documents_read_the_source_once()
    {
        const int documents = 4;
        var w = await WorldAsync(monthsInColumns: false);
        var worlds = new List<World> { w };
        for (var n = 1; n < documents; n++)
        {
            worlds.Add(await AnotherDocumentAsync(w));
        }

        var source = new Source { Value = 7m };
        source.Hold();
        using var app = Host(source);
        using var approver = await SignInAsync(app, w.Approver);

        var presses = Task.WhenAll(
            from round in Enumerable.Range(0, 10) from world in worlds select PostAsync(approver, world, HttpStatusCode.Accepted));
        await Task.WhenAny(presses);
        if (presses.IsFaulted)
        {
            // "Database busy" is a warning of the server, not an error.
            output.WriteLine(string.Join("\n", app.ServerLog.Where(l => l.Contains("SqlException", StringComparison.Ordinal)).Append(app.ErrorsText)));
        }

        var answers = await presses;
        await using var db = Context();

        // Of presses in the very same moment one may still be queued behind the job that has just begun; its next step merges the two.
        Assert.InRange(answers.Select(a => a.GetProperty("jobId").GetString()).Distinct().Count(), documents, 2 * documents);
        await UntilAsync(() => Task.FromResult(!source.Reads.IsEmpty));
        source.Release();
        foreach (var world in worlds)
        {
            await EndedAsync(db, world);
            Assert.Equal(7m, await NumberAsync(db, world));
        }

        output.WriteLine($"presses {answers.Length}, reads {source.Reads.Count}");
        Assert.Single(source.Reads);

        // A press a moment later uses the same reading.
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await EndedAsync(db, w);
        Assert.Single(source.Reads);
    }

    /// <summary>Who may ask and when; every refusal names its reason.</summary>
    [Theory]
    [InlineData("reader", HttpStatusCode.Forbidden, "err.ECR-ACCS-0403.sourceRefreshNotParticipant")]
    [InlineData("stranger", HttpStatusCode.NotFound, "err.ECR-DOC-0404")]
    [InlineData("approved", HttpStatusCode.Conflict, "err.ECR-DOC-0409.sourceRefreshApproved")]
    [InlineData("closed", HttpStatusCode.Conflict, "err.ECR-DOC-0409.sourceRefreshPeriodNotOpen")]
    [InlineData("no source", HttpStatusCode.UnprocessableEntity, "err.ECR-DOC-0422.sourceRefreshNoSources")]
    [InlineData("editor", HttpStatusCode.Accepted, "jobId")]
    [Trait("AC", "AC-3")]
    public async Task Refusal_names_its_reason(string kind, HttpStatusCode status, string text)
    {
        var w = await WorldAsync(monthsInColumns: false);
        await using var db = Context();
        var user = kind switch
        {
            "reader" => await UserAsync(db, w.Doc.ProjectId, GrantLevel.Read),
            "stranger" => await UserAsync(db, projectId: null, GrantLevel.Read),
            "editor" => await UserAsync(db, w.Doc.ProjectId, GrantLevel.Write),
            _ => w.Approver,
        };
        switch (kind)
        {
            case "approved":
                await db.ApprovalStates.Where(a => a.DocumentId == w.Doc.DocumentId)
                    .ExecuteUpdateAsync(a => a.SetProperty(x => x.Status, DocumentStatus.Approved).SetProperty(x => x.ApprovedAt, DateTime.UtcNow));
                break;
            case "closed":
                foreach (var period in await db.Periods.Where(p => p.ProjectId == w.Doc.ProjectId).ToListAsync())
                {
                    period.TransitionTo(PeriodState.Closed, DateTime.UtcNow);
                }

                await db.SaveChangesAsync();
                break;
            case "no source":
                await db.EntityFieldMaps.Where(m => m.SourceEntityId == w.SourceId).ExecuteUpdateAsync(m => m.SetProperty(x => x.IsActive, false));
                break;
        }

        var source = new Source { Value = 7m };
        using var app = Host(source);
        using var client = await SignInAsync(app, user);
        using var response = await client.PostAsJsonAsync(Url(w), Body(w));
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Contains(text, body, StringComparison.Ordinal);
        if (kind == "editor")
        {
            await EndedAsync(db, w);
            return;
        }

        Assert.Empty(source.Reads);
        Assert.False(await db.ApprovalEvents.AnyAsync(e => e.DocumentId == w.Doc.DocumentId));
        if (kind != "stranger")
        {
            var option = await client.GetFromJsonAsync<JsonElement>(new Uri(
                FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/source-refresh?sheetDefId={w.Doc.SheetDefId}&periodKey={PeriodKeyValue}"),
                UriKind.Relative));
            Assert.Equal((false, text), (option.GetProperty("available").GetBoolean(), option.GetProperty("deniedKey").GetString()));
        }
    }

    // -- requests ---------------------------------------------------------

    private static Uri Url(World w) => new(FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/source-refresh"), UriKind.Relative);

    private static object Body(World w) => new { sheetDefId = w.Doc.SheetDefId, periodKey = PeriodKeyValue };

    private static async Task<JsonElement> PostAsync(HttpClient client, World w, HttpStatusCode expected)
    {
        using var response = await client.PostAsJsonAsync(Url(w), Body(w));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, World w)
        => client.PostAsJsonAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/approve"), UriKind.Relative),
            new { sheetDefId = w.Doc.SheetDefId, periodKey = PeriodKeyValue, approved = true, reason = (string?)null });

    private static async Task<JsonElement?> StateAsync(HttpClient client, World w)
    {
        var status = await client.GetFromJsonAsync<JsonElement>(new Uri(
            FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/calc-status?periodKey={PeriodKeyValue}"), UriKind.Relative));
        return status.TryGetProperty("sourceRefresh", out var state) && state.ValueKind == JsonValueKind.Object ? state.Clone() : null;
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    // -- waiting ----------------------------------------------------------

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        for (var until = DateTime.UtcNow + Deadline; !await OnceAsync();)
        {
            Assert.True(DateTime.UtcNow < until, "It did not happen in time.");
            await Task.Delay(200);
        }

        // Some questions move the time of a job that waits, straight in the table: such an update may meet the queue at work and be the one that
        // gives way. Nothing was changed then, so it is asked again.
        async Task<bool> OnceAsync()
        {
            try
            {
                return await done();
            }
            catch (SqlException e) when (e.Number == 1205)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Until neither the refresh nor a recalculation of the document waits or runs. The pauses before a failed reading of the source is tried
    /// again (30, 60 and 120 seconds) are left out.
    /// </summary>
    private static Task EndedAsync(EcrDbContext db, World w)
        => UntilAsync(async () =>
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE itg.JobProgress SET AvailableAt = SYSUTCDATETIME()
                WHERE [State] = 'Queued' AND [Message] LIKE '%jobs.retryScheduled%' AND AvailableAt > SYSUTCDATETIME()
                """);
            return !await db.JobProgresses.AsNoTracking()
                .AnyAsync(j => j.DocumentId == w.Doc.DocumentId && (j.State == "Queued" || j.State == "Running"));
        });

    // -- world ------------------------------------------------------------

    /// <param name="Doc">Document; its first row has a value of the source, 5.</param>
    /// <param name="ColumnId">Column of the value.</param>
    /// <param name="SourceId">Source.</param>
    /// <param name="SourceName">Its name.</param>
    /// <param name="Approver">Who approves.</param>
    private sealed record World(TestDocument Doc, int ColumnId, int SourceId, string SourceName, string Approver);

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    private EcrApiFactory Host(Source source) => new(sql)
    {
        Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
        ExtraServices = services =>
        {
            services.RemoveAll<ICollectionRunner>();
            services.AddScoped<ICollectionRunner>(sp => new Runner(source, sp.GetRequiredService<EcrDbContext>()));
        },
    };

    /// <param name="monthsInColumns">Whether the column is one of the twelve months.</param>
    /// <param name="bound">The cell is bound to the source (only with months in columns); otherwise a mapping writes it.</param>
    private async Task<World> WorldAsync(bool monthsInColumns, bool bound = false)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(
            PeriodKeyValue, columnCount: 2, rowCount: 1, layoutKind: monthsInColumns ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance,
            monthColumns: monthsInColumns ? 12 : 0);
        await using var db = Context();
        var column = monthsInColumns ? doc.MonthColumnDefIds[0] : doc.ColumnDefIds[1];
        var tag = Guid.NewGuid().ToString("N")[..8];
        var data = new DataSource(EcrCode.Create($"SrSrc{tag}"), Name("Source"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(data);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(data.Id, $"Meters {tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == PeriodKeyValue && r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        var map = EntityFieldMap.ToColumn(entity.Id, "Value", column);
        if (!bound)
        {
            map.SetMaterialization(row, AggregationKind.Sum);
        }

        db.EntityFieldMaps.Add(map);
        if (bound)
        {
            await db.SaveChangesAsync();
            var user = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            db.CellSourceBindings.Add(CellSourceBinding.Create(
                map.Id, doc.TableDefId, column, row, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth, allowManualOverride: true,
                user, DateTime.UtcNow));
        }

        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
        }

        await db.SaveChangesAsync();
        var world = new World(doc, column, entity.Id, $"Meters {tag}", await UserAsync(db, doc.ProjectId, GrantLevel.Approve));
        await SheetAsync(db, world);
        return world;
    }

    /// <summary>Another document of the same template and project, with the same row.</summary>
    private async Task<World> AnotherDocumentAsync(World w)
    {
        await using var db = Context();
        var template = await db.Documents.Where(d => d.Id == w.Doc.DocumentId).Select(d => d.TemplateId).SingleAsync();
        var document = new Document(w.Doc.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow, template);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        var like = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == PeriodKeyValue && r.Id == w.Doc.RowIds[0])
            .Select(r => new { r.RowKeyValue, r.RowDefId }).SingleAsync();
        db.TableInstances.Add(new TableInstance(w.Doc.PeriodKey, instance, document.Id, w.Doc.TableDefId, DateTime.UtcNow));
        db.TableRows.Add(new TableRow(w.Doc.PeriodKey, row, instance, RowKey.Create(like.RowKeyValue), 1, DateTime.UtcNow, like.RowDefId));
        await db.SaveChangesAsync();
        var world = w with { Doc = w.Doc with { DocumentId = document.Id, TableInstanceId = instance, RowIds = [row] } };
        await SheetAsync(db, world);
        return world;
    }

    /// <summary>An open sheet with dynamic rows: of the events of a source, or with a value of the time window of the row.</summary>
    private async Task<World> RowsWorldAsync(bool events)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic);
        await using var db = Context();
        var start = new ColumnDef(doc.TableDefId, EcrCode.Create("D_START"), Name("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(doc.TableDefId, EcrCode.Create("D_END"), Name("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        var tag = Guid.NewGuid().ToString("N")[..8];
        var data = new DataSource(EcrCode.Create($"SrRow{tag}"), Name("Source"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(data);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(data.Id, $"Flares {tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var columns = await db.ColumnDefs.Where(c => c.TableDefId == doc.TableDefId).ToDictionaryAsync(c => c.Id);
        var volume = columns[doc.ColumnDefIds[1]];
        if (events)
        {
            db.SourceEventMaps.Add(SourceEventMap.Create(
                entity.Id, doc.DocumentId, await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId),
                [
                    new(start, SourceEventMap.StartAttribute),
                    new(end, SourceEventMap.EndAttribute),
                    new(columns[doc.ColumnDefIds[0]], SourceEventMap.NameAttribute),
                    new(volume, "Volume"),
                ],
                SourceEventVolumeMode.EventAttribute));
        }
        else
        {
            var unit = await db.Units.AsNoTracking().Where(u => u.Code == "Sm3").Select(u => u.Id).SingleAsync();
            var map = RowWindowMap.Create(volume, start, end, null, RowWindowSummaryKind.Total, isStep: false, unit);
            db.RowWindowMaps.Add(map);
            await db.SaveChangesAsync();
            map.AddSource(null, entity.Id, "tag.total", await db.Units.AsNoTracking().Where(u => u.Code == "Sm3_per_h").Select(u => u.Id).SingleAsync());
            var row = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableRows.Add(new TableRow(doc.PeriodKey, row, doc.TableInstanceId, RowKey.Create("W1"), 1, DateTime.UtcNow));
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, row, start.Id), doc.TableDefId, new CellValueData { ValueDate = new DateTime(2026, 1, 20, 14, 0, 0) }));
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, row, end.Id), doc.TableDefId, new CellValueData { ValueDate = new DateTime(2026, 1, 20, 14, 30, 0) }));
        }

        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
        }

        await db.SaveChangesAsync();
        return new World(doc, volume.Id, entity.Id, $"Flares {tag}", await UserAsync(db, doc.ProjectId, GrantLevel.Approve));
    }

    private static async Task SheetAsync(EcrDbContext db, World w)
    {
        db.DocumentSheets.Add(new DocumentSheet(w.Doc.DocumentId, w.Doc.SheetDefId));
        db.CellValues.Add(new CellValue(
            new CellAddress(w.Doc.PeriodKey, w.Doc.RowIds[0], w.ColumnId), w.Doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, PeriodKeyValue);
        state.Submit(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private static async Task<string> UserAsync(EcrDbContext db, int? projectId, GrantLevel level)
    {
        var name = $"srf_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Role"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        if (projectId is { } project)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, project, level));
        }

        await db.SaveChangesAsync();
        return name;
    }

    private static Task<decimal?> NumberAsync(EcrDbContext db, World w)
        => db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == w.Doc.RowIds[0] && c.ColumnDefId == w.ColumnId)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync();

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>The source of a test: what it answers, when, and who asked.</summary>
    private sealed class Source
    {
        private TaskCompletionSource _open = Done();

        public ConcurrentQueue<int> Reads { get; } = new();

        public decimal Value { get; init; }

        public bool Refuses { get; init; }

        public Task Opened => _open.Task;

        public void Hold() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _open.TrySetResult();

        private static TaskCompletionSource Done()
        {
            var done = new TaskCompletionSource();
            done.SetResult();
            return done;
        }
    }

    /// <summary>A source of events and of values of a time window.</summary>
    private sealed class RowsSource(string code, bool refuses) : IExternalDataSource
    {
        private int _windows;

        public ExternalTransport Transport => ExternalTransport.PiWebApi;

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct) => throw new NotSupportedException();

        /// <summary>What the answer to a question for events waits for.</summary>
        public Func<SourceEventQuery, Task>? BeforeEvents { get; init; }

        public async Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
        {
            await (BeforeEvents?.Invoke(query) ?? Task.CompletedTask).WaitAsync(ct);
            SourceEvent[] events = [Event("E1", 9, 3m), Event("E2", 11, 4m)];
            return refuses ? throw Refusal() : new SourceEventResult([.. events.Where(e => e.StartUtc < query.ToUtc && e.StartUtc >= query.FromUtc)], false, null);
        }

        /// <summary>How many times a value of a time window was asked for.</summary>
        public int Windows => Volatile.Read(ref _windows);

        /// <summary>What the answer to a window waits for, by the number of the question.</summary>
        public Func<int, Task>? BeforeWindow { get; init; }

        public async Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
        {
            var number = Interlocked.Increment(ref _windows);
            await (BeforeWindow?.Invoke(number) ?? Task.CompletedTask).WaitAsync(ct);
            return refuses ? throw Refusal() : new WindowResult(28_800m, null, 4, 100m, WindowComputedBy.Local, [], null);
        }

        private static BusinessRuleException Refusal() => new(ErrorCodes.SourceUnavailable, "The source does not answer.");

        private SourceEvent Event(string id, int hour, decimal value)
        {
            var at = new DateTime(2026, 1, 28, hour, 0, 0, DateTimeKind.Utc);
            return new SourceEvent(
                id, code, "Event " + id, at, at.AddMinutes(30), at.AddMinutes(30), null, null,
                [new SourceEventAttribute("Volume", SourceEventAttributeScope.Event, value, null, null)]);
        }
    }

    /// <summary>The collection as the adapter does it: a run in the journal, points of the raw layer.</summary>
    private sealed class Runner(Source source, EcrDbContext db) : ICollectionRunner
    {
        public async Task<CollectionRunSummary> RunAsync(
            int sourceEntityId, DateTime fromUtc, DateTime toUtc, IJobProgress progress, CancellationToken ct)
        {
            source.Reads.Enqueue(sourceEntityId);
            var store = new CollectionStore(db, new SystemClock());
            var run = await store.StartRunAsync(sourceEntityId, fromUtc, toUtc, isCatchUp: false, null, ct);
            await source.Opened.WaitAsync(ct);
            if (source.Refuses)
            {
                await store.FinishRunAsync(run, "Degraded", 0, null, ct);
                return new CollectionRunSummary(fromUtc, 0, Degraded: true);
            }

            await store.UpsertRawPointsAsync(
                run, sourceEntityId, [new SourceDataPoint("Value", MonthStart.AddDays(10), source.Value, null, null, "Good")], ct);
            await store.FinishRunAsync(run, "Succeeded", 1, null, ct);
            return new CollectionRunSummary(fromUtc, 1);
        }
    }
}
