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
public sealed partial class PiSqlClientDataSource : IHierarchicalCatalogSource
{
    /// <summary>Шаблони елементів бази AF; колонка <c>TemplateName</c>.</summary>
    public const string DefaultCatalogTemplatesQuery = """
        SELECT et.Name AS TemplateName
        FROM [Master].[Element].[ElementTemplate] et
        ORDER BY et.Name
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultCatalogTemplatesQuery"/>.</summary>
    public const string CatalogTemplatesQueryKey = "PiSqlClient:CatalogTemplatesQuery";

    /// <summary>Шаблони event frames бази AF; колонка <c>TemplateName</c>.</summary>
    public const string DefaultCatalogEventTemplatesQuery = """
        SELECT eft.Name AS TemplateName
        FROM [Master].[EventFrame].[EventFrameTemplate] eft
        ORDER BY eft.Name
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultCatalogEventTemplatesQuery"/>.</summary>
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

    /// <summary>Ключ перевизначення <see cref="DefaultCatalogTemplateQuery"/>.</summary>
    public const string CatalogTemplateQueryKey = "PiSqlClient:CatalogTemplateQuery";

    /// <summary>Атрибути елемента (параметр <c>?</c> — ім'я елемента) разом із шаблоном — для підпису власника.</summary>
    public const string DefaultCatalogElementQuery = """
        SELECT e.Template AS TemplateName, e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        WHERE e.Name = ?
        ORDER BY a.Name
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultCatalogElementQuery"/>.</summary>
    public const string CatalogElementQueryKey = "PiSqlClient:CatalogElementQuery";

    /// <summary>
    /// Вʼюхи PI SQL Client (<c>ViewName</c>, необов'язково <c>TemplateName</c>). ⚠ Типового тексту НЕМАЄ: системний
    /// перелік вʼюх RTQP у контурі розробки не перевірено (PI недоступний з машини розробки), а вигаданий дефолт
    /// виглядав би робочим налаштуванням (той самий принцип, що <see cref="SummaryQueryKey"/>). Без ключа вʼюх у
    /// корені немає.
    /// </summary>
    public const string CatalogViewsQueryKey = "PiSqlClient:CatalogViewsQuery";

    /// <summary>Префікс шляху вузла «шаблон елементів».</summary>
    /// <remarks>
    /// ⚠ <c>?</c> заборонений в іменах AF, тож шлях шаблону не збіжиться з іменем елемента, яким адресується вузол
    /// елемента (і яким його далі читають синк довідника та збір: <c>WHERE e.Name = ?</c>).
    /// </remarks>
    public const string TemplateNodePrefix = "?template=";

    /// <summary>Шлях вузла шаблону елементів.</summary>
    public static string TemplateNode(string template) => TemplateNodePrefix + template;

    /// <summary>Підпис ланцюга власників: <c>шаблон › елемент › атрибут</c>.</summary>
    public static string Chain(params string?[] parts)
        => string.Join(" › ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct)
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
                        return await RootAsync(connection, source.Code, ct).ConfigureAwait(false);
                    }

                    var template = parentPath[TemplateNodePrefix.Length..];
                    using var command = NewCommand(connection);
                    command.CommandText = Query(source.Code, CatalogTemplateQueryKey, DefaultCatalogTemplateQuery);
                    command.Parameters.Add(new OdbcParameter("template", OdbcType.NVarChar) { Value = template });
                    using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                    return await ReadTemplateNodeAsync(reader, template, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct)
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
                async connection =>
                {
                    using var command = NewCommand(connection);
                    command.CommandText = Query(source.Code, CatalogElementQueryKey, DefaultCatalogElementQuery);
                    command.Parameters.Add(new OdbcParameter("element", OdbcType.NVarChar) { Value = elementPath });
                    using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                    return await ReadElementAttributesAsync(reader, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Корінь: шаблони елементів, вʼюхи (якщо налаштовано), шаблони подій.</summary>
    private async Task<IReadOnlyList<SourceEntityDescriptor>> RootAsync(
        OdbcConnection connection, string dataSourceCode, CancellationToken ct)
    {
        var result = new List<SourceEntityDescriptor>();

        result.AddRange(await NamesAsync(
                connection, Query(dataSourceCode, CatalogTemplatesQueryKey, DefaultCatalogTemplatesQuery),
                SourceCatalogKinds.ElementTemplate, ct)
            .ConfigureAwait(false));

        if (ConfiguredQuery(settings, dataSourceCode, CatalogViewsQueryKey) is { } views)
        {
            result.AddRange(await NamesAsync(connection, views, SourceCatalogKinds.TemplateView, ct).ConfigureAwait(false));
        }

        result.AddRange(await NamesAsync(
                connection, Query(dataSourceCode, CatalogEventTemplatesQueryKey, DefaultCatalogEventTemplatesQuery),
                SourceCatalogKinds.EventTemplate, ct)
            .ConfigureAwait(false));

        return result;
    }

    private async Task<IReadOnlyList<SourceEntityDescriptor>> NamesAsync(
        OdbcConnection connection, string text, string kind, CancellationToken ct)
    {
        using var command = NewCommand(connection);
        command.CommandText = text;
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        return await ReadRootNamesAsync(reader, kind, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Рядки кореня → позиції виду <paramref name="kind"/>: шаблон елементів відкривається (шлях
    /// <see cref="TemplateNode"/>), шаблон подій і вʼюха — ні (шлях <c>null</c>: адресуються іменем).
    /// </summary>
    /// <remarks>Колонки: <c>TemplateName</c> (для вʼюхи — <c>ViewName</c> і необов'язкова <c>TemplateName</c>).</remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadRootNamesAsync(
        DbDataReader reader, string kind, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var isView = kind == SourceCatalogKinds.TemplateView;
        var hasTemplate = HasColumn(reader, "TemplateName");
        var result = new List<SourceEntityDescriptor>();

        while (result.Count < PiAfCatalogReader.MaxNodesPerLevel && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = (isView ? reader["ViewName"] : reader["TemplateName"]) as string;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var owner = isView && hasTemplate ? reader["TemplateName"] as string : null;

            result.Add(new SourceEntityDescriptor(
                name,
                isView ? Chain(owner, name) : name,
                kind == SourceCatalogKinds.ElementTemplate ? TemplateNode(name) : null,
                null,
                null,
                null,
                kind));
        }

        return result;
    }

    /// <summary>
    /// Рядки вузла шаблону → елементи шаблону (відкриваються: шлях = ім'я елемента) і атрибути шаблону
    /// (кожне ім'я один раз, підпис <c>шаблон › атрибут</c>, у типі даних — скільки елементів його мають).
    /// </summary>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadTemplateNodeAsync(
        DbDataReader reader, string template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(template);

        var hasElementId = HasColumn(reader, "ElementId");
        var elements = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, (string? Uom, string? DataType)>(StringComparer.OrdinalIgnoreCase);
        var rows = 0;

        while (rows++ < MaxCatalogRows && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // Порядок звернень — порядок колонок: під SequentialAccess назад не можна.
            var element = reader["ElementName"] as string;
            var attribute = reader["AttributeName"] as string;
            var uom = reader["Uom"] as string;
            var dataType = reader["DataType"] as string;
            var elementId = hasElementId ? reader["ElementId"] : null;

            if (!string.IsNullOrWhiteSpace(element))
            {
                elements.TryAdd(element, elementId is null or DBNull ? null : Convert.ToString(elementId, CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(attribute))
            {
                attributes.TryAdd(attribute, (uom, dataType));
            }
        }

        var result = new List<SourceEntityDescriptor>(elements.Count + attributes.Count);

        // ⛔ Q2 людини: «атрибут не має ходити сам, він сам собі не належить» — атрибут шаблону без шляху (не
        // відкривається й адресою збору не є, доки збір за шаблоном не з'явиться — PI-FLOW-C), але з власником у підписі.
        result.AddRange(attributes.Select(a => new SourceEntityDescriptor(
            $"{template}|{a.Key}", Chain(template, a.Key), null, a.Value.Uom, a.Value.DataType, null,
            SourceCatalogKinds.TemplateAttribute)));

        result.AddRange(elements.Select(e => new SourceEntityDescriptor(
            e.Key, Chain(template, e.Key), e.Key, null, "Element", e.Value, SourceCatalogKinds.Element)));

        return result;
    }

    /// <summary>
    /// Рядки вузла елемента → атрибути з адресою збору <c>елемент|атрибут</c> у шляху і підписом
    /// <c>шаблон › елемент › атрибут</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Шлях = <c>елемент|атрибут</c>, а не ім'я елемента (як у плаского каталогу): сутність без зіставлень полів
    /// збирається за <c>EntityPath</c> (<c>CollectionRunner.Paths</c>), і шлях-елемент давав пару (елемент, елемент)
    /// → 0 точок (FEATURE-PI-DATA-FLOW §2.9). Елемент із тим самим іменем у кількох гілках дає кожен атрибут раз.
    /// </remarks>
    public static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadElementAttributesAsync(
        DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var hasTemplate = HasColumn(reader, "TemplateName");
        var hasElementId = HasColumn(reader, "ElementId");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceEntityDescriptor>();

        while (result.Count < PiAfCatalogReader.MaxNodesPerLevel && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var template = hasTemplate ? reader["TemplateName"] as string : null;
            var element = reader["ElementName"] as string ?? string.Empty;
            var attribute = reader["AttributeName"] as string ?? string.Empty;
            var uom = reader["Uom"] as string;
            var dataType = reader["DataType"] as string;
            var elementId = hasElementId ? reader["ElementId"] : null;

            if (attribute.Length == 0 || !seen.Add(attribute))
            {
                continue;
            }

            var address = $"{element}|{attribute}";
            result.Add(new SourceEntityDescriptor(
                address,
                Chain(template, element, attribute),
                address,
                uom,
                dataType,
                elementId is null or DBNull ? null : Convert.ToString(elementId, CultureInfo.InvariantCulture),
                SourceCatalogKinds.Attribute));
        }

        return result;
    }

    private static bool HasColumn(DbDataReader reader, string name)
        => Enumerable.Range(0, reader.FieldCount)
            .Any(i => string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase));
}
