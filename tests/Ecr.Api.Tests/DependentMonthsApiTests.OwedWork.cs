using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A change is saved and its calculation is still owed: the process that ran it is gone, and the next one has not done it yet. Whoever submits
/// or approves the month then would keep the number of the old value.
/// </summary>
/// <remarks>The next process holds every calculation until the test has looked, so the moment does not depend on the speed of the machine.</remarks>
[Collection("SqlServer")]
public sealed partial class DependentMonthsOwedWorkTests(SqlServerFixture sql) : DependentMonthsTestsBase(sql)
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Month_is_neither_submitted_nor_approved_while_its_calculation_is_owed_after_a_restart(bool databaseQueue, bool approval)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        var sheet = s.ReaderSheet!.Value.Id;
        await ShowInReaderAsync(s).ConfigureAwait(true);
        var approverName = await AddApproverAsync(s).ConfigureAwait(true);
        await SettleFiftyAsync(s, databaseQueue, keepSubmitted: approval).ConfigureAwait(true);
        if (approval)
        {
            await SetStatusAsync(s, month: 3, DocumentStatus.Submitted, sheet).ConfigureAwait(true);
        }

        await KillWhileCalculatingAsync(s, databaseQueue).ConfigureAwait(true);

        var work = new OwedWork(s);
        using var app = Boot(work.Register, databaseQueue);
        try
        {
            using var client = await SignInAsync(app, approval ? approverName : s.Writer).ConfigureAwait(true);
            using var answer = approval
                ? await ApproveMarchAsync(client, s, sheet, await SeenAsync(client, s, sheet).ConfigureAwait(true)).ConfigureAwait(true)
                : await SubmitMarchAsync(client, s, sheet).ConfigureAwait(true);
            var text = $"database {databaseQueue}, approval {approval}: {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync().ConfigureAwait(true)}"
                + $"\nshown {string.Join(",", await ShownAsync(s, otherSheet: true).ConfigureAwait(true))}\n{await OpenWorkAsync(s).ConfigureAwait(true)}";

            Assert.True(await ShownAsync(s, otherSheet: true).ConfigureAwait(true) is [(March, 50m)], $"The new number is there already, so nothing is proven. {text}");
            Assert.False(answer.IsSuccessStatusCode, $"The month was taken with the number of the old value. {text}");
            Assert.True(text.Contains("ECR-SUB-4221", StringComparison.Ordinal), $"Refused, but not because a calculation is owed. {text}");
        }
        finally
        {
            work.Release.TrySetResult();
        }

        await UntilNothingIsOpenAsync(s).ConfigureAwait(true);
        var shown = await ReaderNumbersAsync(s).ConfigureAwait(true);
        var runs = work.Runs.ToArray();
        var done = $"database {databaseQueue}: {string.Join(" ", shown)}\n{string.Join('\n', runs.Select(r => r.ToString()))}\n{app.ErrorsText}";
        Assert.True(shown.Where(n => n.CopyId is null).ToArray() is [(_, 77m)], $"The next process has not calculated the change. {done}");

        // The sheet has a copy with a March of its own, which is opened by the submission: the same row and number there, once.
        Assert.True(shown.All(n => n.Value == 77m) && shown.DistinctBy(n => n.CopyId).Count() == shown.Count, $"A number is there twice. {done}");

        // In memory the recalculation of the document takes the place of the lost job of formulas; in the database the same job goes on.
        var expected = databaseQueue ? nameof(IFormulaRecalculationJob) : nameof(IRecalculationJob);
        var writers = runs.Where(r => r.Before == "50" && r.After == "77").ToArray();
        Assert.True(writers is [var only] && only.Kind == expected, $"77 was expected from one {expected}. {done}");
        Assert.True(runs.DistinctBy(r => (r.Kind, r.Payload)).Count() == runs.Length, $"The same work was done twice. {done}");

        if (!approval)
        {
            using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
            using var again = await SubmitMarchAsync(client, s, sheet).ConfigureAwait(true);
            Assert.True(
                again.IsSuccessStatusCode,
                $"With the new number the submission is refused too: {(int)again.StatusCode} {await again.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{done}");
        }
    }
}

public abstract partial class DependentMonthsTestsBase
{
    /// <summary>The reader shows 50, and nothing is left to do.</summary>
    private protected async Task SettleFiftyAsync(Scenario s, bool databaseQueue, bool keepSubmitted)
    {
        using (var app = Boot(databaseQueue: databaseQueue))
        {
            using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(false);
            _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 50m))).ConfigureAwait(false);
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, March).ConfigureAwait(false);
            await UntilNothingIsOpenAsync(s).ConfigureAwait(false);
            if (keepSubmitted)
            {
                await KeepSubmittedAsync(app, s, s.ReaderSheet!.Value.Id).ConfigureAwait(false);
            }
        }

        await CloseWhatIsDoneAsync(s).ConfigureAwait(false);

        Assert.Equal([(March, 50m)], await ShownAsync(s, otherSheet: true).ConfigureAwait(false));
    }

    /// <summary>
    /// A process saves 77 and is killed while the job of formulas runs. The test host can only stop in order, so the row of the job is put back
    /// to what it was while the job ran (its claim and lease with it), and what the stop has stored is taken away.
    /// </summary>
    private protected async Task KillWhileCalculatingAsync(Scenario s, bool databaseQueue)
    {
        var kept = $"##owed_{Guid.NewGuid():N}";
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        // The answers of one connection: the global temporary table lives as long as it does.
        async Task<int> RunAsync(string text)
        {
            await using var command = new SqlCommand(text, connection);
            command.Parameters.Add("@doc", SqlDbType.BigInt).Value = s.Doc.DocumentId;
            command.Parameters.Add("@named", SqlDbType.NVarChar, 100).Value = $"\"documentId\":{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)},";
            command.Parameters.Add("@gone", SqlDbType.NVarChar, 200).Value = JobProgressStore.InstanceIdOf(
                JobProgressStore.CurrentHostName, JobProgressStore.CurrentRole, Guid.NewGuid());
            return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var work = new StandingFormulas(s.Doc.DocumentId, Listens: true);
        using (var app = Boot(
                   services =>
                   {
                       services.AddSingleton(work);
                       services.AddScoped<IFormulaRecalculationJob, StandingFormulaJob>();
                   },
                   databaseQueue))
        {
            using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(false);
            _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 77m))).ConfigureAwait(false);
            await work.Started.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            Assert.True(
                await RunAsync($"SELECT * INTO {kept} FROM itg.JobProgress WHERE DocumentId = @doc AND [State] = 'Running'").ConfigureAwait(false) == 1,
                "One job should run while the process is killed.");
        }

        var back = await RunAsync(
            $"""
            UPDATE j SET [State] = o.[State], ClaimToken = o.ClaimToken, LeaseUntil = o.LeaseUntil, Attempt = o.Attempt, Error = o.Error,
                         ErrorCode = o.ErrorCode, HeartbeatAt = o.HeartbeatAt, UpdatedAt = o.UpdatedAt, InstanceId = @gone
              FROM itg.JobProgress AS j JOIN {kept} AS o ON o.JobId = j.JobId;
            """).ConfigureAwait(false);
        Assert.Equal(1, back);
        _ = await RunAsync(
            "UPDATE itg.RecalcOutbox SET DispatchedAt = SYSUTCDATETIME(), ClaimedUntil = NULL WHERE DispatchedAt IS NULL AND CHARINDEX(@named, PayloadJson) > 0")
            .ConfigureAwait(false);
        Assert.Equal([(March, 50m)], await ShownAsync(s, otherSheet: true).ConfigureAwait(false));
    }

    private protected static Task<HttpResponseMessage> SubmitMarchAsync(HttpClient client, Scenario s, int sheetDefId)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/submit", UriKind.Relative),
            new { sheetDefId, periodKey = March, acknowledgeWarnings = true });

    /// <summary>The numbers of March in the sheet that reads the changed value: of the sheet itself, and of its copies.</summary>
    private protected static async Task<List<(long? CopyId, decimal Value)>> ReaderNumbersAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var sheet = s.ReaderSheet!.Value.Id;
        var cells = await (
                from table in db.TableDefs.AsNoTracking()
                where table.SheetDefId == sheet
                join instance in db.TableInstances.AsNoTracking() on table.Id equals instance.TableDefId
                where instance.DocumentId == s.Doc.DocumentId && instance.PeriodKeyValue == March
                join row in db.TableRows.AsNoTracking()
                    on new { P = instance.PeriodKeyValue, I = instance.Id } equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
                join cell in db.CellValues.AsNoTracking()
                    on new { P = row.PeriodKeyValue, R = row.Id } equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
                where cell.ValueNumeric != null
                orderby instance.SheetCopyId
                select new { instance.SheetCopyId, Value = cell.ValueNumeric!.Value })
            .ToListAsync().ConfigureAwait(false);
        return [.. cells.Select(c => (c.SheetCopyId, c.Value))];
    }

    /// <summary>What the document still waits for, for the message of a red test.</summary>
    private protected static async Task<string> OpenWorkAsync(Scenario s)
    {
        var named = $"\"documentId\":{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)},";
        await using var db = s.Builder.CreateContext();
        var jobs = await db.JobProgresses.AsNoTracking().Where(j => j.DocumentId == s.Doc.DocumentId)
            .OrderBy(j => j.CreatedAt).ToListAsync().ConfigureAwait(false);
        var intents = await db.RecalcOutbox.AsNoTracking().Where(o => o.DispatchedAt == null && o.PayloadJson.Contains(named))
            .Select(o => o.Kind + " " + o.DedupKey).ToListAsync().ConfigureAwait(false);
        return $"jobs: {string.Join("; ", jobs.Select(j => $"{j.JobId} {j.State} attempt {j.Attempt} {j.Error}"))}\nwaiting: {string.Join("; ", intents)}";
    }

    /// <summary>One calculation of the next process.</summary>
    private protected sealed record OwedRun(string Kind, string Payload, string Before, string After, DateTime From, DateTime To);

    /// <summary>Holds the calculations of the next process until the test has looked, and writes down which one changed the number.</summary>
    private protected sealed class OwedWork(Scenario s)
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<OwedRun> Runs { get; } = new();

        public void Register(IServiceCollection services)
        {
            services.AddSingleton(this);
            services.AddScoped<FormulaRecalculationJob>();
            services.AddScoped<RecalculationJob>();
            services.AddScoped<IFormulaRecalculationJob, HeldFormulaJob>();
            services.AddScoped<IRecalculationJob, HeldRecalculationJob>();
        }

        public async Task RunAsync(string kind, IBackgroundJob job, object? payload, IJobProgress progress, CancellationToken ct)
        {
            await Release.Task.WaitAsync(ct).ConfigureAwait(false);
            var from = DateTime.UtcNow;
            var before = await NumberAsync().ConfigureAwait(false);
            await job.ExecuteAsync(payload, progress, ct).ConfigureAwait(false);

            // Only what has ended: a job that is deferred comes again. The host also does what other tests of the class have left.
            var after = await NumberAsync().ConfigureAwait(false);
            var text = payload as string ?? JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
            if (text.Contains($"\"documentId\":{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)},", StringComparison.Ordinal))
            {
                Runs.Enqueue(new OwedRun(kind, text, before, after, from, DateTime.UtcNow));
            }
        }

        private async Task<string> NumberAsync()
            => string.Join(",", (await ReaderNumbersAsync(s).ConfigureAwait(false)).Where(n => n.CopyId is null)
                .Select(n => n.Value.ToString("0.##", CultureInfo.InvariantCulture)));
    }

    private protected sealed class HeldFormulaJob(FormulaRecalculationJob job, OwedWork work) : IFormulaRecalculationJob
    {
        /// <inheritdoc />
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => work.RunAsync(nameof(IFormulaRecalculationJob), job, payload, progress, ct);
    }

    private protected sealed class HeldRecalculationJob(RecalculationJob job, OwedWork work) : IRecalculationJob
    {
        /// <inheritdoc />
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => work.RunAsync(nameof(IRecalculationJob), job, payload, progress, ct);
    }
}
