using System.Data.Common;
using System.Globalization;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ integ-pi-source-wizard lane 3: reading events by the roles of entity columns (DESIGN "How a view entity reads").
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>View: <c>SELECT TOP n+1 [chosen] FROM [Master].[Category].[view] WHERE [Start] &gt;= ? AND [Start] &lt; ?
/// [AND [ChangedAt] &gt;= ?] ORDER BY [Start]</c> — the event's month is determined by Start (person, 11.12); the ceiling and window are on the PI side,
/// with no unbounded scan at all.</item>
/// <item>Custom query: only a single SELECT (<see cref="RequireSelectOnly"/>, <c>D-44</c>) with BOTH bounds
/// <c>@PeriodStart</c>/<c>@PeriodEnd</c> (without them — refusal before connecting), <c>@Modified</c> — the delta bound; columns — by
/// name; the reader stops at the n+1-th event (the person's text is not rewritten).</item>
/// <item>Template: the existing query by template, attributes — the chosen columns (except the key and times).</item>
/// </list>
/// Time — only via <see cref="PiSqlClientClock"/>: bounds — as parameters, the result — already UTC.
/// </remarks>
public sealed partial class PiSqlClientDataSource
{
    /// <summary>Refusal key "custom query without period bounds".</summary>
    public const string PeriodBoundsMissingKey = "err.ECR-INT-0422.queryPeriodBoundsMissing";

    /// <summary>Refusal key "the response has no chosen column".</summary>
    public const string RoleColumnMissingKey = "err.ECR-INT-0422.roleColumnMissing";

    /// <summary>Value of <c>@Modified</c> of a custom query when the read is full: earlier than any PI event.</summary>
    public static readonly DateTime NoChangedSince = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Roles that become event attributes (the rest are ID and times).</summary>
    private static bool IsAttributeRole(SourceColumnRole role)
        => role is SourceColumnRole.Dimension or SourceColumnRole.Value or SourceColumnRole.Text;

    /// <summary>Attributes of the query by template from roles: chosen attribute columns (the key — as an attribute, if it is not <c>ID</c>).</summary>
    /// <param name="roles">Roles.</param>
    /// <param name="mapped">✎ review #1144 MED-1: attributes of event mappings (fields, narrowing) — read together with the roles.</param>
    public static IReadOnlyList<SourceEventAttributeRef> TemplateAttributes(
        SourceRoleRead roles, IReadOnlyList<SourceEventAttributeRef>? mapped = null)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var own = roles.Columns
            .Where(c => IsAttributeRole(c.Role)
                        || (c.Role == SourceColumnRole.Key
                            && !string.Equals(c.ColumnName, Domain.Entities.External.SourceEntity.RowIdColumn, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new SourceEventAttributeRef(c.ColumnName, SourceEventAttributeScope.Event));
        return [.. own.Concat(mapped ?? []).DistinctBy(a => (a.Name.ToUpperInvariant(), a.Scope))];
    }

    /// <summary>
    /// Event attributes by roles: Dimension/Value/Text columns (event scope) and mapping attributes (✎ review #1144 MED-1 —
    /// fields and narrowing of existing SourceEventMap; scope — as in the mapping), without duplicates.
    /// </summary>
    /// <param name="roles">Roles.</param>
    /// <param name="mapped">Mapping attributes.</param>
    public static IReadOnlyList<SourceEventAttributeRef> RoleAttributes(
        SourceRoleRead roles, IReadOnlyList<SourceEventAttributeRef>? mapped)
    {
        ArgumentNullException.ThrowIfNull(roles);
        return [.. roles.Columns.Where(c => IsAttributeRole(c.Role))
            .Select(c => new SourceEventAttributeRef(c.ColumnName, SourceEventAttributeScope.Event))
            .Concat(mapped ?? [])
            .DistinctBy(a => (a.Name.ToUpperInvariant(), a.Scope))];
    }

    /// <summary>
    /// Text and positional values of a read by roles (view or custom query). Public for tests.
    /// </summary>
    /// <param name="name">View name (entity code); not used for a query.</param>
    /// <param name="roles">Roles; method — <see cref="SourceReadMethod.View"/> or <see cref="SourceReadMethod.Sql"/>.</param>
    /// <param name="fromUtc">Window start, inclusive.</param>
    /// <param name="toUtc">Window end, exclusive.</param>
    /// <param name="maxEvents">Event ceiling; the view reads <c>TOP maxEvents+1</c> (the extra row is the sign "there is more").</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-INT-0422</c>: the query is not a SELECT, has no period bounds, a parameter without a value; a view without a Start column.
    /// </exception>
    /// <param name="mapped">✎ review #1144 MED-1: mapping attributes — the view reads these columns too.</param>
    public static (string Text, IReadOnlyList<object?> Values) RoleEventCommand(
        string name, SourceRoleRead roles, DateTime fromUtc, DateTime toUtc, int maxEvents,
        IReadOnlyList<SourceEventAttributeRef>? mapped = null)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEvents);
        if (toUtc <= fromUtc)
        {
            throw new ArgumentException("Вікно читання порожнє або перевернуте.", nameof(toUtc));
        }

        var start = roles.ColumnOf(SourceColumnRole.Start);
        var changed = roles.ColumnOf(SourceColumnRole.ChangedAt);
        var from = AsUtc(fromUtc);
        var to = AsUtc(toUtc);

        if (roles.Method == SourceReadMethod.Sql)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(roles.Sql, nameof(roles));
            var text = RequireSelectOnly(roles.Sql);
            if (!HasPeriodBounds(text))
            {
                throw new BusinessRuleException(
                    IExternalDataSource.QueryRefusedCode,
                    "Власний запит сутності не має обох меж @PeriodStart і @PeriodEnd: читання без меж періоду не виконується.",
                    new Dictionary<string, object?> { ["messageKey"] = PeriodBoundsMissingKey });
            }

            var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["PeriodStart"] = from,
                ["PeriodEnd"] = to,
                ["Modified"] = roles.IsDelta ? AsUtc(roles.ChangedSinceUtc!.Value) : NoChangedSince,
            };
            return Positional(text, parameters);
        }

        if (roles.Method != SourceReadMethod.View)
        {
            throw new ArgumentException($"Спосіб {roles.Method} читає наявний запит за шаблоном.", nameof(roles));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (start is null)
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                $"Вʼюха «{name}» читається за роллю Start, а її не обрано.",
                new Dictionary<string, object?> { ["messageKey"] = RoleColumnMissingKey, ["column"] = "Start" });
        }

        var columns = string.Join(
            ", ",
            roles.Columns.Select(c => c.ColumnName).Concat((mapped ?? []).Select(a => a.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(QuoteName));
        var startColumn = QuoteName(start);
        var sql = new StringBuilder()
            .Append("SELECT TOP ").Append((maxEvents + 1).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(columns)
            .Append(" FROM [Master].[").Append(CategorySchema).Append("].").Append(QuoteName(name))
            .Append(" WHERE ").Append(startColumn).Append(" >= ? AND ").Append(startColumn).Append(" < ?");
        var values = new List<object?> { from, to };
        if (roles.IsDelta)
        {
            sql.Append(" AND ").Append(QuoteName(changed!)).Append(" >= ?");
            values.Add(AsUtc(roles.ChangedSinceUtc!.Value));
        }

        sql.Append(" ORDER BY ").Append(startColumn);
        return (sql.ToString(), values);
    }

    /// <summary>Whether the text has both period bounds (the same parse as the parameter substitution).</summary>
    /// <param name="text">Query text.</param>
    public static bool HasPeriodBounds(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var names = SqlTextScanner.Parameters(text).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("PeriodStart") && names.Contains("PeriodEnd");
    }

    /// <summary>
    /// Result rows by roles → events: <c>Key</c> → ID (empty — refusal), <c>Start</c> (required),
    /// <c>End</c>, <c>ChangedAt</c> → times; Dimension/Value/Text → attributes named after the column. No more than
    /// <paramref name="maxEvents"/> events: the next one is <see cref="SourceEventResult.Truncated"/> and the read stops.
    /// A chosen column is missing from the response — refusal (the person's query changed). Public for tests.
    /// </summary>
    /// <param name="reader">Open result (time already UTC).</param>
    /// <param name="dataSource">Source code.</param>
    /// <param name="template">Entity name — the event template.</param>
    /// <param name="roles">Roles.</param>
    /// <param name="maxEvents">Event ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="mapped">✎ review #1144 MED-1: attributes of event mappings (fields, narrowing) — also columns of the response.</param>
    public static async Task<SourceEventResult> ReadRoleRowsAsync(
        DbDataReader reader, string dataSource, string template, SourceRoleRead roles, int maxEvents, CancellationToken ct,
        IReadOnlyList<SourceEventAttributeRef>? mapped = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(roles);

        var attributes = RoleAttributes(roles, mapped);
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expected = roles.Columns.Select(c => c.ColumnName).Concat(attributes.Select(a => a.Name));
        if (expected.FirstOrDefault(c => !names.Contains(c)) is { } absent)
        {
            // ⛔ A role column or a mapping field/narrowing is missing from the response — a refusal naming it, rather than a silent "unknown" for every
            // event (review #1144 MED-1).
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                $"Відповідь джерела {dataSource} для «{template}» не має колонки «{absent}» (обраної чи потрібної мапінгу).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = RoleColumnMissingKey,
                    ["column"] = absent,
                    ["dataSource"] = dataSource,
                });
        }

        var key = roles.ColumnOf(SourceColumnRole.Key)
                  ?? throw new ArgumentException("Reading by roles requires a Key column.", nameof(roles));
        var start = roles.ColumnOf(SourceColumnRole.Start)
                    ?? throw new ArgumentException("Події читаються за роллю Start.", nameof(roles));
        var end = roles.ColumnOf(SourceColumnRole.End);
        var changed = roles.ColumnOf(SourceColumnRole.ChangedAt);

        var folder = new SourceEventFolder(template, maxEvents);
        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            var row = Row(reader);
            var id = Text(Column(row, key));
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new BusinessRuleException(
                    IExternalDataSource.QueryRefusedCode,
                    $"Джерело {dataSource} повернуло рядок «{template}» без ключа «{key}»: ключа синхронізації немає.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0422.eventIdMissing",
                        ["dataSource"] = dataSource,
                    });
            }

            var startUtc = (DateTime)EventTime(Column(row, start), dataSource, id, start, required: true)!;
            var endUtc = end is null ? null : EventTime(Column(row, end), dataSource, id, end, required: false);
            var modifiedUtc = changed is null ? null : EventTime(Column(row, changed), dataSource, id, changed, required: false);

            SourceEventRow Make(SourceEventAttributeRef? attribute, object? value)
                => new(
                    id, null, null, startUtc, endUtc, modifiedUtc, null, null,
                    attribute is null ? null : attribute.Scope == SourceEventAttributeScope.PrimaryElement ? "P" : "E",
                    attribute?.Name, value, null);

            var rowsOfEvent = attributes.Count == 0
                ? [Make(null, null)]
                : attributes.Select(a => Make(a, Column(row, a.Name))).ToList();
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

    /// <summary>Read by roles: a view or a custom query — <see cref="RoleEventCommand"/>; a template — the existing query.</summary>
    private Task<SourceEventResult> ReadRoleEventsAsync(
        Domain.Entities.External.DataSource source, SourceEventQuery query, SourceRoleRead roles, DateTime from, DateTime to,
        CancellationToken ct)
    {
        if (roles.Method == SourceReadMethod.Template)
        {
            return ReadEventRowsFromViewOrTemplateAsync(
                source, query with { Attributes = TemplateAttributes(roles, query.Attributes), Roles = null }, from, to, ct);
        }

        var (text, values) = RoleEventCommand(query.Template, roles, from, to, query.MaxEvents, query.Attributes);
        var view = roles.Method == SourceReadMethod.View ? query.Template : null;
        return WithConnectionAsync(
            source,
            async connection =>
            {
                using var command = NewCommand(connection, eventQueryTimeoutSeconds);
                command.CommandText = text;
                for (var i = 0; i < values.Count; i++)
                {
                    command.Parameters.Add(Parameter(i, values[i]));
                }

                using var reader = await ExecuteNamedAsync(command, source.Code, view, ct).ConfigureAwait(false);
                return await ReadRoleRowsAsync(reader, source.Code, query.Template, roles, query.MaxEvents, ct, query.Attributes).ConfigureAwait(false);
            },
            ct);
    }
}
