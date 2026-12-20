using System.Diagnostics;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Integration;

/// <summary>Колонка об'єкта каталогу з підказкою ролі (крок «Attributes» майстра).</summary>
/// <param name="Name">Ім'я колонки.</param>
/// <param name="DataType">Тип у термінах джерела.</param>
/// <param name="Nullable">Чи допускає порожнє; <c>null</c> — джерело не сказало.</param>
/// <param name="Ordinal">Порядковий номер.</param>
/// <param name="IsParameter">Параметр табличної функції.</param>
/// <param name="SuggestedRole">Підказана роль; <c>null</c> — «не читати».</param>
public sealed record SourceObjectColumnDto(
    string Name, string? DataType, bool? Nullable, int Ordinal, bool IsParameter, SourceColumnRole? SuggestedRole);

/// <summary>Запит попереднього перегляду майстра.</summary>
/// <param name="View">Вʼюха <c>[Master].[Category].[…]</c>; задано — <paramref name="Sql"/> не задається.</param>
/// <param name="Sql">Власний запит RTQP (один <c>SELECT</c>; <c>@PeriodStart</c>/<c>@PeriodEnd</c> — межі вікна).</param>
/// <param name="Rows">Скільки рядків; <c>null</c> — 5, не більше 100.</param>
/// <param name="FromUtc">Початок вікна для власного запиту; <c>null</c> — 31 день до кінця.</param>
/// <param name="ToUtc">Кінець вікна; <c>null</c> — зараз.</param>
/// <param name="Template">
/// ✎ all1217-pi-data-flow: шаблон елементів AF — поточні значення <paramref name="Attributes"/> його елементів; задано —
/// <paramref name="View"/> і <paramref name="Sql"/> не задаються.
/// </param>
/// <param name="Attributes">Атрибути шаблону (1–<c>MaxTemplateAttributes</c>).</param>
/// <param name="ElementId">Лише цей елемент шаблону (<c>ID</c> з каталогу).</param>
public sealed record SourceObjectPreviewRequest(
    string? View, string? Sql, int? Rows, DateTime? FromUtc, DateTime? ToUtc,
    string? Template = null, IReadOnlyList<string>? Attributes = null, string? ElementId = null);

/// <summary>✎ all1217-pi-data-flow: повні шляхи ієрархії AF одного елемента.</summary>
/// <param name="ElementId">Елемент.</param>
/// <param name="Paths">Шляхи <c>\…\ім'я</c>, спершу найглибший; порожньо — PI шляху не дав.</param>
public sealed record SourceElementPathsDto(string ElementId, IReadOnlyList<string> Paths);

/// <summary>Колонка перегляду з підказкою ролі.</summary>
/// <param name="Name">Ім'я.</param>
/// <param name="DataType">Тип у термінах джерела.</param>
/// <param name="SuggestedRole">Підказана роль; <c>null</c> — «не читати».</param>
public sealed record SourceObjectPreviewColumnDto(string Name, string? DataType, SourceColumnRole? SuggestedRole);

/// <summary>Результат попереднього перегляду.</summary>
/// <param name="Columns">Колонки в порядку запиту.</param>
/// <param name="Rows">Рядки; значення в порядку <paramref name="Columns"/>.</param>
/// <param name="Truncated">Рядків більше, ніж показано.</param>
/// <param name="ElapsedMs">Скільки тривало читання, мс.</param>
public sealed record SourceObjectPreviewDto(
    IReadOnlyList<SourceObjectPreviewColumnDto> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, bool Truncated, long ElapsedMs);

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): колонки вʼюхи / табличної функції RTQP і попередній перегляд перших рядків
/// вʼюхи чи власного запиту для майстра «Add PI data». Право <c>Integration.Manage</c>; у джерело — лише читання.
/// </summary>
/// <remarks>
/// Межа очікування: колонки — <see cref="SourceCatalogPolicy.Timeout"/> (людина чекає перед екраном, як каталог), перегляд —
/// не менше <see cref="MinPreviewTimeout"/> (вʼюха з подіями за роки читається довше за метадані). Відмови транспорту —
/// <c>503 ECR-INT-0503</c> тими самими ключами, що каталог.
/// </remarks>
public sealed class SourceObjectCatalogHandler(
    IDataSourceStore store,
    IEnumerable<ISourceObjectCatalog> catalogs,
    SourceCatalogPolicy policy,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    SourceReadGate? readGate = null,
    SourceColumnHints? columnHints = null)
{
    private readonly SourceReadGate gate = readGate ?? SourceReadGate.Shared;

    // no-hardcode-sources AC-1: імена для підказок ролей — з конфігурації (Integration:SourceColumnHints:*), типово — стандарт RTQP.
    private readonly SourceColumnHints hints = columnHints ?? SourceColumnHints.Default;

    /// <summary>Типова кількість рядків перегляду (макет: «5 latest»).</summary>
    public const int DefaultRows = 5;

    /// <summary>Стеля рядків перегляду.</summary>
    public const int MaxRows = 100;

    /// <summary>Стеля довжини імені об'єкта.</summary>
    public const int MaxNameLength = 256;

    /// <summary>Стеля довжини власного запиту.</summary>
    public const int MaxSqlLength = 20_000;

    /// <summary>Вікно власного запиту без меж — днів до кінця.</summary>
    public const int DefaultWindowDays = 31;

    /// <summary>Найменша межа очікування перегляду.</summary>
    public static readonly TimeSpan MinPreviewTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Колонки об'єкта <paramref name="name"/> виду <paramref name="kind"/> з підказками ролей.</summary>
    /// <param name="id">Джерело.</param>
    /// <param name="kind"><see cref="SourceCatalogKinds.TemplateView"/> або <see cref="SourceCatalogKinds.TableFunction"/>.</param>
    /// <param name="name">Ім'я з каталогу.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<SourceObjectColumnDto>> ColumnsAsync(int id, string? kind, string? name, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct).ConfigureAwait(false);

        if (kind is not (SourceCatalogKinds.TemplateView or SourceCatalogKinds.TableFunction) || !IsName(name))
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.catalogQueryInvalid",
                $"Колонки — для вʼюхи ({SourceCatalogKinds.TemplateView}) чи табличної функції ({SourceCatalogKinds.TableFunction}); "
                + $"ім'я від 1 до {MaxNameLength} символів.");
        }

        var (source, catalog) = await ResolveAsync(id, ct).ConfigureAwait(false);
        var columns = await BoundedAsync(source, policy.Timeout, t => catalog.ColumnsAsync(source.Id, kind, name!.Trim(), t), ct)
            .ConfigureAwait(false);

        var roles = SuggestRoles(columns.Where(c => !c.IsParameter).Select(c => (c.Name, c.DataType)).ToList(), hints);
        return [.. columns.Select(c => new SourceObjectColumnDto(
            c.Name, c.DataType, c.Nullable, c.Ordinal, c.IsParameter, c.IsParameter ? null : RoleOf(roles, c.Name)))];
    }

    /// <summary>Перші рядки вʼюхи (від найновішого за роллю Start) чи власного запиту — нічого не зберігається.</summary>
    /// <param name="id">Джерело.</param>
    /// <param name="request">Що читати.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<SourceObjectPreviewDto> PreviewAsync(int id, SourceObjectPreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct).ConfigureAwait(false);

        var rows = request.Rows ?? DefaultRows;
        var hasView = !string.IsNullOrWhiteSpace(request.View);
        var hasSql = !string.IsNullOrWhiteSpace(request.Sql);
        if (!string.IsNullOrWhiteSpace(request.Template))
        {
            return await PreviewTemplateAsync(id, request, rows, hasView || hasSql, ct).ConfigureAwait(false);
        }

        var to = request.ToUtc ?? policy.Time.GetUtcNow().UtcDateTime;
        var from = request.FromUtc ?? to.AddDays(-DefaultWindowDays);
        if (rows is < 1 or > MaxRows
            || hasView == hasSql
            || (hasView && !IsName(request.View))
            || (hasSql && request.Sql!.Length > MaxSqlLength)
            || from >= to)
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.catalogQueryInvalid",
                $"Перегляд: або вʼюха (до {MaxNameLength} символів), або власний запит (до {MaxSqlLength} символів); "
                + $"рядків від 1 до {MaxRows}; початок вікна раніше кінця.");
        }

        var (source, catalog) = await ResolveAsync(id, ct).ConfigureAwait(false);
        var timeout = policy.Timeout > MinPreviewTimeout ? policy.Timeout : MinPreviewTimeout;
        var watch = Stopwatch.StartNew();

        // Вʼюха — від найновішого за колонкою ролі Start (метадані: одне коротке звернення); без такої колонки — як є.
        string? order = null;
        if (hasView)
        {
            var columns = await BoundedAsync(
                    source, timeout, t => catalog.ColumnsAsync(source.Id, SourceCatalogKinds.TemplateView, request.View!.Trim(), t), ct)
                .ConfigureAwait(false);
            order = SuggestRoles([.. columns.Select(c => (c.Name, c.DataType))], hints)
                .FirstOrDefault(r => r.Value == SourceColumnRole.Start).Key;
        }

        var query = new SourcePreviewQuery(hasView ? request.View!.Trim() : null, hasSql ? request.Sql : null, order, rows, from, to);
        var preview = await BoundedAsync(source, timeout, t => catalog.PreviewAsync(source.Id, query, t), ct).ConfigureAwait(false);
        watch.Stop();

        var roles = SuggestRoles([.. preview.Columns.Select(c => (c.Name, c.DataType))], hints);
        return new SourceObjectPreviewDto(
            [.. preview.Columns.Select(c => new SourceObjectPreviewColumnDto(c.Name, c.DataType, RoleOf(roles, c.Name)))],
            preview.Rows,
            preview.Truncated,
            watch.ElapsedMilliseconds);
    }

    /// <summary>Стеля атрибутів у перегляді шаблону.</summary>
    public const int MaxTemplateAttributes = 20;

    /// <summary>
    /// ✎ all1217-pi-data-flow: поточні значення атрибутів шаблону елементів тим самим запитом за шаблоном, яким читатиме
    /// збір («перевірка на реальних значеннях» до «Create»). Нічого не зберігається.
    /// </summary>
    private async Task<SourceObjectPreviewDto> PreviewTemplateAsync(
        int id, SourceObjectPreviewRequest request, int rows, bool alsoViewOrSql, CancellationToken ct)
    {
        var attributes = (request.Attributes ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (alsoViewOrSql
            || !IsName(request.Template)
            || attributes.Count is < 1 or > MaxTemplateAttributes
            || attributes.Any(a => !IsName(a))
            || rows is < 1 or > MaxRows
            || (request.ElementId is not null && !IsName(request.ElementId)))
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.catalogQueryInvalid",
                $"Перегляд шаблону: ім'я шаблону, від 1 до {MaxTemplateAttributes} атрибутів (до {MaxNameLength} символів), "
                + $"рядків від 1 до {MaxRows}; без вʼюхи й власного запиту.");
        }

        var (source, catalog) = await ResolveAsync(id, ct).ConfigureAwait(false);
        var timeout = policy.Timeout > MinPreviewTimeout ? policy.Timeout : MinPreviewTimeout;
        var watch = Stopwatch.StartNew();
        var to = policy.Time.GetUtcNow().UtcDateTime;
        var query = new SourcePreviewQuery(
            null, null, null, rows, to.AddDays(-DefaultWindowDays), to, request.Template!.Trim(), attributes, request.ElementId?.Trim());
        var preview = await BoundedAsync(source, timeout, t => catalog.PreviewAsync(source.Id, query, t), ct).ConfigureAwait(false);
        watch.Stop();

        return new SourceObjectPreviewDto(
            [.. preview.Columns.Select(c => new SourceObjectPreviewColumnDto(c.Name, c.DataType, null))],
            preview.Rows,
            preview.Truncated,
            watch.ElapsedMilliseconds);
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: повні шляхи ієрархії AF елемента — «власник і повний шлях видно» у виборі майстра. Одне
    /// звернення до PI на обраний елемент; право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Джерело.</param>
    /// <param name="elementId">Елемент (<c>ID</c> з каталогу).</param>
    /// <param name="ct">Скасування.</param>
    public async Task<SourceElementPathsDto> ElementPathsAsync(int id, string? elementId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct).ConfigureAwait(false);

        if (!IsName(elementId))
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.catalogQueryInvalid", $"Element paths: the element ID is 1 to {MaxNameLength} characters.");
        }

        var (source, catalog) = await ResolveAsync(id, ct).ConfigureAwait(false);
        var paths = await BoundedAsync(source, policy.Timeout, t => catalog.ElementPathsAsync(source.Id, elementId!.Trim(), t), ct)
            .ConfigureAwait(false);

        return new SourceElementPathsDto(elementId!.Trim(), paths);
    }

    /// <summary>
    /// Підказка ролей за іменем і типом (макет, крок 2) з типовими іменами (<see cref="SourceColumnHints.Default"/>).
    /// </summary>
    /// <param name="columns">Колонки: ім'я і тип джерела.</param>
    public static IReadOnlyDictionary<string, SourceColumnRole> SuggestRoles(IReadOnlyList<(string Name, string? DataType)> columns)
        => SuggestRoles(columns, SourceColumnHints.Default);

    /// <summary>
    /// Підказка ролей за іменем і типом (макет, крок 2): перший наявний кандидат <see cref="SourceColumnHints.Key"/> — Key (один);
    /// імена <see cref="SourceColumnHints.Start"/>/<see cref="SourceColumnHints.End"/>/<see cref="SourceColumnHints.ChangedAt"/> —
    /// Start/End/ChangedAt; числа — Value; текст — Text; решта (інші кандидати ключа, інші часи) — без ролі («не читати»).
    /// Остаточно ролі обирає людина; імена — з конфігурації (no-hardcode-sources AC-1), не з коду.
    /// </summary>
    /// <param name="columns">Колонки: ім'я і тип джерела.</param>
    /// <param name="hints">Імена колонок для підказок.</param>
    public static IReadOnlyDictionary<string, SourceColumnRole> SuggestRoles(
        IReadOnlyList<(string Name, string? DataType)> columns, SourceColumnHints hints)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(hints);

        var result = new Dictionary<string, SourceColumnRole>(StringComparer.OrdinalIgnoreCase);
        var key = hints.Key
            .Select(k => columns.FirstOrDefault(c => string.Equals(c.Name, k, StringComparison.OrdinalIgnoreCase)).Name)
            .FirstOrDefault(n => n is not null);
        if (key is not null)
        {
            result[key] = SourceColumnRole.Key;
        }

        foreach (var (name, type) in columns)
        {
            if (result.ContainsKey(name))
            {
                continue;
            }

            SourceColumnRole? role = hints.RoleOf(name) switch
            {
                { } named => named,
                null when hints.IsKeyCandidate(name) => null,
                null when IsNumeric(type) => SourceColumnRole.Value,
                null when IsText(type) => SourceColumnRole.Text,
                _ => null,
            };

            if (role is { } r)
            {
                result[name] = r;
            }
        }

        return result;
    }

    /// <summary>Роль колонки; немає в підказках — <c>null</c> («не читати»), а не нульове значення переліку.</summary>
    private static SourceColumnRole? RoleOf(IReadOnlyDictionary<string, SourceColumnRole> roles, string name)
        => roles.TryGetValue(name, out var role) ? role : null;

    /// <summary>Числові типи .NET і SQL/ODBC (огляд #1121 LOW5: bigint/smallint/tinyint/real/numeric/Float32/Float64).</summary>
    private static readonly HashSet<string> NumericTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Double", "Single", "Float", "Float32", "Float64", "Real", "Decimal", "Numeric", "Money", "SmallMoney",
        "Byte", "SByte", "BigInt", "SmallInt", "TinyInt", "Number",
    };

    private static bool IsNumeric(string? type)
        => type is not null
           && (type.StartsWith("Int", StringComparison.OrdinalIgnoreCase)
               || type.StartsWith("UInt", StringComparison.OrdinalIgnoreCase)
               || NumericTypes.Contains(type));

    private static bool IsText(string? type)
        => type is not null
           && (type.Equals("String", StringComparison.OrdinalIgnoreCase)
               || type.Contains("char", StringComparison.OrdinalIgnoreCase)
               || type.Equals("text", StringComparison.OrdinalIgnoreCase));

    private static bool IsName(string? name)
        => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= MaxNameLength && !name.Any(char.IsControl);

    private async Task<(DataSource Source, ISourceObjectCatalog Catalog)> ResolveAsync(int id, CancellationToken ct)
    {
        var source = await ListDataSourcesHandler.FindAsync(store, id, ct).ConfigureAwait(false);
        var catalog = catalogs.FirstOrDefault(c => c.Transport == source.Transport)
                      ?? throw ListDataSourcesHandler.Invalid(
                          "err.ECR-REQ-0422.catalogQueryInvalid",
                          $"Транспорт {source.Transport} джерела «{source.Code}» не має вʼюх RTQP: перегляд — лише для PI SQL Client.",
                          source.Code);
        return (source, catalog);
    }

    /// <summary>
    /// Стеля одночасних читань PI з майстра на процес (огляд #1121 LOW3) — ✎ SRC-6: тепер у <see cref="SourceReadGate"/>,
    /// спільна з переглядом і перевіркою потоку розрахунку.
    /// </summary>
    public const int MaxConcurrentReads = SourceReadGate.DefaultMaxReads;

    /// <summary>
    /// Читання з межею очікування й стелею (<see cref="SourceReadGate"/>): відмови транспорту — <c>503</c> ключами каталогу,
    /// кодовані відмови адаптера — як є.
    /// </summary>
    private Task<T> BoundedAsync<T>(DataSource source, TimeSpan timeout, Func<CancellationToken, Task<T>> read, CancellationToken ct)
        => gate.RunAsync(
            currentUser.UserId,
            timeout,
            policy.Time,
            read,
            refusal => refusal switch
            {
                SourceReadRefusal.Busy => Unavailable(source, timeout, "err.ECR-INT-0503.catalogUnavailable", "зайняте попередніми читаннями"),
                SourceReadRefusal.TimedOut => Unavailable(source, timeout, "err.ECR-INT-0503.catalogTimeout", "не відповіло вчасно"),
                _ => Unavailable(source, timeout, "err.ECR-INT-0503.catalogUnavailable", "недоступне"),
            },
            translateFailures: true,
            ct);

    /// <summary>Відмова «джерело недоступне / не відповіло» ключами каталогу (✎ lane 4: і для пробного читання).</summary>
    internal static BusinessRuleException Unavailable(DataSource source, TimeSpan timeout, string messageKey, string what)
        => new(
            ErrorCodes.SourceUnavailable,
            $"Джерело «{source.Code}» {what}: перегляд не прочитано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
                ["code"] = source.Code,
                ["timeoutSeconds"] = (int)timeout.TotalSeconds,
            });
}
