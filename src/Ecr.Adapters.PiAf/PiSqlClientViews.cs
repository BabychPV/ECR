using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// PI-FLOW-C2 (<c>D-597</c>, AC-7/AC-9): дані з вʼюх <c>[Master].[Category]</c> і запит за шаблоном
/// <c>[Master].[Element|EventFrame].[Value]&lt;шаблон,{атрибути}&gt;</c> — та сама форма рядка з обох шляхів.
/// </summary>
/// <remarks>
/// Людина 09.12 (Q6/Q7): «В оригінальному проекту через з них брались дані» і «роби також і Запит за шаблоном». Вибір
/// шляху — за видом сутності: <see cref="SourceEntityKind.TemplateView"/> → вʼюха; <see cref="SourceEntityKind.ElementTemplate"/>
/// / <see cref="SourceEntityKind.EventTemplate"/> → запит за шаблоном, але лише коли наявний запит (перелік елементів /
/// подій) для джерела НЕ налаштований: налаштоване замовником працює як до C2.
/// <para>
/// Три форми вʼюх (додаток A DESIGN-PI-FLOW): Element/wide (рядок = елемент, колонки = атрибути, без часу) → рядки
/// довідника; EF/wide (рядок = подія, колонки = атрибути) → розгортання в довгу форму <see cref="SourceEventResult"/>;
/// EF/long (<c>ParameterName</c>/<c>ParameterValue</c>) → як запит подій. Форма визначається колонками відповіді.
/// </para>
/// ⛔ Ім'я вʼюхи — у квадратних дужках з подвоєнням <c>]</c> (<see cref="QuoteName"/>), ім'я шаблону й атрибутів —
/// літералом <c>N'…'</c> з подвоєнням лапки (<see cref="Literal"/>); керівні символи — відмова. Тільки читання (<c>D-44</c>).
/// </remarks>
public sealed partial class PiSqlClientDataSource
{
    /// <summary>Ключ запиту рядків вʼюхи-елементів (Element/wide); <c>{view}</c> — ім'я вʼюхи в дужках.</summary>
    public const string ViewQueryKey = "PiSqlClient:ViewQuery";

    /// <summary>Типовий текст <see cref="ViewQueryKey"/>: вʼюха цілком (поточні значення, часу немає).</summary>
    public const string DefaultViewQuery = "SELECT * FROM [Master].[Category].{view}";

    /// <summary>
    /// Ключ запиту подій із вʼюхи (EF/wide, EF/long); <c>{view}</c> — ім'я вʼюхи, два параметри <c>?</c> — межі
    /// <c>StartTime</c> [від, до).
    /// </summary>
    public const string ViewEventQueryKey = "PiSqlClient:ViewEventQuery";

    /// <summary>Типовий текст <see cref="ViewEventQueryKey"/>: сторінки — фільтром <c>StartTime</c>.</summary>
    public const string DefaultViewEventQuery =
        "SELECT * FROM [Master].[Category].{view} WHERE StartTime >= ? AND StartTime < ? ORDER BY StartTime";

    /// <summary>
    /// Ключ запиту за шаблоном елементів (поточні значення); <c>{template}</c> — шаблон, <c>{columns}</c> — специфікація
    /// колонок таблиці значень (будує адаптер).
    /// </summary>
    public const string TemplateElementValuesQueryKey = "PiSqlClient:TemplateElementValuesQuery";

    /// <summary>Типовий текст <see cref="TemplateElementValuesQueryKey"/> — форма вʼюх <c>*_El_V</c> без артефакту.</summary>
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
    /// Ключ запиту за шаблоном подій; <c>{template}</c>, <c>{columns}</c> — як у <see cref="TemplateElementValuesQueryKey"/>,
    /// два параметри <c>?</c> — межі <c>StartTime</c> [від, до).
    /// </summary>
    public const string TemplateEventValuesQueryKey = "PiSqlClient:TemplateEventValuesQuery";

    /// <summary>Типовий текст <see cref="TemplateEventValuesQueryKey"/> — форма EF/wide-вʼюх без артефакту, з одиницями.</summary>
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

    /// <summary>Ключ відмови «вʼюхи немає в PI» (AC-9).</summary>
    public const string ViewMissingKey = IExternalDataSource.ViewMissingKey;

    /// <summary>Ключ відмови «запиту за шаблоном не задано атрибутів».</summary>
    public const string TemplateAttributesRequiredKey = "err.ECR-INT-0422.templateAttributesRequired";

    /// <summary>Префікс колонки значення в запиті за шаблоном: <c>V0</c>, <c>V1</c>, … (ім'я атрибута — у мапі).</summary>
    private const string ValueColumnPrefix = "V";

    /// <summary>Префікс колонки одиниці: <c>U0</c>, <c>U1</c>, ….</summary>
    private const string UnitColumnPrefix = "U";

    /// <summary>Службові колонки вʼюх (не атрибути), якщо атрибути не названо явно.</summary>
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

        // Налаштований перелік елементів (шлях до C2) лишається чинним для шаблону: поведінка live не змінюється.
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
    /// Чи читає <see cref="ReadEventsAsync"/> цей запит вʼюхою чи запитом за шаблоном (а не налаштованим
    /// <see cref="EventQueryKey"/>).
    /// </summary>
    private bool ReadsEventRows(SourceEventQuery query, string dataSourceCode)
        => query.EntityKind == SourceEntityKind.TemplateView
           || (query.EntityKind == SourceEntityKind.EventTemplate
               && ConfiguredQuery(settings, dataSourceCode, EventQueryKey) is null);

    /// <summary>Події з вʼюхи (EF/wide, EF/long) або запитом за шаблоном подій; сторінка — фільтр <c>StartTime</c>.</summary>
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
    /// Виконує запит; відсутня вʼюха — відмова <see cref="ViewMissingKey"/> без повторів (AC-9). Які відмови повторювати —
    /// <c>transient</c>, типово <see cref="IsTransientOdbcFailure"/>.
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
    /// Чи означає відмова RTQP «об'єкта немає»: SQLSTATE <c>42S02</c> (ODBC «base table or view not found») або текст
    /// із назвою вʼюхи й «not found» / «does not exist» / «invalid object».
    /// </summary>
    /// <remarks>
    /// ⚠ ПРИПУЩЕННЯ: точного тексту відмови RTQP на відсутню вʼюху в контурі розробки не видно (PI недоступний);
    /// стандартний стан ODBC — <c>42S02</c>, текст — запасний шлях. Публічний для тестів.
    /// </remarks>
    /// <param name="states">SQLSTATE відмови.</param>
    /// <param name="message">Текст відмови.</param>
    /// <param name="view">Ім'я вʼюхи.</param>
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

    /// <summary>Відмова «вʼюхи немає в PI» (AC-9, ER-I-02): нічого не видаляється, watermark не рухається.</summary>
    /// <param name="dataSource">Код джерела.</param>
    /// <param name="view">Ім'я вʼюхи.</param>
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

    /// <summary>Ім'я в квадратних дужках: <c>]</c> подвоюється, керівні символи — відмова.</summary>
    /// <param name="name">Ім'я вʼюхи.</param>
    public static string QuoteName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // Та сама заборона керівних символів, що для літералу.
        _ = Literal(name);
        return "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>Текст запиту вʼюхи з підставленим іменем у дужках. Публічний для тестів.</summary>
    /// <param name="configured">Текст із <see cref="ViewQueryKey"/> / <see cref="ViewEventQueryKey"/>.</param>
    /// <param name="view">Ім'я вʼюхи.</param>
    public static string ViewText(string configured, string view)
    {
        ArgumentNullException.ThrowIfNull(configured);

        return configured.Replace("{view}", QuoteName(view), StringComparison.Ordinal);
    }

    /// <summary>
    /// Текст запиту за шаблоном: <c>{template}</c> — літерал, <c>{columns}</c> — по блоку
    /// <c>{N'атрибут', NULL, N'V0', N'U0'|NULL, NULL, NULL}</c> на атрибут; мапа «колонка → атрибут». Публічний для тестів.
    /// </summary>
    /// <param name="configured">Текст із ключа запиту за шаблоном.</param>
    /// <param name="dataSource">Код джерела — для відмови.</param>
    /// <param name="template">Шаблон.</param>
    /// <param name="attributes">Атрибути шаблону; порожньо — відмова <see cref="TemplateAttributesRequiredKey"/>.</param>
    /// <param name="units">Додати колонки одиниць <c>U{n}</c>.</param>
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

        // ⛔ Огляд #1104 (LOW): один прохід — підставлене значення (ім'я шаблону чи атрибута з `{columns}` /
        // `{template}` усередині) не розгортається вдруге.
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
    /// Рядки Element/wide: <c>ID</c> (<c>ElementId</c> / <c>ID</c> / <c>ElementID</c>), ім'я (<c>ElementName</c> / <c>Name</c>),
    /// значення атрибутів. Публічний для тестів: <c>OdbcDataReader</c> ззовні не зробиш.
    /// </summary>
    /// <param name="reader">Відкритий результат.</param>
    /// <param name="ceiling">Стеля рядків; дійшли до неї — неповно.</param>
    /// <param name="attributes">Які колонки-атрибути брати; порожньо — усі, крім службових.</param>
    /// <param name="columns">Мапа «колонка → атрибут» запиту за шаблоном; <c>null</c> — колонки названі атрибутами.</param>
    /// <param name="ct">Скасування.</param>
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

        // ⛔ Огляд #1104: змапленого атрибута немає серед колонок — не мовчки: рядок відмови і неповний знімок (D-187),
        // як відмова шляху в поточних значеннях.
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

        while (read < ceiling && await reader.ReadAsync(ct).ConfigureAwait(false))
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
    /// Події з вʼюхи чи запиту за шаблоном: EF/long (<c>ParameterName</c>/<c>AttributeName</c> + <c>ParameterValue</c>) —
    /// рядок = атрибут; EF/wide — рядок = подія, кожна колонка-атрибут розгортається в рядок довгої форми; подія без
    /// колонок-атрибутів (EF/meta) — подія без атрибутів. Публічний для тестів.
    /// </summary>
    /// <param name="reader">Відкритий результат.</param>
    /// <param name="dataSource">Код джерела.</param>
    /// <param name="template">Вʼюха чи шаблон — шаблон подій за замовчуванням.</param>
    /// <param name="maxEvents">Стеля подій.</param>
    /// <param name="attributes">Які атрибути лишити; порожньо — усі.</param>
    /// <param name="columns">Мапа «колонка → атрибут» запиту за шаблоном; <c>null</c> — колонки названі атрибутами.</param>
    /// <param name="ct">Скасування.</param>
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
        // ⚠ `EFName`, якщо є: у `Dictionary_Land_V` колонка `Name` — атрибут (`ef.Name AS EFName, a.*`).
        var nameColumn = First(names, "EventName", "EFName", "Name");
        var longName = First(names, "ParameterName", "AttributeName", "AttrName");
        var longValue = First(names, "ParameterValue", "AttrValue");
        var attributeColumns = longName is null
            ? AttributeColumns(names, null, columns, idColumn, nameColumn)
            : [];

        var folder = new SourceEventFolder(template, maxEvents, attributes);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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

    /// <summary>Колонки-атрибути: мапа запиту за шаблоном, названі атрибути або всі не службові.</summary>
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

    /// <summary>Перша колонка з переліку, яка є у відповіді (точне ім'я з відповіді).</summary>
    private static string? First(IReadOnlyList<string> names, params string[] candidates)
        => candidates
            .Select(c => names.FirstOrDefault(n => string.Equals(n, c, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(n => n is not null);
}
