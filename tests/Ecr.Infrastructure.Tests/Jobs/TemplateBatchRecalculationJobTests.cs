// tests/Ecr.Infrastructure.Tests/Jobs/TemplateBatchRecalculationJobTests.cs
using System.Collections.Concurrent;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Template batch shell (integ-recalc-template-batch): chunking, per-document execution in its own scope, failure isolation,
/// time budget and the queue shape the schedule's ceiling relies on.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class TemplateBatchRecalculationJobTests
{
    private const int Year = 2026;

    private const string Parent = "IRecalculationJob~nightly-p7~x";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(200, 200, 4, new[] { 50, 50, 50, 50 })]
    [InlineData(900, 200, 4, new[] { 180, 180, 180, 180, 180 })]
    [InlineData(450, 200, 4, new[] { 112, 112, 113, 113 })]
    [InlineData(3, 200, 4, new[] { 1, 1, 1 })]
    [InlineData(10, 200, 1, new[] { 10 })]
    [InlineData(401, 200, 1, new[] { 133, 134, 134 })]
    public void Chunks_keep_the_order_respect_the_size_and_spread_over_the_ceiling(int n, int size, int spread, int[] lengths)
    {
        long[] documents = [.. Enumerable.Range(1, n).Select(i => (long)i)];

        var chunks = TemplateBatchPlan.Chunks(documents, size, spread);

        Assert.Equal(lengths, chunks.Select(c => c.Count));
        Assert.Equal(documents, chunks.SelectMany(c => c));
        Assert.All(chunks, c => Assert.InRange(c.Count, 1, size));
    }

    [Fact]
    public async Task A_planned_batch_splits_into_chunks_of_the_same_schedule_and_runs_nothing_itself()
    {
        var world = new World(new TemplateBatchOptions { Size = 200, Spread = 4 });

        await world.Job.ExecuteAsync(Batch(1, 2, 3, 4, 5, 6, 7, 8, 9, 10), new Progress(), CancellationToken.None);

        Assert.Empty(world.Runs);
        Assert.Empty(world.Fallbacks);
        Assert.Equal([[1, 2], [3, 4], [5, 6, 7], [8, 9, 10]], world.Chunks.Select(c => c.Request.DocumentIds.ToArray()));
        Assert.All(world.Chunks, c =>
        {
            Assert.False(c.Request.Split);
            Assert.Equal(Parent, c.Request.FanOutParentJobId);
            Assert.Equal(TemplateBatchPlan.TargetOf(c.Request), c.Target);
            Assert.Null(c.CreatedBy);
        });
        Assert.Equal(4, world.Chunks.Select(c => c.Target).Distinct().Count());
    }

    [Fact]
    public async Task A_chunk_runs_every_document_alone_in_its_own_scope_with_the_per_document_request()
    {
        var world = new World(new TemplateBatchOptions { Spread = 4 });
        var progress = new Progress();

        await world.Job.ExecuteAsync(Batch(11, 12, 13) with { Split = false }, progress, CancellationToken.None);

        Assert.Equal([11L, 12L, 13L], world.Runs.Select(r => r.Request.DocumentId));
        Assert.All(world.Runs, r =>
        {
            Assert.Equal(Year, r.Request.Year);
            Assert.True(r.Request.Nightly);
            Assert.Null(r.Request.TriggeredByUserId);
            Assert.Equal(Parent, r.Request.FanOutParentJobId);
        });
        Assert.Equal(3, world.Runs.Select(r => r.Instance).Distinct().Count());
        Assert.Empty(world.Chunks);
        Assert.Empty(world.Fallbacks);
        Assert.Equal(100, progress.Last);
    }

    [Fact]
    public async Task A_failing_document_retries_alone_then_falls_back_to_its_own_job_and_the_rest_still_runs()
    {
        var world = new World(new TemplateBatchOptions { RetryAloneMax = 1 });
        world.Fail[22] = int.MaxValue;
        world.Fail[23] = 1;

        await world.Job.ExecuteAsync(Batch(21, 22, 23, 24) with { Split = false }, new Progress(), CancellationToken.None);

        Assert.Equal([21L, 22L, 22L, 23L, 23L, 24L], world.Runs.Select(r => r.Request.DocumentId));
        var fallback = Assert.Single(world.Fallbacks);
        Assert.Equal(RecalculationJob.NightlyTargetOf(22, Year), fallback.Target);
        Assert.Equal(22, fallback.Request.DocumentId);
        Assert.Equal(Year, fallback.Request.Year);
        Assert.Equal(Parent, fallback.Request.FanOutParentJobId);
        Assert.Null(fallback.CreatedBy);
    }

    [Fact]
    public async Task A_busy_document_lock_hands_the_document_to_its_own_job_without_a_retry()
    {
        var world = new World(new TemplateBatchOptions { RetryAloneMax = 3 });
        world.Defer.Add(32);

        await world.Job.ExecuteAsync(Batch(31, 32, 33) with { Split = false }, new Progress(), CancellationToken.None);

        Assert.Equal([31L, 32L, 33L], world.Runs.Select(r => r.Request.DocumentId));
        Assert.Equal(32, Assert.Single(world.Fallbacks).Request.DocumentId);
    }

    [Fact]
    public async Task The_time_budget_hands_the_rest_over_to_a_continuation_chunk()
    {
        var world = new World(new TemplateBatchOptions { TimeBudget = TimeSpan.FromMinutes(10) })
        {
            PerDocument = TimeSpan.FromMinutes(6),
        };

        await world.Job.ExecuteAsync(Batch(41, 42, 43, 44, 45) with { Split = false }, new Progress(), CancellationToken.None);

        Assert.Equal([41L, 42L], world.Runs.Select(r => r.Request.DocumentId));
        var rest = Assert.Single(world.Chunks);
        Assert.Equal([43L, 44L, 45L], rest.Request.DocumentIds);
        Assert.False(rest.Request.Split);
        Assert.Equal(Parent, rest.Request.FanOutParentJobId);
        Assert.Empty(world.Fallbacks);
    }

    [Fact]
    public async Task Cancellation_is_not_a_document_failure()
    {
        var world = new World(new TemplateBatchOptions());
        world.Cancel.Add(52);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            world.Job.ExecuteAsync(Batch(51, 52, 53) with { Split = false }, new Progress(), CancellationToken.None));

        Assert.Equal([51L, 52L], world.Runs.Select(r => r.Request.DocumentId));
        Assert.Empty(world.Fallbacks);
    }

    [Fact]
    public async Task The_queue_payload_carries_the_schedule_parent_top_level_and_parses_back()
    {
        var batch = Batch(61, 62) with { Split = false };
        var json = JsonSerializer.Serialize(batch, WebJson);

        // The persisted column FanOutParentJobId is JSON_VALUE(Payload, '$.fanOutParentJobId'): the D-561 ceiling and the
        // cancellation of the schedule see the batch only through it.
        Assert.Equal(Parent, JsonDocument.Parse(json).RootElement.GetProperty("fanOutParentJobId").GetString());

        var world = new World(new TemplateBatchOptions());
        await world.Job.ExecuteAsync(json, new Progress(), CancellationToken.None);
        Assert.Equal([61L, 62L], world.Runs.Select(r => r.Request.DocumentId));
    }

    [Fact]
    public void The_batch_runs_in_the_recalc_lane_and_the_settings_follow_the_schedule_ceiling()
    {
        Assert.Equal(JobLanes.Recalc, JobLaneMap.Of<ITemplateBatchRecalculationJob>());

        var defaults = TemplateBatchOptions.From(new ConfigurationBuilder().Build());
        Assert.Equal((200, 4, TimeSpan.FromMinutes(10), 1), (defaults.Size, defaults.Spread, defaults.TimeBudget, defaults.RetryAloneMax));

        var configured = TemplateBatchOptions.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jobs:Recalculation:FanOutMaxConcurrency"] = "6",
                ["Jobs:Recalculation:TemplateBatch:Size"] = "150",
                ["Jobs:Recalculation:TemplateBatch:TimeBudget"] = "00:05:00",
                ["Jobs:Recalculation:TemplateBatch:RetryAloneMax"] = "-1",
            })
            .Build());
        Assert.Equal((150, 6, TimeSpan.FromMinutes(5), 1), (configured.Size, configured.Spread, configured.TimeBudget, configured.RetryAloneMax));
    }

    /// <summary>
    /// Review L #1412 (MED): on the DB queue every document scope carries THIS job's claim (the per-document job takes the
    /// chain/park path), and a chain step of a document continues the BATCH row with the cursor: the next execution resumes
    /// that document from its step payload, then goes on with the next documents.
    /// </summary>
    [Fact]
    public async Task On_the_queue_a_document_step_continues_the_batch_row_with_a_cursor_and_the_documents_carry_the_claim()
    {
        var claim = new JobClaimToken("ITemplateBatchRecalculationJob~x", Guid.NewGuid());
        var world = new World(new TemplateBatchOptions(), claim);
        var stepTwo = JsonSerializer.Serialize(
            new RecalculationRequest(7, 72, PeriodKey: null, TriggeredByUserId: null, FanOutParentJobId: Parent, Year: Year,
                Nightly: true, ChainAfter: 202601), WebJson);
        world.Steps[72] = new Queue<string>([stepTwo]);

        var continued = await Assert.ThrowsAsync<JobContinuedException>(() =>
            world.Job.ExecuteAsync(Batch(71, 72, 73) with { Split = false }, new Progress(), CancellationToken.None));

        Assert.Equal(202601, continued.SettleThrough);
        var cursor = JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>(continued.PayloadJson, WebJson)!;
        Assert.Equal((1, stepTwo), (cursor.Next, cursor.Step));
        Assert.Equal([71L, 72L], world.Runs.Select(r => r.Request.DocumentId));
        Assert.All(world.Runs, r => Assert.Equal(claim, r.Claim));
        await world.Queue.Received(1).UnparkAsync(claim, Arg.Any<CancellationToken>());

        // Next execution of the same row: document 72 resumes from its step (not from its request), then 73; 71 not again.
        world.Runs.Clear();
        await world.Job.ExecuteAsync(continued.PayloadJson, new Progress(), CancellationToken.None);

        Assert.Equal([(72L, true), (73L, false)], world.Runs.Select(r => (r.Request.DocumentId, r.FromStep)));
        Assert.Equal(202601, world.Runs.First().Request.ChainAfter);
        Assert.Empty(world.Chunks);
        Assert.Empty(world.Fallbacks);
    }

    /// <summary>Review L #1412 (LOW): on the queue the time budget continues THIS row with the cursor, not a new chunk.</summary>
    [Fact]
    public async Task On_the_queue_the_time_budget_continues_the_row_with_the_cursor_instead_of_a_new_chunk()
    {
        var world = new World(
            new TemplateBatchOptions { TimeBudget = TimeSpan.FromMinutes(10) }, new JobClaimToken("batch", Guid.NewGuid()))
        {
            PerDocument = TimeSpan.FromMinutes(6),
        };

        var continued = await Assert.ThrowsAsync<JobContinuedException>(() =>
            world.Job.ExecuteAsync(Batch(81, 82, 83, 84) with { Split = false }, new Progress(), CancellationToken.None));

        var cursor = JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>(continued.PayloadJson, WebJson)!;
        Assert.Equal((2, (string?)null), (cursor.Next, cursor.Step));
        Assert.Equal([81L, 82L], world.Runs.Select(r => r.Request.DocumentId));
        Assert.Empty(world.Chunks);
    }

    /// <summary>
    /// Work a document hands to "after its row settles" (purge outside the lock) reaches THIS job's after-settle list, which
    /// JobWorker runs after it settles the batch row; the document scope stays alive until then.
    /// </summary>
    [Fact]
    public async Task After_settle_work_of_a_document_runs_after_the_batch_row_settles()
    {
        var world = new World(new TemplateBatchOptions(), new JobClaimToken("batch", Guid.NewGuid()));
        world.AfterSettle.Add(91);

        await world.Job.ExecuteAsync(Batch(91, 92) with { Split = false }, new Progress(), CancellationToken.None);

        Assert.Empty(world.AfterSettleRan);
        foreach (var work in world.Lease.TakeAfterSettle())
        {
            await work(CancellationToken.None);
        }

        Assert.Equal([91L], world.AfterSettleRan);
    }

    private static TemplateBatchRecalculationRequest Batch(params long[] documents)
        => new(
            7,
            501,
            Year,
            TemplateBatchModes.Nightly,
            new RecalculationRequest(7, 0, PeriodKey: null, TriggeredByUserId: null, FanOutParentJobId: Parent, Year: Year, Nightly: true),
            documents,
            Parent);

    private sealed record Run(RecalculationRequest Request, object Instance, JobClaimToken? Claim = null, bool FromStep = false);

    private sealed record ChunkCall(string Target, TemplateBatchRecalculationRequest Request, int? CreatedBy);

    private sealed record FallbackCall(string Target, RecalculationRequest Request, int? CreatedBy);

    /// <summary>Queue and per-document job fakes around the real shell.</summary>
    private sealed class World
    {
        public World(TemplateBatchOptions options, JobClaimToken? claim = null)
        {
            var scheduler = Substitute.For<IBackgroundJobScheduler>();
            scheduler.EnqueueCoalescedAsync<ITemplateBatchRecalculationJob>(
                    Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns(ci =>
                {
                    Chunks.Add(new ChunkCall(
                        ci.ArgAt<string>(0), Assert.IsType<TemplateBatchRecalculationRequest>(ci.ArgAt<object?>(1)), ci.ArgAt<int?>(3)));
                    return Task.FromResult("chunk");
                });
            scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
                    Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns(ci =>
                {
                    Fallbacks.Add(new FallbackCall(
                        ci.ArgAt<string>(0), Assert.IsType<RecalculationRequest>(ci.ArgAt<object?>(1)), ci.ArgAt<int?>(3)));
                    return Task.FromResult("doc");
                });

            var services = new ServiceCollection();
            services.AddScoped<JobLeaseContext>();
            services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
            services.AddScoped<IRecalculationJob>(sp => new FakeDocumentJob(this, sp.GetRequiredService<IJobLeaseContext>()));
            if (claim is not null)
            {
                Lease.Bind(claim);
                Queue.SupportsContinuation.Returns(true);
            }

            Job = new TemplateBatchRecalculationJob(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), scheduler, options, Clock,
                lease: Lease, queue: Queue);
        }

        /// <summary>Lease of the batch job itself (bound when the world has a claim), as JobWorker binds it.</summary>
        public JobLeaseContext Lease { get; } = new();

        public IJobQueue Queue { get; } = Substitute.For<IJobQueue>();

        /// <summary>Per document: the next chain step it throws (payload), as a per-document job in chain mode does.</summary>
        public Dictionary<long, Queue<string>> Steps { get; } = [];

        /// <summary>Documents that hand "after settle" work to their lease (purge of superseded runs).</summary>
        public HashSet<long> AfterSettle { get; } = [];

        public List<long> AfterSettleRan { get; } = [];

        public TestClock Clock { get; } = new(new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc));

        public TemplateBatchRecalculationJob Job { get; }

        public TimeSpan PerDocument { get; init; } = TimeSpan.FromSeconds(1);

        public ConcurrentQueue<Run> Runs { get; } = new();

        public List<ChunkCall> Chunks { get; } = [];

        public List<FallbackCall> Fallbacks { get; } = [];

        public Dictionary<long, int> Fail { get; } = [];

        public HashSet<long> Defer { get; } = [];

        public HashSet<long> Cancel { get; } = [];
    }

    private sealed class FakeDocumentJob(World world, IJobLeaseContext lease) : IRecalculationJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            var request = payload is string json
                ? JsonSerializer.Deserialize<RecalculationRequest>(json, WebJson)!
                : Assert.IsType<RecalculationRequest>(payload);
            world.Runs.Enqueue(new Run(request, this, lease.Current, payload is string));
            world.Clock.Advance(world.PerDocument);

            if (world.AfterSettle.Contains(request.DocumentId))
            {
                Assert.True(lease.TryRunAfterSettle(_ =>
                {
                    world.AfterSettleRan.Add(request.DocumentId);
                    return Task.CompletedTask;
                }));
            }

            if (world.Steps.TryGetValue(request.DocumentId, out var steps) && steps.Count > 0)
            {
                throw new JobContinuedException(steps.Dequeue(), TimeSpan.Zero, 202600 + steps.Count + 1);
            }

            if (world.Cancel.Contains(request.DocumentId))
            {
                throw new OperationCanceledException();
            }

            if (world.Defer.Contains(request.DocumentId))
            {
                throw new JobDeferredException(TimeSpan.FromSeconds(30), "document lock busy");
            }

            if (world.Fail.TryGetValue(request.DocumentId, out var left) && left > 0)
            {
                world.Fail[request.DocumentId] = left - 1;
                throw new InvalidOperationException("document failed");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Progress : IJobProgress
    {
        public int Last { get; private set; }

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            Last = percent;
            return Task.CompletedTask;
        }
    }
}
