using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): об'єкти RTQP схеми <c>[Master].[Category]</c> — вʼюхи й табличні функції з
/// метаданих ODBC (<c>SQLTables</c>/<c>SQLProcedures</c>/<c>SQLColumns</c>, те саме дерево, що в PI SQL Commander), і
/// попередній перегляд перших рядків вʼюхи чи власного запиту.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Перевірено на живому PI 11.12 (лише читання): <c>GetSchema("Views")</c> дає вʼюхи <c>Master.Category.*_V</c>,
/// <c>GetSchema("Columns", …)</c> — колонки з типами за ~150 мс, <c>SELECT TOP 5 … ORDER BY StartTime DESC</c> — ~330 мс.</item>
/// <item>Налаштований <see cref="CatalogViewsQueryKey"/> лишається першим: метадані — типовий шлях, коли ключа немає.</item>
/// <item>⛔ Лише читання (<c>D-44</c>): власний запит — <see cref="RequireSelectOnly"/> до з'єднання; значення — параметрами.</item>
/// </list>
/// </remarks>
public sealed partial class PiSqlClientDataSource : ISourceObjectCatalog, IViewListingCatalogSource
{
    /// <summary>Схема RTQP, де лежать вʼюхи й табличні функції над шаблонами.</summary>
    public const string CategorySchema = "Category";

    /// <summary>Стеля рядків перегляду.</summary>
    public const int MaxPreviewRows = 100;

    /// <summary>Суфікс номера процедури, який деякі драйвери ODBC додають до імені (<c>Name;1</c>).</summary>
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

        // Порожньо — об'єкта немає (або він зник з AF): та сама відмова, що й при читанні вʼюхи (AC-9 PI-FLOW).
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
    /// ✎ all1217-pi-data-flow: поточні значення атрибутів елементів шаблону — запит за шаблоном
    /// (<see cref="TemplateElementValuesQueryKey"/>, як у зборі), читання зупиняється після <c>n</c> рядків.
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

    /// <summary>Колонка перегляду шаблону з ім'ям елемента.</summary>
    public const string PreviewElementColumn = "Element";

    /// <summary>
    /// Рядки запиту за шаблоном → «Element» + атрибути (колонки <c>V0…</c> → імена атрибутів); службові <c>ID</c> не
    /// показуються. <paramref name="elementId"/> — лише рядки цього елемента (перегляд не довше
    /// <see cref="PiSqlClientDataSource.MaxCatalogRows"/> рядків). Публічний для тестів.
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

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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

    /// <summary>Стеля кандидатів одного імені (більше — однаково «неоднозначно», людині досить побачити перші).</summary>
    public const int MaxElementCandidates = 50;

    /// <summary>
    /// ✎ all1217-pi-data-flow: рядки <c>ElementId</c> + <c>Path</c> + <c>Name</c> → кандидати, згруповані за ID (елемент може
    /// стояти в кількох місцях ієрархії — це ОДИН кандидат із кількома шляхами). Публічний для тестів.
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
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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

    /// <summary>Стеля шляхів одного елемента.</summary>
    public const int MaxElementPaths = 20;

    /// <summary>
    /// Рядки <c>Path</c> (батьківський шлях) + <c>Name</c> → повні шляхи <c>\…\ім'я</c>, кожен раз, спершу найглибший;
    /// не більше <see cref="MaxElementPaths"/>. Публічний для тестів.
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
        while (await reader.ReadAsync(ct).ConfigureAwait(false) && result.Count < MaxElementPaths * 2)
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
    /// Текст і позиційні значення перегляду: вʼюха — <see cref="PreviewViewText"/>; власний запит — один <c>SELECT</c>
    /// (<see cref="RequireSelectOnly"/>), <c>@PeriodStart</c>/<c>@PeriodEnd</c> → <c>?</c>. Публічний для тестів.
    /// </summary>
    /// <param name="query">Запит перегляду.</param>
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
    /// <c>SELECT TOP n+1 * FROM [Master].[Category].[вʼюха] [ORDER BY [колонка] DESC]</c>: імена — у дужках
    /// (<see cref="QuoteName"/>), <c>n</c> — ціле в межах <see cref="MaxPreviewRows"/>. Публічний для тестів.
    /// </summary>
    /// <param name="view">Вʼюха.</param>
    /// <param name="rows">Скільки рядків.</param>
    /// <param name="orderDescColumn">Колонка сортування від найновішого; <c>null</c> — без сортування.</param>
    public static string PreviewViewText(string view, int rows, string? orderDescColumn)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxPreviewRows);

        // TOP n+1: один зайвий рядок — ознака «є ще» (Truncated), а не мовчки рівно n.
        var text = $"SELECT TOP {(rows + 1).ToString(CultureInfo.InvariantCulture)} * FROM [Master].[{CategorySchema}].{QuoteName(view)}";
        return orderDescColumn is null ? text : $"{text} ORDER BY {QuoteName(orderDescColumn)} DESC";
    }

    /// <summary>
    /// Не більше <paramref name="rows"/> рядків із типами колонок; значення — для JSON: <c>Guid</c> → текст,
    /// <c>DateTimeOffset</c> → UTC, байти → hex, <c>DBNull</c> → <c>null</c>. Публічний для тестів.
    /// </summary>
    /// <param name="reader">Результат.</param>
    /// <param name="rows">Стеля.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<SourcePreview> ReadPreviewRowsAsync(DbDataReader reader, int rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var columns = Enumerable.Range(0, reader.FieldCount)
            .Select(i => new SourcePreviewColumn(reader.GetName(i), TypeOf(reader, i)))
            .ToList();
        var result = new List<IReadOnlyList<object?>>();
        var truncated = false;

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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
    /// Метадані ODBC (<c>SQLTables</c> / <c>SQLProcedures</c>) → позиції каталогу виду <paramref name="kind"/> лише схеми
    /// <see cref="CategorySchema"/>: без повторів, за іменем, пошук — підрядком; понад
    /// <see cref="PiAfCatalogReader.MaxNodesPerLevel"/> — позначка обрізання. Публічний для тестів.
    /// </summary>
    /// <param name="table">Результат <c>GetSchema</c>.</param>
    /// <param name="kind"><see cref="SourceCatalogKinds.TemplateView"/> чи <see cref="SourceCatalogKinds.TableFunction"/>.</param>
    /// <param name="search">Пошук; <c>null</c> — усі.</param>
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
    /// Метадані ODBC (<c>SQLColumns</c> / <c>SQLProcedureColumns</c>) → колонки об'єкта <paramref name="name"/> схеми
    /// <see cref="CategorySchema"/> за порядком; у процедури — без значення, що повертається (<c>COLUMN_TYPE = 5</c>),
    /// параметри (<c>1</c>, <c>2</c>, <c>4</c>) позначено. Публічний для тестів.
    /// </summary>
    /// <param name="table">Результат <c>GetSchema</c>.</param>
    /// <param name="name">Ім'я об'єкта.</param>
    /// <param name="procedure">Таблична функція.</param>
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
    /// Чи бере корінь каталогу вʼюхи з метаданих ODBC: так, коли <see cref="CatalogViewsQueryKey"/> (джерела чи спільний) не
    /// задано; заданий ключ — першим, як до integ-pi-source-wizard.
    /// </summary>
    /// <param name="dataSourceCode">Код джерела.</param>
    internal bool ReadsViewsFromMetadata(string dataSourceCode)
        => ConfiguredQuery(settings, dataSourceCode, CatalogViewsQueryKey) is null;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ debts-1216 (огляд #1274 LOW): налаштований запит вʼюх — перелічує; інакше — чи драйвер має колекцію метаданих
    /// <c>Views</c> (той самий виклик, що в <see cref="MetadataObjects"/>, і ті самі відмови → <c>false</c>).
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
    /// <summary>Вʼюхи схеми <see cref="CategorySchema"/> з метаданих ODBC (корінь каталогу).</summary>
    /// <remarks>
    /// ⚠ Табличні функції (<see cref="ReadMetadataObjects"/> з <see cref="SourceCatalogKinds.TableFunction"/>) у корінь поки НЕ
    /// йдуть: наявний клієнт каталогу не знає цього виду і показав би функцію як «Element», який можна завести сутністю.
    /// Вони з'являться разом із клієнтом майстра (ланка 6 DESIGN), колонки функції вже читаються (<see cref="ColumnsAsync"/>).
    /// <para>
    /// ⛔ Самоогляд: драйвер без колекції метаданих «Views» (інша версія PI SQL Client) не має валити весь корінь каталогу
    /// (шаблони вже прочитано) — тоді вʼюх у корені просто немає, як до цієї зміни.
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
            // ⚠ PI SQL Client (живий PI 11.12) віддає порожнє ім'я типу — тоді тип .NET колонки (Guid, DateTime, Double…).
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
