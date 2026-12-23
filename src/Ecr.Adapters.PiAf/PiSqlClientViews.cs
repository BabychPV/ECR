using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// PI-FLOW-C2 (<c>D-597</c>, AC-7/AC-9): data from the views of <c>[Master].[Category]</c> and the query by template
/// <c>[Master].[Element|EventFrame].[Value]&lt;template,{attributes}&gt;</c> — the same row shape from both paths.
/// </summary>
/// <remarks>
/// Person, 09.12 (Q6/Q7): "In the original project data was taken from them" and "also do the Query by template". The choice
/// of path is by entity kind: <see cref="SourceEntityKind.TemplateView"/> → view; <see cref="SourceEntityKind.ElementTemplate"/>
/// / <see cref="SourceEntityKind.EventTemplate"/> → query by template, but only when the existing query (element /
/// event list) is NOT configured for the source: a customer-configured one works as before C2.
/// <para>
/// Three view shapes (appendix A of DESIGN-PI-FLOW): Element/wide (row = element, columns = attributes, no time) → reference
/// rows; EF/wide (row = event, columns = attributes) → unfolding into the long form <see cref="SourceEventResult"/>;
/// EF/long (<c>ParameterName</c>/<c>ParameterValue</c>) → like the events query. The shape is determined by the response columns.
/// </para>
/// ⛔ The view name — in square brackets with <c>]</c> doubled (<see cref="QuoteName"/>), the template and attribute names —
/// as an <c>N'…'</c> literal with the quote doubled (<see cref="Literal"/>); control characters — refusal. Read-only (<c>D-44</c>).
/// </remarks>
public sealed partial class PiSqlClientDataSource
{
    /// <summary>Key of the rows query of element views (Element/wide); <c>{view}</c> — the view name in brackets.</summary>
    public const string ViewQueryKey = "PiSqlClient:ViewQuery";

    /// <summary>Default text of <see cref="ViewQueryKey"/>: the whole view (current values, no time).</summary>
    public const string DefaultViewQuery = "SELECT * FROM [Master].[Category].{view}";

    /// <summary>
    /// Key of the events query from a view (EF/wide, EF/long); <c>{view}</c> — the view name, two <c>?</c> parameters — the bounds of
    /// <c>StartTime</c> [from, to).
    /// </summary>
    public const string ViewEventQueryKey = "PiSqlClient:ViewEventQuery";

    /// <summary>Default text of <see cref="ViewEventQueryKey"/>: pages — by a <c>StartTime</c> filter.</summary>
    public const string DefaultViewEventQuery =
        "SELECT * FROM [Master].[Category].{view} WHERE StartTime >= ? AND StartTime < ? ORDER BY StartTime";

    /// <summary>
    /// Key of the query by element template (current values); <c>{template}</c> — the template, <c>{columns}</c> — the specification
    /// of the value table columns (built by the adapter).
    /// </summary>
    public const string TemplateElementValuesQueryKey = "PiSqlClient:TemplateElementValuesQuery";

    /// <summary>Default text of <see cref="TemplateElementValuesQueryKey"/> — the shape of the <c>*_El_V</c> views without the artifact.</summary>
    public const string DefaultTemplateElementValuesQuery = """
        SELECT e.ID AS ElementId, e.Name AS ElementName, v.*
        FROM [Master].[Element].[Element] e
        INNER JOIN [Master].[Element].[Value]
        <
            N'{template}',
            {columns}
        > v ON e.ID = v.ElementID
        WHERE e.Template = N'{template}'
        ORDER BY e.Name
        """;

    /// <summary>
    /// Key of the query by event template; <c>{template}</c>, <c>{columns}</c> — as in <see cref="TemplateElementValuesQueryKey"/>,
    /// two <c>?</c> parameters — the bounds of <c>StartTime</c> [from, to).
    /// </summary>
    public const string TemplateEventValuesQueryKey = "PiSqlClient:TemplateEventValuesQuery";

    /// <summary>Default text of <see cref="TemplateEventValuesQueryKey"/> — the shape of EF/wide views without the artifact, with units.</summary>
    public const string DefaultTemplateEventValuesQuery = """
        SELECT ef.ID AS EventId, ef.Name AS EventName, ef.StartTime AS StartTime, ef.EndTime AS EndTime, ef.Modified AS Modified, v.*
        FROM [Master].[EventFrame].[EventFrame] ef
        INNER JOIN [Master].[EventFrame].[Value]
        <
            N'{template}',
            {columns}
        > v ON ef.ID = v.EventFrameID
        WHERE ef.Template = N'{template}' AND ef.StartTime >= ? AND ef.StartTime < ?
        ORDER BY ef.StartTime, ef.ID
        """;

    /// <summary>Refusal key "the view does not exist in PI" (AC-9).</summary>
    public const string ViewMissingKey = IExternalDataSource.ViewMissingKey;

    /// <summary>Refusal key "the query by template has no attributes set".</summary>
    public const string TemplateAttributesRequiredKey = "err.ECR-INT-0422.templateAttributesRequired";

    /// <summary>Prefix of the value column in the query by template: <c>V0</c>, <c>V1</c>, … (the attribute name is in the map).</summary>
    private const string ValueColumnPrefix = "V";

    /// <summary>Prefix of the unit column: <c>U0</c>, <c>U1</c>, ….</summary>
    private const string UnitColumnPrefix = "U";

    /// <summary>Service columns of views (not attributes), if the attributes are not named explicitly.</summary>
    private static readonly HashSet<string> MetaColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "ID", "ElementID", "EventFrameID", "EFID", "EventId", "ElementName", "EventName", "EFName",
        "Description", "Comment", "Modified", "StartTime", "EndTime", "Template", "Time", "ATID", "Category",
        "PrimaryElement", "ParentId",
    };

    /// <inheritdoc />
    public async Task<SourceRowsResult?> ReadEntityRowsAsync(SourceRowsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.Kind is not (SourceEntityKind.TemplateView or SourceEntityKind.ElementTemplate))
        {
            return null;
        }

        var source = await store.FindDataSourceAsync(query.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {query.DataSourceId} не існує або вимкнене.", query.DataSourceId);

        // The configured element list (the path to C2) remains in force for a template: live behaviour does not change.
        if (query.Kind == SourceEntityKind.ElementTemplate
            && ConfiguredQuery(settings, source.Code, ElementListQueryKey) is not null)
        {
            return null;
        }

        var view = query.Kind == SourceEntityKind.TemplateView ? query.Name : null;
        var (text, columns) = view is not null
            ? (ViewText(Query(source.Code, ViewQueryKey, DefaultViewQuery), view), null)
            : TemplateValuesText(
                Query(source.Code, TemplateElementValuesQueryKey, DefaultTemplateElementValuesQuery),
                source.Code, query.Name, query.Attributes, units: false);

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    using var command = NewCommand(connection);
                    command.CommandText = text;

                    using var reader = await ExecuteNamedAsync(command, source.Code, view, ct).ConfigureAwait(false);
                    return await ReadEntityRowsAsync(reader, MaxCatalogRows, columns is null ? query.Attributes : null, columns, ct)
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Whether <see cref="ReadEventsAsync"/> reads this query via a view or via a query by template (rather than a configured
    /// <see cref="EventQueryKey"/>).
    /// </summary>
    private bool ReadsEventRows(SourceEventQuery query, string dataSourceCode)
        => query.EntityKind == SourceEntityKind.TemplateView
           || (query.EntityKind == SourceEntityKind.EventTemplate
               && ConfiguredQuery(settings, dataSourceCode, EventQueryKey) is null);

    /// <summary>Events from a view (EF/wide, EF/long) or by a query by event template; the page is a <c>StartTime</c> filter.</summary>
    private Task<SourceEventResult> ReadEventRowsFromViewOrTemplateAsync(
        Domain.Entities.External.DataSource source, SourceEventQuery query, DateTime from, DateTime to, CancellationToken ct)
    {
        var view = query.EntityKind == SourceEntityKind.TemplateView ? query.Template : null;
        var (text, columns) = view is not null
            ? (ViewText(Query(source.Code, ViewEventQueryKey, DefaultViewEventQuery), view), null)
            : TemplateValuesText(
                Query(source.Code, TemplateEventValuesQueryKey, DefaultTemplateEventValuesQuery),
                source.Code, query.Template, [.. query.Attributes.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase)],
                units: true);

        return WithConnectionAsync(
            source,
            async connection =>
            {
                using var command = NewCommand(connection, eventQueryTimeoutSeconds);
                command.CommandText = text;
                command.Parameters.Add(clock.Parameter("from", from));
                command.Parameters.Add(clock.Parameter("to", to));

                using var reader = await ExecuteNamedAsync(command, source.Code, view, ct).ConfigureAwait(false);
                return await ReadEventViewRowsAsync(reader, source.Code, query.Template, query.MaxEvents, query.Attributes, columns, ct)
                    .ConfigureAwait(false);
            },
            ct);
    }

    /// <summary>
    /// Executes the query; a missing view — refusal <see cref="ViewMissingKey"/> without retries (AC-9). Which failures to retry —
    /// <c>transient</c>, by default <see cref="IsTransientOdbcFailure"/>.
    /// </summary>
    private Task<DbDataReader> ExecuteNamedAsync(
        OdbcCommand command, string dataSource, string? view, CancellationToken ct, Func<Exception, bool>? transient = null)
        => RetryAsync<DbDataReader>(
                async () =>
                {
                    try
                    {
                        return await ExecuteAsync(command, CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                    }
                    catch (OdbcException error) when (view is not null && IsObjectMissing(StatesOf(error), error.Message, view))
                    {
                        throw ViewMissing(dataSource, view);
                    }
                },
                transient ?? IsTransientOdbcFailure,
                ct);

    /// <summary>
    /// Whether an RTQP failure means "the object does not exist": SQLSTATE <c>42S02</c> (ODBC "base table or view not found") or text
    /// with the view name and "not found" / "does not exist" / "invalid object".
    /// </summary>
    /// <remarks>
    /// ⚠ ASSUMPTION: the exact RTQP failure text for a missing view is not visible in the dev environment (PI is unavailable);
    /// the standard ODBC state is <c>42S02</c>, the text is a fallback path. Public for tests.
    /// </remarks>
    /// <param name="states">SQLSTATE of the failure.</param>
    /// <param name="message">Failure text.</param>
    /// <param name="view">View name.</param>
    public static bool IsObjectMissing(IReadOnlyList<string> states, string? message, string view)
    {
        ArgumentNullException.ThrowIfNull(states);

        if (states.Any(s => string.Equals(s, "42S02", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return message is not null
               && message.Contains(view, StringComparison.OrdinalIgnoreCase)
               && (message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                   || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                   || message.Contains("invalid object", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Refusal "the view does not exist in PI" (AC-9, ER-I-02): nothing is deleted, the watermark does not move.</summary>
    /// <param name="dataSource">Source code.</param>
    /// <param name="view">View name.</param>
    public static BusinessRuleException ViewMissing(string dataSource, string view)
        => new(
            IExternalDataSource.QueryRefusedCode,
            $"Вʼюхи «{view}» у джерелі {dataSource} немає (шаблон міг зникнути з AF після переходу, ER-I-02): дані не прочитано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ViewMissingKey,
                ["view"] = view,
                ["dataSource"] = dataSource,
            });

    /// <summary>Name in square brackets: <c>]</c> is doubled, control characters — refusal.</summary>
    /// <param name="name">View name.</param>
    public static string QuoteName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // The same ban on control characters as for the literal.
        _ = Literal(name);
        return "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>View query text with the name substituted in brackets. Public for tests.</summary>
    /// <param name="configured">Text from <see cref="ViewQueryKey"/> / <see cref="ViewEventQueryKey"/>.</param>
    /// <param name="view">View name.</param>
    public static string ViewText(string configured, string view)
    {
        ArgumentNullException.ThrowIfNull(configured);

        return configured.Replace("{view}", QuoteName(view), StringComparison.Ordinal);
    }

    /// <summary>
    /// Text of the query by template: <c>{template}</c> — a literal, <c>{columns}</c> — one block
    /// <c>{N'attribute', NULL, N'V0', N'U0'|NULL, NULL, NULL}</c> per attribute; map "column → attribute". Public for tests.
    /// </summary>
    /// <param name="configured">Text from the query-by-template key.</param>
    /// <param name="dataSource">Source code — for the refusal.</param>
    /// <param name="template">Template.</param>
    /// <param name="attributes">Template attributes; empty — refusal <see cref="TemplateAttributesRequiredKey"/>.</param>
    /// <param name="units">Add the unit columns <c>U{n}</c>.</param>
    public static (string Text, IReadOnlyDictionary<string, string> Columns) TemplateValuesText(
        string configured, string dataSource, string template, IReadOnlyList<string> attributes, bool units)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        ArgumentNullException.ThrowIfNull(attributes);

        var names = attributes.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                $"Запит за шаблоном «{template}» джерела {dataSource}: не названо жодного атрибута (мапінгу полів немає).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = TemplateAttributesRequiredKey,
                    ["template"] = template,
                    ["dataSource"] = dataSource,
                });
        }

        var spec = new StringBuilder();
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Count; i++)
        {
            var value = ValueColumnPrefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var unit = units ? "N'" + UnitColumnPrefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "'" : "NULL";
            if (i > 0)
            {
                spec.Append(",\n    ");
            }

            spec.Append("{ N'").Append(Literal(names[i])).Append("', NULL, N'").Append(value).Append("', ").Append(unit)
                .Append(", NULL, NULL }");
            columns[value] = names[i];
        }

        // ⛔ Review #1104 (LOW): a single pass — a substituted value (a template or attribute name with `{columns}` /
        // `{template}` inside) is not expanded a second time.
        var literal = Literal(template);
        var columnsText = spec.ToString();
        var text = System.Text.RegularExpressions.Regex.Replace(
            configured,
            @"\{(template|columns)\}",
            m => m.Groups[1].Value == "template" ? literal : columnsText,
            System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        return (text, columns);
    }

    /// <summary>
    /// Element/wide rows: <c>ID</c> (<c>ElementId</c> / <c>ID</c> / <c>ElementID</c>), name (<c>ElementName</c> / <c>Name</c>),
    /// attribute values. Public for tests: an <c>OdbcDataReader</c> cannot be created from outside.
    /// </summary>
    /// <param name="reader">Open result.</param>
    /// <param name="ceiling">Row ceiling; reaching it means incomplete.</param>
    /// <param name="attributes">Which attribute columns to take; empty — all except service ones.</param>
    /// <param name="columns">Map "column → attribute" of the query by template; <c>null</c> — columns are named after attributes.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<SourceRowsResult> ReadEntityRowsAsync(
        DbDataReader reader,
        int ceiling,
        IReadOnlyCollection<string>? attributes,
        IReadOnlyDictionary<string, string>? columns,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var idColumn = First(names, "ElementId", "ID", "ElementID");
        var nameColumn = First(names, "ElementName", "Name");
        var attributeColumns = AttributeColumns(names, attributes, columns, idColumn, nameColumn);

        // ⛔ Review #1104: the mapped attribute is not among the columns — not silently: a refusal row and an incomplete snapshot (D-187),
        // like a path refusal in current values.
        var present = attributeColumns.Select(c => c.Attribute).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> requested = columns is not null ? columns.Values : attributes ?? [];
        var rejections = requested
            .Where(a => !string.IsNullOrWhiteSpace(a) && !present.Contains(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(a => $"element=—; path={a}; error=ECR-INT-0404; messageKey=err.ECR-INT-0404.sourcePathNotFound")
            .ToList();

        var rows = new List<SourceRow>();
        var complete = rejections.Count == 0;
        var read = 0;

        while (read < ceiling && await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            read++;
            var row = Row(reader);
            var id = Text(idColumn is null ? null : Column(row, idColumn));
            complete &= !string.IsNullOrWhiteSpace(id);

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (column, attribute) in attributeColumns)
            {
                var (numeric, text) = Value(Column(row, column));
                values[attribute] = numeric is { } number ? number : text;
            }

            rows.Add(new SourceRow(id, Text(nameColumn is null ? null : Column(row, nameColumn)), values));
        }

        return new SourceRowsResult(rows, complete && read < ceiling, rejections);
    }

    /// <summary>
    /// Events from a view or a query by template: EF/long (<c>ParameterName</c>/<c>AttributeName</c> + <c>ParameterValue</c>) —
    /// row = attribute; EF/wide — row = event, each attribute column is unfolded into a long-form row; an event without
    /// attribute columns (EF/meta) — an event without attributes. Public for tests.
    /// </summary>
    /// <param name="reader">Open result.</param>
    /// <param name="dataSource">Source code.</param>
    /// <param name="template">View or template — the event template by default.</param>
    /// <param name="maxEvents">Event ceiling.</param>
    /// <param name="attributes">Which attributes to keep; empty — all.</param>
    /// <param name="columns">Map "column → attribute" of the query by template; <c>null</c> — columns are named after attributes.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<SourceEventResult> ReadEventViewRowsAsync(
        DbDataReader reader,
        string dataSource,
        string template,
        int maxEvents,
        IReadOnlyCollection<SourceEventAttributeRef>? attributes,
        IReadOnlyDictionary<string, string>? columns,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var idColumn = First(names, "EventId", "EFID", "ID", "EventFrameID");
        // ⚠ `EFName`, if present: in `Dictionary_Land_V` the `Name` column is an attribute (`ef.Name AS EFName, a.*`).
        var nameColumn = First(names, "EventName", "EFName", "Name");
        var longName = First(names, "ParameterName", "AttributeName", "AttrName");
        var longValue = First(names, "ParameterValue", "AttrValue");
        var attributeColumns = longName is null
            ? AttributeColumns(names, null, columns, idColumn, nameColumn)
            : [];

        var folder = new SourceEventFolder(template, maxEvents, attributes);

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            var row = Row(reader);
            var id = Text(idColumn is null ? null : Column(row, idColumn));
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new BusinessRuleException(
                    IExternalDataSource.QueryRefusedCode,
                    $"Вʼюха чи запит за шаблоном «{template}» джерела {dataSource} повернув рядок без ID події: ключа синхронізації немає.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0422.eventIdMissing",
                        ["dataSource"] = dataSource,
                    });
            }

            var start = (DateTime)EventTime(Column(row, "StartTime"), dataSource, id, "StartTime", required: true)!;
            var end = EventTime(Column(row, "EndTime"), dataSource, id, "EndTime", required: false);
            var modified = EventTime(Column(row, "Modified"), dataSource, id, "Modified", required: false);
            var eventName = Text(nameColumn is null ? null : Column(row, nameColumn));
            var rowTemplate = Text(Column(row, "Template"));

            SourceEventRow Make(string? attribute, object? value, string? unit)
                => new(id, eventName, rowTemplate, start, end, modified, null, null, null, attribute, value, unit);

            var rowsOfEvent = longName is not null
                ? [Make(Text(Column(row, longName)), longValue is null ? null : Column(row, longValue), null)]
                : attributeColumns.Count == 0
                    ? [Make(null, null, null)]
                    : attributeColumns.Select(c => Make(
                        c.Attribute,
                        Column(row, c.Column),
                        columns is null ? null : Text(Column(row, UnitColumnPrefix + c.Column[ValueColumnPrefix.Length..])))).ToList();

            foreach (var eventRow in rowsOfEvent)
            {
                if (!folder.Add(eventRow))
                {
                    return folder.ToResult();
                }
            }
        }

        return folder.ToResult();
    }

    /// <summary>Attribute columns: the query-by-template map, named attributes or all non-service ones.</summary>
    private static List<(string Column, string Attribute)> AttributeColumns(
        IReadOnlyList<string> names,
        IReadOnlyCollection<string>? attributes,
        IReadOnlyDictionary<string, string>? columns,
        string? idColumn,
        string? nameColumn)
    {
        if (columns is not null)
        {
            return [.. names.Where(columns.ContainsKey).Select(n => (n, columns[n]))];
        }

        if (attributes is { Count: > 0 })
        {
            var wanted = attributes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. names.Where(wanted.Contains).Select(n => (n, n))];
        }

        return [.. names
            .Where(n => !MetaColumns.Contains(n)
                        && !string.Equals(n, idColumn, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(n, nameColumn, StringComparison.OrdinalIgnoreCase))
            .Select(n => (n, n))];
    }

    /// <summary>The first column from the list that is present in the response (the exact name from the response).</summary>
    private static string? First(IReadOnlyList<string> names, params string[] candidates)
        => candidates
            .Select(c => names.FirstOrDefault(n => string.Equals(n, c, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(n => n is not null);
}
