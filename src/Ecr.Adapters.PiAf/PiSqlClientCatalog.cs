using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// PI-FLOW-A (<c>D-597</c>): ієрархічний каталог PI SQL Client — шаблон → елементи й атрибути шаблону → атрибути елемента.
/// </summary>
/// <remarks>
/// ⛔ Колега людини 09.12: «Назви самих атрибутів нічого не кажуть, треба ще сутності до яких ці атрибути прив'язані».
/// Плаский каталог (<see cref="DefaultCatalogQuery"/>) віддавав сотні рядків <c>Name_En</c> без власника; тут кожен
/// атрибут підписано ланцюгом <c>шаблон › елемент › атрибут</c>, а корінь — шаблони елементів, вʼюхи і шаблони подій.
/// <para>
/// Одне звернення до PI на розкриття вузла (корінь — два: шаблони елементів і шаблони подій; вʼюхи — третє, лише якщо
/// налаштовано <see cref="CatalogViewsQueryKey"/>). Імена таблиць і колонок — лише ті, що є в експорті чинного рішення
/// (<c>ECR_01_Air_PISqlClientExportedObjects.sql</c>: <c>e.Template</c>, <c>ef.TemplateID</c>, <c>et.Id</c>) і в
/// <see cref="DefaultCatalogQuery"/>; кожен запит перевизначається ключем <c>PiSqlClient:[код:]…</c>.
/// </para>
/// ⛔ Тільки читання (<c>D-44</c>).
/// </remarks>
public sealed partial class PiSqlClientDataSource : ISearchableCatalogSource, ITemplateElementExpansionSource
{
    /// <summary>Шаблони елементів бази AF; колонка <c>TemplateName</c>.</summary>
    public const string DefaultCatalogTemplatesQuery = """
        SELECT et.Name AS TemplateName
        FROM [Master].[Element].[ElementTemplate] et
        ORDER BY et.Name
        """;

    /// <summary>
    /// Ключ перевизначення <see cref="DefaultCatalogTemplatesQuery"/>: запит має дати колонку <c>TemplateName</c>
    /// (інші колонки й порядок — будь-які). ⚠ Пошук у SQL додається лише до типового тексту.
    /// </summary>
    public const string CatalogTemplatesQueryKey = "PiSqlClient:CatalogTemplatesQuery";

    /// <summary>Шаблони event frames бази AF; колонка <c>TemplateName</c>.</summary>
    public const string DefaultCatalogEventTemplatesQuery = """
        SELECT eft.Name AS TemplateName
        FROM [Master].[EventFrame].[EventFrameTemplate] eft
        ORDER BY eft.Name
        """;

    /// <summary>
    /// Ключ перевизначення <see cref="DefaultCatalogEventTemplatesQuery"/>: колонка <c>TemplateName</c> (інші колонки й
    /// порядок — будь-які).
    /// </summary>
    public const string CatalogEventTemplatesQueryKey = "PiSqlClient:CatalogEventTemplatesQuery";

    /// <summary>
    /// Елементи шаблону з їхніми атрибутами (параметр <c>?</c> — ім'я шаблону): з цього ж рядка виводяться і
    /// елементи, і атрибути шаблону — одне звернення на вузол.
    /// </summary>
    public const string DefaultCatalogTemplateQuery = """
        SELECT e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE e.Template = ?
        ORDER BY e.Name, a.Name
        """;

    /// <summary>
    /// ✎ all1217-pi-data-flow: атрибути шаблону елементів з <c>[Master].[Element].[AttributeTemplate]</c> (параметр <c>?</c> —
    /// ім'я шаблону; успадковані від базового шаблону теж). Разом з <see cref="DefaultCatalogTemplateElementListQuery"/>
    /// замінює типовий <see cref="DefaultCatalogTemplateQuery"/>: той читав добуток «елементи × атрибути» і на шаблоні з
    /// тисячами елементів упирався в стелю <see cref="PiSqlClientDataSource.MaxCatalogRows"/> (Flert_real 17.12:
    /// FlareValve_EDV — 150 × 48 = 7 202 рядки проти 48 + 150).
    /// </summary>
    public const string DefaultCatalogTemplateAttributesQuery = """
        SELECT at.Name AS AttributeName, at.UnitOfMeasure AS Uom, at.ValueType AS DataType
        FROM [Master].[Element].[AttributeTemplate] at
        WHERE at.ElementTemplate = ?
        ORDER BY at.Name
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultCatalogTemplateAttributesQuery"/>: колонки <c>AttributeName</c>, <c>Uom</c>, <c>DataType</c>.</summary>
    public const string CatalogTemplateAttributesQueryKey = "PiSqlClient:CatalogTemplateAttributesQuery";

    /// <summary>Елементи шаблону з <c>ID</c> (параметр <c>?</c> — ім'я шаблону): імена в AF не унікальні, вузол — за <c>ID</c>.</summary>
    public const string DefaultCatalogTemplateElementListQuery = """
        SELECT e.ID AS ElementId, e.Name AS ElementName
        FROM [Master].[Element].[Element] e
        WHERE e.Template = ?
        ORDER BY e.Name
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultCatalogTemplateElementListQuery"/>: колонки <c>ElementName</c>, необов'язкова <c>ElementId</c>.</summary>
    public const string CatalogTemplateElementListQueryKey = "PiSqlClient:CatalogTemplateElementListQuery";

    /// <summary>
    /// ✎ all1217-pi-data-flow: усі шляхи ієрархії AF елемента (параметр <c>?</c> — <c>ID</c>): елемент може стояти в кількох
    /// місцях (посилання, агрегати), а імена елементів повторюються — повний шлях їх розрізняє. Колонки <c>Path</c>
    /// (батьківський шлях з <c>\</c> наприкінці) і <c>Name</c>.
    /// </summary>
    public const string DefaultElementPathsQuery = """
        SELECT eh.Path AS Path, eh.Name AS Name
        FROM [Master].[Element].[ElementHierarchy] eh
        WHERE eh.ElementID = ?
        """;

    /// <summary>
    /// ✎ all1217-pi-data-flow: елементи за іменем (параметр — ім'я): <c>ElementId</c>, <c>Path</c> (батьківський шлях),
    /// <c>Name</c>; рядок на кожне місце елемента в ієрархії.
    /// </summary>
    public const string DefaultElementsByNameQuery = """
        SELECT eh.ElementID AS ElementId, eh.Path AS Path, eh.Name AS Name
        FROM [Master].[Element].[ElementHierarchy] eh
        WHERE eh.Name = ?
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultElementsByNameQuery"/>.</summary>
    public const string ElementsByNameQueryKey = "PiSqlClient:ElementsByNameQuery";

    /// <summary>Ключ перевизначення <see cref="DefaultElementPathsQuery"/>.</summary>
    public const string ElementPathsQueryKey = "PiSqlClient:ElementPathsQuery";

    /// <summary>
    /// Ключ перевизначення <see cref="DefaultCatalogTemplateQuery"/> (параметр — ім'я шаблону): колонки
    /// <c>ElementName</c>, <c>AttributeName</c>, <c>Uom</c>, <c>DataType</c>, необов'язкова <c>ElementId</c> — у будь-якому
    /// порядку. Без <c>ElementId</c> вузол елемента адресується іменем (<see cref="CatalogElementQueryKey"/>).
    /// </summary>
    public const string CatalogTemplateQueryKey = "PiSqlClient:CatalogTemplateQuery";

    /// <summary>
    /// Атрибути елемента за ІМЕНЕМ (параметр <c>?</c> — ім'я елемента) разом із шаблоном — для підпису власника.
    /// Колонки: <c>TemplateName</c> (необов'язково), <c>ElementName</c>, <c>AttributeName</c>, <c>Uom</c>,
    /// <c>DataType</c>, <c>ElementId</c> (необов'язково) — у будь-якому порядку. Вузол без <c>ID</c>: перевизначений
    /// запит шаблону без колонки <c>ElementId</c>.
    /// </summary>
    public const string DefaultCatalogElementQuery = """
        SELECT e.Template AS TemplateName, e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE e.Name = ?
        ORDER BY a.Name
        """;

    /// <summary>
    /// Ключ перевизначення <see cref="DefaultCatalogElementQuery"/>: параметр — ІМ'Я елемента, як до PI-FLOW (огляд
    /// #1092: наявні перевизначення замовника за іменем не мають тихо повертати порожнє).
    /// </summary>
    public const string CatalogElementQueryKey = "PiSqlClient:CatalogElementQuery";

    /// <summary>
    /// Атрибути елемента за <c>ID</c> (параметр <c>?</c> — <c>ID</c> елемента з вузла шаблону
    /// <see cref="ElementNodePrefix"/>). Колонки — як у <see cref="DefaultCatalogElementQuery"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ За <c>ID</c>, а не за іменем: імена елементів AF не унікальні, і <c>WHERE e.Name = ?</c> зливав атрибути
    /// однойменних елементів із різних гілок (огляд #1089). Адреса збору лишається <c>елемент|атрибут</c>.
    /// </remarks>
    public const string DefaultCatalogElementByIdQuery = """
        SELECT e.Template AS TemplateName, e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE a.ElementID = ?
        ORDER BY a.Name
        """;

    /// <summary>
    /// Ключ перевизначення <see cref="DefaultCatalogElementByIdQuery"/> (параметр — <c>ID</c> елемента). Окремий від
    /// <see cref="CatalogElementQueryKey"/>, бо значення параметра інше.
    /// </summary>
    public const string CatalogElementByIdQueryKey = "PiSqlClient:CatalogElementByIdQuery";

    /// <summary>
    /// PI-FLOW-C: елементи шаблону (параметр <c>?</c> — ім'я шаблону) для збору атрибута шаблону; колонка
    /// <c>ElementName</c>. Та сама форма, що <see cref="DefaultCatalogTemplateQuery"/>, лише елементи.
    /// </summary>
    /// ✎ all1217-pi-data-flow: + <c>ElementId</c> (необов'язкова в перевизначенні) — імена AF не унікальні, збір читає за ID.
    public const string DefaultTemplateElementsQuery = """
        SELECT e.Name AS ElementName, e.ID AS ElementId
        FROM [Master].[Element].[Element] e
        WHERE e.Template = ?
        ORDER BY e.Name
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultTemplateElementsQuery"/>.</summary>
    public const string TemplateElementsQueryKey = "PiSqlClient:TemplateElementsQuery";

    /// <summary>
    /// Вʼюхи PI SQL Client: колонка <c>ViewName</c> і необов'язкова <c>TemplateName</c> — у будь-якому порядку
    /// (рядок читається цілим, колонки шукаються за іменем). ⚠ Типового тексту НЕМАЄ: системний
    /// перелік вʼюх RTQP у контурі розробки не перевірено (PI недоступний з машини розробки), а вигаданий дефолт
    /// виглядав би робочим налаштуванням (той самий принцип, що <see cref="SummaryQueryKey"/>).
    /// ✎ integ-pi-source-wizard (11.12, перевірено на живому PI): без ключа вʼюхи кореня беруться з
    /// метаданих ODBC (<see cref="ReadMetadataObjects"/>), а не вигаданим запитом; ключ, якщо заданий, — першим.
    /// </summary>
    public const string CatalogViewsQueryKey = "PiSqlClient:CatalogViewsQuery";

    /// <summary>Префікс шляху вузла елемента: далі — <c>ID</c> елемента AF.</summary>
    public const string ElementNodePrefix = "?element=";

    /// <summary>Шлях вузла елемента за його <c>ID</c>.</summary>
    public static string ElementNode(string elementId) => ElementNodePrefix + elementId;

    /// <summary>Префікс шляху вузла «шаблон елементів».</summary>
    /// <remarks>
    /// ⚠ <c>?</c> заборонений в іменах AF, тож шлях шаблону не збіжиться ні з іменем елемента, ні з вузлом
    /// <see cref="ElementNodePrefix"/>.
    /// </remarks>
    public const string TemplateNodePrefix = "?template=";

    /// <summary>Шлях вузла шаблону елементів.</summary>
    public static string TemplateNode(string template) => TemplateNodePrefix + template;

    /// <summary>Підпис ланцюга власників: <c>шаблон › елемент › атрибут</c>.</summary>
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
        // Вузол елемента дітей у цьому каталозі не має — лише атрибути (AttributesAsync): без звернення до PI.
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

                        // ✎ integ-pi-source-wizard (AC-0): без налаштованого запиту вʼюх — вʼюхи
                        // `[Master].[Category]` з метаданих ODBC (те саме дерево, що PI SQL Commander).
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

        // Вузол шаблону: його атрибути вже віддав BrowseAsync тим самим зверненням.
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
    /// PI-FLOW-C (DESIGN §1a): атрибут шаблону <c>шаблон|атрибут</c> → <c>елемент|атрибут</c> для КОЖНОГО елемента
    /// шаблону — без стелі (огляд #1092: стеля каталогу <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> тихо губила
    /// елементи понад тисячу); одне з'єднання, сторінки ключем <c>e.Name &gt; ?</c> (<see cref="ReadAllTemplateElementsAsync"/>).
    /// </summary>
    /// <remarks>Код без <c>|</c> чи з порожньою частиною адресою збору не є — порожній перелік.</remarks>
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
    /// ✎ all1217-pi-data-flow: <see cref="ExpandTemplateAttributeAsync"/> з ID кожного елемента. Однойменні елементи
    /// шаблону (імена AF не унікальні) — окремі адреси <c>ім'я{ID}|атрибут</c>; унікальні імена — <c>ім'я|атрибут</c>, як
    /// раніше (сирі точки наявних адрес не переїжджають).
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
    /// Адреси збору елементів шаблону. ✎ огляд L #1312 MED-2: адреса — частина природного ключа сирої точки й НІКОЛИ не
    /// переїжджає:
    /// <list type="number">
    /// <item>елемент, якому адресу вже видано (<paramref name="owners"/>: адреса → ID), лишає її — і після появи двійника, і
    /// після перейменування, і після зникнення двійника;</item>
    /// <item>інакше <c>ім'я|атрибут</c> — лише якщо ім'я в шаблоні унікальне і цю адресу ще нікому не видано;</item>
    /// <item>інакше (однойменні, або <c>ім'я|атрибут</c> належить іншому, зокрема зниклому елементу) — <c>ім'я{ID}|атрибут</c>.</item>
    /// </list>
    /// Елемент без ID — <c>ім'я|атрибут</c>, як до ID. <c>{}</c> заборонені в іменах AF — збігу зі справжнім ім'ям немає.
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

    /// <summary>Параметр команди каталогу.</summary>
    internal sealed record CatalogParameter(string Name, OdbcType Type, object Value);

    /// <summary>
    /// Команда каталогу: вид позицій, текст і параметри — окремо від виконання (тестований шов: живого RTQP немає).
    /// </summary>
    internal sealed record CatalogCommand(string Kind, string Text, IReadOnlyList<CatalogParameter> Parameters);

    /// <summary>Команди кореня: шаблони елементів, вʼюхи (лише з ключем <see cref="CatalogViewsQueryKey"/>), шаблони подій.</summary>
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
    /// Команди вузла шаблону: перевизначений <see cref="CatalogTemplateQueryKey"/> — як був (одна команда); інакше — атрибути
    /// шаблону й перелік елементів окремо (два звернення, кожне O(n), а не O(елементи × атрибути)).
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

    /// <summary>Вузол шаблону з кількох читань: атрибути шаблону, далі елементи, позначка обрізання — одна, останньою.</summary>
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

    /// <summary>Команда шляхів ієрархії елемента за <c>ID</c>.</summary>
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

    /// <summary>Команда вузла шаблону: ім'я шаблону — параметром, не в тексті.</summary>
    internal CatalogCommand TemplateCommand(string dataSourceCode, string template, string? search)
        => Command(
            dataSourceCode, CatalogTemplateQueryKey, DefaultCatalogTemplateQuery, SourceCatalogKinds.ElementTemplate,
            "(e.Name LIKE ? OR a.Name LIKE ?)", Term(search), Text("template", template));

    /// <summary>Команда атрибутів елемента: вузол <see cref="ElementNodePrefix"/> — за <c>ID</c>, інакше — за іменем.</summary>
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

    /// <summary>Розмір сторінки переліку елементів шаблону (<see cref="ReadAllTemplateElementsAsync"/>).</summary>
    internal const int TemplateElementsPageSize = PiAfCatalogReader.MaxNodesPerLevel;

    /// <summary>
    /// Команда переліку елементів шаблону (PI-FLOW-C); <paramref name="after"/> — ключ сторінки: умова
    /// <c>e.Name &gt; ?</c> у ТИПОВОМУ тексті (у перевизначений текст умову надійно не вставити — він читається цілим).
    /// </summary>
    /// <remarks>
    /// ✎ all1217-pi-data-flow: <paramref name="inclusive"/> — <c>e.Name &gt;= ?</c>: однойменні елементи на межі сторінки
    /// перечитуються наступною сторінкою (дедуплікація — за ID), а не губляться.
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
    /// УСІ елементи шаблону (кожен раз): типовий текст — сторінками по <see cref="TemplateElementsPageSize"/> рядків
    /// ключем <c>e.Name &gt; останнє</c> (<c>ORDER BY e.Name</c>); перевизначений — одним читанням без стелі.
    /// </summary>
    /// <remarks>
    /// ⛔ Огляд #1092: стеля <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> — для екрана каталогу; у зборі вона
    /// мовчки лишала елементи понад тисячу без даних. Ключ, а не <c>OFFSET/FETCH</c>: підтримку останнього в RTQP не
    /// перевірено (PI недоступний з машини розробки), а <c>WHERE … &gt; ?</c> з <c>ORDER BY</c> — та сама форма, що
    /// вже працює в каталозі. Ключ, що не просунувся, зупиняє читання (запобіжник від нескінченного циклу).
    /// </remarks>
    /// <param name="dataSourceCode">Код джерела (ключі перевизначення).</param>
    /// <param name="template">Ім'я шаблону.</param>
    /// <param name="run">Виконує команду й читає результат (шов для тестів: живого RTQP немає).</param>
    /// <param name="ct">Скасування.</param>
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
    /// ✎ all1217-pi-data-flow: усі елементи шаблону з ID (кожен раз; без ID — кожне ім'я раз). Сторінка, що впирається в
    /// стелю, віддає однойменний «хвіст» наступній сторінці (<c>e.Name &gt;= останнє</c>) — однойменні елементи на межі
    /// не губляться; дедуплікація за ID. Сторінка з одного імені — далі строго <c>&gt;</c> (запобіжник від циклу).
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
                // Хвіст з імені `tail` — у наступну сторінку разом з рештою однойменних.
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

    /// <summary>Елемент шаблону: ім'я і ID (<c>null</c> — перевизначений запит без колонки <c>ElementId</c>).</summary>
    internal sealed record TemplateElement(string Name, string? Id);

    /// <summary>Сторінка переліку елементів шаблону.</summary>
    /// <param name="Elements">Елементи (без порожніх імен).</param>
    /// <param name="Full">Прочитано рівно стелю сторінки — далі можуть бути ще рядки.</param>
    /// <param name="Last">Останнє непорожнє ім'я — ключ наступної сторінки.</param>
    internal sealed record TemplateElementPage(IReadOnlyList<TemplateElement> Elements, bool Full, string? Last)
    {
        /// <summary>Імена елементів сторінки.</summary>
        public IReadOnlyList<string> Names => [.. Elements.Select(e => e.Name)];
    }

    /// <summary>Не більше <paramref name="limit"/> рядків переліку елементів шаблону; <c>ElementId</c> — необов'язкова.</summary>
    internal static async Task<TemplateElementPage> ReadTemplateElementPageAsync(
        DbDataReader reader, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var row = new CatalogRow(reader);
        row.Require("ElementName");
        var elements = new List<TemplateElement>();
        var rows = 0;
        string? last = null;

        while (rows < limit && await reader.ReadAsync(ct).ConfigureAwait(false))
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

    /// <summary>Шаблон <c>LIKE</c> для пошуку: <c>%term%</c>, де <c>[</c>, <c>%</c>, <c>_</c> — літерали.</summary>
    internal static string LikePattern(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return "%" + term.Replace("[", "[[]", StringComparison.Ordinal)
            .Replace("%", "[%]", StringComparison.Ordinal)
            .Replace("_", "[_]", StringComparison.Ordinal) + "%";
    }

    /// <summary>
    /// Текст із ключа (спершу джерела, далі спільний) або типовий; пошук — умовою <paramref name="filter"/> лише в
    /// ТИПОВОМУ тексті (у перевизначений текст умову не вставити надійно — там фільтрує викликач у пам'яті).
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

    /// <summary>Умова перед <c>ORDER BY</c>: <c>AND</c>, якщо <c>WHERE</c> уже є, інакше <c>WHERE</c>.</summary>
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

    /// <summary>Виконує команду каталогу на орендованому з'єднанні.</summary>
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
    /// Рядки кореня → позиції виду <paramref name="kind"/>: шаблон елементів відкривається (шлях
    /// <see cref="TemplateNode"/>), шаблон подій і вʼюха — ні (шлях <c>null</c>: адресуються іменем).
    /// </summary>
    /// <remarks>
    /// Колонки: <c>TemplateName</c> (для вʼюхи — <c>ViewName</c> і необов'язкова <c>TemplateName</c>) у будь-якому
    /// порядку. Понад <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> — позначка <see cref="SourceCatalogKinds.Truncated"/>.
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

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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
    /// Рядки вузла шаблону → елементи шаблону (відкриваються: шлях <see cref="ElementNode"/> за <c>ID</c>, без
    /// <c>ID</c> — ім'я елемента) і атрибути шаблону (кожне ім'я один раз, підпис <c>шаблон › атрибут</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Понад <see cref="PiSqlClientDataSource.MaxCatalogRows"/> рядків — позначка <see cref="SourceCatalogKinds.Truncated"/>
    /// останньою позицією, а не мовчки обрізаний вузол (огляд #1089).
    /// </remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadTemplateNodeAsync(
        DbDataReader reader, string template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(template);

        var row = new CatalogRow(reader);
        // ✎ all1217-pi-data-flow: ключ — ID елемента (імена в AF повторюються: Flert_real має два «1300-EDV-001» у різних
        // гілках — другий раніше губився); без ID — ім'я, як було.
        var elements = new Dictionary<string, (string Name, string? Id)>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, (string? Uom, string? DataType)>(StringComparer.OrdinalIgnoreCase);
        var rows = 0;
        var truncated = false;

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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

        // ⛔ Q2 людини: «атрибут не має ходити сам, він сам собі не належить» — атрибут шаблону без шляху (не
        // відкривається), але з власником у підписі; збирається розгортанням на елементи шаблону (PI-FLOW-C).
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
    /// Рядки вузла елемента → атрибути з адресою збору <c>елемент|атрибут</c> у шляху і підписом
    /// <c>шаблон › елемент › атрибут</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Шлях = <c>елемент|атрибут</c>, а не ім'я елемента (як у плаского каталогу): сутність без зіставлень полів
    /// збирається за <c>EntityPath</c> (<c>CollectionRunner.Paths</c>), і шлях-елемент давав пару (елемент, елемент)
    /// → 0 точок (FEATURE-PI-DATA-FLOW §2.9). Повтор імені атрибута (запит за іменем) — раз.
    /// </remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadElementAttributesAsync(
        DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var row = new CatalogRow(reader);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceEntityDescriptor>();
        var truncated = false;

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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

    /// <summary>Рядки переліку елементів шаблону → імена (кожне раз), усі — без стелі.</summary>
    public static async Task<IReadOnlyList<string>> ReadTemplateElementsAsync(DbDataReader reader, CancellationToken ct)
    {
        var page = await ReadTemplateElementPageAsync(reader, int.MaxValue, ct).ConfigureAwait(false);
        return [.. page.Names.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Рядок результату каталогу: читається ЦІЛИМ у порядку колонок (<see cref="DbDataReader.GetValues"/>), колонки
    /// шукаються за іменем.
    /// </summary>
    /// <remarks>
    /// ⛔ Під <see cref="CommandBehavior.SequentialAccess"/> назад не можна: звернення за іменем у «своєму» порядку
    /// ламало весь вузол, коли перевизначений адміністратором запит віддавав колонки в іншому порядку (огляд #1089).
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
