using System.Diagnostics.Metrics;

namespace Ecr.Infrastructure.Observability;

/// <summary>
/// Metrics <c>FR-12.7</c> / <c>NFR-8.6.2</c> emitted from Infrastructure: job failures and
/// cache hit rates. The <c>Ecr</c> Meter is the same as in <c>EcrMetrics</c> (OpenTelemetry
/// subscribes by name).
/// </summary>
/// <remarks>
/// ⚠ A static Meter, not <c>IMeterFactory</c>: <c>Ecr.Worker</c> has no <c>EcrMetrics</c>,
/// and caches and job executors are created without DI too (direct <c>new</c> in tests). Tags are only
/// the job code, reason and cache name: no user or document identifiers.
/// </remarks>
public static class InfrastructureMetrics
{
    /// <summary>The Meter name — the same as <c>EcrMetrics.MeterName</c>.</summary>
    public const string MeterName = "Ecr";

    /// <summary>Counter of finally failed jobs (without retries).</summary>
    public const string JobFailed = "ecr.job.failed";

    /// <summary>Cache hits.</summary>
    public const string CacheHit = "ecr.cache.hit";

    /// <summary>Cache misses.</summary>
    public const string CacheMiss = "ecr.cache.miss";

    /// <summary>Template metadata cache — the value of the <c>cache</c> tag.</summary>
    public const string MetadataCacheName = "metadata";

    /// <summary>Access profile cache — the value of the <c>cache</c> tag.</summary>
    public const string AccessProfileCacheName = "access_profile";

    /// <summary>Profile cache reset failures (fail-closed mode enabled).</summary>
    public const string AccessProfileInvalidationFailures = "ecr.access_profile.invalidation_failures";

    /// <summary>Duration of an actual access profile build (not from the cache), seconds.</summary>
    public const string AccessProfileBuild = "ecr.access.profile.build";

    /// <summary>
    /// Duration of one background job execution by the worker, seconds (tags <c>job</c>, <c>outcome</c> = <c>ok</c>/<c>error</c>).
    /// ⚠ Not <c>ecr.job.duration</c> (that one covers only four HTTP actions in Api): here — every attempt of a queued job.
    /// </summary>
    public const string JobRunDuration = "ecr.job.run.duration";

    /// <summary>
    /// Job queue depth in the database (B5.10): a gauge, tags <c>lane</c> and <c>state</c>
    /// (<c>Queued</c>/<c>Running</c>) — both from fixed lists. The value is a CACHE
    /// updated by <c>JobQueueDepthSampler</c>; reading the gauge does not go to the database.
    /// </summary>
    public const string JobsQueueDepth = "ecr.jobs.queue_depth";

    private static readonly Meter Meter = new(MeterName);
    private static volatile IReadOnlyList<QueueDepthPoint> queueDepth = [];
    private static readonly ObservableGauge<long> QueueDepthGauge =
        Meter.CreateObservableGauge(JobsQueueDepth, ObserveQueueDepth, "{job}", "Задач у черзі в базі за лейном і станом");
    private static readonly Histogram<double> RunDuration =
        Meter.CreateHistogram<double>(JobRunDuration, "s", "Тривалість виконання задачі з черги");
    private static readonly Histogram<double> ProfileBuild =
        Meter.CreateHistogram<double>(AccessProfileBuild, "s", "Побудова AccessProfile");
    private static readonly Counter<long> InvalidationFailures =
        Meter.CreateCounter<long>(AccessProfileInvalidationFailures, "{failure}", "Збої скидання кешу профілів доступу");
    private static readonly Counter<long> Failed =
        Meter.CreateCounter<long>(JobFailed, "{job}", "Остаточно провалені фонові задачі");
    private static readonly Counter<long> Hits =
        Meter.CreateCounter<long>(CacheHit, "{lookup}", "Влучання в кеш");
    private static readonly Counter<long> Misses =
        Meter.CreateCounter<long>(CacheMiss, "{lookup}", "Промахи кешу");

    /// <summary>Puts a fresh queue depth snapshot into the <see cref="JobsQueueDepth"/> gauge cache.</summary>
    public static void PublishQueueDepth(IReadOnlyList<QueueDepthPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        queueDepth = points.ToArray();
        _ = QueueDepthGauge;
    }

    private static IEnumerable<Measurement<long>> ObserveQueueDepth()
        => queueDepth.Select(p => new Measurement<long>(
            p.Count,
            new KeyValuePair<string, object?>("lane", p.Lane),
            new KeyValuePair<string, object?>("state", p.State)));

    /// <summary>Records a finally failed job; <paramref name="reason"/> — <c>error</c>, <c>overtime</c>, <c>deferral_exhausted</c>.</summary>
    public static void RecordJobFailed(string? jobCode, string reason)
        => Failed.Add(
            1,
            new KeyValuePair<string, object?>("job", jobCode ?? "—"),
            new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Records the duration of a job attempt; <paramref name="outcome"/> — <c>ok</c> or <c>error</c>.</summary>
    public static void RecordJobRun(string? jobCode, string outcome, double seconds)
        => RunDuration.Record(
            seconds,
            new KeyValuePair<string, object?>("job", jobCode ?? "—"),
            new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Records the duration of an access profile build.</summary>
    public static void RecordAccessProfileBuild(double seconds) => ProfileBuild.Record(seconds);

    /// <summary>Records a profile cache reset failure.</summary>
    public static void RecordAccessProfileInvalidationFailure() => InvalidationFailures.Add(1);

    /// <summary>Records a hit (<paramref name="hit"/>) or a miss of the <paramref name="cache"/> cache.</summary>
    public static void RecordCache(string cache, bool hit)
    {
        var tag = new KeyValuePair<string, object?>("cache", cache);
        if (hit)
        {
            Hits.Add(1, tag);
        }
        else
        {
            Misses.Add(1, tag);
        }
    }
}
