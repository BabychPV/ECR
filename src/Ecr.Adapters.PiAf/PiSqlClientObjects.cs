using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Integration;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): objects of the RTQP schema <c>[Master].[Category]</c> — views and table functions from
/// ODBC metadata (<c>SQLTables</c>/<c>SQLProcedures</c>/<c>SQLColumns</c>, the same tree as in PI SQL Commander), and
/// preview of the first rows of a view or of a custom query.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Verified on live PI 11.12 (read-only): <c>GetSchema("Views")</c> returns the views <c>Master.Category.*_V</c>,
/// <c>GetSchema("Columns", …)</c> — columns with types in ~150 ms, <c>SELECT TOP 5 … ORDER BY StartTime DESC</c> — ~330 ms.</item>
/// <item>The configured <see cref="CatalogViewsQueryKey"/> stays first: metadata is the default path when there is no key.</item>
/// <item>⛔ Read-only (<c>D-44</c>): a custom query goes through <see cref="RequireSelectOnly"/> before connecting; values — as parameters.</item>
/// </list>
/// </remarks>
public sealed partial class PiSqlClientDataSource : ISourceObjectCatalog, IViewListingCatalogSource
{
    /// <summary>RTQP schema that holds the views and table functions over templates.</summary>
    public const string CategorySchema = "Category";

    /// <summary>Ceiling of preview rows.</summary>
    public const int MaxPreviewRows = 100;

    /// <summary>Suffix of the procedure number that some ODBC drivers append to the name (<c>Name;1</c>).</summary>
    private static readonly Regex ProcedureNumberSuffix = new(@";\d+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceObjectColumn>> ColumnsAsync(int dataSourceId, string kind, string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var procedure = kind == SourceCatalogKinds.TableFunction;
        if (!procedure && kind != SourceCatalogKinds.TemplateView)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Колонки є лише у вʼюхи чи табличної функції.");
        }

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        var columns = await WithConnectionAsync(
                source,
                connection => Task.FromResult(ReadMetadataColumns(
                    connection.GetSchema(procedure ? "ProcedureColumns" : "Columns", [null, CategorySchema, name]), name, procedure)),
                ct)
            .ConfigureAwait(false);

        // Empty — no such object (or it disappeared from AF): the same refusal as when reading a view (AC-9 PI-FLOW).
        return columns.Count == 0 && !procedure ? throw ViewMissing(source.Code, name) : columns;
    }

    /// <inheritdoc />
    public async Task<SourcePreview> PreviewAsync(int dataSourceId, SourcePreviewQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Rows, MaxPreviewRows);

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        if (query.Template is not null)
        {
            return await PreviewTemplateAsync(source, query, ct).ConfigureAwait(false);
        }

        var (text, values) = PreviewCommand(query);
        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    using var command = NewCommand(connection);
                    command.CommandText = text;
                    for (var i = 0; i < values.Count; i++)
                    {
                        command.Parameters.Add(Parameter(i, values[i]));
                    }

                    using var reader = await ExecuteNamedAsync(command, source.Code, query.View, ct).ConfigureAwait(false);
                    return await ReadPreviewRowsAsync(reader, query.Rows, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: current values of the template elements' attributes — a query by template
    /// (<see cref="TemplateElementValuesQueryKey"/>, as in the collection), the read stops after <c>n</c> rows.
    /// </summary>
    private Task<SourcePreview> PreviewTemplateAsync(
        Domain.Entities.External.DataSource source, SourcePreviewQuery query, CancellationToken ct)
    {
        var (text, columns) = TemplateValuesText(
            Query(source.Code, TemplateElementValuesQueryKey, DefaultTemplateElementValuesQuery),
            source.Code, query.Template!, query.Attributes ?? [], units: false);

        return WithConnectionAsync(
            source,
            async connection =>
            {
                using var command = NewCommand(connection);
                command.CommandText = text;

                using var reader = await ExecuteNamedAsync(command, source.Code, null, ct).ConfigureAwait(false);
                return await ReadTemplatePreviewRowsAsync(reader, columns, query.Rows, query.ElementId, ct).ConfigureAwait(false);
            },
            ct);
    }

    /// <summary>Template preview column with the element name.</summary>
    public const string PreviewElementColumn = "Element";

    /// <summary>
    /// Rows of the query by template → "Element" + attributes (columns <c>V0…</c> → attribute names); service <c>ID</c> columns are not
    /// shown. <paramref name="elementId"/> — only the rows of this element (the preview is no longer than
    /// <see cref="PiSqlClientDataSource.MaxCatalogRows"/> rows). Public for tests.
    /// </summary>
    public static async Task<SourcePreview> ReadTemplatePreviewRowsAsync(
        DbDataReader reader, IReadOnlyDictionary<string, string> attributeColumns, int rows, string? elementId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(attributeColumns);

        int? name = null;
        int? id = null;
        var values = new List<(int Ordinal, string Attribute)>();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var column = reader.GetName(i);
            if (attributeColumns.TryGetValue(column, out var attribute))
            {
                values.Add((i, attribute));
            }
            else if (name is null && (column.Equals("ElementName", StringComparison.OrdinalIgnoreCase) || column.Equals("Name", StringComparison.OrdinalIgnoreCase)))
            {
                name = i;
            }
            else if (id is null && (column.Equals("ElementId", StringComparison.OrdinalIgnoreCase) || column.Equals("ID", StringComparison.OrdinalIgnoreCase)))
            {
                id = i;
            }
        }

        var header = new List<SourcePreviewColumn> { new(PreviewElementColumn, "String") };
        header.AddRange(values.Select(v => new SourcePreviewColumn(v.Attribute, TypeOf(reader, v.Ordinal))));
        var result = new List<IReadOnlyList<object?>>();
        var truncated = false;
        var scanned = 0;

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (++scanned > MaxCatalogRows)
            {
                truncated = true;
                break;
            }

            if (elementId is not null
                && (id is null || !string.Equals(
                    Convert.ToString(reader.GetValue(id.Value), CultureInfo.InvariantCulture), elementId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (result.Count >= rows)
            {
                truncated = true;
                break;
            }

            var row = new List<object?> { name is null || reader.IsDBNull(name.Value) ? null : reader.GetValue(name.Value) };
            row.AddRange(values.Select(v => reader.IsDBNull(v.Ordinal) ? null : PreviewValue(reader.GetValue(v.Ordinal))));
            result.Add(row);
        }

        return new SourcePreview(header, result, truncated);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ElementPathsAsync(int dataSourceId, string elementId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elementId);

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        return await WithConnectionAsync(
                source,
                connection => RunAsync(
                    connection, ElementPathsCommand(source.Code, elementId), reader => ReadElementPathsAsync(reader, ct), ct),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceElementCandidate>> FindElementsByNameAsync(
        int dataSourceId, string elementName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elementName);

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        return await WithConnectionAsync(
                source,
                connection => RunAsync(
                    connection, ElementsByNameCommand(source.Code, elementName), reader => ReadElementCandidatesAsync(reader, ct), ct),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Ceiling of candidates for a single name (more is equally "ambiguous", it is enough for a person to see the first ones).</summary>
    public const int MaxElementCandidates = 50;

    /// <summary>
    /// ✎ all1217-pi-data-flow: rows <c>ElementId</c> + <c>Path</c> + <c>Name</c> → candidates grouped by ID (an element may
    /// stand in several places of the hierarchy — that is ONE candidate with several paths). Public for tests.
    /// </summary>
    public static async Task<IReadOnlyList<SourceElementCandidate>> ReadElementCandidatesAsync(DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        int? id = null, path = null, name = null;
        for (var i = 0; i < reader.FieldCount; i++)
        {
            switch (reader.GetName(i).ToUpperInvariant())
            {
                case "ELEMENTID": id = i; break;
                case "PATH": path = i; break;
                case "NAME": name = i; break;
            }
        }

        if (id is null)
        {
            throw new InvalidOperationException("Запит елементів за іменем PI SQL Client не дав колонки ElementId.");
        }

        string Text(int? ordinal)
            => ordinal is null || reader.IsDBNull(ordinal.Value)
                ? string.Empty
                : Convert.ToString(reader.GetValue(ordinal.Value), CultureInfo.InvariantCulture) ?? string.Empty;

        var order = new List<string>();
        var paths = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            var elementId = Text(id);
            if (elementId.Length == 0)
            {
                continue;
            }

            if (!paths.TryGetValue(elementId, out var list))
            {
                if (order.Count >= MaxElementCandidates)
                {
                    continue;
                }

                order.Add(elementId);
                paths[elementId] = list = [];
            }

            var parent = Text(path);
            var own = Text(name);
            var full = own.Length == 0 ? parent : (parent.EndsWith('\\') ? parent : parent + "\\") + own;
            if (full.Length > 0 && list.Count < MaxElementPaths && !list.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(full);
            }
        }

        return [.. order.Select(e => new SourceElementCandidate(e, paths[e]))];
    }

    /// <summary>Ceiling of paths of a single element.</summary>
    public const int MaxElementPaths = 20;

    /// <summary>
    /// Rows <c>Path</c> (parent path) + <c>Name</c> → full paths <c>\…\name</c>, each once, deepest first;
    /// no more than <see cref="MaxElementPaths"/>. Public for tests.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ReadElementPathsAsync(DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        int? path = null;
        int? name = null;
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var column = reader.GetName(i);
            if (column.Equals("Path", StringComparison.OrdinalIgnoreCase))
            {
                path = i;
            }
            else if (column.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                name = i;
            }
        }

        if (path is null)
        {
            throw new InvalidOperationException("Запит шляхів елемента PI SQL Client не дав колонки Path.");
        }

        var result = new List<string>();
        while (await reader.ReadRowAsync(ct).ConfigureAwait(false) && result.Count < MaxElementPaths * 2)
        {
            var parent = reader.IsDBNull(path.Value) ? string.Empty : Convert.ToString(reader.GetValue(path.Value), CultureInfo.InvariantCulture) ?? string.Empty;
            var own = name is null || reader.IsDBNull(name.Value) ? string.Empty : Convert.ToString(reader.GetValue(name.Value), CultureInfo.InvariantCulture) ?? string.Empty;
            var full = own.Length == 0 ? parent : (parent.EndsWith('\\') ? parent : parent + "\\") + own;
            if (full.Length > 0 && !result.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(full);
            }
        }

        return [.. result.OrderByDescending(p => p.Count(c => c == '\\')).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).Take(MaxElementPaths)];
    }

    /// <summary>
    /// Text and positional values of the preview: a view — <see cref="PreviewViewText"/>; a custom query — a single <c>SELECT</c>
    /// (<see cref="RequireSelectOnly"/>), <c>@PeriodStart</c>/<c>@PeriodEnd</c> → <c>?</c>. Public for tests.
    /// </summary>
    /// <param name="query">Preview query.</param>
    public static (string Text, IReadOnlyList<object?> Values) PreviewCommand(SourcePreviewQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.View is not null)
        {
            return (PreviewViewText(query.View, query.Rows, query.OrderDescColumn), []);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(query.Sql);
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PeriodStart"] = AsUtc(query.FromUtc),
            ["PeriodEnd"] = AsUtc(query.ToUtc),
        };

        return Positional(RequireSelectOnly(query.Sql), parameters);
    }

    /// <summary>
    /// <c>SELECT TOP n+1 * FROM [Master].[Category].[view] [ORDER BY [column] DESC]</c>: names — in brackets
    /// (<see cref="QuoteName"/>), <c>n</c> — an integer within <see cref="MaxPreviewRows"/>. Public for tests.
    /// </summary>
    /// <param name="view">View.</param>
    /// <param name="rows">How many rows.</param>
    /// <param name="orderDescColumn">Sort column, newest first; <c>null</c> — no sorting.</param>
    public static string PreviewViewText(string view, int rows, string? orderDescColumn)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxPreviewRows);

        // TOP n+1: one extra row is the sign "there is more" (Truncated), rather than silently exactly n.
        var text = $"SELECT TOP {(rows + 1).ToString(CultureInfo.InvariantCulture)} * FROM [Master].[{CategorySchema}].{QuoteName(view)}";
        return orderDescColumn is null ? text : $"{text} ORDER BY {QuoteName(orderDescColumn)} DESC";
    }

    /// <summary>
    /// No more than <paramref name="rows"/> rows with column types; values — for JSON: <c>Guid</c> → text,
    /// <c>DateTimeOffset</c> → UTC, bytes → hex, <c>DBNull</c> → <c>null</c>. Public for tests.
    /// </summary>
    /// <param name="reader">Result.</param>
    /// <param name="rows">Ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<SourcePreview> ReadPreviewRowsAsync(DbDataReader reader, int rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var columns = Enumerable.Range(0, reader.FieldCount)
            .Select(i => new SourcePreviewColumn(reader.GetName(i), TypeOf(reader, i)))
            .ToList();
        var result = new List<IReadOnlyList<object?>>();
        var truncated = false;

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (result.Count >= rows)
            {
                truncated = true;
                break;
            }

            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            result.Add([.. values.Select(PreviewValue)]);
        }

        return new SourcePreview(columns, result, truncated);
    }

    /// <summary>
    /// ODBC metadata (<c>SQLTables</c> / <c>SQLProcedures</c>) → catalog entries of kind <paramref name="kind"/> of the schema
    /// <see cref="CategorySchema"/> only: without duplicates, by name, search — by substring; beyond
    /// <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> — a truncation flag. Public for tests.
    /// </summary>
    /// <param name="table">Result of <c>GetSchema</c>.</param>
    /// <param name="kind"><see cref="SourceCatalogKinds.TemplateView"/> or <see cref="SourceCatalogKinds.TableFunction"/>.</param>
    /// <param name="search">Search; <c>null</c> — all.</param>
    public static IReadOnlyList<SourceEntityDescriptor> ReadMetadataObjects(DataTable table, string kind, string? search)
    {
        ArgumentNullException.ThrowIfNull(table);

        var procedure = kind == SourceCatalogKinds.TableFunction;
        var nameColumn = procedure ? "PROCEDURE_NAME" : "TABLE_NAME";
        var schemaColumn = procedure ? "PROCEDURE_SCHEM" : "TABLE_SCHEM";
        if (!table.Columns.Contains(nameColumn))
        {
            return [];
        }

        var names = table.Rows.Cast<DataRow>()
            .Where(r => !table.Columns.Contains(schemaColumn)
                        || string.Equals(Cell(r, schemaColumn), CategorySchema, StringComparison.OrdinalIgnoreCase))
            .Select(r => Cell(r, nameColumn))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => procedure ? ProcedureNumberSuffix.Replace(n!, string.Empty) : n!)
            .Where(n => search is null || n.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = names.Take(PiAfCatalogReader.MaxNodesPerLevel)
            .Select(n => new SourceEntityDescriptor(n, n, null, null, null, null, kind))
            .ToList();
        if (names.Count > PiAfCatalogReader.MaxNodesPerLevel)
        {
            result.Add(PiAfCatalogReader.TruncatedMarker(result.Count));
        }

        return result;
    }

    /// <summary>
    /// ODBC metadata (<c>SQLColumns</c> / <c>SQLProcedureColumns</c>) → columns of the object <paramref name="name"/> of the schema
    /// <see cref="CategorySchema"/> in order; for a procedure — without the return value (<c>COLUMN_TYPE = 5</c>),
    /// parameters (<c>1</c>, <c>2</c>, <c>4</c>) are flagged. Public for tests.
    /// </summary>
    /// <param name="table">Result of <c>GetSchema</c>.</param>
    /// <param name="name">Object name.</param>
    /// <param name="procedure">Table function.</param>
    public static IReadOnlyList<SourceObjectColumn> ReadMetadataColumns(DataTable table, string name, bool procedure)
    {
        ArgumentNullException.ThrowIfNull(table);

        var objectColumn = procedure ? "PROCEDURE_NAME" : "TABLE_NAME";
        var schemaColumn = procedure ? "PROCEDURE_SCHEM" : "TABLE_SCHEM";
        if (!table.Columns.Contains("COLUMN_NAME"))
        {
            return [];
        }

        var result = new List<SourceObjectColumn>();
        foreach (var row in table.Rows.Cast<DataRow>())
        {
            var owner = Cell(row, objectColumn);
            if (owner is not null
                && !string.Equals(procedure ? ProcedureNumberSuffix.Replace(owner, string.Empty) : owner, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Cell(row, schemaColumn) is { } schema && !string.Equals(schema, CategorySchema, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var columnType = Number(row, "COLUMN_TYPE");
            if (procedure && columnType == 5)
            {
                continue;
            }

            var column = Cell(row, "COLUMN_NAME");
            if (string.IsNullOrWhiteSpace(column))
            {
                continue;
            }

            bool? nullable = Cell(row, "IS_NULLABLE") switch
            {
                { } y when y.Equals("YES", StringComparison.OrdinalIgnoreCase) => true,
                { } n when n.Equals("NO", StringComparison.OrdinalIgnoreCase) => false,
                _ => Number(row, "NULLABLE") switch { 0 => false, 1 => true, _ => null },
            };

            result.Add(new SourceObjectColumn(
                procedure ? column.TrimStart('@') : column,
                Cell(row, "TYPE_NAME"),
                nullable,
                Number(row, "ORDINAL_POSITION") ?? result.Count + 1,
                procedure && columnType is 1 or 2 or 4));
        }

        return [.. result.OrderBy(c => c.IsParameter ? 0 : 1).ThenBy(c => c.Ordinal)];
    }

    /// <summary>
    /// Whether the catalog root takes views from ODBC metadata: yes when <see cref="CatalogViewsQueryKey"/> (of the source or the shared one) is not
    /// set; a set key goes first, as before integ-pi-source-wizard.
    /// </summary>
    /// <param name="dataSourceCode">Код джерела.</param>
    internal bool ReadsViewsFromMetadata(string dataSourceCode)
        => ConfiguredQuery(settings, dataSourceCode, CatalogViewsQueryKey) is null;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ debts-1216 (review #1274 LOW): a configured views query — enumerates; otherwise — whether the driver has the <c>Views</c> metadata
    /// collection (the same call as in <see cref="MetadataObjects"/>, and the same refusals → <c>false</c>).
    /// </remarks>
    public async Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);
        if (!ReadsViewsFromMetadata(source.Code))
        {
            return true;
        }

        return await WithConnectionAsync(source, connection => Task.FromResult(ViewsMetadataAvailable(connection)), ct)
            .ConfigureAwait(false);
    }

    private static bool ViewsMetadataAvailable(OdbcConnection connection)
    {
        try
        {
            _ = connection.GetSchema("Views", [null, CategorySchema]);
            return true;
        }
        catch (Exception e) when (e is OdbcException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }
    /// <summary>Views of the schema <see cref="CategorySchema"/> from ODBC metadata (catalog root).</summary>
    /// <remarks>
    /// ⚠ Table functions (<see cref="ReadMetadataObjects"/> with <see cref="SourceCatalogKinds.TableFunction"/>) do NOT go to the root
    /// yet: the existing catalog client does not know this kind and would show a function as an "Element" that could be registered as an entity.
    /// They will appear together with the wizard client (link 6 of DESIGN); the function's columns are already read (<see cref="ColumnsAsync"/>).
    /// <para>
    /// ⛔ Self-review: a driver without the "Views" metadata collection (another version of PI SQL Client) must not fail the whole catalog root
    /// (templates are already read) — then there are simply no views in the root, as before this change.
    /// </para>
    /// </remarks>
    private static IReadOnlyList<SourceEntityDescriptor> MetadataObjects(OdbcConnection connection, string? search)
    {
        try
        {
            return ReadMetadataObjects(connection.GetSchema("Views", [null, CategorySchema]), SourceCatalogKinds.TemplateView, search);
        }
        catch (Exception e) when (e is OdbcException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    private static string? TypeOf(DbDataReader reader, int ordinal)
    {
        try
        {
            // ⚠ PI SQL Client (live PI 11.12) returns an empty type name — then the column's .NET type (Guid, DateTime, Double…).
            var name = reader.GetDataTypeName(ordinal);
            return string.IsNullOrEmpty(name) ? reader.GetFieldType(ordinal)?.Name : name;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or OdbcException)
        {
            return reader.GetFieldType(ordinal)?.Name;
        }
    }

    private static object? PreviewValue(object? value) => value switch
    {
        null or DBNull => null,
        Guid g => g.ToString(),
        DateTimeOffset o => o.UtcDateTime,
        byte[] b => Convert.ToHexString(b),
        _ => value,
    };

    private static string? Cell(DataRow row, string column)
        => row.Table.Columns.Contains(column) && row[column] is not DBNull and { } value
            ? Convert.ToString(value, CultureInfo.InvariantCulture)
            : null;

    private static int? Number(DataRow row, string column)
        => int.TryParse(Cell(row, column), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}
