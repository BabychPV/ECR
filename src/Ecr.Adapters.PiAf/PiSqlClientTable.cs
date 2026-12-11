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

                    using var reader = await ExecuteNamedAsync(command, source.Code, null, ct).ConfigureAwait(false);
                    return await ReadTableRowsAsync(reader, maxRows, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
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

    /// <summary>
    /// ⛔ D-44: текст — один оператор, що починається з <c>SELECT</c> (після коментарів); <c>;</c> поза літералами — лише в
    /// кінці; поза літералами, іменами в дужках і коментарями немає жодного слова запису чи виконання
    /// (<see cref="ForbiddenKeywords"/>: <c>SELECT 1 DELETE …</c>, <c>SELECT … INTO</c>, <c>… EXEC …</c> без <c>;</c>);
    /// вкладений блоковий коментар — відмова (розбір вкладеності не повторюється). Інакше відмова до з'єднання.
    /// Публічний для тестів.
    /// </summary>
    /// <remarks>✎ integ-pi-source-wizard, огляд #1121 MED2: власний запит майстра вводить людина, не конфігурація.</remarks>
    /// <param name="text">Текст запиту.</param>
    /// <returns>Той самий текст.</returns>
    public static string RequireSelectOnly(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var code = CodeOnly(text).Trim().TrimEnd(';').Trim();
        var first = code.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (!string.Equals(first, "SELECT", StringComparison.OrdinalIgnoreCase) || code.Contains(';', StringComparison.Ordinal)
            || ForbiddenKeywords.IsMatch(code) || HasNestedComment(text))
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

    /// <summary>Слова запису, зміни схеми, прав і виконання — поза літералами, дужками й коментарями заборонені.</summary>
    private static readonly System.Text.RegularExpressions.Regex ForbiddenKeywords = new(
        @"\b(INSERT|UPDATE|DELETE|MERGE|UPSERT|DROP|ALTER|CREATE|TRUNCATE|RENAME|EXEC|EXECUTE|CALL|INTO|GRANT|REVOKE|DENY|"
        + @"BACKUP|RESTORE|DBCC|SHUTDOWN|KILL|RECONFIGURE|BULK|OPENROWSET|OPENQUERY|OPENDATASOURCE|OPENXML|WAITFOR|DECLARE|USE)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Чи є блоковий коментар, усередині якого відкривається ще один (<c>/* /* */ … */</c>) — консервативна відмова.</summary>
    private static bool HasNestedComment(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var skip = SkipQuoted(text, i);
            if (skip > i)
            {
                if (text[i] == '/' && text.IndexOf("/*", i + 2, skip - i - 2, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }

                i = skip;
                continue;
            }

            i++;
        }

        return false;
    }

    /// <summary>Текст без літералів, імен у дужках і коментарів (для перевірки оператора).</summary>
    private static string CodeOnly(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var skip = SkipQuoted(text, i);
            if (skip > i)
            {
                result.Append(' ');
                i = skip;
                continue;
            }

            result.Append(text[i]);
            i++;
        }

        return result.ToString();
    }

    /// <summary>Кінець літералу, імені чи коментаря — спільний розбір <see cref="SqlTextScanner"/>.</summary>
    private static int SkipQuoted(string text, int i) => SqlTextScanner.SkipQuoted(text, i);

    private static OdbcParameter Parameter(int index, object? value)
    {
        var name = "p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return value switch
        {
            null => new OdbcParameter(name, DBNull.Value),
            DateTime t => new OdbcParameter(name, OdbcType.DateTime) { Value = AsUtc(t) },
            DateTimeOffset o => new OdbcParameter(name, OdbcType.DateTime) { Value = o.UtcDateTime },
            DateOnly d => new OdbcParameter(name, OdbcType.DateTime) { Value = d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) },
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
