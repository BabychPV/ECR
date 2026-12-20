// src/Ecr.Application/Ports/IExternalTableSource.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання ОДНІЄЇ таблиці-довідника зовнішнього SQL-джерела цілком за налаштованим запитом (FLERT, склад газу,
/// <c>D-476</c>): не часовий ряд і не атрибути елементів, а знімок довідника, який ECR дзеркалить.
/// </summary>
/// <remarks>
/// ⛔ Лише ЧИТАННЯ. Реалізація виконує запит у транзакції, яку завжди відкочує, і в джерело не пише нічого
/// (<c>D-44</c>; сторож <c>FlertReadOnlyAdapterTests</c>). Текст запиту — конфігурація: канал секретів, а за його
/// відсутності — <c>fallbackQuery</c> викликача (несекретний ключ appsettings). Немає ні того, ні іншого — відмова
/// <c>ECR-INT-0503</c> <c>.queryNotConfigured</c>.
/// </remarks>
public interface IExternalTableSource
{
    /// <summary>Транспорт, який реалізує адаптер.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>
    /// ✎ pi-sql-local-time: пояс, у якому драйвер джерела віддає час (адаптер переводить його в UTC); <c>null</c> — адаптер
    /// час не переводить. Потрібен синку для форм, записаних до переведення, і для часу текстом.
    /// </summary>
    public TimeZoneInfo? DriverZone => null;

    /// <summary>
    /// ✎ fx-pisql-timezone-utc: пояс, у якому драйвер віддавав час ДО переведення (форми рядків, записані до 12.12); типово —
    /// <see cref="DriverZone"/>. PI SQL: пояс машини-клієнта, хоч сесія драйвера тепер у UTC. Лише для розпізнавання старих форм.
    /// </summary>
    public TimeZoneInfo? LegacyDriverZone => DriverZone;

    /// <summary>Виконує налаштований запит <paramref name="queryKey"/> джерела і повертає всі рядки (до стелі).</summary>
    /// <param name="dataSourceId">Джерело (<c>ext.DataSource</c>).</param>
    /// <param name="queryKey">Ключ запиту в каналі налаштувань, напр. <c>Sql:CompositionQuery</c>.</param>
    /// <param name="fallbackQuery">Текст запиту, коли канал секретів ключа не має; <c>null</c> — лише канал секретів.</param>
    /// <param name="maxRows">Стеля рядків; більше — <see cref="ExternalTable.Truncated"/>.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="Errors.BusinessRuleException">
    /// <c>ECR-INT-0503</c> — джерело недоступне, ненаштоване чи відхилене політикою адреси.
    /// </exception>
    public Task<ExternalTable> ReadTableAsync(
        int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-subject: те саме з параметрами запиту (<c>@PeriodStart</c>, <c>@PeriodEnd</c> суб'єкта розрахунку) —
    /// значення передаються параметрами команди, не підстановкою в текст.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="queryKey">Ключ запиту.</param>
    /// <param name="fallbackQuery">Текст запиту, коли канал налаштувань ключа не має.</param>
    /// <param name="parameters">Параметри: ім'я без <c>@</c> → значення.</param>
    /// <param name="maxRows">Стеля рядків.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotSupportedException">Адаптер параметрів не підтримує, а їх передано.</exception>
    public Task<ExternalTable> ReadTableAsync(
        int dataSourceId,
        string queryKey,
        string? fallbackQuery,
        IReadOnlyDictionary<string, object?> parameters,
        int maxRows,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Count == 0
            ? ReadTableAsync(dataSourceId, queryKey, fallbackQuery, maxRows, ct)
            : throw new NotSupportedException($"Адаптер {Transport} не підтримує параметрів запиту таблиці.");
    }
}

/// <summary>Результат <see cref="IExternalTableSource.ReadTableAsync(int, string, string, int, CancellationToken)"/>.</summary>
/// <param name="Columns">Імена колонок результату в порядку запиту.</param>
/// <param name="Rows">Рядки; значення в порядку <paramref name="Columns"/>, <c>DBNull</c> → <c>null</c>.</param>
/// <param name="Truncated">За стелею лишився ще хоч один рядок: знімок НЕПОВНИЙ.</param>
public sealed record ExternalTable(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    bool Truncated);
