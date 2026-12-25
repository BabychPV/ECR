using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Reading via PI Web API (HTTP).
/// </summary>
/// <remarks>
/// Used for what RTQP cannot do. **There are deliberately no write methods
/// here** (`D-44`): Web API supports them, but the system writes nothing to AF.
/// </remarks>
/// <param name="http">Client for the Basic/Bearer modes (header from the secret).</param>
/// <param name="store">Collection store.</param>
/// <param name="secrets">Source secrets.</param>
/// <param name="clients">
/// Factory from which the client of the <see cref="PiWebApiAuthMode.Negotiate"/> mode is taken
/// (<see cref="PiWebApiAuthentication.NegotiateClientName"/>). <c>null</c> — only
/// in tests that substitute the transport with a single handler: then Negotiate goes through the same
/// <paramref name="http"/>.
/// </param>
/// <param name="logger">Log of the switch to the fallback address (D-462); <c>null</c> — tests.</param>
/// <param name="network">
/// PT-5: <c>PiWebApi:AllowInsecureHttp</c>; <c>null</c> (test factories) — as by default: the secret does not
/// go over <c>http://</c>.
/// </param>
public sealed partial class PiWebApiDataSource(
    HttpClient http, ICollectionStore store, ISecretProvider secrets, IHttpClientFactory? clients = null,
    Microsoft.Extensions.Logging.ILogger<PiWebApiDataSource>? logger = null,
    IEndpointNetwork? network = null)
    : IExternalDataSource, IHierarchicalCatalogSource, IBatchCollectionSource, IWindowBatchSource
{
    /// <summary>Switch to the fallback address when connectivity to the primary fails (D-462).</summary>
    private readonly EndpointFailover failover = new(
        (Microsoft.Extensions.Logging.ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
        nameof(PiWebApiDataSource));

    /// <summary>Role of the address that served the last request (<c>primary</c>/<c>secondary</c>); for tests and diagnostics.</summary>
    internal string? LastServedBy => failover.LastServedBy;

    /// <summary>How many times to retry a request that failed with 5xx or a timeout.</summary>
    /// <remarks>
    /// ⚠ Three, not "until it works". A source that is down does not come back
    /// through persistence — and endless retries turn a single failure into
    /// a load that keeps it from coming back for longer.
    /// </remarks>
    public const int MaxAttempts = 3;

    /// <summary>How long one attempt waits, seconds; not a setting. The timeout message names it (<c>SourceTimeoutTextTests</c>).</summary>
    public const int RequestTimeoutSeconds = 30;

    /// <summary>Base delay between attempts; then it doubles.</summary>
    public static TimeSpan RetryDelay => TimeSpan.FromSeconds(2);

    /// <summary>Default limit of a PI Web API response body — 50 MB.</summary>
    public const long DefaultMaxResponseBytes = 50L * 1024 * 1024;

    /// <summary>Limit of a single response body, bytes; more — a collection failure without retries.</summary>
    public long MaxResponseBytes { get; init; } = DefaultMaxResponseBytes;

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>The source refused authentication — not the same as unavailability (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <inheritdoc />
    public ExternalTransport Transport => ExternalTransport.PiWebApi;

    /// <inheritdoc />
    /// <remarks>
    /// Only the root level. Deeper — lazily, for the requested node
    /// (<see cref="BrowseAsync"/>, <see cref="AttributesAsync"/>): a full traversal
    /// of the AF database would mean minutes of waiting on a tree in which the user
    /// will open two nodes.
    /// </remarks>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(
        int dataSourceId, CancellationToken ct)
        => await BrowseAsync(dataSourceId, null, ct).ConfigureAwait(false);

    /// <summary>How many items of one level to read from the source, following <c>Links.Next</c>.</summary>
    public const int MaxItemsPerLevel = 1_000;

    /// <inheritdoc />
    /// <remarks>
    /// The root — <c>assetdatabases/{webId}/elements</c>; a node — first the WebId
    /// of the element by path (<c>elements?path=</c>), then
    /// <c>elements/{webId}/elements</c>. Direct children only: <c>searchFullHierarchy=false</c>.
    /// </remarks>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct)
    {
        var (source, collection) = await ChildrenCollectionAsync(dataSourceId, parentPath, ct).ConfigureAwait(false);
        return Marked(await ItemsAsync(source, collection, Descriptor, ct).ConfigureAwait(false));
    }

    /// <summary>Source and collection of the node's direct children (<c>null</c> — the database root).</summary>
    private async Task<(Domain.Entities.External.DataSource Source, string Collection)> ChildrenCollectionAsync(
        int dataSourceId, string? parentPath, CancellationToken ct)
    {
        var source = await SourceAsync(dataSourceId, ct).ConfigureAwait(false);

        var collection = string.IsNullOrWhiteSpace(parentPath)
            ? $"assetdatabases/{Uri.EscapeDataString(source.Catalog ?? string.Empty)}/elements"
            : $"elements/{Uri.EscapeDataString(await ElementWebIdAsync(source, parentPath, ct).ConfigureAwait(false))}/elements";
        return (source, collection + "?searchFullHierarchy=false");
    }

    private static SourceEntityDescriptor Descriptor(JsonElement item)
        => new(
                Text(item, "Name") ?? string.Empty,
                Text(item, "Description"),
                Text(item, "Path"),
                SourceUnitSymbol: null,
                DataType: "Element",

                // The element GUID, not the WebId: the WebId also encodes the server and the format
                // (WebID 2.0), so it changes along with them; the GUID does not (S1).
                ExternalId: Text(item, "Id"));

    /// <inheritdoc />
    /// <remarks>
    /// Direct children of <paramref name="root"/> via <see cref="BrowseAsync"/>; the read address is the path
    /// (<c>attributes?path=path|attribute</c>). Complete — only if <see cref="MaxItemsPerLevel"/> was not reached
    /// and every element has an <c>Id</c>.
    /// </remarks>
    public async Task<SourceElementsResult> DiscoverElementsAsync(int dataSourceId, string root, CancellationToken ct)
    {
        // Element template (`TemplateName`) — together with the descriptor: the tree maps the node type from it (person, 03.11).
        var (source, collection) = await ChildrenCollectionAsync(dataSourceId, root, ct).ConfigureAwait(false);
        var children = await ItemsAsync(source, collection, item => (Descriptor: Descriptor(item), Template: Text(item, "TemplateName")), ct)
            .ConfigureAwait(false);

        var complete = children.Count < MaxItemsPerLevel;
        var elements = new List<SourceElement>(children.Count);

        foreach (var (child, template) in children)
        {
            if (string.IsNullOrWhiteSpace(child.ExternalId) || string.IsNullOrWhiteSpace(child.EntityPath))
            {
                complete = false;
                continue;
            }

            elements.Add(new SourceElement(
                child.ExternalId, child.Code, child.EntityPath, child.EntityPath, string.IsNullOrWhiteSpace(template) ? null : template));
        }

        return new SourceElementsResult(elements, complete);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>elements/{webId}/attributes</c>: <c>EntityPath</c> — the full path
    /// of the attribute (the one then read by <see cref="ReadAsync"/>), unit —
    /// <c>DefaultUnitsName</c>, type — <c>Type</c>.
    /// </remarks>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elementPath);

        var source = await SourceAsync(dataSourceId, ct).ConfigureAwait(false);
        var (webId, elementId) = await ElementAsync(source, elementPath, ct).ConfigureAwait(false);
        return Marked(await ItemsAsync(
            source,
            $"elements/{Uri.EscapeDataString(webId)}/attributes?searchFullHierarchy=false",
            item =>
            {
                var units = Text(item, "DefaultUnitsName");
                return new SourceEntityDescriptor(
                    Text(item, "Name") ?? string.Empty,
                    Text(item, "Description"),
                    Text(item, "Path"),
                    string.IsNullOrWhiteSpace(units) ? null : units,
                    Text(item, "Type"),

                    // The attribute belongs to an element: the foreign key of the reference record is
                    // the element's own GUID (FEATURE-REGISTRY-SYNC §2.1).
                    elementId);
            },
            ct).ConfigureAwait(false));
    }

    private async Task<string> ElementWebIdAsync(
        Domain.Entities.External.DataSource source, string path, CancellationToken ct)
        => (await ElementAsync(source, path, ct).ConfigureAwait(false)).WebId;

    /// <summary>WebId and GUID of an element by path.</summary>
    private async Task<(string WebId, string? Id)> ElementAsync(
        Domain.Entities.External.DataSource source, string path, CancellationToken ct)
    {
        using var element = await GetAsync(
            source, $"elements?path={Uri.EscapeDataString(path)}", ct)
            .ConfigureAwait(false);

        var id = Text(element.RootElement, "Id");

        return (Text(element.RootElement, "WebId")
               ?? throw new BusinessRuleException(
                   SourceUnavailable,
                   $"PI Web API не знайшов елемент {path}.",
                   new Dictionary<string, object?>
                   {
                       ["messageKey"] = "err.ECR-INT-0503.catalogUnavailable",
                       ["code"] = source.Code.ToString(),
                       ["path"] = path,
                   }), id);
    }

    /// <summary>A full level gets the mark that it goes on: the source was not asked further.</summary>
    private static List<SourceEntityDescriptor> Marked(List<SourceEntityDescriptor> level)
    {
        if (level.Count >= MaxItemsPerLevel)
        {
            level.Add(PiAfCatalogReader.TruncatedMarker(level.Count));
        }

        return level;
    }

    /// <summary><c>Items</c> of a collection following <c>Links.Next</c> up to the ceiling.</summary>
    /// <remarks>
    /// ⛔ <c>Links.Next</c> goes only to the same host as the source: otherwise the
    /// authentication header would follow an address named by the response.
    /// </remarks>
    private async Task<List<T>> ItemsAsync<T>(
        Domain.Entities.External.DataSource source,
        string path,
        Func<JsonElement, T> map,
        CancellationToken ct)
    {
        var result = new List<T>();
        var origin = new Uri($"{source.Endpoint.TrimEnd('/')}/");
        Uri? next = new(origin, path);

        while (next is not null && result.Count < MaxItemsPerLevel)
        {
            // Q-222: `using`, so that a parse exception does not leave the JsonDocument undisposed.
            using var page = await GetAsync(next, path, source.SecretName, ct).ConfigureAwait(false);
            next = null;

            if (page.RootElement.TryGetProperty("Items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    result.Add(map(item));
                }
            }

            if (page.RootElement.TryGetProperty("Links", out var links)
                && Text(links, "Next") is { } link
                && Uri.TryCreate(link, UriKind.Absolute, out var candidate)
                && Uri.Compare(candidate, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
            {
                next = candidate;
            }
        }

        return result.Count > MaxItemsPerLevel ? result[..MaxItemsPerLevel] : result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ A partial failure of a batch is **not** a general failure: successful points
    /// are returned, the failed interval goes to <see cref="CollectionResult.FailedIntervals"/>
    /// and from there to catch-up. Otherwise a single failure at the end of the range
    /// would throw away everything already read each time.
    /// </remarks>
    public async Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireRaw(request);

        var source = await SourceAsync(request.DataSourceId, ct).ConfigureAwait(false);
        return await ReadRawAsync(source, request, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WindowReadItem>> ReadWindowsAsync(
        Domain.Entities.External.DataSource source, IReadOnlyList<WindowRequest> requests, int atOnce, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        return WindowQuestions.FoldedHereAsync((request, token) => ReadRawAsync(source, request, token), requests, atOnce, ct);
    }

    private void RequireRaw(CollectionRequest request)
    {
        // ⛔ Only raw points (HSE301 F4, D-172). An interpolated query is not
        // implemented here — and it is not replaced by `recorded`: raw points under
        // the name of interpolated ones would give plausible but different numbers.
        // The check happens BEFORE the source: a configuration failure does not touch PI.
        if (request.Kind != SourceQueryKind.Raw)
        {
            throw IExternalDataSource.QueryKindNotSupported(request.Kind, Transport);
        }
    }

    /// <summary>Raw points of one attribute from a source that is known already; several may be read at once.</summary>
    private async Task<CollectionResult> ReadRawAsync(
        Domain.Entities.External.DataSource source, CollectionRequest request, CancellationToken ct)
    {
        // P7: WebId — from the instance cache; a repeated lookup of the same path
        // for every interval was half of all catch-up requests.
        var attribute = await AttributeAsync(source, request.SourcePath, ct).ConfigureAwait(false);

        if (attribute.NotFound is { } missing)
        {
            throw missing;
        }

        if (string.IsNullOrWhiteSpace(attribute.WebId))
        {
            return Unresolved(request);
        }

        using var recorded = await GetAsync(
            source,
            $"streams/{Uri.EscapeDataString(attribute.WebId)}/recorded"
            + $"?startTime={Iso(request.FromUtc)}&endTime={Iso(request.ToUtc)}"
            + $"&maxCount={request.MaxPoints.ToString(CultureInfo.InvariantCulture)}",
            ct).ConfigureAwait(false);

        return Batch(Points(recorded.RootElement, request.SourcePath, attribute.DefaultUnits), request)
            with { ServedBySecondary = failover.IsOnSecondary(source.Id) };
    }

    /// <summary>The attribute does not exist at the path — the whole interval is a failure.</summary>
    /// <remarks>
    /// This is not "zero points": zero would mean the source answered with an empty
    /// period, and coverage for it would be recorded as complete.
    /// </remarks>
    private static CollectionResult Unresolved(CollectionRequest request)
        => new([], [new TimeInterval(request.FromUtc, request.ToUtc)], SourceUnavailable);

    /// <summary>Points of one attribute as a query result — with a tail if the batch is full.</summary>
    /// <remarks>
    /// ⚠ A full batch means the source returned exactly the ceiling — and the tail
    /// of the range remained unread. A silent "collected" here would give
    /// a hole marked as coverage.
    /// ⚠ An empty batch is NOT considered truncated: with MaxPoints = 0 the condition
    /// "reached the ceiling" would always be true, and points[^1] would fail on
    /// an empty list — on a range that simply has no data.
    /// <para>
    /// ✎ Audit 31.10 (G6): a body without <c>Items</c> is not an "empty period" but an unintelligible response: the whole interval is a
    /// failure (like <see cref="Unresolved"/>), otherwise deleting vanished points (D-462) would erase our points of the chunk.
    /// Skipped (unparseable) items or a response made up only of errors — <see cref="CollectionResult.DeletionUnsafe"/>.
    /// </para>
    /// </remarks>
    private static CollectionResult Batch(ParsedPoints parsed, CollectionRequest request)
    {
        if (parsed.MissingItems)
        {
            return Unresolved(request);
        }

        var points = parsed.Points;
        var truncated = points.Count > 0 && points.Count >= request.MaxPoints;

        return new CollectionResult(
            points,
            truncated ? [new TimeInterval(points[^1].Timestamp, request.ToUtc)] : [],
            null)
        {
            DeletionUnsafe = parsed.Unreliable,
        };
    }

    /// <summary>Parsed points of the response and the signs of its suitability as proof of absence (G6).</summary>
    /// <param name="Points">Points.</param>
    /// <param name="MissingItems">The body has no <c>Items</c> array.</param>
    /// <param name="Unreliable">Some items were skipped or all items are errors (<c>Good: false</c>).</param>
    private sealed record ParsedPoints(List<SourceDataPoint> Points, bool MissingItems, bool Unreliable);

    /// <inheritdoc />
    /// <remarks>
    /// For each path — the attribute WebId (<c>attributes?path=</c>, as in
    /// <see cref="ReadAsync"/>), then <c>streams/{webId}/value</c>. For
    /// a static attribute (without a PI Point) PI Web API returns its value in the same
    /// call.
    /// <para>
    /// ⚠ A per-path request, not the batch <c>streamsets/value</c>: the reference sync
    /// reads dozens of attributes once per run, and a batch would need separate
    /// handling of partial failures in the response. Judgement S1; revisit if the
    /// number of attributes grows by orders of magnitude.
    /// </para>
    /// <para>
    /// ⛔ The attribute does not exist (<c>404</c> or a response without <c>WebId</c>) — a failure
    /// of this path <c>ECR-INT-0404</c>, the rest is read on. Any other
    /// failure (5xx, authentication) is thrown as an exception: the snapshot is incomplete.
    /// </para>
    /// </remarks>
    public async Task<CurrentValuesResult> ReadCurrentAsync(
        int dataSourceId, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var source = await SourceAsync(dataSourceId, ct).ConfigureAwait(false);
        var values = new List<SourceDataPoint>();
        var failures = new List<CurrentValueFailure>();

        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal))
        {
            string? webId;
            string? defaultUnits;

            try
            {
                using var attribute = await GetAsync(
                    source, $"attributes?path={Uri.EscapeDataString(path)}", ct)
                    .ConfigureAwait(false);
                webId = Text(attribute.RootElement, "WebId");
                defaultUnits = Text(attribute.RootElement, "DefaultUnitsName");
            }
            catch (BusinessRuleException ex) when (IsNotFound(ex))
            {
                webId = null;
                defaultUnits = null;
            }

            if (string.IsNullOrWhiteSpace(webId))
            {
                failures.Add(new CurrentValueFailure(path, PathNotFound, "err.ECR-INT-0404.sourcePathNotFound"));
                continue;
            }

            using var value = await GetAsync(
                source, $"streams/{Uri.EscapeDataString(webId)}/value", ct)
                .ConfigureAwait(false);

            if (CurrentPoint(value.RootElement, path, defaultUnits) is { } point)
            {
                values.Add(point);
            }
            else
            {
                failures.Add(new CurrentValueFailure(
                    path, SourceUnavailable, "err.ECR-INT-0503.currentValueUnreadable"));
            }
        }

        return new CurrentValuesResult(values, failures);
    }

    /// <summary>The attribute or element does not exist.</summary>
    private const string PathNotFound = "ECR-INT-0404";

    /// <summary>Whether the failure of <see cref="GetAsync(string, string, string, CancellationToken)"/> is "no such path".</summary>
    private static bool IsNotFound(BusinessRuleException error)
        => error.Details is { } details
           && details.TryGetValue("status", out var status)
           && status is "404";

    /// <summary>One value of the <c>streams/{webId}/value</c> response; without a timestamp — <c>null</c>.</summary>
    private static SourceDataPoint? CurrentPoint(JsonElement item, string sourcePath, string? defaultUnits)
    {
        if (!item.TryGetProperty("Timestamp", out var stamp) || !stamp.TryGetDateTime(out var timestamp))
        {
            return null;
        }

        var (numeric, text) = Value(item);
        var units = Text(item, "UnitsAbbreviation");

        return new SourceDataPoint(
            sourcePath,
            timestamp.ToUniversalTime(),
            numeric,
            text,
            string.IsNullOrWhiteSpace(units) ? defaultUnits : units,
            Quality(item));
    }

    /// <summary>Source by identifier; remembered for the duration of the run.</summary>
    private async Task<Domain.Entities.External.DataSource> SourceAsync(int dataSourceId, CancellationToken ct)
    {
        if (cached is { } known && known.Id == dataSourceId)
        {
            return known;
        }

        cached = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                 ?? throw new BusinessRuleException(
                     SourceUnavailable,
                     $"Джерело {dataSourceId} не існує або вимкнене.",
                     new Dictionary<string, object?>
                     {
                         // The same key as SqlDataSource.cs/CollectionRunner.cs/
                         // PiAfCatalogReader.cs/PiSqlClientDataSource.cs.
                         ["messageKey"] = "err.ECR-INT-0503.sourceMissing",
                         ["dataSourceId"] = dataSourceId.ToString(CultureInfo.InvariantCulture),
                     });

        return cached;
    }

    private Domain.Entities.External.DataSource? cached;

    /// <summary>GET with retries on 5xx and timeouts.</summary>
    /// <remarks>
    /// ⛔ A 4xx is not retried: a wrong path or an access denial is not fixed
    /// by repetition, it only lengthens the collection by the time of all attempts.
    /// </remarks>
    private Task<JsonDocument> GetAsync(
        string endpoint, string path, string secretName, CancellationToken ct)
        => GetAsync(new Uri($"{endpoint.TrimEnd('/')}/{path}"), path, secretName, ct);

    /// <summary>GET to the source: the primary address, and on a CONNECTIVITY failure — the fallback (D-462).</summary>
    /// <remarks>
    /// ⚠ Both addresses go through the same client and the same handler: <c>GuardedSocketConnect</c> (forbidden
    /// IPs) and the Q-250 timeout apply to the fallback just as to the primary.
    /// </remarks>
    private Task<JsonDocument> GetAsync(
        Domain.Entities.External.DataSource source, string path, CancellationToken ct)
        => failover.RunAsync(
            source,
            (endpoint, token) => GetAsync(endpoint, path, source.SecretName, token),
            IsConnectionFailure,
            ct);

    /// <summary>
    /// A CONNECTIVITY failure: network (no response code) or a timeout after all attempts. A response code (4xx/5xx),
    /// authentication and an oversized response are not: the server answered, and another address of the same PI would answer the same way.
    /// </summary>
    internal static bool IsConnectionFailure(Exception ex) => ex switch
    {
        SourceAuthenticationException => false,
        HttpRequestException { StatusCode: null } => true,
        BusinessRuleException rule => rule.Details?.GetValueOrDefault("messageKey") is "err.ECR-INT-0503.piWebApiTimeout",
        _ => false,
    };

    private async Task<JsonDocument> GetAsync(
        Uri uri, string path, string secretName, CancellationToken ct)
    {
        var delay = RetryDelay;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, uri);
                var client = Authorize(message, secretName);

                // ⛔ I1-05: ONLY headers. The default `ResponseContentRead` buffers the WHOLE body in `HttpClient` (up to its
                // `MaxResponseContentBufferSize`, 2 GB) before `SendAsync` returns - so the `MaxResponseBytes` limit
                // in `ReadBoundedAsync` fired AFTER memory was already exhausted, and protected nothing.
                // The body is read as a stream where it is measured.
                using var response = await client
                    .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    // ⛔ 401/403 is a SEPARATE kind of failure, and it is not retried
                    // even once (`H-20`). The same header will give the same
                    // response, and the run will become slower, not
                    // more successful. The exception type here is the only thing that keeps the collector
                    // from swallowing the failure and going into catch-up.
                    if (Unauthorized(response.StatusCode))
                    {
                        throw new SourceAuthenticationException(
                            AuthenticationRefused,
                            $"PI Web API відповів {(int)response.StatusCode} на {path}: "
                            + "джерело не приймає облікові дані.",
                            new Dictionary<string, object?>
                            {
                                ["messageKey"] = "err.ECR-INT-0502.piWebApiUnauthorized",
                                ["status"] = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                                ["path"] = path,
                            });
                    }

                    if (attempt >= MaxAttempts || !Retryable(response.StatusCode))
                    {
                        throw new BusinessRuleException(
                            SourceUnavailable,
                            $"PI Web API відповів {(int)response.StatusCode} на {path}.",
                            new Dictionary<string, object?>
                            {
                                ["messageKey"] = "err.ECR-INT-0503.piWebApiErrorStatus",
                                ["status"] = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                                ["path"] = path,
                            });
                    }
                }
                else
                {
                    using var body = await ReadBoundedAsync(response, path, ct).ConfigureAwait(false);
                    return await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
                // A network failure is exactly the case for which the retry
                // exists: the source is alive, a switch is between us.
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < MaxAttempts)
            {
                // The HttpClient timeout comes exactly this way; cancellation from outside
                // does not, and it must not be retried.
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // ⛔ The last attempt is intercepted too — and turned into
                // `BusinessRuleException`, rather than letting `TaskCanceledException` go
                // further (audit 2026-09-16, §7.1). The raw exception bypassed both
                // `CollectionRunner.ReadAsync`'s `catch
                // (OperationCanceledException) { throw; }`, and the watchdog check
                // in `RunAsync` (which looks only at
                // `watchdog.IsCancellationRequested`, which is `false` here —
                // the cancellation came from HttpClient's INTERNAL timer, not from
                // the watchdog). `RunAsync` threw it unhandled, `FinishRunAsync` and
                // `WriteCoverageAsync` were NEVER called — and the
                // `CollectionRun` row stayed "Running" forever instead of the
                // planned "Degraded".
                //
                // ⚠ The condition `!ct.IsCancellationRequested` is mandatory here too: if
                // the cancellation came from OUTSIDE (watchdog, service stop), it
                // must fly as a cancellation — this is how the collector tells
                // "we were stopped" from "the source did not answer".
                throw new BusinessRuleException(
                    SourceUnavailable,
                    $"PI Web API не відповів на {path} за {MaxAttempts} спроб: тайм-аут запиту.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0503.piWebApiTimeout",
                        ["path"] = path,
                        ["attempts"] = MaxAttempts.ToString(CultureInfo.InvariantCulture),
                        ["reason"] = "timeout",
                    });
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay += delay;
        }
    }

    /// <summary>
    /// Reads the response body no further than <see cref="MaxResponseBytes"/>: a source (including
    /// a substituted address, SSRF) cannot exhaust the collector's memory
    /// with an endless response. Exceeding it is a collection failure without retries.
    /// </summary>
    private async Task<MemoryStream> ReadBoundedAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        SourceResponseTooLargeException TooLarge() => new(
            SourceUnavailable,
            $"PI Web API на {path} віддав відповідь понад {MaxResponseBytes} байт: збір відхилено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0503.piWebApiResponseTooLarge",
                ["path"] = path,
                ["limitBytes"] = MaxResponseBytes.ToString(CultureInfo.InvariantCulture),
            });

        if (response.Content.Headers.ContentLength is { } declared && declared > MaxResponseBytes)
        {
            throw TooLarge();
        }

        var result = new MemoryStream();
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (result.Length + read > MaxResponseBytes)
                {
                    throw TooLarge();
                }

                result.Write(buffer, 0, read);
            }

            result.Position = 0;
            return result;
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Authenticates the request by the mode named in the source's secret; returns
    /// the client with which the request must be sent.
    /// </summary>
    /// <remarks>
    /// ⚠ The scheme is a **setting**, not a code branch (<c>P-12</c>). How exactly
    /// PI Web API authenticates in a particular environment cannot be seen from the code:
    /// Kerberos, Basic and Bearer are equally plausible. A mistake here gives the collection
    /// a permanent <c>401</c>.
    /// <para>
    /// ⛔ Previously such a <c>401</c> went into catch-up and the run
    /// <b>finished successfully</b> — exactly as designed for a temporarily
    /// unavailable source. That was our defect (<c>H-20</c>): a configuration
    /// error did not show up as an error. Now an authentication failure
    /// throws <see cref="SourceAuthenticationException"/>, the run becomes
    /// <c>Failed</c>, and the alert goes out immediately — in each of the three modes.
    /// </para>
    /// <para>
    /// The mode by the secret value — <see cref="PiWebApiAuthentication.ModeOf"/>:
    /// <c>Basic …</c>, <c>Bearer …</c> (or a value without a space) — a header;
    /// <c>Negotiate</c> or a missing secret — Windows authentication of
    /// the service account (D-34) by a separate client whose handler
    /// has <c>UseDefaultCredentials</c>.
    /// </para>
    /// <para>
    /// ⛔ The secret value is not logged — neither itself, nor its length, nor the fact
    /// of a match (FR-6.11).
    /// </para>
    /// </remarks>
    private HttpClient Authorize(HttpRequestMessage message, string secretName)
    {
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var secret = secrets.Find(secretName);

        if (PiWebApiAuthentication.ModeOf(secret) == PiWebApiAuthMode.Negotiate)
        {
            // No header: the OS supplies the credentials in response to a 401 challenge.
            return negotiateClient ??= clients?.CreateClient(PiWebApiAuthentication.NegotiateClientName) ?? http;
        }

        // ⛔ PT-5 (pentest 2026-11): a secret in a header does not go in clear text. Saving already
        // rejects such an address (`DataSourceHandlers.RequireAllowedEndpointAsync`), and this check covers sources saved
        // EARLIER: a refusal before connecting, the exception type is "we are not let in" (run Failed, alert at once), because it will not pass by itself.
        if (message.RequestUri is { IsAbsoluteUri: true } target
            && string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && network is not { AllowInsecureHttp: true })
        {
            throw new SourceAuthenticationException(
                AuthenticationRefused,
                "Джерело PI Web API із секретом у заголовку налаштоване на http://: секрет не надсилається відкритим текстом.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-INT-0502.piWebApiInsecureHttp" });
        }

        message.Headers.Authorization = PiWebApiAuthentication.HeaderOf(secret);
        return http;
    }

    private HttpClient? negotiateClient;

    private static bool Retryable(HttpStatusCode status)
        => (int)status >= 500 || status == HttpStatusCode.RequestTimeout;

    /// <summary>Whether this is a refusal specifically of authentication, not of availability.</summary>
    /// <remarks>
    /// ⚠ <c>403</c> is included here on a par with <c>401</c>. For PI Web API the difference
    /// between "did not introduce itself" and "introduced itself wrongly" is a difference in the configuration
    /// of the service account, and both cases are cured by a person, not by a retry.
    /// </remarks>
    private static bool Unauthorized(HttpStatusCode status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    /// <summary>Batch points in the SOURCE unit (FR-16.10).</summary>
    private static ParsedPoints Points(JsonElement root, string sourcePath, string? defaultUnits)
    {
        var points = new List<SourceDataPoint>();

        if (!root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return new ParsedPoints(points, MissingItems: true, Unreliable: true);
        }

        var skipped = false;
        var total = 0;
        var bad = 0;

        foreach (var item in items.EnumerateArray())
        {
            total++;
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("Good", out var good) && good.ValueKind == JsonValueKind.False)
            {
                bad++;
            }

            if (!item.TryGetProperty("Timestamp", out var stamp)
                || !stamp.TryGetDateTime(out var timestamp))
            {
                // ⚠ G6: an unparseable timestamp — the point cannot be recorded, but its absence is not assumed either.
                skipped = true;
                continue;
            }

            var (numeric, text) = Value(item);

            points.Add(new SourceDataPoint(
                sourcePath,
                timestamp.ToUniversalTime(),
                numeric,
                text,
                Text(item, "UnitsAbbreviation") ?? defaultUnits,
                Quality(item)));
        }

        // ⚠ G6: a response made only of errors (every item `Good: false`) — a source failure, not data.
        return new ParsedPoints(points, MissingItems: false, Unreliable: skipped || (total > 0 && bad == total));
    }

    /// <summary>Point value: a number or text, never both.</summary>
    /// <remarks>
    /// ⚠ An AF digital state (<c>{"Name":"Off","Value":0}</c>) is stored
    /// as text, not as its numeric code: the zero of the state "Off" in a sum over the period
    /// is indistinguishable from a measured zero.
    /// </remarks>
    private static (decimal? Numeric, string? Text) Value(JsonElement item)
    {
        if (!item.TryGetProperty("Value", out var value))
        {
            return (null, null);
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDecimal(out var number)
                ? (number, null)

                // A number that does not fit in decimal is not a measurement number,
                // but a source marker. Rounding it would mean recording an invention.
                : (null, value.GetRawText()),
            JsonValueKind.String => (null, value.GetString()),
            JsonValueKind.True or JsonValueKind.False => (null, value.GetRawText()),
            JsonValueKind.Object => (null, Text(value, "Name") ?? value.GetRawText()),
            _ => (null, null),
        };
    }

    /// <summary>Якість у термінах джерела.</summary>
    private static string Quality(JsonElement item)
    {
        var good = !item.TryGetProperty("Good", out var g) || g.ValueKind != JsonValueKind.False;
        var questionable = item.TryGetProperty("Questionable", out var q) && q.ValueKind == JsonValueKind.True;

        return !good ? "Bad" : questionable ? "Questionable" : "Good";
    }

    private static string? Text(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Moment in ISO 8601 UTC format for a PI Web API request.</summary>
    /// <remarks>
    /// ⛔ Interval bounds in the collector are UTC by contract (<c>FromUtc</c>/<c>ToUtc</c>),
    /// but from the database they may come with <c>Kind = Unspecified</c>. <c>ToUniversalTime()</c>
    /// treats such a moment as LOCAL and shifts it by the server's zone (UTC+5 at the customer),
    /// so only an explicit <c>Local</c> is converted (audit 2026-10-03, L3-01).
    /// </remarks>
    private static string Iso(DateTime moment)
    {
        var utc = moment.Kind == DateTimeKind.Local
            ? moment.ToUniversalTime()
            : DateTime.SpecifyKind(moment, DateTimeKind.Utc);

        return Uri.EscapeDataString(utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
    }
}
