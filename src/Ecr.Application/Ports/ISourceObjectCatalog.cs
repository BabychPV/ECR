using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): колонки об'єкта каталогу джерела (вʼюха RTQP <c>[Master].[Category]</c>,
/// табличні функції) і попередній перегляд перших рядків вʼюхи чи власного запиту — для майстра «Add PI data».
/// </summary>
/// <remarks>⛔ Лише ЧИТАННЯ (<c>D-44</c>): адаптер виконує тільки метадані ODBC і один <c>SELECT</c>.</remarks>
public interface ISourceObjectCatalog
{
    /// <summary>Транспорт, який реалізує адаптер.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Колонки об'єкта <paramref name="name"/> виду <paramref name="kind"/> (<see cref="SourceCatalogKinds"/>).</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="kind"><see cref="SourceCatalogKinds.TemplateView"/> або <see cref="SourceCatalogKinds.TableFunction"/>.</param>
    /// <param name="name">Ім'я об'єкта з каталогу.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<SourceObjectColumn>> ColumnsAsync(int dataSourceId, string kind, string name, CancellationToken ct);

    /// <summary>Перші рядки вʼюхи чи власного запиту (<see cref="SourcePreviewQuery"/>).</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="query">Що читати.</param>
    /// <param name="ct">Скасування.</param>
    public Task<SourcePreview> PreviewAsync(int dataSourceId, SourcePreviewQuery query, CancellationToken ct);

    /// <summary>
    /// ✎ all1217-pi-data-flow: повні шляхи ієрархії AF елемента за його <c>ID</c> (елемент може стояти в кількох місцях;
    /// імена елементів у AF повторюються). Кожен шлях — <c>\батьки\…\ім'я</c>.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="elementId">Незмінний <c>ID</c> елемента з каталогу.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<string>> ElementPathsAsync(int dataSourceId, string elementId, CancellationToken ct);

    /// <summary>
    /// ✎ all1217-pi-data-flow: усі елементи AF з іменем <paramref name="elementName"/> — ID і шляхи кожного (імена в AF не
    /// унікальні). Звірка ID сутностей збору: один — визначено, кілька — неоднозначно (адміністратор обирає), нуль — немає.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="elementName">Ім'я елемента.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<SourceElementCandidate>> FindElementsByNameAsync(int dataSourceId, string elementName, CancellationToken ct);
}

/// <summary>✎ all1217-pi-data-flow: елемент AF — кандидат за іменем.</summary>
/// <param name="ElementId">Незмінний <c>ID</c> елемента.</param>
/// <param name="Paths">Повні шляхи ієрархії (<c>\батьки\…\ім'я</c>), для вибору людиною.</param>
public sealed record SourceElementCandidate(string ElementId, IReadOnlyList<string> Paths);

/// <summary>Колонка об'єкта каталогу.</summary>
/// <param name="Name">Ім'я колонки.</param>
/// <param name="DataType">Тип у термінах джерела (<c>Guid</c>, <c>DateTime</c>, <c>String</c>, <c>Double</c>…).</param>
/// <param name="Nullable">Чи допускає порожнє; <c>null</c> — джерело не сказало.</param>
/// <param name="Ordinal">Порядковий номер (з 1).</param>
/// <param name="IsParameter">Параметр табличної функції, а не колонка результату.</param>
public sealed record SourceObjectColumn(string Name, string? DataType, bool? Nullable, int Ordinal, bool IsParameter = false);

/// <summary>Запит попереднього перегляду.</summary>
/// <param name="View">Вʼюха <c>[Master].[Category].[…]</c>; <c>null</c> — власний запит <paramref name="Sql"/>.</param>
/// <param name="Sql">Власний запит RTQP (один <c>SELECT</c>); параметри <c>@PeriodStart</c>/<c>@PeriodEnd</c>.</param>
/// <param name="OrderDescColumn">Колонка, за якою вʼюха сортується від найновішого; <c>null</c> — без сортування.</param>
/// <param name="Rows">Скільки рядків.</param>
/// <param name="FromUtc">Значення <c>@PeriodStart</c>.</param>
/// <param name="ToUtc">Значення <c>@PeriodEnd</c>.</param>
/// <param name="Template">
/// ✎ all1217-pi-data-flow: шаблон елементів — поточні значення <paramref name="Attributes"/> його елементів (той самий запит
/// за шаблоном, яким читатиме збір); тоді <paramref name="View"/> і <paramref name="Sql"/> — <c>null</c>.
/// </param>
/// <param name="Attributes">Атрибути шаблону для <paramref name="Template"/>.</param>
/// <param name="ElementId">Лише цей елемент шаблону (<c>ID</c> з каталогу); <c>null</c> — перші елементи.</param>
public sealed record SourcePreviewQuery(
    string? View, string? Sql, string? OrderDescColumn, int Rows, DateTime FromUtc, DateTime ToUtc,
    string? Template = null, IReadOnlyList<string>? Attributes = null, string? ElementId = null);

/// <summary>Колонка результату перегляду.</summary>
/// <param name="Name">Ім'я.</param>
/// <param name="DataType">Тип у термінах джерела.</param>
public sealed record SourcePreviewColumn(string Name, string? DataType);

/// <summary>Результат перегляду.</summary>
/// <param name="Columns">Колонки в порядку запиту.</param>
/// <param name="Rows">Рядки; значення в порядку <paramref name="Columns"/>.</param>
/// <param name="Truncated">За стелею лишилися ще рядки.</param>
public sealed record SourcePreview(
    IReadOnlyList<SourcePreviewColumn> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, bool Truncated);
