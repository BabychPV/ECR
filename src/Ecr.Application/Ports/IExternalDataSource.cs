// src/Ecr.Application/Ports/IExternalDataSource.cs

using Ecr.Application.Errors;
using Ecr.Application.Sources;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Reading from an external source. PI AF is <b>a source only</b>: the system writes
/// nothing to it (D-44), so there is no paired <c>IExternalDataSink</c>.
/// </summary>
public interface IExternalDataSource
{
    /// <summary>Transport implemented by the adapter.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Catalog of source entities — for the configurator, so that names are not typed by hand.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct);

    /// <summary>
    /// Reads a range. Idempotent: re-running the same range does not
    /// duplicate data (FR-11.3).
    /// </summary>
    public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct);

    /// <summary>
    /// Folds one window <c>[FromUtc, ToUtc)</c> into a number (HSE301 §4.3, <c>D-172</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ The default implementation is <b>local</b>: raw points with a margin at the boundaries
    /// via <see cref="ReadAsync"/> and the <see cref="WindowFold"/> fold, i.e.
    /// the same <see cref="PeriodFold"/> as the monthly materialization. The adapter
    /// overrides the method only if it can do summary on the server and this is configured
    /// (<see cref="WindowComputedBy.Server"/>). Existing implementations do not change.
    /// </remarks>
    /// <param name="request">Window, attribute and fold method.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
        => WindowFold.FromRawAsync(this, request, ct);

    /// <summary>
    /// Current attribute values (reference list synchronization, S1,
    /// FEATURE-REGISTRY-SYNC §4, FR-8.11): value, quality and timestamp for
    /// each path.
    /// </summary>
    /// <remarks>
    /// ⛔ An attribute that is not in the source is not in
    /// <see cref="CurrentValuesResult.Values"/> either: it goes to
    /// <see cref="CurrentValuesResult.Failures"/> with its path. A "zero" or
    /// <c>null</c> instead of a failure would be read by the sync as "the source cleared the field".
    /// A failure of the whole source (unavailability, authentication) is an exception, as in
    /// <see cref="ReadAsync"/>: an incomplete snapshot is not passed off as a complete one (D-187).
    /// <para>
    /// ⚠ The default implementation is a <b>refusal</b> <c>ECR-INT-0422</c>
    /// (<c>.currentValueNotSupported</c>): a transport that cannot do current
    /// values must say so rather than return an empty snapshot. Existing
    /// implementations do not change because of this.
    /// </para>
    /// </remarks>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="paths">Attribute paths; duplicates are read once.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CurrentValuesResult> ReadCurrentAsync(
        int dataSourceId, IReadOnlyCollection<string> paths, CancellationToken ct)
        => Task.FromException<CurrentValuesResult>(new BusinessRuleException(
            QueryRefusedCode,
            $"Транспорт {Transport} не читає поточних значень атрибутів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.currentValueNotSupported",
                ["transport"] = Transport.ToString(),
            }));

    /// <summary>
    /// List of ELEMENTS under a root for reference list sync (FEATURE-REGISTRY-SYNC §4, <c>D-212</c>):
    /// GUID, name, path and the address by which <see cref="ReadCurrentAsync"/> reads attributes
    /// (<c>ReadAddress|attribute</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Not the configurator catalog: <see cref="DiscoverAsync"/> in PI SQL Client gives attribute rows,
    /// and a snapshot from it was empty and "complete" (a false <c>RegistrySourceMissing</c> for all links).
    /// <see cref="SourceElementsResult.IsComplete"/> = <c>false</c> when the list may have been truncated
    /// or an element has no GUID — then disappearance is not judged (<c>D-187</c>).
    /// <para>
    /// ⚠ The default implementation is a <b>refusal</b> <c>ECR-INT-0422</c> (<c>.queryKindNotSupported</c>,
    /// <c>queryKind = ElementList</c>): a transport without a list must say so rather than return
    /// an empty complete snapshot.
    /// </para>
    /// </remarks>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="root">Root: a path (PI Web API) or what the query text understands (PI SQL Client).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<SourceElementsResult> DiscoverElementsAsync(int dataSourceId, string root, CancellationToken ct)
        => Task.FromException<SourceElementsResult>(new BusinessRuleException(
            QueryRefusedCode,
            $"Транспорт {Transport} не дає переліку елементів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.queryKindNotSupported",
                ["queryKind"] = ElementListQueryKind,
                ["transport"] = Transport.ToString(),
            }));

    /// <summary>
    /// PI-FLOW-C (DESIGN §1a): template attribute <c>template|attribute</c> → collection addresses <c>element|attribute</c> for each
    /// element of the template.
    /// </summary>
    /// <remarks>
    /// ⚠ The default implementation returns the input unchanged: a transport without templates (PI Web API, SQL) reads the address as is.
    /// </remarks>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="templateAttribute">Template attribute code <c>template|attribute</c>.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<string>> ExpandTemplateAttributeAsync(
        int dataSourceId, string templateAttribute, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([templateAttribute]);

    /// <summary>
    /// PI-FLOW-C2 (D-597, AC-7): rows "element = row, attributes = columns" (current values) from a view
    /// (<see cref="SourceEntityKind.TemplateView"/>) or from a template query (<see cref="SourceEntityKind.ElementTemplate"/>)
    /// — for reference list sync instead of the <see cref="DiscoverElementsAsync"/> + <see cref="ReadCurrentAsync"/> pair.
    /// </summary>
    /// <remarks>
    /// <c>null</c> — the transport does not give rows for this kind, and the sync goes the existing way (element list + current
    /// values). ⚠ The default implementation is <c>null</c>: PI Web API and SQL behave as before C2.
    /// </remarks>
    /// <param name="query">Kind, view or template name, attributes.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<SourceRowsResult?> ReadEntityRowsAsync(SourceRowsQuery query, CancellationToken ct)
        => Task.FromResult<SourceRowsResult?>(null);

    /// <summary>
    /// PI-FLOW-C2 (AC-9): key of the adapter refusal "the view is not in the source" (parameter <c>view</c>) — the template disappeared from AF
    /// after the transition (ER-I-02). The sync catches it, writes a coverage event and ends the job with a refusal: it deletes nothing.
    /// </summary>
    public const string ViewMissingKey = "err.ECR-INT-0422.sourceViewMissing";

    /// <summary>Name of the "element list" query kind in refusal details.</summary>
    public const string ElementListQueryKind = "ElementList";

    /// <summary>Refusal code "the read type is not configured or the transport does not perform it".</summary>
    public const string QueryRefusedCode = "ECR-INT-0422";

    /// <summary>
    /// Refusal of an adapter that does not perform the query kind <paramref name="kind"/> at all
    /// (HSE301 F4, a request to PI Web API and SQL).
    /// </summary>
    /// <remarks>
    /// ⚠ The code is the same as in PI SQL Client without a configured text
    /// (<c>.queryKindNotConfigured</c>), and the key is its own <c>.queryKindNotSupported</c>:
    /// the <c>.queryKindNotConfigured</c> template advises "set {configKey}", and
    /// a setting that would enable this kind for PI Web API or SQL does not exist.
    /// An invented configuration key would send the person to look for it (and
    /// <c>MessageKeyRatchetTests</c> does not let an empty placeholder through).
    /// </remarks>
    /// <param name="kind">Query kind.</param>
    /// <param name="transport">Adapter transport.</param>
    public static BusinessRuleException QueryKindNotSupported(SourceQueryKind kind, ExternalTransport transport)
        => QueryKindNotSupported(kind.ToString(), transport);

    /// <summary>
    /// Catalog of the source's event templates and their attributes — for the configurator,
    /// so that the template and attributes are chosen from a list and not typed by hand (HSE301 §4.7.1).
    /// </summary>
    /// <remarks>
    /// ⚠ The default implementation is a <b>refusal</b> <c>ECR-INT-0422</c>
    /// (<c>.queryKindNotSupported</c>, kind <see cref="EventTemplateQueryKind"/>):
    /// a transport that does not read events must say so rather than return
    /// an empty catalog. Existing implementations do not change because of this.
    /// </remarks>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<SourceEventTemplate>> DiscoverEventTemplatesAsync(int dataSourceId, CancellationToken ct)
        => Task.FromException<IReadOnlyList<SourceEventTemplate>>(
            QueryKindNotSupported(EventTemplateQueryKind, Transport));

    /// <summary>
    /// Template events that <b>intersect</b> the window <c>[FromUtc, ToUtc)</c>, with their
    /// attributes (HSE301 §4.7.1).
    /// </summary>
    /// <remarks>
    /// ⚠ The default implementation is a <b>refusal</b> <c>ECR-INT-0422</c>
    /// (<c>.queryKindNotSupported</c>, kind <see cref="EventQueryKind"/>), not
    /// an empty list: the synchronization would read an empty list as "all events
    /// disappeared" (§4.7.4, step 6).
    /// </remarks>
    /// <param name="query">Template, window, attributes, ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
        => Task.FromException<SourceEventResult>(QueryKindNotSupported(EventQueryKind, Transport));

    /// <summary>Name of the "source events" query kind in <c>ECR-INT-0422</c> refusals.</summary>
    public const string EventQueryKind = "Event";

    /// <summary>Name of the "event template catalog" query kind in <c>ECR-INT-0422</c> refusals.</summary>
    public const string EventTemplateQueryKind = "EventTemplate";

    /// <summary>Refusal of an adapter that does not perform the query kind <paramref name="kind"/> at all.</summary>
    /// <param name="kind">Query kind name.</param>
    /// <param name="transport">Adapter transport.</param>
    public static BusinessRuleException QueryKindNotSupported(string kind, ExternalTransport transport)
        => new(
            QueryRefusedCode,
            $"Запит типу {kind} транспорт {transport} не виконує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.queryKindNotSupported",
                ["queryKind"] = kind,
                ["transport"] = transport.ToString(),
            });
}

/// <summary>Attribute to read from an event.</summary>
/// <param name="Name">Attribute name from the catalog.</param>
/// <param name="Scope">Where the attribute comes from.</param>
public sealed record SourceEventAttributeRef(string Name, SourceEventAttributeScope Scope);

/// <summary>Request for the events of one template for a window (HSE301 §4.7.1).</summary>
/// <param name="DataSourceId">Source.</param>
/// <param name="SourceEntityId">Source entity — an event template from the catalog.</param>
/// <param name="Template">Name of the event template in the source.</param>
/// <param name="FromUtc">Window start, inclusive; UTC.</param>
/// <param name="ToUtc">Window end, exclusive; UTC.</param>
/// <param name="Attributes">Which attributes to keep; an empty list — all that the source returned.</param>
/// <param name="MaxEvents">Event ceiling; if there is another event beyond it — <see cref="SourceEventResult.Truncated"/>.</param>
/// <param name="EntityKind">
/// PI-FLOW-C2: entity kind — <see cref="SourceEntityKind.TemplateView"/> is read from the view <paramref name="Template"/>,
/// <see cref="SourceEntityKind.EventTemplate"/> without a configured event query — by a template query; <c>null</c> — as before C2.
/// </param>
/// <param name="Roles">
/// ✎ integ-pi-source-wizard lane 3: reading by column roles (view / query / template); <c>null</c> — as before.
/// </param>
public sealed record SourceEventQuery(
    int DataSourceId,
    int SourceEntityId,
    string Template,
    DateTime FromUtc,
    DateTime ToUtc,
    IReadOnlyList<SourceEventAttributeRef> Attributes,
    int MaxEvents = SourceEventQuery.DefaultMaxEvents,
    SourceEntityKind? EntityKind = null,
    SourceRoleRead? Roles = null)
{
    /// <summary>Default event ceiling per query (§4.7.2).</summary>
    public const int DefaultMaxEvents = 2_000;
}

/// <summary>
/// ✎ integ-pi-source-wizard lane 3: a selected column with a role for reading by roles (<see cref="SourceEventQuery.Roles"/>).
/// </summary>
/// <param name="ColumnName">Column name in the source.</param>
/// <param name="Role">Role.</param>
public sealed record SourceRoleColumn(string ColumnName, SourceColumnRole Role);

/// <summary>
/// ✎ integ-pi-source-wizard lane 3: reading events by the roles of the entity's columns — a view, a custom query or a template. Event:
/// <c>Key</c> → ID, <c>Start</c>/<c>End</c>/<c>ChangedAt</c> → times, the remaining roles → attributes named after the column.
/// </summary>
/// <param name="Method">Read method.</param>
/// <param name="Sql">Custom query (only <see cref="SourceReadMethod.Sql"/>): a single SELECT with <c>@PeriodStart</c>/<c>@PeriodEnd</c>.</param>
/// <param name="Columns">Selected columns with roles.</param>
/// <param name="ChangedSinceUtc">
/// Delta: only rows with <c>ChangedAt &gt;=</c> this bound (the <c>@Modified</c> parameter of the custom query); <c>null</c> — full
/// read of the window. A delta does not prove absence — disappeared ones are not determined by it.
/// </param>
public sealed record SourceRoleRead(
    SourceReadMethod Method,
    string? Sql,
    IReadOnlyList<SourceRoleColumn> Columns,
    DateTime? ChangedSinceUtc = null)
{
    /// <summary>Column of the role <paramref name="role"/>; <c>null</c> — none.</summary>
    /// <param name="role">Role.</param>
    public string? ColumnOf(SourceColumnRole role)
        => Columns.FirstOrDefault(c => c.Role == role)?.ColumnName;

    /// <summary>
    /// Whether it is read as a delta: there is a bound and a modification-time column; a custom query — only if it really narrows by
    /// <c>@Modified</c> (✎ review #1144 MED-2: a query without the parameter reads the whole window — that is a full read, and disappeared ones are determined).
    /// </summary>
    public bool IsDelta => ChangedSinceUtc is not null
                           && ColumnOf(SourceColumnRole.ChangedAt) is not null
                           && (Method != SourceReadMethod.Sql
                               || (Sql is { } text
                                   && Integration.SqlTextScanner.Parameters(text)
                                       .Any(p => string.Equals(p.Name, "Modified", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Reading by entity roles; <c>null</c> — an entity without a method or columns (existing rows, behaviour unchanged).
    /// </summary>
    /// <param name="entity">Collection entity.</param>
    /// <param name="changedSinceUtc">Delta bound; <c>null</c> — full read.</param>
    public static SourceRoleRead? Of(Domain.Entities.External.SourceEntity entity, DateTime? changedSinceUtc = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return entity.ReadMethod is { } method && entity.Columns.Count > 0
            ? new SourceRoleRead(
                method,
                entity.SourceSql,
                [.. entity.Columns.OrderBy(c => c.Ordinal).Select(c => new SourceRoleColumn(c.ColumnName, c.Role))],
                changedSinceUtc)
            : null;
    }
}

/// <summary>Value of an event attribute: a number <b>or</b> text, never both.</summary>
/// <param name="Name">Attribute name.</param>
/// <param name="Scope">Where the attribute comes from.</param>
/// <param name="ValueNumeric">Number in the source unit.</param>
/// <param name="ValueString">Text: a digital state, an enumeration, a string that is not a number.</param>
/// <param name="SourceUnitSymbol">Source UOM; <c>null</c> — the source did not name one.</param>
public sealed record SourceEventAttribute(
    string Name,
    SourceEventAttributeScope Scope,
    decimal? ValueNumeric,
    string? ValueString,
    string? SourceUnitSymbol);

/// <summary>Source event — a neutral core concept (V-16); in PI AF it is an Event Frame.</summary>
/// <param name="EventId">Immutable event identifier in the source — the sync key.</param>
/// <param name="TemplateName">Event template.</param>
/// <param name="Name">Event name; not unique.</param>
/// <param name="StartUtc">Start, UTC.</param>
/// <param name="EndUtc">End, UTC; <c>null</c> — the event is still ongoing.</param>
/// <param name="ModifiedUtc">Last change in the source, UTC; <c>null</c> — the source does not give it.</param>
/// <param name="PrimaryElementPath">Primary element of the event; <c>null</c> — none.</param>
/// <param name="ParentId">Identifier of the parent event; <c>null</c> — a top-level event.</param>
/// <param name="Attributes">Attributes in the order in which the source returned them.</param>
public sealed record SourceEvent(
    string EventId,
    string TemplateName,
    string? Name,
    DateTime StartUtc,
    DateTime? EndUtc,
    DateTime? ModifiedUtc,
    string? PrimaryElementPath,
    string? ParentId,
    IReadOnlyList<SourceEventAttribute> Attributes);

/// <summary>Events read.</summary>
/// <param name="Events">Events in source order.</param>
/// <param name="Truncated">
/// The ceiling was reached and there were more events: the window was not read completely, and no event
/// can be marked "disappeared" in this run (§4.7.4, step 6).
/// </param>
/// <param name="ErrorCode">Source refusal code; <c>null</c> — there were no refusals.</param>
public sealed record SourceEventResult(
    IReadOnlyList<SourceEvent> Events,
    bool Truncated,
    string? ErrorCode);

/// <summary>Event template attribute in the catalog.</summary>
/// <param name="Name">Attribute name.</param>
/// <param name="Scope">Where the attribute comes from.</param>
/// <param name="SourceUnitSymbol">Source UOM; <c>null</c> — dimensionless or not named.</param>
/// <param name="DataType">Value type in source terms.</param>
public sealed record SourceEventAttributeDescriptor(
    string Name,
    SourceEventAttributeScope Scope,
    string? SourceUnitSymbol,
    string? DataType);

/// <summary>Source event template with attributes — for the configurator.</summary>
/// <param name="TemplateName">Template name.</param>
/// <param name="Attributes">Attributes of the template and the primary element.</param>
public sealed record SourceEventTemplate(
    string TemplateName,
    IReadOnlyList<SourceEventAttributeDescriptor> Attributes);

/// <summary>Current attribute values — the result of <see cref="IExternalDataSource.ReadCurrentAsync"/>.</summary>
/// <param name="Values">
/// Values read in the <b>source unit</b> (FR-16.9): <see cref="SourceDataPoint.Timestamp"/> —
/// the timestamp of the value in the source, <see cref="SourceDataPoint.Quality"/> — quality in its terms.
/// </param>
/// <param name="Failures">Paths that could not be read — each with its own reason.</param>
public sealed record CurrentValuesResult(
    IReadOnlyList<SourceDataPoint> Values,
    IReadOnlyList<CurrentValueFailure> Failures);

/// <summary>Element list — the result of <see cref="IExternalDataSource.DiscoverElementsAsync"/>.</summary>
/// <param name="Elements">Elements under the root.</param>
/// <param name="IsComplete">The list is not truncated and every element has a GUID — disappearance can be judged.</param>
public sealed record SourceElementsResult(IReadOnlyList<SourceElement> Elements, bool IsComplete);

/// <summary>Source element for reference list sync.</summary>
/// <param name="ExternalId">GUID of the AF element (<c>dic.RegistryExternalKey.ExternalId</c>); empty — cannot be matched.</param>
/// <param name="Name">Element name.</param>
/// <param name="Path">Path in the hierarchy; <c>null</c> — the source does not give it.</param>
/// <param name="ReadAddress">
/// What comes before <c>|attribute</c> in the path for <see cref="IExternalDataSource.ReadCurrentAsync"/>:
/// PI Web API — the path, PI SQL Client — the name (RTQP looks up the element with <c>WHERE e.Name = ?</c>).
/// </param>
/// <param name="TemplateName">
/// AF element template (PI Web API — <c>TemplateName</c>, PI SQL Client — an optional <c>TemplateName</c> column);
/// <c>null</c> — the source does not give it. Read by the NAE tree loading by template (human 03.11); the reference list sync does not take it.
/// </param>
public sealed record SourceElement(string ExternalId, string Name, string? Path, string ReadAddress, string? TemplateName = null);

/// <summary>PI-FLOW-C2: query for rows of a view or element template (<see cref="IExternalDataSource.ReadEntityRowsAsync"/>).</summary>
/// <param name="DataSourceId">Source.</param>
/// <param name="Kind">Entity kind: a view or an element template.</param>
/// <param name="Name">Name of the view or template (entity code).</param>
/// <param name="Attributes">Attributes (columns) that are needed; for a template query — mandatory.</param>
public sealed record SourceRowsQuery(
    int DataSourceId,
    SourceEntityKind Kind,
    string Name,
    IReadOnlyList<string> Attributes);

/// <summary>View / template-query row: an element and the values of its attributes.</summary>
/// <param name="Id"><c>ID</c> of the AF element; empty — a row without a key.</param>
/// <param name="Name">Element name.</param>
/// <param name="Values">Values by attribute (column) name; a number — <see cref="decimal"/>, otherwise — text.</param>
public sealed record SourceRow(string? Id, string? Name, IReadOnlyDictionary<string, object?> Values);

/// <summary>Rows read.</summary>
/// <param name="Rows">Rows in source order.</param>
/// <param name="IsComplete">Not truncated by the ceiling and every row has an <c>ID</c> — disappearance can be judged (D-187).</param>
/// <param name="Rejections">Refusal rows (e.g. a mapped attribute that is not among the columns); <c>null</c> — none.</param>
public sealed record SourceRowsResult(IReadOnlyList<SourceRow> Rows, bool IsComplete, IReadOnlyList<string>? Rejections = null);

/// <summary>Path whose current value was not read.</summary>
/// <param name="SourcePath">Attribute path.</param>
/// <param name="ErrorCode">
/// <c>ECR-INT-0404</c> — the attribute or element does not exist; <c>ECR-INT-0503</c> — the source answered without a value.
/// </param>
/// <param name="MessageKey">Message catalog key.</param>
public sealed record CurrentValueFailure(string SourcePath, string ErrorCode, string MessageKey);

/// <summary>What exactly <see cref="IExternalDataSource.ReadAsync"/> reads.</summary>
public enum SourceQueryKind : byte
{
    /// <summary>Raw (archive) points — as before.</summary>
    Raw = 0,

    /// <summary>
    /// Interpolated values with the <see cref="CollectionRequest.Step"/> step.
    /// An adapter that has no query of this kind configured refuses with
    /// <c>ECR-INT-0422</c> (<c>.queryKindNotConfigured</c>) rather than substituting raw ones.
    /// </summary>
    Interpolated = 1,
}

/// <summary>Window fold method (PI summary type).</summary>
public enum SourceSummaryKind : byte
{
    /// <summary>Time integral, "unit × second" (an analogue of PI Total, but without the "per day" trap).</summary>
    Total = 0,

    /// <summary>Time-weighted average over the covered time.</summary>
    Average = 1,

    /// <summary>Smallest of the usable points in the window.</summary>
    Minimum = 2,

    /// <summary>Largest of the usable points in the window.</summary>
    Maximum = 3,

    /// <summary>Number of usable points in the window.</summary>
    Count = 4,
}

/// <summary>Who computed the window value.</summary>
public enum WindowComputedBy : byte
{
    /// <summary>Local fold of raw points — the reference (<c>D-172</c>).</summary>
    Local = 0,

    /// <summary>Source summary by a configured query.</summary>
    Server = 1,
}

/// <summary>Request to fold one window.</summary>
/// <param name="DataSourceId">Source.</param>
/// <param name="SourceEntityId">Source entity.</param>
/// <param name="SourcePath">Attribute path.</param>
/// <param name="FromUtc">Window start, inclusive.</param>
/// <param name="ToUtc">Window end, exclusive.</param>
/// <param name="Summary">Fold method.</param>
/// <param name="IsStep">The series is stepped (the value holds until the next point).</param>
/// <param name="MaxGap">
/// Gap between points, beyond which the segment is a gap; <c>null</c> — no
/// threshold. It also sets the margin for looking up points outside the window (<see cref="WindowFold"/>).
/// </param>
public sealed record WindowRequest(
    int DataSourceId,
    int SourceEntityId,
    string SourcePath,
    DateTime FromUtc,
    DateTime ToUtc,
    SourceSummaryKind Summary,
    bool IsStep,
    TimeSpan? MaxGap = null)
{
    /// <summary>
    /// ✎ all1217-pi-data-flow: ID of the AF element addressed by <see cref="SourcePath"/> (an entity with a defined ID); <c>null</c> —
    /// the adapter looks up the element by name, as before. AF names are not unique — with an ID exactly this element is read.
    /// </summary>
    public string? ElementId { get; init; }
}

/// <summary>Folded window.</summary>
/// <param name="Value">Number in the source unit; <c>null</c> — there was nothing to fold.</param>
/// <param name="SourceUnitSymbol">Source UOM of the last used point.</param>
/// <param name="PointCount">Usable points inside the window.</param>
/// <param name="PercentGood">Share of the window covered by data (0–100); <c>null</c> — for point folds.</param>
/// <param name="ComputedBy">Locally or by the server.</param>
/// <param name="Gaps">Uncovered segments of the window: gaps, bad quality, failed reads.</param>
/// <param name="ErrorCode">Source refusal code; <c>null</c> — there were no refusals.</param>
public sealed record WindowResult(
    decimal? Value,
    string? SourceUnitSymbol,
    int PointCount,
    decimal? PercentGood,
    WindowComputedBy ComputedBy,
    IReadOnlyList<TimeInterval> Gaps,
    string? ErrorCode);

// ─────────────────────────────────────────────────────────────────────────────
// Types that were not in the package (Q-014). A draft for approval.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Source catalog item — what the configurator sees in the list and from which it
/// creates <c>ext.SourceEntity</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, rationale — partial</b> (first "weak"; refined after the
/// Stage 0 review). The fields correspond literally to the columns of <c>ext.SourceEntity</c>
/// (<c>02a</c> line 1342): <c>Code</c>, <c>DisplayName</c>, <c>EntityPath</c> —
/// exactly those are filled by the "source entity catalog — for the configurator, so as not to
/// type names by hand". The adapter does <b>not create artifacts in the source
/// database</b> (FR-11.2): <c>Discover</c> only reads.
/// <see cref="SourceUnitSymbol"/> was added by me, because both implementations of
/// <c>DiscoverAsync</c> write in their <c>TODO</c> "collect attributes
/// <b>with their UOM</b>": the source unit is "the most frequent source of silent
/// number discrepancies" (FR-16.9), and it must be seen already in the catalog.
/// <c>Id</c>, <c>DataSourceId</c>, <c>RegistryDefId</c>, <c>IsActive</c> are not
/// included here: these are our fields, not the source's fields.
/// </remarks>
/// <param name="Code">Code unique within the source.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="EntityPath">Path in the AF hierarchy.</param>
/// <param name="SourceUnitSymbol">UOM of the attribute in source terms; <c>null</c> — dimensionless.</param>
/// <param name="DataType">Value type in source terms.</param>
/// <param name="ExternalId">
/// Immutable identifier of the AF <b>element</b> (GUID <c>Id</c>) — what goes into
/// <c>dic.RegistryExternalKey.ExternalId</c> (FEATURE-REGISTRY-SYNC §2.1, S1).
/// For an attribute — the GUID of the element it belongs to. <c>null</c> — the source does not give it
/// (an SQL source, an overridden catalog query without an <c>ElementId</c> column).
/// </param>
/// <param name="Kind">
/// PI-FLOW-A: kind of a hierarchical catalog item (<see cref="SourceCatalogKinds"/>); <c>null</c> — the old
/// flat catalog, where the kind is derived from <paramref name="DataType"/> (<c>Element</c> or an attribute).
/// </param>
public sealed record SourceEntityDescriptor(
    string Code,
    string? DisplayName,
    string? EntityPath,
    string? SourceUnitSymbol,
    string? DataType,
    string? ExternalId = null,
    string? Kind = null);

/// <summary>
/// PI-FLOW-A: kinds of source catalog items (human's Q1 09.12: "an attribute is an entity; a template is an entity;
/// a view based on a template is also an entity; an event frame and its template are also separate entities").
/// </summary>
/// <remarks>
/// ⚠ Strings, not an enum: they go into the <c>SourceCatalogItem.Kind</c> contract as is, and the client branches precisely on them.
/// </remarks>
public static class SourceCatalogKinds
{
    /// <summary>AF element template; "Open" → its elements and template attributes.</summary>
    public const string ElementTemplate = "ElementTemplate";

    /// <summary>Attribute of an element template — "by template", does not walk on its own (Q2): the caption is always <c>template › attribute</c>.</summary>
    public const string TemplateAttribute = "TemplateAttribute";

    /// <summary>PI SQL Client view over a template (<c>[Master].[Category].[…]</c>).</summary>
    public const string TemplateView = "TemplateView";

    /// <summary>Event frame template.</summary>
    public const string EventTemplate = "EventTemplate";

    /// <summary>
    /// ✎ integ-pi-source-wizard: RTQP table function of the <c>[Master].[Category]</c> schema (with parameters); a catalog leaf.
    /// </summary>
    public const string TableFunction = "TableFunction";

    /// <summary>AF element (an instance of a template).</summary>
    public const string Element = "Element";

    /// <summary>Attribute of a specific element: the collection address <c>element|attribute</c>.</summary>
    public const string Attribute = "Attribute";

    /// <summary>
    /// "Level truncated" mark: the last row of a level when there are more rows than the catalog shows. The caption — how many are
    /// shown; there is no path (it is neither opened nor selected) — the client writes "list truncated, refine the search".
    /// </summary>
    public const string Truncated = "Truncated";

    /// <summary>Code of the <see cref="Truncated"/> item: <c>?</c> is forbidden in AF names, so it does not coincide with a name.</summary>
    public const string TruncatedCode = "?truncated";

    /// <summary>Order of kinds at a catalog level: templates first, then views, events, elements, attributes.</summary>
    public static int Rank(string? kind) => kind switch
    {
        ElementTemplate => 0,
        TemplateView => 1,
        TableFunction => 1,
        EventTemplate => 2,
        TemplateAttribute => 3,
        Element => 4,
        _ => 5,
    };
}

/// <summary>Request to read a range from the source.</summary>
/// <remarks>
/// ⚠ <b>Q-014, rationale — weak (a guess).</b> The shape is derived from
/// <c>CollectionRunner.RunAsync(int sourceEntityId, DateTime from, DateTime to, …)</c>
/// and from the table <c>itg.CollectionRun</c> (<c>SourceEntityId</c>,
/// <c>RangeFrom</c>, <c>RangeTo</c>). <see cref="SourcePath"/> is needed because the
/// natural key of <c>ext.RawDataPoint</c> is
/// <c>(SourceEntityId, SourcePath, Timestamp)</c>, and one source entity may
/// have several attributes. <see cref="MaxPoints"/> was added by me: both
/// implementations of <c>ReadAsync</c> in the <c>TODO</c> require "batches of limited size".
/// </remarks>
/// <param name="DataSourceId">Source — determines the transport and credentials.</param>
/// <param name="SourceEntityId">Source entity.</param>
/// <param name="SourcePath">Attribute path; part of the point's natural key.</param>
/// <param name="FromUtc">Range start, inclusive.</param>
/// <param name="ToUtc">Range end, exclusive.</param>
/// <param name="MaxPoints">Batch size limit.</param>
/// <param name="Kind">Query kind (HSE301 §4.3); default — raw points, as before.</param>
/// <param name="Step">Step; mandatory for <see cref="SourceQueryKind.Interpolated"/>.</param>
public sealed record CollectionRequest(
    int DataSourceId,
    int SourceEntityId,
    string SourcePath,
    DateTime FromUtc,
    DateTime ToUtc,
    int MaxPoints,
    SourceQueryKind Kind = SourceQueryKind.Raw,
    TimeSpan? Step = null)
{
    /// <summary>
    /// ✎ all1217-pi-data-flow: ID of the AF element of the address; <c>null</c> — unknown (reading by name, as before). Names
    /// of AF elements are not unique: when an ID is given, the adapter looks up the element (and its template) by ID, and the name in
    /// <see cref="SourcePath"/> is only for display and the point's natural key (there may be <c>name{ID}</c> for same-named ones).
    /// </summary>
    public string? ElementId { get; init; }
}

/// <summary>
/// ✎ all1217-pi-data-flow: an adapter that expands a template attribute with the ID of each element (AF names are not unique). A separate
/// port (like <c>IBatchCollectionSource</c>): an adapter without it is expanded via <see cref="IExternalDataSource.ExpandTemplateAttributeAsync"/>
/// without an ID, the <see cref="IExternalDataSource"/> substitutes in tests remain valid.
/// </summary>
public interface ITemplateElementExpansionSource
{
    /// <summary>Addresses <c>element|attribute</c> of each template element with an ID (same-named ones — <c>name{ID}|attribute</c>).</summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="templateAttribute">Template attribute code <c>template|attribute</c>.</param>
    /// <param name="keyOwners">
    /// ✎ review L #1312 MED-2: addresses of the entity already issued (address → element ID, <see cref="ISourceElementKeyStore"/>):
    /// an element with an issued address keeps it, new same-named ones get <c>name{ID}</c> — the point key does not move.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<SourceElementAddress>> ExpandTemplateAttributeElementsAsync(
        int dataSourceId, string templateAttribute, IReadOnlyDictionary<string, string> keyOwners, CancellationToken ct);
}

/// <summary>
/// ✎ all1217-pi-data-flow: an adapter that resolves elements by ID in one query per run (before reading values), rather than
/// a separate query per address. A separate port: an adapter without it reads by ID as it can (or by name).
/// </summary>
public interface IElementIdPrimingSource
{
    /// <summary>Prepares (caches for the run) the elements from <paramref name="elementIds"/>.</summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="elementIds">IDs of the elements of the run's addresses.</param>
    /// <param name="ct">Cancellation.</param>
    public Task PrimeElementIdsAsync(int dataSourceId, IReadOnlyCollection<string> elementIds, CancellationToken ct);
}

/// <summary>✎ all1217-pi-data-flow: collection address with the ID of the AF element (<c>null</c> — the transport does not give an ID).</summary>
/// <param name="Path">Address <c>element|attribute</c> (for same-named elements — <c>name{ID}|attribute</c>).</param>
/// <param name="ElementId">ID of the AF element.</param>
public sealed record SourceElementAddress(string Path, string? ElementId);

/// <summary>What was read from the source plus what could not be read.</summary>
/// <remarks>
/// ⚠ <b>Q-014, rationale — partial.</b> The presence of
/// <see cref="FailedIntervals"/> is not decoration, but a direct requirement of the <c>TODO</c>
/// of both implementations: "a partial batch failure is NOT a general failure: save the successful
/// points, return the failed ones to catch-up". Without this field the adapter can
/// report only "all good" or "all bad", and the coverage log
/// (<c>itg.CollectionCoverage</c>) would become untrue.
/// </remarks>
/// <param name="Points">Points in the <b>source unit</b> (FR-16.9).</param>
/// <param name="FailedIntervals">Intervals that must be collected later.</param>
/// <param name="ErrorCode">Source error code (<c>ECR-INT-0503</c>); <c>null</c> — there were no refusals.</param>
public sealed record CollectionResult(
    IReadOnlyList<SourceDataPoint> Points,
    IReadOnlyList<TimeInterval> FailedIntervals,
    string? ErrorCode)
{
    /// <summary>
    /// ✎ Audit 31.10 (G5, D-462): the answer came from the source's SECONDARY address (<c>SecondaryEndpoint</c>). The secondary server
    /// may lag: its empty or incomplete answer does not prove that there are no more points in PI, so deleting
    /// disappeared points for such a chunk is disabled (<c>Collection:DeleteMissingOnSecondary</c>, <c>false</c> by default).
    /// </summary>
    public bool ServedBySecondary { get; init; }

    /// <summary>
    /// ✎ Audit 31.10 (G6, D-462): the answer is successful, but does not qualify as evidence of "what is absent from the source" — part of the
    /// elements was not read (the timestamp cannot be parsed) or it consists only of errors (all elements
    /// <c>Good: false</c>, a system value such as a 1970 timestamp). What was read is saved, deletion of disappeared
    /// points for the chunk is not.
    /// </summary>
    public bool DeletionUnsafe { get; init; }
}

/// <summary>One point read — an <c>ext.RawDataPoint</c> row before saving.</summary>
/// <param name="SourcePath">Attribute path.</param>
/// <param name="Timestamp">Point timestamp.</param>
/// <param name="ValueNumeric">Numeric value in the source unit.</param>
/// <param name="ValueString">Text value for non-numeric tags.</param>
/// <param name="SourceUnitSymbol">Source UOM; conversion — at the boundary, with a log entry.</param>
/// <param name="Quality">Quality in source terms.</param>
public sealed record SourceDataPoint(
    string SourcePath,
    DateTime Timestamp,
    decimal? ValueNumeric,
    string? ValueString,
    string? SourceUnitSymbol,
    string? Quality);

/// <summary>Time interval; the end is exclusive.</summary>
public sealed record TimeInterval(DateTime FromUtc, DateTime ToUtc);
