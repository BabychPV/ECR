// src/Ecr.Application/Ports/IExternalDataSource.cs

using Ecr.Application.Errors;
using Ecr.Application.Sources;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання із зовнішнього джерела. PI AF — <b>виключно джерело</b>: система в
/// нього нічого не пише (D-44), тому парного <c>IExternalDataSink</c> не існує.
/// </summary>
public interface IExternalDataSource
{
    /// <summary>Транспорт, який реалізує адаптер.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Каталог сутностей джерела — для конфігуратора, щоб не вводити імена руками.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct);

    /// <summary>
    /// Читає діапазон. Ідемпотентно: повторний запуск того самого діапазону не
    /// дублює даних (ФВ-11.3).
    /// </summary>
    public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct);

    /// <summary>
    /// Згортає одне вікно <c>[FromUtc, ToUtc)</c> у число (HSE301 §4.3, <c>D-172</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Типова реалізація — <b>локальна</b>: сирі точки з запасом на межах
    /// через <see cref="ReadAsync"/> і згортка <see cref="WindowFold"/>, тобто
    /// тим самим <see cref="PeriodFold"/>, що й місячна матеріалізація. Адаптер
    /// перевизначає метод, лише якщо вміє summary на сервері й це налаштовано
    /// (<see cref="WindowComputedBy.Server"/>). Чинні реалізації не змінюються.
    /// </remarks>
    /// <param name="request">Вікно, атрибут і спосіб згортки.</param>
    /// <param name="ct">Скасування.</param>
    public Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
        => WindowFold.FromRawAsync(this, request, ct);

    /// <summary>
    /// Поточні значення атрибутів (синхронізація довідників, S1,
    /// FEATURE-REGISTRY-SYNC §4, ФВ-8.11): значення, якість і мітка часу на
    /// кожен шлях.
    /// </summary>
    /// <remarks>
    /// ⛔ Атрибута, якого немає в джерелі, немає і в
    /// <see cref="CurrentValuesResult.Values"/>: він іде в
    /// <see cref="CurrentValuesResult.Failures"/> зі своїм шляхом. «Нуль» чи
    /// <c>null</c> замість відмови синк прочитав би як «джерело очистило поле».
    /// Відмова всього джерела (недоступність, автентифікація) — виняток, як у
    /// <see cref="ReadAsync"/>: неповний знімок не видається за повний (D-187).
    /// <para>
    /// ⚠ Типова реалізація — <b>відмова</b> <c>ECR-INT-0422</c>
    /// (<c>.currentValueNotSupported</c>): транспорт, який не вміє поточних
    /// значень, мусить сказати це, а не повернути порожній знімок. Чинні
    /// реалізації від цього не змінюються.
    /// </para>
    /// </remarks>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="paths">Шляхи атрибутів; повтори читаються один раз.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CurrentValuesResult> ReadCurrentAsync(
        int dataSourceId, IReadOnlyCollection<string> paths, CancellationToken ct)
        => Task.FromException<CurrentValuesResult>(new BusinessRuleException(
            QueryRefusedCode,
            $"Транспорт {Transport} не читає поточних значень атрибутів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.currentValueNotSupported",
                ["transport"] = Transport.ToString(),
            }));

    /// <summary>
    /// Перелік ЕЛЕМЕНТІВ під коренем для синку довідника (FEATURE-REGISTRY-SYNC §4, <c>D-212</c>):
    /// GUID, ім'я, шлях і адреса, за якою <see cref="ReadCurrentAsync"/> читає атрибути
    /// (<c>ReadAddress|атрибут</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Не каталог конфігуратора: <see cref="DiscoverAsync"/> у PI SQL Client дає рядки-атрибути,
    /// і знімок із нього був порожнім і «повним» (хибний <c>RegistrySourceMissing</c> на всі зв'язки).
    /// <see cref="SourceElementsResult.IsComplete"/> = <c>false</c>, коли перелік міг бути обрізаний
    /// або елемент без GUID — тоді про зникнення не судять (<c>D-187</c>).
    /// <para>
    /// ⚠ Типова реалізація — <b>відмова</b> <c>ECR-INT-0422</c> (<c>.queryKindNotSupported</c>,
    /// <c>queryKind = ElementList</c>): транспорт без переліку мусить сказати це, а не повернути
    /// порожній повний знімок.
    /// </para>
    /// </remarks>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="root">Корінь: шлях (PI Web API) або те, що розуміє текст запиту (PI SQL Client).</param>
    /// <param name="ct">Скасування.</param>
    public Task<SourceElementsResult> DiscoverElementsAsync(int dataSourceId, string root, CancellationToken ct)
        => Task.FromException<SourceElementsResult>(new BusinessRuleException(
            QueryRefusedCode,
            $"Транспорт {Transport} не дає переліку елементів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.queryKindNotSupported",
                ["queryKind"] = ElementListQueryKind,
                ["transport"] = Transport.ToString(),
            }));

    /// <summary>
    /// PI-FLOW-C (DESIGN §1a): атрибут шаблону <c>шаблон|атрибут</c> → адреси збору <c>елемент|атрибут</c> для кожного
    /// елемента шаблону.
    /// </summary>
    /// <remarks>
    /// ⚠ Типова реалізація повертає вхід без змін: транспорт без шаблонів (PI Web API, SQL) читає адресу як є.
    /// </remarks>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="templateAttribute">Код атрибута шаблону <c>шаблон|атрибут</c>.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<string>> ExpandTemplateAttributeAsync(
        int dataSourceId, string templateAttribute, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([templateAttribute]);

    /// <summary>
    /// PI-FLOW-C2 (D-597, AC-7): рядки «елемент = рядок, атрибути = колонки» (поточні значення) з вʼюхи
    /// (<see cref="SourceEntityKind.TemplateView"/>) або із запиту за шаблоном (<see cref="SourceEntityKind.ElementTemplate"/>)
    /// — для синку довідника замість пари <see cref="DiscoverElementsAsync"/> + <see cref="ReadCurrentAsync"/>.
    /// </summary>
    /// <remarks>
    /// <c>null</c> — транспорт рядків для цього виду не дає, і синк іде наявним шляхом (перелік елементів + поточні
    /// значення). ⚠ Типова реалізація — <c>null</c>: PI Web API і SQL поводяться як до C2.
    /// </remarks>
    /// <param name="query">Вид, ім'я вʼюхи чи шаблону, атрибути.</param>
    /// <param name="ct">Скасування.</param>
    public Task<SourceRowsResult?> ReadEntityRowsAsync(SourceRowsQuery query, CancellationToken ct)
        => Task.FromResult<SourceRowsResult?>(null);

    /// <summary>
    /// PI-FLOW-C2 (AC-9): ключ відмови адаптера «вʼюхи немає в джерелі» (параметр <c>view</c>) — шаблон зник з AF
    /// після переходу (ER-I-02). Синк ловить її, пише подію покриття і завершує задачу відмовою: нічого не видаляє.
    /// </summary>
    public const string ViewMissingKey = "err.ECR-INT-0422.sourceViewMissing";

    /// <summary>Ім'я виду запиту «перелік елементів» у деталях відмови.</summary>
    public const string ElementListQueryKind = "ElementList";

    /// <summary>Код відмови «тип читання не налаштовано або транспорт його не виконує».</summary>
    public const string QueryRefusedCode = "ECR-INT-0422";

    /// <summary>
    /// Відмова адаптера, який тип запиту <paramref name="kind"/> не виконує взагалі
    /// (HSE301 F4, прохання до PI Web API і SQL).
    /// </summary>
    /// <remarks>
    /// ⚠ Код той самий, що в PI SQL Client без налаштованого тексту
    /// (<c>.queryKindNotConfigured</c>), а ключ — власний <c>.queryKindNotSupported</c>:
    /// шаблон <c>.queryKindNotConfigured</c> радить «задати {configKey}», а
    /// налаштування, яке ввімкнуло б цей тип для PI Web API чи SQL, не існує.
    /// Вигаданий ключ конфігурації послав би людину шукати його (і
    /// <c>MessageKeyRatchetTests</c> порожнього плейсхолдера не пропускає).
    /// </remarks>
    /// <param name="kind">Тип запиту.</param>
    /// <param name="transport">Транспорт адаптера.</param>
    public static BusinessRuleException QueryKindNotSupported(SourceQueryKind kind, ExternalTransport transport)
        => QueryKindNotSupported(kind.ToString(), transport);

    /// <summary>
    /// Каталог шаблонів подій джерела та їхніх атрибутів — для конфігуратора,
    /// щоб шаблон і атрибути обирались зі списку, а не вводились руками (HSE301 §4.7.1).
    /// </summary>
    /// <remarks>
    /// ⚠ Типова реалізація — <b>відмова</b> <c>ECR-INT-0422</c>
    /// (<c>.queryKindNotSupported</c>, тип <see cref="EventTemplateQueryKind"/>):
    /// транспорт, який подій не читає, мусить сказати це, а не повернути
    /// порожній каталог. Чинні реалізації від цього не змінюються.
    /// </remarks>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<SourceEventTemplate>> DiscoverEventTemplatesAsync(int dataSourceId, CancellationToken ct)
        => Task.FromException<IReadOnlyList<SourceEventTemplate>>(
            QueryKindNotSupported(EventTemplateQueryKind, Transport));

    /// <summary>
    /// Події шаблону, що <b>перетинають</b> вікно <c>[FromUtc, ToUtc)</c>, з їхніми
    /// атрибутами (HSE301 §4.7.1).
    /// </summary>
    /// <remarks>
    /// ⚠ Типова реалізація — <b>відмова</b> <c>ECR-INT-0422</c>
    /// (<c>.queryKindNotSupported</c>, тип <see cref="EventQueryKind"/>), не
    /// порожній список: порожній список синхронізація прочитала б як «усі події
    /// зникли» (§4.7.4, крок 6).
    /// </remarks>
    /// <param name="query">Шаблон, вікно, атрибути, стеля.</param>
    /// <param name="ct">Скасування.</param>
    public Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
        => Task.FromException<SourceEventResult>(QueryKindNotSupported(EventQueryKind, Transport));

    /// <summary>Ім'я типу запиту «події джерела» у відмовах <c>ECR-INT-0422</c>.</summary>
    public const string EventQueryKind = "Event";

    /// <summary>Ім'я типу запиту «каталог шаблонів подій» у відмовах <c>ECR-INT-0422</c>.</summary>
    public const string EventTemplateQueryKind = "EventTemplate";

    /// <summary>Відмова адаптера, який тип запиту <paramref name="kind"/> не виконує взагалі.</summary>
    /// <param name="kind">Ім'я типу запиту.</param>
    /// <param name="transport">Транспорт адаптера.</param>
    public static BusinessRuleException QueryKindNotSupported(string kind, ExternalTransport transport)
        => new(
            QueryRefusedCode,
            $"Запит типу {kind} транспорт {transport} не виконує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.queryKindNotSupported",
                ["queryKind"] = kind,
                ["transport"] = transport.ToString(),
            });
}

/// <summary>Атрибут, який треба прочитати з події.</summary>
/// <param name="Name">Ім'я атрибута з каталогу.</param>
/// <param name="Scope">Звідки атрибут.</param>
public sealed record SourceEventAttributeRef(string Name, SourceEventAttributeScope Scope);

/// <summary>Запит подій одного шаблону за вікно (HSE301 §4.7.1).</summary>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="SourceEntityId">Сутність джерела — шаблон подій із каталогу.</param>
/// <param name="Template">Ім'я шаблону подій у джерелі.</param>
/// <param name="FromUtc">Початок вікна, включно; UTC.</param>
/// <param name="ToUtc">Кінець вікна, виключно; UTC.</param>
/// <param name="Attributes">Які атрибути лишити; порожній список — усі, що повернуло джерело.</param>
/// <param name="MaxEvents">Стеля подій; є ще подія понад неї — <see cref="SourceEventResult.Truncated"/>.</param>
/// <param name="EntityKind">
/// PI-FLOW-C2: вид сутності — <see cref="SourceEntityKind.TemplateView"/> читається з вʼюхи <paramref name="Template"/>,
/// <see cref="SourceEntityKind.EventTemplate"/> без налаштованого запиту подій — запитом за шаблоном; <c>null</c> — як до C2.
/// </param>
/// <param name="Roles">
/// ✎ integ-pi-source-wizard lane 3: читання за ролями колонок (вʼюха / запит / шаблон); <c>null</c> — як раніше.
/// </param>
public sealed record SourceEventQuery(
    int DataSourceId,
    int SourceEntityId,
    string Template,
    DateTime FromUtc,
    DateTime ToUtc,
    IReadOnlyList<SourceEventAttributeRef> Attributes,
    int MaxEvents = SourceEventQuery.DefaultMaxEvents,
    SourceEntityKind? EntityKind = null,
    SourceRoleRead? Roles = null)
{
    /// <summary>Типова стеля подій на запит (§4.7.2).</summary>
    public const int DefaultMaxEvents = 2_000;
}

/// <summary>
/// ✎ integ-pi-source-wizard lane 3: обрана колонка з роллю для читання за ролями (<see cref="SourceEventQuery.Roles"/>).
/// </summary>
/// <param name="ColumnName">Ім'я колонки в джерелі.</param>
/// <param name="Role">Роль.</param>
public sealed record SourceRoleColumn(string ColumnName, SourceColumnRole Role);

/// <summary>
/// ✎ integ-pi-source-wizard lane 3: читання подій за ролями колонок сутності — вʼюха, власний запит чи шаблон. Подія:
/// <c>Key</c> → ID, <c>Start</c>/<c>End</c>/<c>ChangedAt</c> → часи, решта ролей → атрибути з іменем колонки.
/// </summary>
/// <param name="Method">Спосіб читання.</param>
/// <param name="Sql">Власний запит (лише <see cref="SourceReadMethod.Sql"/>): один SELECT з <c>@PeriodStart</c>/<c>@PeriodEnd</c>.</param>
/// <param name="Columns">Обрані колонки з ролями.</param>
/// <param name="ChangedSinceUtc">
/// Дельта: лише рядки з <c>ChangedAt &gt;=</c> цієї межі (параметр <c>@Modified</c> власного запиту); <c>null</c> — повне
/// читання вікна. Дельта не доводить відсутності — зниклих за нею не визначають.
/// </param>
public sealed record SourceRoleRead(
    SourceReadMethod Method,
    string? Sql,
    IReadOnlyList<SourceRoleColumn> Columns,
    DateTime? ChangedSinceUtc = null)
{
    /// <summary>Колонка ролі <paramref name="role"/>; <c>null</c> — немає.</summary>
    /// <param name="role">Роль.</param>
    public string? ColumnOf(SourceColumnRole role)
        => Columns.FirstOrDefault(c => c.Role == role)?.ColumnName;

    /// <summary>
    /// Чи читається дельтою: є межа і колонка часу зміни; власний запит — лише якщо він справді звужує за
    /// <c>@Modified</c> (✎ огляд #1144 MED-2: запит без параметра читає все вікно — це повне читання, і зниклі визначаються).
    /// </summary>
    public bool IsDelta => ChangedSinceUtc is not null
                           && ColumnOf(SourceColumnRole.ChangedAt) is not null
                           && (Method != SourceReadMethod.Sql
                               || (Sql is { } text
                                   && Integration.SqlTextScanner.Parameters(text)
                                       .Any(p => string.Equals(p.Name, "Modified", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Читання за ролями сутності; <c>null</c> — сутність без способу чи колонок (наявні рядки, поведінка без змін).
    /// </summary>
    /// <param name="entity">Сутність збору.</param>
    /// <param name="changedSinceUtc">Межа дельти; <c>null</c> — повне читання.</param>
    public static SourceRoleRead? Of(Domain.Entities.External.SourceEntity entity, DateTime? changedSinceUtc = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return entity.ReadMethod is { } method && entity.Columns.Count > 0
            ? new SourceRoleRead(
                method,
                entity.SourceSql,
                [.. entity.Columns.OrderBy(c => c.Ordinal).Select(c => new SourceRoleColumn(c.ColumnName, c.Role))],
                changedSinceUtc)
            : null;
    }
}

/// <summary>Значення атрибута події: число <b>або</b> текст, ніколи обидва.</summary>
/// <param name="Name">Ім'я атрибута.</param>
/// <param name="Scope">Звідки атрибут.</param>
/// <param name="ValueNumeric">Число в одиниці джерела.</param>
/// <param name="ValueString">Текст: цифровий стан, перелік, рядок, який не є числом.</param>
/// <param name="SourceUnitSymbol">UOM джерела; <c>null</c> — джерело не назвало.</param>
public sealed record SourceEventAttribute(
    string Name,
    SourceEventAttributeScope Scope,
    decimal? ValueNumeric,
    string? ValueString,
    string? SourceUnitSymbol);

/// <summary>Подія джерела — нейтральне поняття ядра (V-16); у PI AF це Event Frame.</summary>
/// <param name="EventId">Незмінний ідентифікатор події в джерелі — ключ синхронізації.</param>
/// <param name="TemplateName">Шаблон події.</param>
/// <param name="Name">Назва події; не унікальна.</param>
/// <param name="StartUtc">Початок, UTC.</param>
/// <param name="EndUtc">Кінець, UTC; <c>null</c> — подія ще триває.</param>
/// <param name="ModifiedUtc">Остання зміна в джерелі, UTC; <c>null</c> — джерело не дає.</param>
/// <param name="PrimaryElementPath">Первинний елемент події; <c>null</c> — немає.</param>
/// <param name="ParentId">Ідентифікатор батьківської події; <c>null</c> — подія верхнього рівня.</param>
/// <param name="Attributes">Атрибути в порядку, у якому їх повернуло джерело.</param>
public sealed record SourceEvent(
    string EventId,
    string TemplateName,
    string? Name,
    DateTime StartUtc,
    DateTime? EndUtc,
    DateTime? ModifiedUtc,
    string? PrimaryElementPath,
    string? ParentId,
    IReadOnlyList<SourceEventAttribute> Attributes);

/// <summary>Прочитані події.</summary>
/// <param name="Events">Події в порядку джерела.</param>
/// <param name="Truncated">
/// Стелю досягнуто й подій було більше: вікно прочитано не повністю, і «зниклою»
/// за цей прогін не можна позначити жодну подію (§4.7.4, крок 6).
/// </param>
/// <param name="ErrorCode">Код відмови джерела; <c>null</c> — відмов не було.</param>
public sealed record SourceEventResult(
    IReadOnlyList<SourceEvent> Events,
    bool Truncated,
    string? ErrorCode);

/// <summary>Атрибут шаблону подій у каталозі.</summary>
/// <param name="Name">Ім'я атрибута.</param>
/// <param name="Scope">Звідки атрибут.</param>
/// <param name="SourceUnitSymbol">UOM джерела; <c>null</c> — безрозмірний або не названий.</param>
/// <param name="DataType">Тип значення в термінах джерела.</param>
public sealed record SourceEventAttributeDescriptor(
    string Name,
    SourceEventAttributeScope Scope,
    string? SourceUnitSymbol,
    string? DataType);

/// <summary>Шаблон подій джерела з атрибутами — для конфігуратора.</summary>
/// <param name="TemplateName">Ім'я шаблону.</param>
/// <param name="Attributes">Атрибути шаблону й первинного елемента.</param>
public sealed record SourceEventTemplate(
    string TemplateName,
    IReadOnlyList<SourceEventAttributeDescriptor> Attributes);

/// <summary>Поточні значення атрибутів — результат <see cref="IExternalDataSource.ReadCurrentAsync"/>.</summary>
/// <param name="Values">
/// Прочитані значення в <b>одиниці джерела</b> (ФВ-16.9): <see cref="SourceDataPoint.Timestamp"/> —
/// мітка часу значення в джерелі, <see cref="SourceDataPoint.Quality"/> — якість у його термінах.
/// </param>
/// <param name="Failures">Шляхи, які прочитати не вдалося, — кожен зі своєю причиною.</param>
public sealed record CurrentValuesResult(
    IReadOnlyList<SourceDataPoint> Values,
    IReadOnlyList<CurrentValueFailure> Failures);

/// <summary>Перелік елементів — результат <see cref="IExternalDataSource.DiscoverElementsAsync"/>.</summary>
/// <param name="Elements">Елементи під коренем.</param>
/// <param name="IsComplete">Перелік не обрізано і кожен елемент має GUID — можна судити про зникнення.</param>
public sealed record SourceElementsResult(IReadOnlyList<SourceElement> Elements, bool IsComplete);

/// <summary>Елемент джерела для синку довідника.</summary>
/// <param name="ExternalId">GUID елемента AF (<c>dic.RegistryExternalKey.ExternalId</c>); порожній — не зіставити.</param>
/// <param name="Name">Ім'я елемента.</param>
/// <param name="Path">Шлях в ієрархії; <c>null</c> — джерело його не дає.</param>
/// <param name="ReadAddress">
/// Що стоїть перед <c>|атрибут</c> у шляху для <see cref="IExternalDataSource.ReadCurrentAsync"/>:
/// PI Web API — шлях, PI SQL Client — ім'я (RTQP шукає елемент <c>WHERE e.Name = ?</c>).
/// </param>
/// <param name="TemplateName">
/// Шаблон елемента AF (PI Web API — <c>TemplateName</c>, PI SQL Client — необов'язкова колонка <c>TemplateName</c>);
/// <c>null</c> — джерело його не дає. Читає завантаження дерева НАЕ за шаблоном (людина 03.11); синк довідників його не бере.
/// </param>
public sealed record SourceElement(string ExternalId, string Name, string? Path, string ReadAddress, string? TemplateName = null);

/// <summary>PI-FLOW-C2: запит рядків вʼюхи чи шаблону елементів (<see cref="IExternalDataSource.ReadEntityRowsAsync"/>).</summary>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="Kind">Вид сутності: вʼюха чи шаблон елементів.</param>
/// <param name="Name">Ім'я вʼюхи чи шаблону (код сутності).</param>
/// <param name="Attributes">Атрибути (колонки), які потрібні; для запиту за шаблоном — обов'язкові.</param>
public sealed record SourceRowsQuery(
    int DataSourceId,
    SourceEntityKind Kind,
    string Name,
    IReadOnlyList<string> Attributes);

/// <summary>Рядок вʼюхи / запиту за шаблоном: елемент і значення його атрибутів.</summary>
/// <param name="Id"><c>ID</c> елемента AF; порожній — рядок без ключа.</param>
/// <param name="Name">Ім'я елемента.</param>
/// <param name="Values">Значення за іменем атрибута (колонки); число — <see cref="decimal"/>, інше — текст.</param>
public sealed record SourceRow(string? Id, string? Name, IReadOnlyDictionary<string, object?> Values);

/// <summary>Прочитані рядки.</summary>
/// <param name="Rows">Рядки в порядку джерела.</param>
/// <param name="IsComplete">Не обрізано стелею і кожен рядок має <c>ID</c> — можна судити про зникнення (D-187).</param>
/// <param name="Rejections">Рядки відмови (напр. змаплений атрибут, якого немає серед колонок); <c>null</c> — немає.</param>
public sealed record SourceRowsResult(IReadOnlyList<SourceRow> Rows, bool IsComplete, IReadOnlyList<string>? Rejections = null);

/// <summary>Шлях, поточне значення якого не прочитано.</summary>
/// <param name="SourcePath">Шлях атрибута.</param>
/// <param name="ErrorCode">
/// <c>ECR-INT-0404</c> — атрибута чи елемента немає; <c>ECR-INT-0503</c> — джерело відповіло без значення.
/// </param>
/// <param name="MessageKey">Ключ каталогу повідомлень.</param>
public sealed record CurrentValueFailure(string SourcePath, string ErrorCode, string MessageKey);

/// <summary>Що саме читає <see cref="IExternalDataSource.ReadAsync"/>.</summary>
public enum SourceQueryKind : byte
{
    /// <summary>Сирі (архівні) точки — як досі.</summary>
    Raw = 0,

    /// <summary>
    /// Інтерпольовані значення з кроком <see cref="CollectionRequest.Step"/>.
    /// Адаптер, у якого запит цього типу не налаштований, відмовляє
    /// <c>ECR-INT-0422</c> (<c>.queryKindNotConfigured</c>), а не підміняє сирими.
    /// </summary>
    Interpolated = 1,
}

/// <summary>Спосіб згортки вікна (PI summary type).</summary>
public enum SourceSummaryKind : byte
{
    /// <summary>Інтеграл за часом, «одиниця × секунда» (аналог PI Total, але без пастки «за добу»).</summary>
    Total = 0,

    /// <summary>Середнє, зважене за часом, по покритому часу.</summary>
    Average = 1,

    /// <summary>Найменше з придатних точок у вікні.</summary>
    Minimum = 2,

    /// <summary>Найбільше з придатних точок у вікні.</summary>
    Maximum = 3,

    /// <summary>Кількість придатних точок у вікні.</summary>
    Count = 4,
}

/// <summary>Хто порахував значення вікна.</summary>
public enum WindowComputedBy : byte
{
    /// <summary>Локальна згортка сирих точок — еталон (<c>D-172</c>).</summary>
    Local = 0,

    /// <summary>Summary джерела за налаштованим запитом.</summary>
    Server = 1,
}

/// <summary>Запит згортки одного вікна.</summary>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourcePath">Шлях атрибута.</param>
/// <param name="FromUtc">Початок вікна, включно.</param>
/// <param name="ToUtc">Кінець вікна, виключно.</param>
/// <param name="Summary">Спосіб згортки.</param>
/// <param name="IsStep">Ряд ступінчастий (значення тримається до наступної точки).</param>
/// <param name="MaxGap">
/// Розрив між точками, довший за який відрізок — прогалина; <c>null</c> — порога
/// немає. Задає й запас пошуку точок за межами вікна (<see cref="WindowFold"/>).
/// </param>
public sealed record WindowRequest(
    int DataSourceId,
    int SourceEntityId,
    string SourcePath,
    DateTime FromUtc,
    DateTime ToUtc,
    SourceSummaryKind Summary,
    bool IsStep,
    TimeSpan? MaxGap = null)
{
    /// <summary>
    /// ✎ all1217-pi-data-flow: ID елемента AF, який адресує <see cref="SourcePath"/> (сутність з визначеним ID); <c>null</c> —
    /// адаптер шукає елемент за іменем, як раніше. Імена AF не унікальні — з ID читається саме цей елемент.
    /// </summary>
    public string? ElementId { get; init; }
}

/// <summary>Згорнуте вікно.</summary>
/// <param name="Value">Число в одиниці джерела; <c>null</c> — згортати не було чого.</param>
/// <param name="SourceUnitSymbol">UOM джерела останньої використаної точки.</param>
/// <param name="PointCount">Придатних точок усередині вікна.</param>
/// <param name="PercentGood">Покрита даними частка вікна (0–100); <c>null</c> — для згорток точок.</param>
/// <param name="ComputedBy">Локально чи сервером.</param>
/// <param name="Gaps">Непокриті відрізки вікна: прогалини, погана якість, невдале читання.</param>
/// <param name="ErrorCode">Код відмови джерела; <c>null</c> — відмов не було.</param>
public sealed record WindowResult(
    decimal? Value,
    string? SourceUnitSymbol,
    int PointCount,
    decimal? PercentGood,
    WindowComputedBy ComputedBy,
    IReadOnlyList<TimeInterval> Gaps,
    string? ErrorCode);

// ─────────────────────────────────────────────────────────────────────────────
// Типи, яких у пакеті не було (Q-014). Чернетка на затвердження.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Елемент каталогу джерела — те, що конфігуратор бачить у списку і з чого
/// створює <c>ext.SourceEntity</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове</b> (спершу «слабке»; уточнено після
/// рев'ю Етапу 0). Поля дослівно відповідають колонкам <c>ext.SourceEntity</c>
/// (<c>02a</c> рядок 1342): <c>Code</c>, <c>DisplayName</c>, <c>EntityPath</c> —
/// саме їх заповнює «каталог сутностей джерела — для конфігуратора, щоб не
/// вводити імена руками». Адаптер при цьому <b>не створює артефактів у базі
/// джерела</b> (ФВ-11.2): <c>Discover</c> лише читає.
/// <see cref="SourceUnitSymbol"/> додано мною, бо обидві реалізації
/// <c>DiscoverAsync</c> у своїх <c>TODO</c> пишуть «збирати атрибути
/// <b>з їхнім UOM</b>»: одиниця джерела — «найчастіше джерело мовчазних
/// розбіжностей у числах» (ФВ-16.9), і побачити її треба вже в каталозі.
/// <c>Id</c>, <c>DataSourceId</c>, <c>RegistryDefId</c>, <c>IsActive</c> сюди
/// не входять: це наші поля, а не поля джерела.
/// </remarks>
/// <param name="Code">Унікальний у межах джерела код.</param>
/// <param name="DisplayName">Людська назва.</param>
/// <param name="EntityPath">Шлях в ієрархії AF.</param>
/// <param name="SourceUnitSymbol">UOM атрибута в термінах джерела; <c>null</c> — безрозмірний.</param>
/// <param name="DataType">Тип значення в термінах джерела.</param>
/// <param name="ExternalId">
/// Незмінний ідентифікатор <b>елемента</b> AF (GUID <c>Id</c>) — те, що лягає в
/// <c>dic.RegistryExternalKey.ExternalId</c> (FEATURE-REGISTRY-SYNC §2.1, S1).
/// Для атрибута — GUID елемента, якому він належить. <c>null</c> — джерело його не дає
/// (SQL-джерело, перевизначений запит каталогу без колонки <c>ElementId</c>).
/// </param>
/// <param name="Kind">
/// PI-FLOW-A: вид позиції ієрархічного каталогу (<see cref="SourceCatalogKinds"/>); <c>null</c> — старий
/// плаский каталог, де вид виводиться з <paramref name="DataType"/> (<c>Element</c> чи атрибут).
/// </param>
public sealed record SourceEntityDescriptor(
    string Code,
    string? DisplayName,
    string? EntityPath,
    string? SourceUnitSymbol,
    string? DataType,
    string? ExternalId = null,
    string? Kind = null);

/// <summary>
/// PI-FLOW-A: види позицій каталогу джерела (Q1 людини 09.12: «атрибут — сутність; шаблон — сутність;
/// вʼюха на основі шаблону — теж сутність; івентфрейм і його шаблон також окремі сутності»).
/// </summary>
/// <remarks>
/// ⚠ Рядки, а не enum: вони йдуть у контракт <c>SourceCatalogItem.Kind</c> як є, і клієнт гілкується саме за ними.
/// </remarks>
public static class SourceCatalogKinds
{
    /// <summary>Шаблон елементів AF; «Open» → його елементи й атрибути шаблону.</summary>
    public const string ElementTemplate = "ElementTemplate";

    /// <summary>Атрибут шаблону елементів — «за шаблоном», не ходить сам (Q2): підпис завжди <c>шаблон › атрибут</c>.</summary>
    public const string TemplateAttribute = "TemplateAttribute";

    /// <summary>Вʼюха PI SQL Client над шаблоном (<c>[Master].[Category].[…]</c>).</summary>
    public const string TemplateView = "TemplateView";

    /// <summary>Шаблон event frames.</summary>
    public const string EventTemplate = "EventTemplate";

    /// <summary>
    /// ✎ integ-pi-source-wizard: таблична функція RTQP схеми <c>[Master].[Category]</c> (з параметрами); листок каталогу.
    /// </summary>
    public const string TableFunction = "TableFunction";

    /// <summary>Елемент AF (екземпляр шаблону).</summary>
    public const string Element = "Element";

    /// <summary>Атрибут конкретного елемента: адреса збору <c>елемент|атрибут</c>.</summary>
    public const string Attribute = "Attribute";

    /// <summary>
    /// Позначка «рівень обрізано»: останній рядок рівня, коли рядків більше, ніж каталог показує. Підпис — скільки
    /// показано; шляху немає (не відкривається й не обирається) — клієнт пише «список обрізано, уточніть пошук».
    /// </summary>
    public const string Truncated = "Truncated";

    /// <summary>Код позиції <see cref="Truncated"/>: <c>?</c> заборонений в іменах AF, тож з іменем не збігається.</summary>
    public const string TruncatedCode = "?truncated";

    /// <summary>Порядок видів на рівні каталогу: спершу шаблони, потім вʼюхи, події, елементи, атрибути.</summary>
    public static int Rank(string? kind) => kind switch
    {
        ElementTemplate => 0,
        TemplateView => 1,
        TableFunction => 1,
        EventTemplate => 2,
        TemplateAttribute => 3,
        Element => 4,
        _ => 5,
    };
}

/// <summary>Запит на читання діапазону з джерела.</summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — слабке (здогадка).</b> Форма виведена з
/// <c>CollectionRunner.RunAsync(int sourceEntityId, DateTime from, DateTime to, …)</c>
/// і з таблиці <c>itg.CollectionRun</c> (<c>SourceEntityId</c>,
/// <c>RangeFrom</c>, <c>RangeTo</c>). <see cref="SourcePath"/> потрібен, бо
/// природний ключ <c>ext.RawDataPoint</c> — це
/// <c>(SourceEntityId, SourcePath, Timestamp)</c>, а одна сутність джерела може
/// мати кілька атрибутів. <see cref="MaxPoints"/> додано мною: обидві
/// реалізації <c>ReadAsync</c> у <c>TODO</c> вимагають «батчі обмеженого розміру».
/// </remarks>
/// <param name="DataSourceId">Джерело — визначає транспорт і облікові дані.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourcePath">Шлях атрибута; частина природного ключа точки.</param>
/// <param name="FromUtc">Початок діапазону, включно.</param>
/// <param name="ToUtc">Кінець діапазону, виключно.</param>
/// <param name="MaxPoints">Обмеження розміру батча.</param>
/// <param name="Kind">Тип запиту (HSE301 §4.3); типове — сирі точки, як досі.</param>
/// <param name="Step">Крок; обов'язковий для <see cref="SourceQueryKind.Interpolated"/>.</param>
public sealed record CollectionRequest(
    int DataSourceId,
    int SourceEntityId,
    string SourcePath,
    DateTime FromUtc,
    DateTime ToUtc,
    int MaxPoints,
    SourceQueryKind Kind = SourceQueryKind.Raw,
    TimeSpan? Step = null)
{
    /// <summary>
    /// ✎ all1217-pi-data-flow: ID елемента AF адреси; <c>null</c> — не відомий (читання за іменем, як раніше). Імена
    /// елементів AF не унікальні: коли ID задано, адаптер шукає елемент (і його шаблон) за ID, а ім'я в
    /// <see cref="SourcePath"/> — лише показ і природний ключ точки (там може стояти <c>ім'я{ID}</c> для однойменних).
    /// </summary>
    public string? ElementId { get; init; }
}

/// <summary>
/// ✎ all1217-pi-data-flow: адаптер, що розгортає атрибут шаблону з ID кожного елемента (імена AF не унікальні). Окремий
/// порт (як <c>IBatchCollectionSource</c>): адаптер без нього розгортається <see cref="IExternalDataSource.ExpandTemplateAttributeAsync"/>
/// без ID, підміни <see cref="IExternalDataSource"/> у тестах чинні.
/// </summary>
public interface ITemplateElementExpansionSource
{
    /// <summary>Адреси <c>елемент|атрибут</c> кожного елемента шаблону з ID (однойменні — <c>ім'я{ID}|атрибут</c>).</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="templateAttribute">Код атрибута шаблону <c>шаблон|атрибут</c>.</param>
    /// <param name="keyOwners">
    /// ✎ огляд L #1312 MED-2: уже видані адреси сутності (адреса → ID елемента, <see cref="ISourceElementKeyStore"/>):
    /// елемент із виданою адресою лишає її, нові однойменні отримують <c>ім'я{ID}</c> — ключ точки не переїжджає.
    /// </param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<SourceElementAddress>> ExpandTemplateAttributeElementsAsync(
        int dataSourceId, string templateAttribute, IReadOnlyDictionary<string, string> keyOwners, CancellationToken ct);
}

/// <summary>
/// ✎ all1217-pi-data-flow: адаптер, що визначає елементи за ID одним запитом на прогін (до читання значень), а не
/// окремим запитом на кожну адресу. Окремий порт: адаптер без нього читає за ID як уміє (або за іменем).
/// </summary>
public interface IElementIdPrimingSource
{
    /// <summary>Готує (кешує на прогін) елементи з <paramref name="elementIds"/>.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="elementIds">ID елементів адрес прогону.</param>
    /// <param name="ct">Скасування.</param>
    public Task PrimeElementIdsAsync(int dataSourceId, IReadOnlyCollection<string> elementIds, CancellationToken ct);
}

/// <summary>✎ all1217-pi-data-flow: адреса збору з ID елемента AF (<c>null</c> — транспорт ID не дає).</summary>
/// <param name="Path">Адреса <c>елемент|атрибут</c> (для однойменних елементів — <c>ім'я{ID}|атрибут</c>).</param>
/// <param name="ElementId">ID елемента AF.</param>
public sealed record SourceElementAddress(string Path, string? ElementId);

/// <summary>Прочитане з джерела плюс те, що прочитати не вдалося.</summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Наявність
/// <see cref="FailedIntervals"/> — не прикраса, а пряма вимога <c>TODO</c>
/// обох реалізацій: «часткова відмова батча — це НЕ загальний провал: успішні
/// точки зберегти, невдалі повернути в catch-up». Без цього поля адаптер може
/// повідомити лише «все добре» або «все погано», і журнал покриття
/// (<c>itg.CollectionCoverage</c>) стане неправдивим.
/// </remarks>
/// <param name="Points">Точки в <b>одиниці джерела</b> (ФВ-16.9).</param>
/// <param name="FailedIntervals">Інтервали, які треба дозібрати.</param>
/// <param name="ErrorCode">Код помилки джерела (<c>ECR-INT-0503</c>); <c>null</c> — відмов не було.</param>
public sealed record CollectionResult(
    IReadOnlyList<SourceDataPoint> Points,
    IReadOnlyList<TimeInterval> FailedIntervals,
    string? ErrorCode)
{
    /// <summary>
    /// ✎ Аудит 31.10 (G5, D-462): відповідь дала ЗАПАСНА адреса джерела (<c>SecondaryEndpoint</c>). Запасний сервер
    /// може відставати: його порожня чи неповна відповідь не доводить, що точок у PI більше немає, тож видалення
    /// зниклих точок за такий шматок вимкнене (<c>Collection:DeleteMissingOnSecondary</c>, типово <c>false</c>).
    /// </summary>
    public bool ServedBySecondary { get; init; }

    /// <summary>
    /// ✎ Аудит 31.10 (G6, D-462): відповідь успішна, але як доказ «чого в джерелі немає» не годиться — частину
    /// елементів не прочитано (мітка не розбирається) або вона складається лише з помилок (усі елементи
    /// <c>Good: false</c>, системне значення на кшталт мітки 1970 року). Прочитане зберігається, видалення зниклих
    /// точок за шматок — ні.
    /// </summary>
    public bool DeletionUnsafe { get; init; }
}

/// <summary>Одна прочитана точка — рядок <c>ext.RawDataPoint</c> до збереження.</summary>
/// <param name="SourcePath">Шлях атрибута.</param>
/// <param name="Timestamp">Мітка часу точки.</param>
/// <param name="ValueNumeric">Числове значення в одиниці джерела.</param>
/// <param name="ValueString">Текстове значення для нечислових тегів.</param>
/// <param name="SourceUnitSymbol">UOM джерела; конверсія — на межі, із записом у журнал.</param>
/// <param name="Quality">Якість у термінах джерела.</param>
public sealed record SourceDataPoint(
    string SourcePath,
    DateTime Timestamp,
    decimal? ValueNumeric,
    string? ValueString,
    string? SourceUnitSymbol,
    string? Quality);

/// <summary>Часовий інтервал; кінець виключно.</summary>
public sealed record TimeInterval(DateTime FromUtc, DateTime ToUtc);
