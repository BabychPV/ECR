using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>WebId cache and batched reading of <c>streamsets/recorded</c> (performance audit P7).</summary>
/// <remarks>
/// Was: for every interval × attribute pair — <c>GET attributes?path=</c> and
/// <c>GET streams/{webId}/recorded</c>, sequentially. Catching up 30 days
/// hourly on 20 attributes — ~14,400 requests, half of which looked up the
/// same WebId. Now: the WebId is looked up once per instance (i.e. per run —
/// the adapter lives in the DI scope of a single run), the points of all attributes of one
/// interval — in a single <c>streamsets/recorded</c>.
/// </remarks>
public sealed partial class PiWebApiDataSource
{
    /// <summary>How many WebIds in one <c>streamsets/recorded</c>.</summary>
    /// <remarks>
    /// ⚠ A judgement, not a vendor reference: fifty attributes at the ceiling of
    /// <see cref="CollectionRunner.MaxPointsPerRequest"/> — up to 250,000 points in
    /// the response, i.e. tens of megabytes of JSON. A bigger batch gives no gain in
    /// the number of requests for a typical entity (up to 20–30 mappings), while the response
    /// and the load on AF in the worst case grow linearly.
    /// </remarks>
    public const int MaxStreamsPerRequest = 50;

    /// <summary>Ceiling of the length of the <c>webId=…</c> parameters of one request, in characters.</summary>
    /// <remarks>
    /// ⚠ An attribute WebID 2.0 is usually 40–100 characters, but the "path"
    /// format can be longer. Two thousand is the smallest common URL limit in intermediate
    /// proxies (and the typical IIS <c>maxQueryString</c> — 2048); the HTTP.sys limits of
    /// PI Web API itself are larger. A batch is cut by whichever comes first: 50 WebIds
    /// or 2000 characters.
    /// </remarks>
    public const int MaxWebIdQueryLength = 2_000;

    /// <summary>WebId of an attribute, its default unit, or the refusal "no such path".</summary>
    /// <param name="WebId">WebId; empty — a response without a WebId.</param>
    /// <param name="DefaultUnits"><c>DefaultUnitsName</c> of the attribute.</param>
    /// <param name="NotFound">A <c>404</c> response — the same refusal a direct request would throw.</param>
    private sealed record AttributeRef(string? WebId, string? DefaultUnits, BusinessRuleException? NotFound);

    /// <summary>Found WebIds: key — source and path, value — the lookup (including one still in progress).</summary>
    /// <remarks>
    /// ⚠ A TASK is stored, not the result: parallel reads of the same
    /// path wait for one lookup rather than each sending its own.
    /// <see cref="Lazy{T}"/> — because <c>GetOrAdd</c> under a race may call
    /// the factory twice, and without the wrapper two parallel reads would send two
    /// lookups.
    /// </remarks>
    private readonly ConcurrentDictionary<(int DataSourceId, string Path), Lazy<Task<AttributeRef>>> webIds = new();

    /// <summary>WebId of an attribute — from the cache or by a single <c>attributes?path=</c>.</summary>
    /// <remarks>
    /// ⛔ Only the source's ANSWERS about a path stay in the cache: found, without a WebId
    /// or <c>404</c>. Any other failure (5xx, timeout, authentication,
    /// cancellation) is removed from the cache: otherwise a moment of unavailability
    /// would turn into "the attribute does not exist" until the end of the run.
    /// </remarks>
    private async Task<AttributeRef> AttributeAsync(DataSource source, string path, CancellationToken ct)
    {
        var key = (source.Id, path);
        var lookup = webIds.GetOrAdd(key, _ => new Lazy<Task<AttributeRef>>(() => LookupAsync(source, path, ct)));

        try
        {
            return await lookup.Value.ConfigureAwait(false);
        }
        catch
        {
            webIds.TryRemove(new KeyValuePair<(int, string), Lazy<Task<AttributeRef>>>(key, lookup));
            throw;
        }
    }

    private async Task<AttributeRef> LookupAsync(DataSource source, string path, CancellationToken ct)
    {
        try
        {
            using var attribute = await GetAsync(
                source, $"attributes?path={Uri.EscapeDataString(path)}", ct)
                .ConfigureAwait(false);

            return new AttributeRef(
                Text(attribute.RootElement, "WebId"), Text(attribute.RootElement, "DefaultUnitsName"), null);
        }
        catch (BusinessRuleException ex) when (IsNotFound(ex))
        {
            return new AttributeRef(null, null, ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Requests with identical bounds (the first page of an interval is the same for all
    /// attributes) go in a single <c>streamsets/recorded</c> per batch;
    /// tails beyond the ceiling each have their own cursor and therefore mostly go
    /// as a batch of one. The batches of one call go sequentially: parallelism
    /// is set by the collector (<c>ext.DataSource.MaxParallel</c>, <c>CollectionRunner.ParallelReadsOf</c>),
    /// and a second level here would multiply it.
    /// <para>
    /// ⚠ Whether <c>maxCount</c> in <c>streamsets/recorded</c> is a ceiling per
    /// stream or for the response as a whole is not documented in the repository and is not
    /// verified on live PI. The code is correct under both: stream truncation
    /// is determined as for <c>streams/{webId}/recorded</c> (the stream returned exactly
    /// the ceiling), and a batch whose sum of points reached the ceiling is re-read
    /// per stream (see <see cref="ReadChunkAsync"/>).
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<BatchReadItem>> ReadBatchAsync(
        DataSource source, IReadOnlyList<CollectionRequest> requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(requests);

        var items = new BatchReadItem?[requests.Count];
        var resolved = new List<(int Index, AttributeRef Attribute)>();

        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];

            if (request.Kind != SourceQueryKind.Raw)
            {
                items[i] = new BatchReadItem(null, IExternalDataSource.QueryKindNotSupported(request.Kind, Transport));
                continue;
            }

            try
            {
                var attribute = await AttributeAsync(source, request.SourcePath, ct).ConfigureAwait(false);

                if (attribute.NotFound is { } missing)
                {
                    items[i] = new BatchReadItem(null, missing);
                }
                else if (string.IsNullOrWhiteSpace(attribute.WebId))
                {
                    items[i] = new BatchReadItem(Unresolved(request), null);
                }
                else
                {
                    resolved.Add((i, attribute));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                items[i] = new BatchReadItem(null, ex);
            }
        }

        foreach (var chunk in Chunks(requests, resolved))
        {
            await ReadChunkAsync(source, requests, chunk, items, ct).ConfigureAwait(false);
        }

        return [.. items.Select(item => item ?? throw new InvalidOperationException("Запит пакета лишився без відповіді."))];
    }

    /// <summary>Batches: identical bounds and ceiling, no more than 50 WebIds and 2000 characters.</summary>
    private static IEnumerable<List<(int Index, AttributeRef Attribute)>> Chunks(
        IReadOnlyList<CollectionRequest> requests, List<(int Index, AttributeRef Attribute)> resolved)
    {
        foreach (var group in resolved.GroupBy(r =>
                     (requests[r.Index].FromUtc, requests[r.Index].ToUtc, requests[r.Index].MaxPoints)))
        {
            var chunk = new List<(int Index, AttributeRef Attribute)>();
            var webIdsInChunk = new HashSet<string>(StringComparer.Ordinal);
            var length = 0;

            foreach (var entry in group)
            {
                var webId = entry.Attribute.WebId!;
                var cost = WebIdParameter(webId).Length;

                // The same WebId a second time (two mappings of one attribute) takes no space in the
                // URL — it goes as a single parameter.
                if (!webIdsInChunk.Contains(webId)
                    && webIdsInChunk.Count > 0
                    && (webIdsInChunk.Count >= MaxStreamsPerRequest || length + cost > MaxWebIdQueryLength))
                {
                    yield return chunk;
                    chunk = [];
                    webIdsInChunk.Clear();
                    length = 0;
                }

                if (webIdsInChunk.Add(webId))
                {
                    length += cost;
                }

                chunk.Add(entry);
            }

            yield return chunk;
        }
    }

    private static string WebIdParameter(string webId) => $"webId={Uri.EscapeDataString(webId)}&";

    /// <summary>One <c>streamsets/recorded</c> per batch; a request failure is a failure of each of its attributes.</summary>
    private async Task ReadChunkAsync(
        DataSource source,
        IReadOnlyList<CollectionRequest> requests,
        List<(int Index, AttributeRef Attribute)> chunk,
        BatchReadItem?[] items,
        CancellationToken ct)
    {
        var first = requests[chunk[0].Index];
        var query = new StringBuilder("streamsets/recorded?");

        foreach (var webId in chunk.Select(c => c.Attribute.WebId!).Distinct(StringComparer.Ordinal))
        {
            query.Append(WebIdParameter(webId));
        }

        query.Append("startTime=").Append(Iso(first.FromUtc))
            .Append("&endTime=").Append(Iso(first.ToUtc))
            .Append("&maxCount=").Append(first.MaxPoints.ToString(CultureInfo.InvariantCulture));

        JsonDocument recorded;

        try
        {
            recorded = await GetAsync(source, query.ToString(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var (index, _) in chunk)
            {
                items[index] = new BatchReadItem(null, ex);
            }

            return;
        }

        using (recorded)
        {
            var streams = Streams(recorded.RootElement);
            var distinct = chunk.Select(c => c.Attribute.WebId!).Distinct(StringComparer.Ordinal).ToList();

            // ⛔ Safeguard against the unknown semantics of maxCount. If the ceiling in
            // streamsets is for the WHOLE response and not per stream, a stream could
            // be truncated below the ceiling (or even to zero), and the "returned exactly
            // the ceiling" sign would not see it: a hole would be recorded as coverage.
            // A sum of the batch's points ≥ the ceiling is a sign that the ceiling COULD have fired
            // under any semantics. Then the batch is re-read per stream:
            // for a single stream both semantics coincide. The cost is only on
            // full pages (tails beyond 5000 points), where there are as many requests
            // as data anyway; in an ordinary hourly collection the sum
            // is far below the ceiling.
            if (distinct.Count > 1 && streams.Values.Sum(PointCount) >= first.MaxPoints)
            {
                foreach (var webId in distinct)
                {
                    await ReadChunkAsync(
                            source,
                            requests,
                            [.. chunk.Where(c => string.Equals(c.Attribute.WebId, webId, StringComparison.Ordinal))],
                            items,
                            ct)
                        .ConfigureAwait(false);
                }

                return;
            }

            foreach (var (index, attribute) in chunk)
            {
                var request = requests[index];

                // ⚠ A stream without points and a stream that is NOT in the response or which
                // came with an error are different things. The first is an empty period
                // (covered), the second is a failure of this attribute: the whole
                // interval goes into FailedIntervals, as when the WebId is not found.
                // Neighbours from the same request do not suffer from this.
                items[index] = streams.TryGetValue(attribute.WebId!, out var stream) && !Failed(stream)
                    ? new BatchReadItem(
                        Batch(Points(stream, request.SourcePath, attribute.DefaultUnits), request)
                            with { ServedBySecondary = failover.IsOnSecondary(source.Id) },
                        null)
                    : new BatchReadItem(Unresolved(request), null);
            }
        }
    }

    /// <summary>Response streams by WebId.</summary>
    /// <remarks>
    /// ⚠ Matching is by <c>WebId</c>, not by position: the order of <c>Items</c>
    /// matches the request order by custom, not by contract, and
    /// a shift error would record the points of one attribute under the name of another.
    /// </remarks>
    private static Dictionary<string, JsonElement> Streams(JsonElement root)
    {
        var streams = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in items.EnumerateArray())
            {
                if (Text(stream, "WebId") is { } webId)
                {
                    streams.TryAdd(webId, stream);
                }
            }
        }

        return streams;
    }

    /// <summary>How many points the stream returned.</summary>
    private static int PointCount(JsonElement stream)
        => stream.TryGetProperty("Items", out var points) && points.ValueKind == JsonValueKind.Array
            ? points.GetArrayLength()
            : 0;

    /// <summary>Whether the stream came with an error instead of points.</summary>
    /// <remarks>
    /// PI Web API describes a partial failure of a collection item as <c>Errors</c>
    /// (an array of strings) or <c>Exception.Errors</c>; both forms are checked.
    /// </remarks>
    private static bool Failed(JsonElement stream)
        => HasErrors(stream)
           || (stream.TryGetProperty("Exception", out var exception)
               && exception.ValueKind == JsonValueKind.Object
               && (HasErrors(exception) || !exception.TryGetProperty("Errors", out _)));

    private static bool HasErrors(JsonElement element)
        => element.TryGetProperty("Errors", out var errors)
           && errors.ValueKind == JsonValueKind.Array
           && errors.GetArrayLength() > 0;
}
