using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// One row of the long form of the events query: an event + one of its attributes (HSE301 §4.7.2).
/// </summary>
/// <remarks>
/// Time here is already UTC — it is normalized by whoever reads the query result
/// (<see cref="PiSqlClientDataSource"/>): it knows which source the row came from, and
/// a refusal can name it. The sentinel end date and the value text are parsed by
/// <see cref="SourceEventFolder"/>.
/// </remarks>
/// <param name="EventId">Event identifier in the source.</param>
/// <param name="EventName">Event name.</param>
/// <param name="Template">Event template; <c>null</c> — no column, the query's template is used.</param>
/// <param name="StartUtc">Start, UTC.</param>
/// <param name="EndUtc">End, UTC, as the source returned it (with the sentinel date).</param>
/// <param name="ModifiedUtc">Last modification, UTC.</param>
/// <param name="PrimaryElement">Primary element.</param>
/// <param name="ParentId">Parent event.</param>
/// <param name="AttrScope"><c>E</c> — an event attribute, <c>P</c> — of the primary element.</param>
/// <param name="AttrName">Attribute name; <c>null</c> — an event without attributes.</param>
/// <param name="AttrValue">Raw attribute value.</param>
/// <param name="AttrUom">UOM of the attribute.</param>
public sealed record SourceEventRow(
    string EventId,
    string? EventName,
    string? Template,
    DateTime StartUtc,
    DateTime? EndUtc,
    DateTime? ModifiedUtc,
    string? PrimaryElement,
    string? ParentId,
    string? AttrScope,
    string? AttrName,
    object? AttrValue,
    string? AttrUom);

/// <summary>
/// Folds the long form "a row per attribute" into events: grouping by
/// <see cref="SourceEventRow.EventId"/>, in order of first appearance (HSE301 F4e).
/// </summary>
/// <remarks>
/// ⛔ The grouping key is the <b>identifier</b>, not the name: two Event Frames with
/// the same name are two different events, and merging them into one would double the attributes
/// of one and lose the other.
/// <para>
/// ⚠ The ceiling counts <b>events</b>, not rows: there are as many rows per event as
/// there are attributes. An event beyond the ceiling is not added, and <see cref="Truncated"/> becomes
/// <c>true</c> — i.e. the flag is set only when there really are more events,
/// not when there are exactly as many as the ceiling. Hence the contract of the query text: the rows of one event
/// go consecutively (<c>ORDER BY StartTime, EventId</c>), otherwise the attributes of an earlier
/// event that arrived after the cut are lost.
/// </para>
/// </remarks>
public sealed class SourceEventFolder
{
    /// <summary>
    /// The end from which an event is considered not closed: PI AF writes the sentinel date
    /// <c>9999-12-31</c> to an open Event Frame, not <c>NULL</c>.
    /// </summary>
    public static readonly DateTime OpenEndSentinel = new(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string template;
    private readonly int maxEvents;
    private readonly HashSet<(string Name, SourceEventAttributeScope Scope)>? wanted;
    private readonly Dictionary<string, Draft> byId = new(StringComparer.Ordinal);
    private readonly List<Draft> order = [];

    /// <summary>Empty folder.</summary>
    /// <param name="template">Query template — for rows without the <c>Template</c> column.</param>
    /// <param name="maxEvents">Event ceiling.</param>
    /// <param name="attributes">Which attributes to keep; <c>null</c> or empty — all.</param>
    public SourceEventFolder(
        string template, int maxEvents, IReadOnlyCollection<SourceEventAttributeRef>? attributes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEvents);

        this.template = template;
        this.maxEvents = maxEvents;

        if (attributes is { Count: > 0 })
        {
            wanted = new HashSet<(string, SourceEventAttributeScope)>(
                attributes.Select(a => (a.Name, a.Scope)), NameAndScope.Instance);
        }
    }

    /// <summary>The ceiling was reached and there were more events.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Adds a row.</summary>
    /// <param name="row">Long-form row.</param>
    /// <returns><c>false</c> — the ceiling is exhausted, there is no point in reading further.</returns>
    public bool Add(SourceEventRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (Truncated)
        {
            return false;
        }

        if (!byId.TryGetValue(row.EventId, out var draft))
        {
            if (order.Count >= maxEvents)
            {
                Truncated = true;
                return false;
            }

            draft = new Draft(row, string.IsNullOrWhiteSpace(row.Template) ? template : row.Template);
            byId.Add(row.EventId, draft);
            order.Add(draft);
        }

        if (string.IsNullOrWhiteSpace(row.AttrName))
        {
            // An event without attributes — a row with AttrName = NULL (§4.7.2).
            return true;
        }

        var scope = Scope(row.AttrScope);
        if (wanted is not null && !wanted.Contains((row.AttrName, scope)))
        {
            return true;
        }

        // A repeat of the same attribute — the first wins: the row order belongs to
        // the query, and "last" is no more correct here than "first".
        if (draft.Seen.Add((row.AttrName, scope)))
        {
            var (numeric, text) = Value(row.AttrValue);
            draft.Attributes.Add(new SourceEventAttribute(row.AttrName, scope, numeric, text, row.AttrUom));
        }

        return true;
    }

    /// <summary>Folded events.</summary>
    /// <remarks>
    /// ⚠ The name is <c>ToResult</c>, not <c>Result</c>: the blocking-calls guard
    /// (<c>LayerRulesTests</c>, rule 5) reads the text and sees <c>Task.Result</c> in <c>.Result(</c>.
    /// </remarks>
    public SourceEventResult ToResult()
        => new([.. order.Select(d => d.Build())], Truncated, null);

    /// <summary>Folds all rows (a pure function).</summary>
    /// <param name="rows">Long-form rows.</param>
    /// <param name="template">Query template.</param>
    /// <param name="maxEvents">Event ceiling.</param>
    /// <param name="attributes">Which attributes to keep; <c>null</c> or empty — all.</param>
    public static SourceEventResult Fold(
        IEnumerable<SourceEventRow> rows,
        string template,
        int maxEvents,
        IReadOnlyCollection<SourceEventAttributeRef>? attributes = null)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var folder = new SourceEventFolder(template, maxEvents, attributes);
        foreach (var row in rows)
        {
            if (!folder.Add(row))
            {
                break;
            }
        }

        return folder.ToResult();
    }

    /// <summary>End of an event: <c>NULL</c> or the sentinel date — the event is still ongoing.</summary>
    /// <param name="end">End from the source.</param>
    public static DateTime? OpenEnd(DateTime? end)
        => end is { } value && value >= OpenEndSentinel ? null : end;

    /// <summary>Attribute scope: <c>P</c> — primary element, the rest — event.</summary>
    /// <remarks>
    /// ⚠ Accepted default (coordinator, 2026-09-29): <c>P</c> or <c>PrimaryElement</c>
    /// (case-insensitive, trimmed) — <see cref="SourceEventAttributeScope.PrimaryElement"/>;
    /// everything else — <c>E</c>, <c>NULL</c>, empty and <b>any unknown value</b> —
    /// <see cref="SourceEventAttributeScope.Event"/>, without refusal. The contract of the query
    /// text gives only <c>E</c>/<c>P</c> (§4.7.2), so an unknown value is a defect of the
    /// text, and the attribute will land in the event scope.
    /// </remarks>
    /// <param name="raw">Value of the <c>AttrScope</c> column.</param>
    public static SourceEventAttributeScope Scope(string? raw)
        => raw?.Trim() is { } text
           && (string.Equals(text, "P", StringComparison.OrdinalIgnoreCase)
               || string.Equals(text, nameof(SourceEventAttributeScope.PrimaryElement), StringComparison.OrdinalIgnoreCase))
            ? SourceEventAttributeScope.PrimaryElement
            : SourceEventAttributeScope.Event;

    /// <summary>Attribute value: a number or text, never both.</summary>
    /// <remarks>
    /// ⚠ The AS-IS view returns the attribute as text (<c>CAST(Value AS String)</c>).
    /// The text is parsed to <c>decimal</c> only with the <b>invariant</b> culture and
    /// <see cref="NumberStyles.Float"/> — the same as <c>CellValueReader</c>
    /// (D-30): <c>"1.5"</c> is a number, while <c>"1,5"</c> stays text, because the comma
    /// in <see cref="NumberStyles.Number"/> would be read as thousands (15), and there is no guessing of
    /// the culture from the string itself. Non-numeric (a digital state, an enumeration) — text.
    /// A typed value — by the same rule as the points.
    /// </remarks>
    /// <param name="raw">Raw value.</param>
    public static (decimal? Numeric, string? Text) Value(object? raw)
        => raw switch
        {
            string text when string.IsNullOrWhiteSpace(text) => (null, null),
            string text when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                => (number, null),
            string text => (null, text),
            _ => PiSqlClientDataSource.Value(raw),
        };

    /// <summary>The event being assembled.</summary>
    private sealed class Draft(SourceEventRow first, string templateName)
    {
        public HashSet<(string Name, SourceEventAttributeScope Scope)> Seen { get; } = new(NameAndScope.Instance);

        public List<SourceEventAttribute> Attributes { get; } = [];

        public SourceEvent Build()
            => new(
                first.EventId,
                templateName,
                first.EventName,
                first.StartUtc,
                OpenEnd(first.EndUtc),
                first.ModifiedUtc,
                first.PrimaryElement,
                first.ParentId,
                [.. Attributes]);
    }

    /// <summary>Attribute name case-insensitively, scope exactly.</summary>
    private sealed class NameAndScope : IEqualityComparer<(string Name, SourceEventAttributeScope Scope)>
    {
        public static readonly NameAndScope Instance = new();

        public bool Equals((string Name, SourceEventAttributeScope Scope) x, (string Name, SourceEventAttributeScope Scope) y)
            => x.Scope == y.Scope && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, SourceEventAttributeScope Scope) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name), obj.Scope);
    }
}
