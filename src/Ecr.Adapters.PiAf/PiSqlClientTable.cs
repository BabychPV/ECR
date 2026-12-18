using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-2, DESIGN calc-universal-pi §1): таблиця з вʼюхи PI SQL Client для потоків розрахунку —
/// <see cref="IExternalTableSource"/> (рядки) і <see cref="IExternalEventIdSource"/> (типовий запит вʼюхи; ✎ fx-calc-streams-live-ready:
/// ID-звірка — тим самим запитом потоку, окремого читання ID немає).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>ODBC RTQP знає лише позиційні <c>?</c>: іменовані <c>@Name</c> тексту замінюються на <c>?</c> у порядку появи (поза
/// літералами, дужками й коментарями), значення — параметрами команди, ніколи підстановкою.</item>
/// <item>⛔ Лише читання (<c>D-44</c>): текст має починатися з <c>SELECT</c> і бути одним оператором — інакше відмова до
/// з'єднання (<see cref="RequireSelectOnly"/>).</item>
/// <item>Імена вʼюхи й колонок — з конфігурації потоку, у квадратних дужках (<see cref="QuoteName"/>).</item>
/// </list>
/// </remarks>
public sealed partial class PiSqlClientDataSource : IExternalTableSource, IExternalEventIdSource
{
    /// <summary>Колонка часу вʼюх подій RTQP.</summary>
    public const string StartTimeColumn = "StartTime";

    /// <summary>Ключ відмови: текст запиту не є одним <c>SELECT</c>.</summary>
    public const string SelectOnlyKey = "err.ECR-INT-0422.querySelectOnly";

    /// <summary>Ключ відмови: у тексті є параметр, якого не передано.</summary>
    public const string ParameterMissingKey = "err.ECR-INT-0422.queryParameterMissing";

    /// <inheritdoc />
    public string DefaultRangeColumn => StartTimeColumn;

    /// <inheritdoc />
    public async Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        return await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false) is { } source
               && ConfiguredQuery(settings, source.Code, queryKey) is not null;
    }

    /// <inheritdoc />
    public async Task<string?> QueryOverrideStampAsync(int dataSourceId, string queryKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        return await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false) is { } source
               && ConfiguredQuery(settings, source.Code, queryKey) is { } text
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            : null;
    }

    /// <inheritdoc />
    public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
        => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

    /// <inheritdoc />
    public async Task<ExternalTable> ReadTableAsync(
        int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);
        var text = ConfiguredQuery(settings, source.Code, queryKey) ?? fallbackQuery;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new BusinessRuleException(
                SourceUnavailable,
                $"Запит {queryKey} для джерела {source.Code} не налаштовано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.queryNotConfigured",
                    ["dataSource"] = source.Code,
                    ["settingKey"] = queryKey,
                });
        }

        var (positional, values) = Positional(RequireSelectOnly(text), parameters);
        try
        {
            return await WithConnectionAsync(
                    source,
                    async connection =>
                    {
                        using var command = NewCommand(connection, eventQueryTimeoutSeconds);
                        command.CommandText = positional;
                        for (var i = 0; i < values.Count; i++)
                        {
                            command.Parameters.Add(Parameter(i, values[i]));
                        }

                        return await ReadCancellableAsync(
                                command, () => ExecuteNamedAsync(command, source.Code, null, ct, IsTransientTableFailure), maxRows, ct)
                            .ConfigureAwait(false);
                    },
                    ct)
                .ConfigureAwait(false);
        }
        catch (OdbcException error) when (!ct.IsCancellationRequested && IsQueryTimeoutOf(ErrorsOf(error)))
        {
            // ✎ integ-pi-sync-live-load (огляд #1149 LOW): тайм-аут команди — той самий «шматок не прочитано вчасно», що й тайм-аут
            // синку: без повтору адаптером і без повтору фонової задачі (повтор поверх недочитаного запиту AF лише множить запити).
            throw new SourceReadTimeoutException(
                SourceUnavailable,
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"Запит {queryKey} джерела {source.Code} не вклався в тайм-аут команди {eventQueryTimeoutSeconds} с."),
                new Dictionary<string, object?> { ["dataSource"] = source.Code });
        }
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load: SQLSTATE тайм-ауту запиту (<c>HYT00</c>) чи з'єднання (<c>HYT01</c>) — читання таблиці не
    /// повторюється, а стає <see cref="SourceReadTimeoutException"/>. Публічний для тестів (OdbcException ззовні збірки не
    /// сконструюєш).
    /// </summary>
    /// <param name="states">SQLSTATE усіх помилок драйвера.</param>
    public static bool IsQueryTimeout(IReadOnlyList<string> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        return states.Any(s => string.Equals(s, "HYT00", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "HYT01", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ✎ integ-pi-sync-timeout: тайм-аут запиту за помилками драйвера — <see cref="IsQueryTimeout"/> за SQLSTATE або текст
    /// тайм-ауту PI SQL Client. Live b65/b67 (12–13.12): драйвер віддає тайм-аут команди станом <c>42000</c> з текстом
    /// <c>Command timeout has expired.</c> чи <c>The operation has timed out.</c>, а не <c>HYT00</c>; інша <c>42000</c>
    /// (синтаксис, відсутній об'єкт) — не тайм-аут. Публічний для тестів (OdbcException ззовні збірки не сконструюєш).
    /// </summary>
    /// <param name="errors">SQLSTATE і текст кожної помилки драйвера.</param>
    public static bool IsQueryTimeoutOf(IReadOnlyList<(string State, string Message)> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return IsQueryTimeout([.. errors.Select(e => e.State)])
               || errors.Any(e => e.Message is { } text && TimeoutTexts.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Тексти тайм-ауту команди PI SQL Client (стан 42000).</summary>
    private static readonly string[] TimeoutTexts = ["timeout has expired", "operation has timed out"];

    /// <summary>SQLSTATE і текст усіх помилок драйвера.</summary>
    private static IReadOnlyList<(string State, string Message)> ErrorsOf(OdbcException error)
        => [.. error.Errors.Cast<OdbcError>().Select(e => (e.SQLState ?? string.Empty, e.Message ?? string.Empty))];

    /// <summary>Транзитивна відмова читання таблиці: як <see cref="IsTransientOdbcFailure"/>, але тайм-аут — ні.</summary>
    private static bool IsTransientTableFailure(Exception ex)
        => IsTransientOdbcFailure(ex) && !(ex is OdbcException odbc && IsQueryTimeoutOf(ErrorsOf(odbc)));

    /// <summary>
    /// Виконання команди й читання рядків під скасуванням. ✎ integ-pi-sync-live-load (live b67: покинутий запит жив на AF після
    /// тайм-ауту ECR): базовий <c>ExecuteReaderAsync</c> скасовує команду лише під час виконання, а <c>ReadAsync</c> драйвера ODBC
    /// синхронний і токена не чує — скасування зупиняє команду (SQLCancel) і поки читаються рядки; результат закривається до
    /// повернення (з'єднання закриває <see cref="ConnectionSlot{TConnection}"/>: скасоване читання в оренду не повертає).
    /// Внутрішній для тестів (підробка повільного драйвера, debts-1216-pi).
    /// </summary>
    /// <param name="command">Команда (CommandTimeout уже задано).</param>
    /// <param name="execute">Виконання команди.</param>
    /// <param name="maxRows">Стеля рядків.</param>
    /// <param name="ct">Скасування (тайм-аут шматка синку).</param>
    internal static async Task<ExternalTable> ReadCancellableAsync(
        DbCommand command, Func<Task<DbDataReader>> execute, int maxRows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(execute);
        using var cancel = ct.Register(static c => CancelQuietly((DbCommand)c!), command);
        using var reader = await execute().ConfigureAwait(false);
        return await ReadTableRowsAsync(reader, maxRows, ct).ConfigureAwait(false);
    }

    /// <summary>SQLCancel команди; відмова скасування (команда вже завершилась, з'єднання закрито) не важлива.</summary>
    private static void CancelQuietly(DbCommand command)
    {
        try
        {
            command.Cancel();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ObjectDisposedException)
        {
            // Скасовувати вже нічого.
        }
    }

    /// <inheritdoc />
    public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => ViewRowsQuery(view, rangeColumn, modifiedColumn);

    /// <summary>Текст запиту рядків вʼюхи потоку (див. <see cref="IExternalEventIdSource.ViewQuery"/>). Публічний для тестів.</summary>
    /// <param name="view">Вʼюха.</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="modifiedColumn">Колонка водяного знаку.</param>
    public static string ViewRowsQuery(string view, string rangeColumn, string? modifiedColumn)
    {
        var range = QuoteName(rangeColumn);
        var text = new StringBuilder("SELECT * FROM [Master].[Category].")
            .Append(QuoteName(view))
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd");
        if (modifiedColumn is not null)
        {
            // ⚠ «>=», не «>»: подія з тим самим часом зміни, що й водяний знак, не губиться; незмінене відсіює хеш рядка.
            text.Append(" AND ").Append(QuoteName(modifiedColumn)).Append(" >= @Modified");
        }

        return text.Append(" ORDER BY ").Append(range).ToString();
    }

    /// <inheritdoc />
    public string? IdQuery(string view, string rangeColumn, string idColumn) => ViewIdsQuery(view, rangeColumn, idColumn);

    /// <summary>
    /// ✎ PERF-3 (аудит calc-perf): текст запиту ЛИШЕ колонки ID вʼюхи потоку — той самий <c>FROM</c> і <c>WHERE</c>, що
    /// <see cref="ViewRowsQuery"/> без водяного знаку, без <c>ORDER BY</c>. RTQP не обчислює решту атрибутів подій, тож ID-звірка
    /// всього періоду на кожному синку читає з AF лише ідентифікатори. Публічний для тестів.
    /// </summary>
    /// <param name="view">Вʼюха.</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="idColumn">Колонка ID подій.</param>
    public static string ViewIdsQuery(string view, string rangeColumn, string idColumn)
    {
        var range = QuoteName(rangeColumn);
        return new StringBuilder("SELECT ").Append(QuoteName(idColumn)).Append(" FROM [Master].[Category].")
            .Append(QuoteName(view))
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd")
            .ToString();
    }

    /// <inheritdoc />
    public string? ProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn)
        => ViewProbeQuery(from, rangeColumn, idColumn, modifiedColumn);

    /// <inheritdoc />
    public string? TableQuery(string from, string rangeColumn, IReadOnlyList<string> columns)
        => ViewTableQuery(from, rangeColumn, columns);

    /// <summary>
    /// ✎ integ-pi-read-architecture: одне читання вʼюхи для всіх гілок власного запиту — <c>SELECT [a], [b], … FROM &lt;таблиця&gt;
    /// WHERE [діапазон] &gt;= @PeriodStart AND [діапазон] &lt; @PeriodEnd</c>. Публічний для тестів.
    /// </summary>
    /// <param name="from">Таблиця (ланцюжок імен із запиту потоку).</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="columns">Колонки (не порожньо).</param>
    public static string ViewTableQuery(string from, string rangeColumn, IReadOnlyList<string> columns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("No columns.", nameof(columns));
        }

        var range = QuoteName(rangeColumn);
        return new StringBuilder("SELECT ").AppendJoin(", ", columns.Select(QuoteName))
            .Append(" FROM ").Append(from)
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd")
            .ToString();
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: текст проби змін — <c>SELECT [id], [modified] FROM &lt;таблиця&gt; WHERE [діапазон] &gt;= @PeriodStart
    /// AND [діапазон] &lt; @PeriodEnd</c>. RTQP бере ID і час зміни із заголовка події AF, не завантажуючи значень атрибутів (live
    /// 17.12: місяць FlareDailyReport_V — 0,7 с і 4,3 тис. логічних читань PIFD проти 4,7 с і 1,96 млн у повного читання).
    /// Публічний для тестів.
    /// </summary>
    /// <param name="from">Таблиця — ланцюжок імен із запиту потоку (перевірено розбором <c>SyncQueryBounds.ChangeProbeSources</c>).</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="idColumn">Колонка ID.</param>
    /// <param name="modifiedColumn">Колонка часу зміни.</param>
    public static string ViewProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        var range = QuoteName(rangeColumn);
        return new StringBuilder("SELECT ").Append(QuoteName(idColumn)).Append(", ").Append(QuoteName(modifiedColumn))
            .Append(" FROM ").Append(from)
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd")
            .ToString();
    }

    /// <summary>
    /// ⛔ D-44: текст — один оператор, що починається з <c>SELECT</c> (після коментарів); <c>;</c> поза літералами — лише в
    /// кінці; поза літералами, іменами в дужках і коментарями немає жодного слова запису чи виконання
    /// (<see cref="SqlTextScanner.IsSelectOnly"/>: <c>SELECT 1 DELETE …</c>, <c>SELECT … INTO</c>, <c>… EXEC …</c> без <c>;</c>);
    /// вкладений блоковий коментар — відмова (розбір вкладеності не повторюється). Інакше відмова до з'єднання.
    /// Публічний для тестів.
    /// </summary>
    /// <remarks>✎ integ-pi-source-wizard, огляд #1121 MED2: власний запит майстра вводить людина, не конфігурація.</remarks>
    /// <param name="text">Текст запиту.</param>
    /// <returns>Той самий текст.</returns>
    public static string RequireSelectOnly(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!SqlTextScanner.IsSelectOnly(text))
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                "Запит таблиці PI SQL Client має бути одним SELECT: інші оператори не виконуються (D-44).",
                new Dictionary<string, object?> { ["messageKey"] = SelectOnlyKey });
        }

        return text;
    }

    /// <summary>
    /// <c>@Name</c> → <c>?</c> у порядку появи поза літералами, дужками й коментарями; значення — у тому ж порядку (той
    /// самий параметр двічі — двічі). Параметр, якого не передано, — відмова. Публічний для тестів.
    /// </summary>
    /// <param name="text">Текст.</param>
    /// <param name="parameters">Значення за іменем (без <c>@</c>, без регістру).</param>
    public static (string Text, IReadOnlyList<object?> Values) Positional(string text, IReadOnlyDictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(parameters);
        var lookup = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
        var result = new StringBuilder(text.Length);
        var values = new List<object?>();
        var at = 0;
        foreach (var (start, end, name) in SqlTextScanner.Parameters(text))
        {
            if (!lookup.TryGetValue(name, out var value))
            {
                throw new BusinessRuleException(
                    IExternalDataSource.QueryRefusedCode,
                    $"Запит має параметр @{name}, якого не передано.",
                    new Dictionary<string, object?> { ["messageKey"] = ParameterMissingKey, ["parameter"] = name });
            }

            values.Add(value);
            result.Append(text, at, start - at).Append('?');
            at = end;
        }

        result.Append(text, at, text.Length - at);
        return (result.ToString(), values);
    }


    private OdbcParameter Parameter(int index, object? value)
    {
        var name = "p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return value switch
        {
            null => new OdbcParameter(name, DBNull.Value),
            DateTime t => clock.Parameter(name, t),
            DateTimeOffset o => clock.Parameter(name, o.UtcDateTime),
            DateOnly d => PiSqlClientClock.DateParameter(name, d),
            decimal m => new OdbcParameter(name, OdbcType.Decimal) { Value = m },
            int n => new OdbcParameter(name, OdbcType.Int) { Value = n },
            long n => new OdbcParameter(name, OdbcType.BigInt) { Value = n },
            double f => new OdbcParameter(name, OdbcType.Double) { Value = f },
            bool b => new OdbcParameter(name, OdbcType.Bit) { Value = b },
            _ => new OdbcParameter(name, OdbcType.NVarChar) { Value = Text(value) },
        };
    }

    /// <summary>Рядки результату до стелі (<paramref name="maxRows"/> + 1 — ознака обрізання). Публічний для тестів.</summary>
    /// <param name="reader">Результат.</param>
    /// <param name="maxRows">Стеля.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<ExternalTable> ReadTableRowsAsync(DbDataReader reader, int maxRows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }

            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add([.. values.Select(v => v switch
            {
                DBNull => null,
                DateTimeOffset o => (object?)o.UtcDateTime,
                _ => v,
            })]);
        }

        return new ExternalTable(columns, rows, truncated);
    }
}
