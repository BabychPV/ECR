using System.Data.Common;
using System.Globalization;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ integ-pi-source-wizard lane 3: читання подій за ролями колонок сутності (DESIGN «How a view entity reads»).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Вʼюха: <c>SELECT TOP n+1 [обрані] FROM [Master].[Category].[вʼюха] WHERE [Start] &gt;= ? AND [Start] &lt; ?
/// [AND [ChangedAt] &gt;= ?] ORDER BY [Start]</c> — місяць події визначає Start (людина 11.12); стеля і вікно — на боці PI,
/// без жодного необмеженого скану.</item>
/// <item>Власний запит: лише один SELECT (<see cref="RequireSelectOnly"/>, <c>D-44</c>) з ОБОМА межами
/// <c>@PeriodStart</c>/<c>@PeriodEnd</c> (без них — відмова до з'єднання), <c>@Modified</c> — межа дельти; колонки — за
/// іменем; читач зупиняється на n+1 події (текст людини не переписуємо).</item>
/// <item>Шаблон: наявний запит за шаблоном, атрибути — обрані колонки (крім ключа й часів).</item>
/// </list>
/// Час — лише через <see cref="PiSqlClientClock"/>: межі — параметрами, результат — уже UTC.
/// </remarks>
public sealed partial class PiSqlClientDataSource
{
    /// <summary>Ключ відмови «власний запит без меж періоду».</summary>
    public const string PeriodBoundsMissingKey = "err.ECR-INT-0422.queryPeriodBoundsMissing";

    /// <summary>Ключ відмови «у відповіді немає обраної колонки».</summary>
    public const string RoleColumnMissingKey = "err.ECR-INT-0422.roleColumnMissing";

    /// <summary>Значення <c>@Modified</c> власного запиту, коли читання повне: раніше за будь-яку подію PI.</summary>
    public static readonly DateTime NoChangedSince = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Ролі, що стають атрибутами події (решта — ID і часи).</summary>
    private static bool IsAttributeRole(SourceColumnRole role)
        => role is SourceColumnRole.Dimension or SourceColumnRole.Value or SourceColumnRole.Text;

    /// <summary>Атрибути запиту за шаблоном із ролей: обрані колонки-атрибути (ключ — атрибутом, якщо це не <c>ID</c>).</summary>
    /// <param name="roles">Ролі.</param>
    public static IReadOnlyList<SourceEventAttributeRef> TemplateAttributes(SourceRoleRead roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        return [.. roles.Columns
            .Where(c => IsAttributeRole(c.Role)
                        || (c.Role == SourceColumnRole.Key
                            && !string.Equals(c.ColumnName, Domain.Entities.External.SourceEntity.RowIdColumn, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new SourceEventAttributeRef(c.ColumnName, SourceEventAttributeScope.Event))];
    }

    /// <summary>
    /// Текст і позиційні значення читання за ролями (вʼюха чи власний запит). Публічний для тестів.
    /// </summary>
    /// <param name="name">Ім'я вʼюхи (код сутності); для запиту — не використовується.</param>
    /// <param name="roles">Ролі; спосіб — <see cref="SourceReadMethod.View"/> або <see cref="SourceReadMethod.Sql"/>.</param>
    /// <param name="fromUtc">Початок вікна, включно.</param>
    /// <param name="toUtc">Кінець вікна, виключно.</param>
    /// <param name="maxEvents">Стеля подій; вʼюха читає <c>TOP maxEvents+1</c> (зайвий рядок — ознака «є ще»).</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-INT-0422</c>: запит не SELECT, без меж періоду, параметр без значення; вʼюха без колонки Start.
    /// </exception>
    public static (string Text, IReadOnlyList<object?> Values) RoleEventCommand(
        string name, SourceRoleRead roles, DateTime fromUtc, DateTime toUtc, int maxEvents)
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

        var columns = string.Join(", ", roles.Columns.Select(c => QuoteName(c.ColumnName)).Distinct(StringComparer.OrdinalIgnoreCase));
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

    /// <summary>Чи має текст обидві межі періоду (той самий розбір, що й підстановка параметрів).</summary>
    /// <param name="text">Текст запиту.</param>
    public static bool HasPeriodBounds(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var names = SqlTextScanner.Parameters(text).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("PeriodStart") && names.Contains("PeriodEnd");
    }

    /// <summary>
    /// Рядки результату за ролями → події: <c>Key</c> → ID (порожній — відмова), <c>Start</c> (обов'язковий),
    /// <c>End</c>, <c>ChangedAt</c> → часи; Dimension/Value/Text → атрибути з іменем колонки. Не більше
    /// <paramref name="maxEvents"/> подій: наступна — <see cref="SourceEventResult.Truncated"/> і читання зупиняється.
    /// Обраної колонки немає у відповіді — відмова (запит людини змінився). Публічний для тестів.
    /// </summary>
    /// <param name="reader">Відкритий результат (час уже UTC).</param>
    /// <param name="dataSource">Код джерела.</param>
    /// <param name="template">Ім'я сутності — шаблон подій.</param>
    /// <param name="roles">Ролі.</param>
    /// <param name="maxEvents">Стеля подій.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<SourceEventResult> ReadRoleRowsAsync(
        DbDataReader reader, string dataSource, string template, SourceRoleRead roles, int maxEvents, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(roles);

        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (roles.Columns.FirstOrDefault(c => !names.Contains(c.ColumnName)) is { } absent)
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                $"Відповідь джерела {dataSource} для «{template}» не має обраної колонки «{absent.ColumnName}».",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = RoleColumnMissingKey,
                    ["column"] = absent.ColumnName,
                    ["dataSource"] = dataSource,
                });
        }

        var key = roles.ColumnOf(SourceColumnRole.Key)
                  ?? throw new ArgumentException("Читання за ролями потребує колонки Key.", nameof(roles));
        var start = roles.ColumnOf(SourceColumnRole.Start)
                    ?? throw new ArgumentException("Події читаються за роллю Start.", nameof(roles));
        var end = roles.ColumnOf(SourceColumnRole.End);
        var changed = roles.ColumnOf(SourceColumnRole.ChangedAt);
        var attributes = roles.Columns.Where(c => IsAttributeRole(c.Role)).Select(c => c.ColumnName).ToList();

        var folder = new SourceEventFolder(template, maxEvents);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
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

            SourceEventRow Make(string? attribute, object? value)
                => new(id, null, null, startUtc, endUtc, modifiedUtc, null, null, null, attribute, value, null);

            var rowsOfEvent = attributes.Count == 0
                ? [Make(null, null)]
                : attributes.Select(a => Make(a, Column(row, a))).ToList();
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

    /// <summary>Читання за ролями: вʼюха чи власний запит — <see cref="RoleEventCommand"/>; шаблон — наявний запит.</summary>
    private Task<SourceEventResult> ReadRoleEventsAsync(
        Domain.Entities.External.DataSource source, SourceEventQuery query, SourceRoleRead roles, DateTime from, DateTime to,
        CancellationToken ct)
    {
        if (roles.Method == SourceReadMethod.Template)
        {
            return ReadEventRowsFromViewOrTemplateAsync(
                source, query with { Attributes = TemplateAttributes(roles), Roles = null }, from, to, ct);
        }

        var (text, values) = RoleEventCommand(query.Template, roles, from, to, query.MaxEvents);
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
                return await ReadRoleRowsAsync(reader, source.Code, query.Template, roles, query.MaxEvents, ct).ConfigureAwait(false);
            },
            ct);
    }
}
