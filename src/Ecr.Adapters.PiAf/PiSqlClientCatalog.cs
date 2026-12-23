using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Globalization;
using Ecr.Application.Integration;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// PI-FLOW-A (<c>D-597</c>): PI SQL Client hierarchical catalog - template → elements and template attributes → element attributes.
/// </summary>
/// <remarks>
/// ⛔ A colleague of the human, 09.12: "Attribute names alone say nothing, we also need the entities these attributes are attached to".
/// The flat catalog (<see cref="DefaultCatalogQuery"/>) returned hundreds of <c>Name_En</c> rows with no owner; here each
/// attribute is labeled with the chain <c>template › element › attribute</c>, and the root consists of element templates, views and event templates.
/// <para>
/// One PI call per node expansion (the root takes two: element templates and event templates; views a third, only if
/// <see cref="CatalogViewsQueryKey"/> is configured). Table and column names are only those present in the export of the current solution
/// (<c>ECR_01_Air_PISqlClientExportedObjects.sql</c>: <c>e.Template</c>, <c>ef.TemplateID</c>, <c>et.Id</c>) and in
/// <see cref="DefaultCatalogQuery"/>; each query is overridden by the key <c>PiSqlClient:[code:]...</c>.
/// </para>
/// ⛔ Read-only (<c>D-44</c>).
/// </remarks>
public sealed partial class PiSqlClientDataSource : ISearchableCatalogSource, ITemplateElementExpansionSource
{
    /// <summary>Element templates of the AF database; column <c>TemplateName</c>.</summary>
    public const string DefaultCatalogTemplatesQuery = """
        SELECT et.Name AS TemplateName
        FROM [Master].[Element].[ElementTemplate] et
        ORDER BY et.Name
        """;

    /// <summary>
    /// Override key for <see cref="DefaultCatalogTemplatesQuery"/>: the query must return the column <c>TemplateName</c>
    /// (other columns and order - any). ⚠ SQL search is added only to the default text.
    /// </summary>
    public const string CatalogTemplatesQueryKey = "PiSqlClient:CatalogTemplatesQuery";

    /// <summary>Event frame templates of the AF database; column <c>TemplateName</c>.</summary>
    public const string DefaultCatalogEventTemplatesQuery = """
        SELECT eft.Name AS TemplateName
        FROM [Master].[EventFrame].[EventFrameTemplate] eft
        ORDER BY eft.Name
        """;

    /// <summary>
    /// Override key for <see cref="DefaultCatalogEventTemplatesQuery"/>: column <c>TemplateName</c> (other columns and
    /// order - any).
    /// </summary>
    public const string CatalogEventTemplatesQueryKey = "PiSqlClient:CatalogEventTemplatesQuery";

    /// <summary>
    /// Template elements with their attributes (parameter <c>?</c> - template name): both the
    /// elements and the template attributes are derived from this same row - one call per node.
    /// </summary>
    public const string DefaultCatalogTemplateQuery = """
        SELECT e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE e.Template = ?
        ORDER BY e.Name, a.Name
        """;

    /// <summary>
    /// ✎ all1217-pi-data-flow: attributes of an element template from <c>[Master].[Element].[AttributeTemplate]</c> (parameter <c>?</c> -
    /// template name; those inherited from the base template too). Together with <see cref="DefaultCatalogTemplateElementListQuery"/>
    /// replaces the default <see cref="DefaultCatalogTemplateQuery"/>: that one read the product "elements × attributes" and on a template with
    /// thousands of elements hit the <see cref="PiSqlClientDataSource.MaxCatalogRows"/> ceiling (Flert_real 17.12:
    /// FlareValve_EDV - 150 × 48 = 7,202 rows versus 48 + 150).
    /// </summary>
    public const string DefaultCatalogTemplateAttributesQuery = """
        SELECT at.Name AS AttributeName, at.UnitOfMeasure AS Uom, at.ValueType AS DataType
        FROM [Master].[Element].[AttributeTemplate] at
        WHERE at.ElementTemplate = ?
        ORDER BY at.Name
        """;

    /// <summary>Override key for <see cref="DefaultCatalogTemplateAttributesQuery"/>: columns <c>AttributeName</c>, <c>Uom</c>, <c>DataType</c>.</summary>
    public const string CatalogTemplateAttributesQueryKey = "PiSqlClient:CatalogTemplateAttributesQuery";

    /// <summary>Template elements with <c>ID</c> (parameter <c>?</c> - template name): names in AF are not unique, the node is by <c>ID</c>.</summary>
    public const string DefaultCatalogTemplateElementListQuery = """
        SELECT e.ID AS ElementId, e.Name AS ElementName
        FROM [Master].[Element].[Element] e
        WHERE e.Template = ?
        ORDER BY e.Name
        """;

    /// <summary>Override key for <see cref="DefaultCatalogTemplateElementListQuery"/>: columns <c>ElementName</c>, optional <c>ElementId</c>.</summary>
    public const string CatalogTemplateElementListQueryKey = "PiSqlClient:CatalogTemplateElementListQuery";

    /// <summary>
    /// ✎ all1217-pi-data-flow: all AF hierarchy paths of an element (parameter <c>?</c> - <c>ID</c>): an element may stand in several
    /// places (references, aggregates), and element names repeat - the full path tells them apart. Columns <c>Path</c>
    /// (parent path with a trailing <c>\</c>) and <c>Name</c>.
    /// </summary>
    public const string DefaultElementPathsQuery = """
        SELECT eh.Path AS Path, eh.Name AS Name
        FROM [Master].[Element].[ElementHierarchy] eh
        WHERE eh.ElementID = ?
        """;

    /// <summary>
    /// ✎ all1217-pi-data-flow: elements by name (parameter - name): <c>ElementId</c>, <c>Path</c> (parent path),
    /// <c>Name</c>; one row per each place of the element in the hierarchy.
    /// </summary>
    public const string DefaultElementsByNameQuery = """
        SELECT eh.ElementID AS ElementId, eh.Path AS Path, eh.Name AS Name
        FROM [Master].[Element].[ElementHierarchy] eh
        WHERE eh.Name = ?
        """;

    /// <summary>Override key for <see cref="DefaultElementsByNameQuery"/>.</summary>
    public const string ElementsByNameQueryKey = "PiSqlClient:ElementsByNameQuery";

    /// <summary>Override key for <see cref="DefaultElementPathsQuery"/>.</summary>
    public const string ElementPathsQueryKey = "PiSqlClient:ElementPathsQuery";

    /// <summary>
    /// Override key for <see cref="DefaultCatalogTemplateQuery"/> (parameter - template name): columns
    /// <c>ElementName</c>, <c>AttributeName</c>, <c>Uom</c>, <c>DataType</c>, optional <c>ElementId</c> - in any
    /// order. Without <c>ElementId</c> the element node is addressed by name (<see cref="CatalogElementQueryKey"/>).
    /// </summary>
    public const string CatalogTemplateQueryKey = "PiSqlClient:CatalogTemplateQuery";

    /// <summary>
    /// Attributes of an element by NAME (parameter <c>?</c> - element name) together with the template - for the owner label.
    /// Columns: <c>TemplateName</c> (optional), <c>ElementName</c>, <c>AttributeName</c>, <c>Uom</c>,
    /// <c>DataType</c>, <c>ElementId</c> (optional) - in any order. A node without <c>ID</c>: an overridden
    /// template query without the <c>ElementId</c> column.
    /// </summary>
    public const string DefaultCatalogElementQuery = """
        SELECT e.Template AS TemplateName, e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE e.Name = ?
        ORDER BY a.Name
        """;

    /// <summary>
    /// Override key for <see cref="DefaultCatalogElementQuery"/>: the parameter is the element NAME, as before PI-FLOW (review
    /// #1092: existing customer overrides by name must not silently return empty).
    /// </summary>
    public const string CatalogElementQueryKey = "PiSqlClient:CatalogElementQuery";

    /// <summary>
    /// Attributes of an element by <c>ID</c> (parameter <c>?</c> - the element <c>ID</c> from a template node
    /// <see cref="ElementNodePrefix"/>). Columns - as in <see cref="DefaultCatalogElementQuery"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ By <c>ID</c>, not by name: AF element names are not unique, and <c>WHERE e.Name = ?</c> merged the attributes
    /// of same-named elements from different branches (review #1089). The collection address stays <c>element|attribute</c>.
    /// </remarks>
    public const string DefaultCatalogElementByIdQuery = """
        SELECT e.Template AS TemplateName, e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE a.ElementID = ?
        ORDER BY a.Name
        """;

    /// <summary>
    /// Override key for <see cref="DefaultCatalogElementByIdQuery"/> (parameter - element <c>ID</c>). Separate from
    /// <see cref="CatalogElementQueryKey"/>, because the parameter value is different.
    /// </summary>
    public const string CatalogElementByIdQueryKey = "PiSqlClient:CatalogElementByIdQuery";

    /// <summary>
    /// PI-FLOW-C: template elements (parameter <c>?</c> - template name) for collecting a template attribute; column
    /// <c>ElementName</c>. The same shape as <see cref="DefaultCatalogTemplateQuery"/>, elements only.
    /// </summary>
    /// ✎ all1217-pi-data-flow: + <c>ElementId</c> (optional in an override) - AF names are not unique, collection reads by ID.
    public const string DefaultTemplateElementsQuery = """
        SELECT e.Name AS ElementName, e.ID AS ElementId
        FROM [Master].[Element].[Element] e
        WHERE e.Template = ?
        ORDER BY e.Name
        """;

    /// <summary>Override key for <see cref="DefaultTemplateElementsQuery"/>.</summary>
    public const string TemplateElementsQueryKey = "PiSqlClient:TemplateElementsQuery";

    /// <summary>
    /// PI SQL Client views: column <c>ViewName</c> and optional <c>TemplateName</c> - in any order
    /// (a row is read whole, columns are looked up by name). ⚠ There is NO default text: the system
    /// RTQP view listing has not been verified in the development environment (PI is unavailable from the development machine), and an invented default
    /// would look like a working setting (the same principle as <see cref="SummaryQueryKey"/>).
    /// ✎ integ-pi-source-wizard (11.12, verified on live PI): without the key, root views are taken from
    /// ODBC metadata (<see cref="ReadMetadataObjects"/>), not by an invented query; the key, if set, goes first.
    /// </summary>
    public const string CatalogViewsQueryKey = "PiSqlClient:CatalogViewsQuery";

    /// <summary>Path prefix of an element node: followed by the AF element <c>ID</c>.</summary>
    public const string ElementNodePrefix = "?element=";

    /// <summary>Path of an element node by its <c>ID</c>.</summary>
    public static string ElementNode(string elementId) => ElementNodePrefix + elementId;

    /// <summary>Path prefix of an "element template" node.</summary>
    /// <remarks>
    /// ⚠ <c>?</c> is forbidden in AF names, so a template path will match neither an element name nor a node
    /// <see cref="ElementNodePrefix"/>.
    /// </remarks>
    public const string TemplateNodePrefix = "?template=";

    /// <summary>Path of an element template node.</summary>
    public static string TemplateNode(string template) => TemplateNodePrefix + template;

    /// <summary>Owner chain label: <c>template › element › attribute</c>.</summary>
    public static string Chain(params string?[] parts)
        => string.Join(" › ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <inheritdoc />
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct)
        => BrowseAsync(dataSourceId, parentPath, null, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, string? search, CancellationToken ct)
    {
        // An element node has no children in this catalog - only attributes (AttributesAsync): without a PI call.
        if (parentPath is not null && !parentPath.StartsWith(TemplateNodePrefix, StringComparison.Ordinal))
        {
            return [];
        }

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    if (parentPath is null)
                    {
                        var result = new List<SourceEntityDescriptor>();
                        foreach (var root in RootCommands(source.Code, search))
                        {
                            result.AddRange(await RunAsync(
                                    connection, root, reader => ReadRootNamesAsync(reader, root.Kind, ct), ct)
                                .ConfigureAwait(false));
                        }

                        // ✎ integ-pi-source-wizard (AC-0): without a configured views query - views
                        // `[Master].[Category]` from ODBC metadata (the same tree as PI SQL Commander).
                        if (ReadsViewsFromMetadata(source.Code))
                        {
                            result.AddRange(MetadataObjects(connection, Term(search)));
                        }

                        return result;
                    }

                    var template = parentPath[TemplateNodePrefix.Length..];
                    var node = new List<SourceEntityDescriptor>();
                    foreach (var command in TemplateCommands(source.Code, template, search))
                    {
                        node.AddRange(await RunAsync(
                                connection, command, reader => ReadTemplateNodeAsync(reader, template, ct), ct)
                            .ConfigureAwait(false));
                    }

                    return TemplateNodeOrdered(node);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct)
        => AttributesAsync(dataSourceId, elementPath, null, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, string? search, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elementPath);

        // Template node: its attributes were already returned by BrowseAsync in the same call.
        if (elementPath.StartsWith(TemplateNodePrefix, StringComparison.Ordinal))
        {
            return [];
        }

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        return await WithConnectionAsync(
                source,
                connection => RunAsync(
                    connection,
                    ElementCommand(source.Code, elementPath, search),
                    reader => ReadElementAttributesAsync(reader, ct),
                    ct),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// PI-FLOW-C (DESIGN §1a): template attribute <c>template|attribute</c> → <c>element|attribute</c> for EVERY element
    /// of the template - without a ceiling (review #1092: the catalog ceiling <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> silently lost
    /// elements beyond a thousand); one connection, pages by key <c>e.Name &gt; ?</c> (<see cref="ReadAllTemplateElementsAsync"/>).
    /// </summary>
    /// <remarks>A code without <c>|</c> or with an empty part is not a collection address - an empty list.</remarks>
    public async Task<IReadOnlyList<string>> ExpandTemplateAttributeAsync(
        int dataSourceId, string templateAttribute, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateAttribute);

        var split = templateAttribute.IndexOf('|', StringComparison.Ordinal);
        if (split <= 0 || split == templateAttribute.Length - 1)
        {
            return [];
        }

        var template = templateAttribute[..split];
        var attribute = templateAttribute[(split + 1)..];

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        var elements = await WithConnectionAsync(
                source,
                connection => ReadAllTemplateElementsAsync(
                    source.Code, template, (command, read) => RunAsync(connection, command, read, ct), ct),
                ct)
            .ConfigureAwait(false);

        return [.. elements.Select(element => $"{element}|{attribute}")];
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: <see cref="ExpandTemplateAttributeAsync"/> with each element's ID. Same-named elements
    /// of a template (AF names are not unique) - separate addresses <c>name{ID}|attribute</c>; unique names - <c>name|attribute</c>, as
    /// before (raw points of existing addresses do not move).
    /// </summary>
    public async Task<IReadOnlyList<SourceElementAddress>> ExpandTemplateAttributeElementsAsync(
        int dataSourceId, string templateAttribute, IReadOnlyDictionary<string, string> keyOwners, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateAttribute);
        ArgumentNullException.ThrowIfNull(keyOwners);

        var split = templateAttribute.IndexOf('|', StringComparison.Ordinal);
        if (split <= 0 || split == templateAttribute.Length - 1)
        {
            return [];
        }

        var template = templateAttribute[..split];
        var attribute = templateAttribute[(split + 1)..];

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        var elements = await WithConnectionAsync(
                source,
                connection => ReadAllTemplateElementIdsAsync(
                    source.Code, template, (command, read) => RunAsync(connection, command, read, ct), ct),
                ct)
            .ConfigureAwait(false);

        return ElementAddresses(elements, attribute, keyOwners);
    }

    /// <summary>
    /// Collection addresses of template elements. ✎ review L #1312 MED-2: the address is part of the natural key of a raw point and NEVER
    /// moves:
    /// <list type="number">
    /// <item>an element that has already been issued an address (<paramref name="owners"/>: address → ID) keeps it - after a twin appears, after
    /// a rename, and after the twin disappears;</item>
    /// <item>otherwise <c>name|attribute</c> - only if the name is unique in the template and this address has not yet been issued to anyone;</item>
    /// <item>otherwise (same-named, or <c>name|attribute</c> belongs to another, including a vanished, element) - <c>name{ID}|attribute</c>.</item>
    /// </list>
    /// An element without ID - <c>name|attribute</c>, as before ID. <c>{}</c> are forbidden in AF names - there is no clash with a real name.
    /// </summary>
    internal static List<SourceElementAddress> ElementAddresses(
        IReadOnlyList<TemplateElement> elements, string attribute, IReadOnlyDictionary<string, string>? owners = null)
    {
        owners ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var suffix = "|" + attribute;
        var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, id) in owners)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                owned.TryAdd(id, path);
            }
        }

        var duplicated = elements
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return [.. elements.Select(Address)];

        SourceElementAddress Address(TemplateElement e)
        {
            var plain = $"{e.Name}{suffix}";
            if (e.Id is not { } id)
            {
                return new SourceElementAddress(plain, null);
            }

            if (owned.TryGetValue(id, out var kept))
            {
                return new SourceElementAddress(kept, id);
            }

            return !duplicated.Contains(e.Name) && !owners.ContainsKey(plain)
                ? new SourceElementAddress(plain, id)
                : new SourceElementAddress($"{e.Name}{{{id}}}{suffix}", id);
        }
    }

    /// <summary>Catalog command parameter.</summary>
    internal sealed record CatalogParameter(string Name, OdbcType Type, object Value);

    /// <summary>
    /// Catalog command: entry kind, text and parameters - separate from execution (a testable seam: there is no live RTQP).
    /// </summary>
    internal sealed record CatalogCommand(string Kind, string Text, IReadOnlyList<CatalogParameter> Parameters);

    /// <summary>Root commands: element templates, views (only with key <see cref="CatalogViewsQueryKey"/>), event templates.</summary>
    internal IReadOnlyList<CatalogCommand> RootCommands(string dataSourceCode, string? search)
    {
        var term = Term(search);
        var result = new List<CatalogCommand>
        {
            Command(dataSourceCode, CatalogTemplatesQueryKey, DefaultCatalogTemplatesQuery, SourceCatalogKinds.ElementTemplate, "et.Name LIKE ?", term),
        };

        if (ConfiguredQuery(settings, dataSourceCode, CatalogViewsQueryKey) is { } views)
        {
            result.Add(new CatalogCommand(SourceCatalogKinds.TemplateView, views, []));
        }

        result.Add(Command(
            dataSourceCode, CatalogEventTemplatesQueryKey, DefaultCatalogEventTemplatesQuery, SourceCatalogKinds.EventTemplate,
            "eft.Name LIKE ?", term));

        return result;
    }

    /// <summary>
    /// Template node commands: an overridden <see cref="CatalogTemplateQueryKey"/> - as it was (one command); otherwise - template
    /// attributes and the element list separately (two calls, each O(n), not O(elements × attributes)).
    /// </summary>
    internal IReadOnlyList<CatalogCommand> TemplateCommands(string dataSourceCode, string template, string? search)
    {
        if (ConfiguredQuery(settings, dataSourceCode, CatalogTemplateQueryKey) is not null)
        {
            return [TemplateCommand(dataSourceCode, template, search)];
        }

        var term = Term(search);
        return
        [
            Command(
                dataSourceCode, CatalogTemplateAttributesQueryKey, DefaultCatalogTemplateAttributesQuery,
                SourceCatalogKinds.TemplateAttribute, "at.Name LIKE ?", term, Text("template", template)),
            Command(
                dataSourceCode, CatalogTemplateElementListQueryKey, DefaultCatalogTemplateElementListQuery,
                SourceCatalogKinds.Element, "e.Name LIKE ?", term, Text("template", template)),
        ];
    }

    /// <summary>A template node from several reads: template attributes, then elements, the truncation marker - one, last.</summary>
    internal static IReadOnlyList<SourceEntityDescriptor> TemplateNodeOrdered(IReadOnlyList<SourceEntityDescriptor> items)
    {
        var truncated = items.Any(i => i.Kind == SourceCatalogKinds.Truncated);
        var result = items.Where(i => i.Kind == SourceCatalogKinds.TemplateAttribute)
            .Concat(items.Where(i => i.Kind != SourceCatalogKinds.TemplateAttribute && i.Kind != SourceCatalogKinds.Truncated))
            .ToList();
        if (truncated)
        {
            result.Add(PiAfCatalogReader.TruncatedMarker(result.Count));
        }

        return result;
    }

    /// <summary>Command for element hierarchy paths by <c>ID</c>.</summary>
    internal CatalogCommand ElementsByNameCommand(string dataSourceCode, string elementName)
        => Command(
            dataSourceCode, ElementsByNameQueryKey, DefaultElementsByNameQuery, SourceCatalogKinds.Element, null, null,
            Text("name", elementName));

    internal CatalogCommand ElementPathsCommand(string dataSourceCode, string elementId)
        => Command(
            dataSourceCode, ElementPathsQueryKey, DefaultElementPathsQuery, SourceCatalogKinds.Element, null, null,
            Guid.TryParse(elementId, out var guid)
                ? new CatalogParameter("elementId", OdbcType.UniqueIdentifier, guid)
                : Text("elementId", elementId));

    /// <summary>Template node command: the template name - as a parameter, not in the text.</summary>
    internal CatalogCommand TemplateCommand(string dataSourceCode, string template, string? search)
        => Command(
            dataSourceCode, CatalogTemplateQueryKey, DefaultCatalogTemplateQuery, SourceCatalogKinds.ElementTemplate,
            "(e.Name LIKE ? OR a.Name LIKE ?)", Term(search), Text("template", template));

    /// <summary>Element attributes command: node <see cref="ElementNodePrefix"/> - by <c>ID</c>, otherwise - by name.</summary>
    internal CatalogCommand ElementCommand(string dataSourceCode, string elementPath, string? search)
    {
        if (elementPath.StartsWith(ElementNodePrefix, StringComparison.Ordinal))
        {
            var id = elementPath[ElementNodePrefix.Length..];
            var parameter = Guid.TryParse(id, out var guid)
                ? new CatalogParameter("elementId", OdbcType.UniqueIdentifier, guid)
                : Text("elementId", id);

            return Command(
                dataSourceCode, CatalogElementByIdQueryKey, DefaultCatalogElementByIdQuery, SourceCatalogKinds.Attribute,
                "a.Name LIKE ?", Term(search), parameter);
        }

        return Command(
            dataSourceCode, CatalogElementQueryKey, DefaultCatalogElementQuery, SourceCatalogKinds.Attribute,
            "a.Name LIKE ?", Term(search), Text("element", elementPath));
    }

    /// <summary>Page size of the template element list (<see cref="ReadAllTemplateElementsAsync"/>).</summary>
    internal const int TemplateElementsPageSize = PiAfCatalogReader.MaxNodesPerLevel;

    /// <summary>
    /// Command for the template element list (PI-FLOW-C); <paramref name="after"/> - the page key: the condition
    /// <c>e.Name &gt; ?</c> in the DEFAULT text (a condition cannot be reliably inserted into an overridden text - it is read whole).
    /// </summary>
    /// <remarks>
    /// ✎ all1217-pi-data-flow: <paramref name="inclusive"/> - <c>e.Name &gt;= ?</c>: same-named elements at a page boundary
    /// are re-read by the next page (deduplication - by ID), not lost.
    /// </remarks>
    internal CatalogCommand TemplateElementsCommand(string dataSourceCode, string template, string? after = null, bool inclusive = false)
    {
        var command = Command(
            dataSourceCode, TemplateElementsQueryKey, DefaultTemplateElementsQuery, SourceCatalogKinds.Element,
            null, null, Text("template", template));

        return after is null || ConfiguredQuery(settings, dataSourceCode, TemplateElementsQueryKey) is not null
            ? command
            : command with
            {
                Text = WithFilter(command.Text, inclusive ? "e.Name >= ?" : "e.Name > ?"),
                Parameters = [.. command.Parameters, Text("after", after)],
            };
    }

    /// <summary>
    /// ALL template elements (each once): the default text - in pages of <see cref="TemplateElementsPageSize"/> rows
    /// by key <c>e.Name &gt; last</c> (<c>ORDER BY e.Name</c>); an overridden one - in a single read without a ceiling.
    /// </summary>
    /// <remarks>
    /// ⛔ Review #1092: the <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> ceiling is for the catalog screen; in collection it
    /// silently left elements beyond a thousand without data. A key, not <c>OFFSET/FETCH</c>: support for the latter in RTQP has not
    /// been verified (PI is unavailable from the development machine), while <c>WHERE ... &gt; ?</c> with <c>ORDER BY</c> is the same shape that
    /// already works in the catalog. A key that did not advance stops the read (a safeguard against an infinite loop).
    /// </remarks>
    /// <param name="dataSourceCode">Source code (override keys).</param>
    /// <param name="template">Template name.</param>
    /// <param name="run">Executes the command and reads the result (a seam for tests: there is no live RTQP).</param>
    /// <param name="ct">Cancellation.</param>
    internal async Task<IReadOnlyList<string>> ReadAllTemplateElementsAsync(
        string dataSourceCode,
        string template,
        Func<CatalogCommand, Func<DbDataReader, Task<TemplateElementPage>>, Task<TemplateElementPage>> run,
        CancellationToken ct)
    {
        var elements = await ReadAllTemplateElementIdsAsync(dataSourceCode, template, run, ct).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return [.. elements.Select(e => e.Name).Where(seen.Add)];
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: all template elements with ID (each once; without ID - each name once). A page that hits
    /// the ceiling hands the same-named "tail" to the next page (<c>e.Name &gt;= last</c>) - same-named elements at the boundary
    /// are not lost; deduplication by ID. A page of a single name - then strictly <c>&gt;</c> (a safeguard against a loop).
    /// </summary>
    internal async Task<IReadOnlyList<TemplateElement>> ReadAllTemplateElementIdsAsync(
        string dataSourceCode,
        string template,
        Func<CatalogCommand, Func<DbDataReader, Task<TemplateElementPage>>, Task<TemplateElementPage>> run,
        CancellationToken ct)
    {
        var paged = ConfiguredQuery(settings, dataSourceCode, TemplateElementsQueryKey) is null;
        var limit = paged ? TemplateElementsPageSize : int.MaxValue;
        var result = new List<TemplateElement>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? after = null;
        var inclusive = false;

        while (true)
        {
            var page = await run(
                    TemplateElementsCommand(dataSourceCode, template, after, inclusive),
                    reader => ReadTemplateElementPageAsync(reader, limit, ct))
                .ConfigureAwait(false);

            var rows = page.Elements;
            var tail = page.Last;
            var nextInclusive = false;
            if (paged && page.Full && tail is not null && page.Elements.All(e => e.Id is not null))
            {
                // The tail from name `tail` - into the next page together with the rest of the same-named ones.
                var head = rows.Where(e => !string.Equals(e.Name, tail, StringComparison.OrdinalIgnoreCase)).ToList();
                if (head.Count > 0)
                {
                    rows = head;
                    nextInclusive = true;
                }
            }

            result.AddRange(rows.Where(e => seen.Add(e.Id is { } id ? "#" + id : "@" + e.Name)));

            if (!paged || !page.Full || tail is null
                || (string.Equals(tail, after, StringComparison.Ordinal) && !inclusive))
            {
                return result;
            }

            after = tail;
            inclusive = nextInclusive;
        }
    }

    /// <summary>Template element: name and ID (<c>null</c> - an overridden query without the <c>ElementId</c> column).</summary>
    internal sealed record TemplateElement(string Name, string? Id);

    /// <summary>Page of the template element list.</summary>
    /// <param name="Elements">Elements (without empty names).</param>
    /// <param name="Full">Exactly the page ceiling was read - there may be more rows.</param>
    /// <param name="Last">Last non-empty name - the next page key.</param>
    internal sealed record TemplateElementPage(IReadOnlyList<TemplateElement> Elements, bool Full, string? Last)
    {
        /// <summary>Element names of the page.</summary>
        public IReadOnlyList<string> Names => [.. Elements.Select(e => e.Name)];
    }

    /// <summary>No more than <paramref name="limit"/> rows of the template element list; <c>ElementId</c> - optional.</summary>
    internal static async Task<TemplateElementPage> ReadTemplateElementPageAsync(
        DbDataReader reader, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var row = new CatalogRow(reader);
        row.Require("ElementName");
        var elements = new List<TemplateElement>();
        var rows = 0;
        string? last = null;

        while (rows < limit && await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            rows++;
            row.Load(reader);
            if (row.Text("ElementName") is { } element && !string.IsNullOrWhiteSpace(element))
            {
                var id = row.Value("ElementId") is { } raw ? Convert.ToString(raw, CultureInfo.InvariantCulture) : null;
                elements.Add(new TemplateElement(element, string.IsNullOrWhiteSpace(id) ? null : id));
                last = element;
            }
        }

        return new TemplateElementPage(elements, rows >= limit, last);
    }

    /// <summary>A <c>LIKE</c> pattern for search: <c>%term%</c>, where <c>[</c>, <c>%</c>, <c>_</c> are literals.</summary>
    internal static string LikePattern(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return "%" + term.Replace("[", "[[]", StringComparison.Ordinal)
            .Replace("%", "[%]", StringComparison.Ordinal)
            .Replace("_", "[_]", StringComparison.Ordinal) + "%";
    }

    /// <summary>
    /// Text from the key (the source's first, then the shared one) or the default; search - by the <paramref name="filter"/> condition only in
    /// the DEFAULT text (a condition cannot be reliably inserted into an overridden text - there the caller filters in memory).
    /// </summary>
    private CatalogCommand Command(
        string dataSourceCode, string key, string fallback, string kind, string? filter, string? term,
        params CatalogParameter[] leading)
    {
        var configured = ConfiguredQuery(settings, dataSourceCode, key);
        var parameters = new List<CatalogParameter>(leading);

        if (configured is not null || filter is null || term is null)
        {
            return new CatalogCommand(kind, configured ?? fallback, parameters);
        }

        var pattern = LikePattern(term);
        for (var i = 0; i < filter.Count(c => c == '?'); i++)
        {
            parameters.Add(Text($"search{i}", pattern));
        }

        return new CatalogCommand(kind, WithFilter(fallback, filter), parameters);
    }

    /// <summary>Condition before <c>ORDER BY</c>: <c>AND</c> if <c>WHERE</c> already exists, otherwise <c>WHERE</c>.</summary>
    private static string WithFilter(string text, string condition)
    {
        var order = text.LastIndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase);
        var head = (order < 0 ? text : text[..order]).TrimEnd();
        var tail = order < 0 ? string.Empty : text[order..];
        var glue = head.Contains("WHERE", StringComparison.OrdinalIgnoreCase) ? "AND" : "WHERE";
        return $"{head}\n{glue} {condition}\n{tail}";
    }

    private static string? Term(string? search) => string.IsNullOrWhiteSpace(search) ? null : search.Trim();

    private static CatalogParameter Text(string name, string value) => new(name, OdbcType.NVarChar, value);

    /// <summary>Executes a catalog command on a leased connection.</summary>
    private async Task<T> RunAsync<T>(
        OdbcConnection connection, CatalogCommand catalog, Func<DbDataReader, Task<T>> read, CancellationToken ct)
    {
        using var command = NewCommand(connection);
        command.CommandText = catalog.Text;
        foreach (var parameter in catalog.Parameters)
        {
            command.Parameters.Add(new OdbcParameter(parameter.Name, parameter.Type) { Value = parameter.Value });
        }

        using var reader = await ExecuteAsync(command, CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        return await read(reader).ConfigureAwait(false);
    }

    /// <summary>
    /// Root rows → entries of kind <paramref name="kind"/>: an element template opens (path
    /// <see cref="TemplateNode"/>), an event template and a view do not (path <c>null</c>: addressed by name).
    /// </summary>
    /// <remarks>
    /// Columns: <c>TemplateName</c> (for a view - <c>ViewName</c> and optional <c>TemplateName</c>) in any
    /// order. Beyond <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> - the <see cref="SourceCatalogKinds.Truncated"/> marker.
    /// </remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadRootNamesAsync(
        DbDataReader reader, string kind, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var isView = kind == SourceCatalogKinds.TemplateView;
        var row = new CatalogRow(reader);
        row.Require(isView ? "ViewName" : "TemplateName");

        var result = new List<SourceEntityDescriptor>();
        var truncated = false;

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (result.Count >= PiAfCatalogReader.MaxNodesPerLevel)
            {
                truncated = true;
                break;
            }

            row.Load(reader);
            var name = row.Text(isView ? "ViewName" : "TemplateName");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var owner = isView ? row.Text("TemplateName") : null;

            result.Add(new SourceEntityDescriptor(
                name,
                isView ? Chain(owner, name) : name,
                kind == SourceCatalogKinds.ElementTemplate ? TemplateNode(name) : null,
                null,
                null,
                null,
                kind));
        }

        if (truncated)
        {
            result.Add(PiAfCatalogReader.TruncatedMarker(result.Count));
        }

        return result;
    }

    /// <summary>
    /// Template node rows → template elements (they open: path <see cref="ElementNode"/> by <c>ID</c>, without
    /// <c>ID</c> - the element name) and template attributes (each name once, label <c>template › attribute</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Beyond <see cref="PiSqlClientDataSource.MaxCatalogRows"/> rows - the <see cref="SourceCatalogKinds.Truncated"/> marker
    /// as the last entry, not a silently truncated node (review #1089).
    /// </remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadTemplateNodeAsync(
        DbDataReader reader, string template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(template);

        var row = new CatalogRow(reader);
        // ✎ all1217-pi-data-flow: the key is the element ID (names in AF repeat: Flert_real has two "1300-EDV-001" in different
        // branches - the second used to get lost); without ID - the name, as before.
        var elements = new Dictionary<string, (string Name, string? Id)>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, (string? Uom, string? DataType)>(StringComparer.OrdinalIgnoreCase);
        var rows = 0;
        var truncated = false;

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (rows++ >= MaxCatalogRows)
            {
                truncated = true;
                break;
            }

            row.Load(reader);
            var element = row.Text("ElementName");
            var attribute = row.Text("AttributeName");
            var elementId = row.Value("ElementId");

            if (!string.IsNullOrWhiteSpace(element))
            {
                var id = elementId is null ? null : Convert.ToString(elementId, CultureInfo.InvariantCulture);
                elements.TryAdd(id ?? element, (element, id));
            }

            if (!string.IsNullOrWhiteSpace(attribute))
            {
                attributes.TryAdd(attribute, (row.Text("Uom"), row.Text("DataType")));
            }
        }

        var result = new List<SourceEntityDescriptor>(elements.Count + attributes.Count + 1);

        // ⛔ Human's Q2: "an attribute must not walk on its own, it does not belong to itself" - a template attribute without a path (does not
        // open), but with an owner in the label; collected by expanding to the template elements (PI-FLOW-C).
        result.AddRange(attributes.Select(a => new SourceEntityDescriptor(
            $"{template}|{a.Key}", Chain(template, a.Key), null, a.Value.Uom, a.Value.DataType, null,
            SourceCatalogKinds.TemplateAttribute)));

        result.AddRange(elements.Values.Select(e => new SourceEntityDescriptor(
            e.Name, Chain(template, e.Name), e.Id is { } id ? ElementNode(id) : e.Name, null, "Element", e.Id,
            SourceCatalogKinds.Element)));

        if (truncated)
        {
            result.Add(PiAfCatalogReader.TruncatedMarker(result.Count));
        }

        return result;
    }

    /// <summary>
    /// Element node rows → attributes with the collection address <c>element|attribute</c> in the path and the label
    /// <c>template › element › attribute</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Path = <c>element|attribute</c>, not the element name (as in the flat catalog): an entity without field mappings
    /// is collected by <c>EntityPath</c> (<c>CollectionRunner.Paths</c>), and an element path gave the pair (element, element)
    /// → 0 points (FEATURE-PI-DATA-FLOW §2.9). A repeated attribute name (query by name) - once.
    /// </remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadElementAttributesAsync(
        DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var row = new CatalogRow(reader);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceEntityDescriptor>();
        var truncated = false;

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            row.Load(reader);
            var element = row.Text("ElementName") ?? string.Empty;
            var attribute = row.Text("AttributeName") ?? string.Empty;

            if (attribute.Length == 0 || seen.Contains(attribute))
            {
                continue;
            }

            if (result.Count >= PiAfCatalogReader.MaxNodesPerLevel)
            {
                truncated = true;
                break;
            }

            seen.Add(attribute);
            var elementId = row.Value("ElementId");
            var address = $"{element}|{attribute}";
            result.Add(new SourceEntityDescriptor(
                address,
                Chain(row.Text("TemplateName"), element, attribute),
                address,
                row.Text("Uom"),
                row.Text("DataType"),
                elementId is null ? null : Convert.ToString(elementId, CultureInfo.InvariantCulture),
                SourceCatalogKinds.Attribute));
        }

        if (truncated)
        {
            result.Add(PiAfCatalogReader.TruncatedMarker(result.Count));
        }

        return result;
    }

    /// <summary>Template element list rows → names (each once), all - without a ceiling.</summary>
    public static async Task<IReadOnlyList<string>> ReadTemplateElementsAsync(DbDataReader reader, CancellationToken ct)
    {
        var page = await ReadTemplateElementPageAsync(reader, int.MaxValue, ct).ConfigureAwait(false);
        return [.. page.Names.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// A catalog result row: read WHOLE in column order (<see cref="DbDataReader.GetValues"/>), columns
    /// are looked up by name.
    /// </summary>
    /// <remarks>
    /// ⛔ Under <see cref="CommandBehavior.SequentialAccess"/> going back is impossible: access by name in "its own" order
    /// broke the whole node when the administrator-overridden query returned columns in a different order (review #1089).
    /// </remarks>
    private sealed class CatalogRow
    {
        private readonly Dictionary<string, int> ordinals = new(StringComparer.OrdinalIgnoreCase);
        private readonly object[] values;

        public CatalogRow(DbDataReader reader)
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                ordinals.TryAdd(reader.GetName(i), i);
            }

            values = new object[reader.FieldCount];
        }

        public void Require(string column)
        {
            if (!ordinals.ContainsKey(column))
            {
                throw new InvalidOperationException($"Запит каталогу PI SQL Client не дав колонки {column}.");
            }
        }

        public void Load(DbDataReader reader) => reader.GetValues(values);

        public object? Value(string column)
            => ordinals.TryGetValue(column, out var i) && values[i] is not DBNull ? values[i] : null;

        public string? Text(string column) => Value(column) as string;
    }
}
