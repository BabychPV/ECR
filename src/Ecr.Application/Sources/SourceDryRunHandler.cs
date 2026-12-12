// src/Ecr.Application/Sources/SourceDryRunHandler.cs
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Sources;

/// <summary>Пробне читання сутності по місяцях (майстер PI, крок 4; integ-pi-source-wizard lane 4).</summary>
/// <param name="FromMonth">Перший місяць <c>yyyy-MM</c>.</param>
/// <param name="ToMonth">Останній місяць <c>yyyy-MM</c> (включно); не більше <see cref="SourceDryRunHandler.MaxMonths"/> місяців.</param>
/// <param name="ProjectId">Проєкт, чий пояс задає межі місяців; <c>null</c> — пояс проєкту мапінгу сутності, інакше типовий.</param>
/// <param name="Dimensions">Словники для колонок ролі Dimension — незіставлені значення рахуються лише для названих.</param>
public sealed record SourceDryRunRequest(
    string FromMonth,
    string ToMonth,
    int? ProjectId = null,
    IReadOnlyList<SourceDryRunDimension>? Dimensions = null);

/// <summary>Словник для колонки ролі Dimension: значення зіставляються з кодом, потім з назвою позиції.</summary>
/// <param name="ColumnName">Колонка джерела.</param>
/// <param name="RegistryDefId">Словник.</param>
public sealed record SourceDryRunDimension(string ColumnName, int RegistryDefId);

/// <summary>Результат пробного читання.</summary>
/// <param name="SourceEntityId">Сутність.</param>
/// <param name="TimeZoneId">Пояс (IANA), у якому взято межі місяців.</param>
/// <param name="MaxEventsPerMonth">Стеля подій одного місяця: понад неї — <c>Truncated</c>.</param>
/// <param name="Months">Місяці по порядку.</param>
/// <param name="ElapsedMs">Скільки тривало читання, мс.</param>
public sealed record SourceDryRunDto(
    int SourceEntityId, string TimeZoneId, int MaxEventsPerMonth, IReadOnlyList<SourceDryRunMonthDto> Months, long ElapsedMs);

/// <summary>Місяць пробного читання (місяць події — за роллю Start, у поясі майданчика).</summary>
/// <param name="Month"><c>yyyy-MM</c>.</param>
/// <param name="Events">Подій.</param>
/// <param name="Truncated">Подій більше за стелю — показано неповно.</param>
/// <param name="Sums">Суми колонок ролі Value.</param>
/// <param name="Unmatched">Незіставлені значення колонок ролі Dimension (лише для колонок зі словником у запиті).</param>
/// <param name="Status">
/// ✎ огляд #1144 LOW-2: <c>read</c> — прочитано; <c>failed</c> — джерело відмовило чи не відповіло (причина —
/// <paramref name="MessageKey"/>); <c>notRead</c> — не читалось (попередній місяць відмовив або вичерпано межу часу
/// <see cref="SourceDryRunHandler.MaxTotalTime"/>).
/// </param>
/// <param name="MessageKey">Ключ причини для <c>failed</c>; інакше <c>null</c>.</param>
public sealed record SourceDryRunMonthDto(
    string Month,
    int Events,
    bool Truncated,
    IReadOnlyList<SourceDryRunSumDto> Sums,
    IReadOnlyList<SourceDryRunUnmatchedDto> Unmatched,
    string Status = SourceDryRunHandler.StatusRead,
    string? MessageKey = null);

/// <summary>Сума колонки ролі Value за місяць.</summary>
/// <param name="ColumnName">Колонка джерела.</param>
/// <param name="EcrName">Назва в ECR.</param>
/// <param name="Sum">Сума числових значень.</param>
/// <param name="Count">Скільки подій мали число.</param>
public sealed record SourceDryRunSumDto(string ColumnName, string EcrName, decimal Sum, int Count);

/// <summary>Незіставлені значення колонки ролі Dimension за місяць.</summary>
/// <param name="ColumnName">Колонка джерела.</param>
/// <param name="EcrName">Назва в ECR.</param>
/// <param name="Events">Подій із незіставленим значенням.</param>
/// <param name="Values">Різні незіставлені значення (не більше <see cref="SourceDryRunHandler.MaxUnmatchedValues"/>).</param>
public sealed record SourceDryRunUnmatchedDto(string ColumnName, string EcrName, int Events, IReadOnlyList<string> Values);

/// <summary>
/// ✎ integ-pi-source-wizard lane 4 (AC-4): пробне читання сутності з ролями по місяцях — нічого не зберігається. Право
/// <c>Integration.Manage</c>; у джерело — лише читання.
/// </summary>
/// <remarks>
/// ⛔ Межа навантаження PI (12.12: п'ять одночасних синків перевантажили PIFD): читається ПО ОДНОМУ місяцю, послідовно;
/// кожен місяць — вікно [початок, кінець) за Start і стеля <see cref="MaxEventsPerMonth"/> (вʼюха — <c>TOP n+1</c> на боці PI,
/// власний запит — обов'язкові межі періоду і зупинка читача); місяців не більше <see cref="MaxMonths"/>; кожне читання —
/// під спільною стелею одночасних читань <see cref="SourceReadGate"/> (зі стелею користувача) і межею очікування. Читає ТИМ
/// САМИМ шляхом, що синк (<see cref="SourceRoleRead"/>), — пробне читання доводить справжнє.
/// </remarks>
public sealed class SourceDryRunHandler(
    ICollectionStore sources,
    ISourceDryRunStore store,
    IEnumerable<IExternalDataSource> adapters,
    SourceCatalogPolicy policy,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    SourceReadGate? readGate = null)
{
    private readonly SourceReadGate gate = readGate ?? SourceReadGate.Shared;

    /// <summary>Найбільше місяців одного пробного читання.</summary>
    public const int MaxMonths = 12;

    /// <summary>Стеля подій одного місяця.</summary>
    public const int MaxEventsPerMonth = 5_000;

    /// <summary>Найбільше різних незіставлених значень у відповіді на колонку й місяць.</summary>
    public const int MaxUnmatchedValues = 20;

    /// <summary>Типовий пояс, коли сутність не пов'язана з проєктом.</summary>
    public const string DefaultTimeZoneId = "Asia/Atyrau";

    /// <summary>
    /// ✎ огляд #1144 LOW-2: межа часу всього пробного читання — HTTP-запит не тримається 12 × межа місяця; що не встигло,
    /// повертається зі статусом <see cref="StatusNotRead"/>, прочитане — лишається.
    /// </summary>
    public static readonly TimeSpan MaxTotalTime = TimeSpan.FromMinutes(3);

    /// <summary>Місяць прочитано.</summary>
    public const string StatusRead = "read";

    /// <summary>Джерело відмовило чи не відповіло за місяць.</summary>
    public const string StatusFailed = "failed";

    /// <summary>Місяць не читався.</summary>
    public const string StatusNotRead = "notRead";

    /// <summary>Право бачити довідник (словник колонки Dimension).</summary>
    public const string RegistryViewPermission = "Registry.View";

    /// <summary>Найменша межа очікування одного місяця.</summary>
    public static readonly TimeSpan MinMonthTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Відмова: місяці чи словники задано неправильно.</summary>
    public const string InvalidKey = "err.ECR-REQ-0422.dryRunInvalid";

    /// <summary>Відмова: у сутності немає способу читання й колонок з ролями.</summary>
    public const string NoColumnsKey = "err.ECR-REQ-0422.dryRunNoColumns";

    /// <summary>Читає сутність по місяцях.</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="request">Місяці, проєкт, словники.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<SourceDryRunDto> HandleAsync(int sourceEntityId, SourceDryRunRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct).ConfigureAwait(false);

        var months = Months(request.FromMonth, request.ToMonth);
        var entity = await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
                     ?? throw new NotFoundException(
                         ErrorCodes.SourceEntityNotFound,
                         $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                             ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                         });

        var roles = SourceRoleRead.Of(entity)
                    ?? throw Invalid(NoColumnsKey, $"Сутність {entity.Code} ще не має способу читання й колонок з ролями.");
        if (roles.ColumnOf(SourceColumnRole.Start) is null)
        {
            throw Invalid(NoColumnsKey, $"Сутність {entity.Code} не має колонки Start: місяць події визначити нічим.");
        }

        var dimensions = request.Dimensions ?? [];
        var dimensionColumns = entity.Columns.Where(c => c.Role == SourceColumnRole.Dimension)
            .ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
        if (dimensions.Any(d => d is null || d.RegistryDefId <= 0 || !dimensionColumns.ContainsKey(d.ColumnName ?? string.Empty))
            || dimensions.Select(d => d.ColumnName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != dimensions.Count)
        {
            throw Invalid(InvalidKey, "Словник можна задати лише колонці ролі Dimension, по одному на колонку.");
        }

        var dataSource = await sources.FindDataSourceAsync(entity.DataSourceId, ct).ConfigureAwait(false)
                         ?? throw Invalid(NoColumnsKey, $"Джерела {entity.DataSourceId} немає або воно вимкнене.");
        var adapter = adapters.FirstOrDefault(a => a.Transport == dataSource.Transport)
                      ?? throw Invalid(NoColumnsKey, $"Транспорт {dataSource.Transport} не читає подій.");

        // ✎ огляд #1144 LOW-2: проєкт — лише видимий користувачу (чужий — та сама відповідь, що й відсутній: без оракула).
        if (request.ProjectId is { } visible
            && !PermissionCheck.IsGrantedIn(profile, ListProjectsHandler.Permission, visible)
            && !PermissionCheck.IsGrantedIn(profile, ListProjectsHandler.ReportPermission, visible))
        {
            throw Invalid(InvalidKey, $"Проєкту {visible} немає.");
        }

        var zoneId = request.ProjectId is { } projectId
            ? await store.ProjectTimeZoneAsync(projectId, ct).ConfigureAwait(false)
              ?? throw Invalid(InvalidKey, $"Проєкту {projectId} немає.")
            : await store.EntityTimeZoneAsync(entity.Id, ct).ConfigureAwait(false) ?? DefaultTimeZoneId;
        var zone = SiteTimeZone.Create(zoneId).ToTimeZoneInfo();

        var known = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dimension in dimensions)
        {
            // ✎ огляд #1144 LOW-2: словник — лише з правом Registry.View і без заборони на нього (як у довідниках).
            await RegistryAccess.RequireAsync(
                    access, currentUser, RegistryViewPermission, GrantLevel.Read, dimension.RegistryDefId, ct)
                .ConfigureAwait(false);
            known[dimension.ColumnName] = new HashSet<string>(
                (await store.RegistryKeysAsync(dimension.RegistryDefId, ct).ConfigureAwait(false)).Select(Normalize),
                StringComparer.OrdinalIgnoreCase);
        }

        var timeout = policy.Timeout > MinMonthTimeout ? policy.Timeout : MinMonthTimeout;
        var watch = Stopwatch.StartNew();
        var started = policy.Time.GetUtcNow();
        var result = new List<SourceDryRunMonthDto>(months.Count);
        var stopped = false;
        foreach (var month in months)
        {
            // ✎ огляд #1144 LOW-2: межа часу всього читання (місяць не починається, якщо лишилось менше за межу одного
            // місяця); після відмови місяця решта не читається (не навантажувати PI, що відмовляє), прочитане повертається.
            var remaining = MaxTotalTime - (policy.Time.GetUtcNow() - started);
            if (stopped || remaining < MinMonthTimeout)
            {
                result.Add(Empty(month, StatusNotRead, null));
                continue;
            }

            var (fromUtc, toUtc) = MonthBounds(month, zone);
            var query = new SourceEventQuery(
                dataSource.Id, entity.Id, entity.Code, fromUtc, toUtc, [], MaxEventsPerMonth, entity.Kind, roles);
            try
            {
                // ✎ #1137 SRC-6: кожен місяць — окремо через спільну стелю читань (SourceReadGate) зі стелею користувача.
                var monthTimeout = remaining < timeout ? remaining : timeout;
                var read = await gate.RunAsync(
                        currentUser.UserId,
                        monthTimeout,
                        policy.Time,
                        t => adapter.ReadEventsAsync(query, t),
                        refusal => refusal switch
                        {
                            SourceReadRefusal.Busy => SourceObjectCatalogHandler.Unavailable(
                                dataSource, monthTimeout, "err.ECR-INT-0503.catalogUnavailable", "зайняте попередніми читаннями"),
                            SourceReadRefusal.TimedOut => SourceObjectCatalogHandler.Unavailable(
                                dataSource, monthTimeout, "err.ECR-INT-0503.catalogTimeout", "не відповіло вчасно"),
                            _ => SourceObjectCatalogHandler.Unavailable(
                                dataSource, monthTimeout, "err.ECR-INT-0503.catalogUnavailable", "недоступне"),
                        },
                        translateFailures: true,
                        ct)
                    .ConfigureAwait(false);
                result.Add(Summarize(month, read, entity, known));
            }
            catch (EcrException failure) when (!ct.IsCancellationRequested)
            {
                result.Add(Empty(month, StatusFailed, failure.Details?.GetValueOrDefault("messageKey") as string ?? failure.ErrorCode));
                stopped = true;
            }
        }

        watch.Stop();
        return new SourceDryRunDto(entity.Id, zoneId, MaxEventsPerMonth, result, watch.ElapsedMilliseconds);
    }

    /// <summary>Місяці від <paramref name="from"/> до <paramref name="to"/> включно; формат <c>yyyy-MM</c>, не більше <see cref="MaxMonths"/>.</summary>
    /// <param name="from">Перший місяць.</param>
    /// <param name="to">Останній місяць.</param>
    public static IReadOnlyList<DateOnly> Months(string? from, string? to)
    {
        if (!TryMonth(from, out var first) || !TryMonth(to, out var last) || last < first
            || ((last.Year - first.Year) * 12) + last.Month - first.Month + 1 > MaxMonths)
        {
            throw Invalid(InvalidKey, $"Місяці — yyyy-MM, перший не пізніше останнього, не більше {MaxMonths}.");
        }

        var months = new List<DateOnly>();
        for (var m = first; m <= last; m = m.AddMonths(1))
        {
            months.Add(m);
        }

        return months;
    }

    /// <summary>Межі місяця в UTC: північ першого дня в поясі майданчика → північ першого дня наступного.</summary>
    /// <param name="month">Перший день місяця.</param>
    /// <param name="zone">Пояс.</param>
    public static (DateTime FromUtc, DateTime ToUtc) MonthBounds(DateOnly month, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var start = month.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return (TimeZoneInfo.ConvertTimeToUtc(start, zone), TimeZoneInfo.ConvertTimeToUtc(start.AddMonths(1), zone));
    }

    /// <summary>Підсумок місяця: подій, суми Value, незіставлені Dimension. Публічний для тестів.</summary>
    /// <param name="month">Місяць.</param>
    /// <param name="read">Прочитані події.</param>
    /// <param name="entity">Сутність (колонки з ролями).</param>
    /// <param name="known">Колонка Dimension → відомі коди й назви словника (нормалізовані).</param>
    public static SourceDryRunMonthDto Summarize(
        DateOnly month, SourceEventResult read, SourceEntity entity, IReadOnlyDictionary<string, HashSet<string>> known)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(known);

        var sums = entity.Columns.Where(c => c.Role == SourceColumnRole.Value)
            .Select(c =>
            {
                var numbers = read.Events
                    .Select(e => Attribute(e, c.ColumnName))
                    .Select(a => a?.ValueNumeric ?? ParseNumber(a?.ValueString))
                    .OfType<decimal>()
                    .ToList();
                return new SourceDryRunSumDto(c.ColumnName, c.EcrName, numbers.Sum(), numbers.Count);
            })
            .ToList();

        var unmatched = entity.Columns.Where(c => c.Role == SourceColumnRole.Dimension && known.ContainsKey(c.ColumnName))
            .Select(c =>
            {
                var registry = known[c.ColumnName];
                var missing = read.Events
                    .Select(e => DimensionText(Attribute(e, c.ColumnName)))
                    .Where(v => v is not null && !registry.Contains(Normalize(v)))
                    .Select(v => v!)
                    .ToList();
                return new SourceDryRunUnmatchedDto(
                    c.ColumnName,
                    c.EcrName,
                    missing.Count,
                    [.. missing.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Take(MaxUnmatchedValues)]);
            })
            .ToList();

        return new SourceDryRunMonthDto(
            month.ToString("yyyy-MM", CultureInfo.InvariantCulture), read.Events.Count, read.Truncated, sums, unmatched);
    }

    private static SourceDryRunMonthDto Empty(DateOnly month, string status, string? messageKey)
        => new(month.ToString("yyyy-MM", CultureInfo.InvariantCulture), 0, false, [], [], status, messageKey);

    private static SourceEventAttribute? Attribute(SourceEvent e, string column)
        => e.Attributes.FirstOrDefault(a => string.Equals(a.Name, column, StringComparison.OrdinalIgnoreCase));

    private static string? DimensionText(SourceEventAttribute? a)
    {
        var text = a?.ValueString ?? a?.ValueNumeric?.ToString(CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static decimal? ParseNumber(string? text)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Normalize(string value) => value.Trim();

    private static bool TryMonth(string? text, out DateOnly month)
    {
        var ok = DateOnly.TryParseExact(text?.Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out month);
        return ok && month.Year is >= 2000 and <= 2100;
    }

    private static DomainException Invalid(string key, string message)
        => new(ErrorCodes.RequestInvalid, message, new Dictionary<string, object?> { ["messageKey"] = key, ["max"] = MaxMonths });
}
