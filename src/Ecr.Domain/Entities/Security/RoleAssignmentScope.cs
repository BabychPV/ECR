// src/Ecr.Domain/Entities/Security/RoleAssignmentScope.cs
using System.Text.Json;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Security;

/// <summary>
/// Область дії призначення ролі (ФВ-6.14): роль діє ЛИШЕ в перелічених
/// проєктах і — за бажанням — лише на перелічених аркушах і в проміжку
/// звітних періодів. Зберігається в <c>sec.RoleAssignment.ScopeJson</c> як
/// <c>{"projects":[1,2],"sheets":["F1"],"periods":{"from":202601,"to":null}}</c>.
/// <para>
/// ✎ project-window (перехід року, рішення власника 14.12, варіант B): необов'язковий ключ <c>projectPeriods</c> —
/// ВЛАСНІ межі періодів окремого проєкту області: <c>{"projects":[1,2],"periods":{"from":202601,"to":202612},
/// "projectPeriods":{"2":{"from":202701,"to":202712}}}</c>. Проєкт без запису бере спільні <c>periods</c>
/// (<see cref="PeriodsFor"/>), тож область без ключа діє як досі.
/// </para>
/// </summary>
/// <remarks>
/// ⛔ D-214 (рішення людини 2026-09-29): усі виміри — ПЕРЕТИН, кожен лише
/// звужує. Порожнє або відсутнє <c>sheets</c>/<c>periods</c> — без обмеження за
/// цим виміром; <c>projects</c> обов'язкове й непорожнє.
///
/// ⚠ Аркуш адресується КОДОМ (<c>SheetDef.Code</c>), а не ідентифікатором:
/// код унікальний у версії шаблону (<c>UQ_SheetDef</c>), переходить у клон
/// версії без змін і є ідентичністю аркуша для виразів, тоді як
/// <c>SheetDefId</c> у кожної версії свій. Область, записана за
/// ідентифікатором, мовчки перестала б діяти після переходу проєкту на нову
/// версію шаблону.
///
/// ⚠ Невідомий ключ у збереженому JSON НЕ ігнорується (<see cref="TryParse"/>):
/// поле, яке записали й не застосували, розширило б права мовчки.
/// </remarks>
public sealed class RoleAssignmentScope
{
    private const string ProjectsKey = "projects";
    private const string SheetsKey = "sheets";
    private const string PeriodsKey = "periods";
    private const string FromKey = "from";
    private const string ToKey = "to";
    private const string ProjectPeriodsKey = "projectPeriods";

    private static readonly IReadOnlyDictionary<int, RoleScopePeriodBounds> NoProjectPeriods
        = new Dictionary<int, RoleScopePeriodBounds>();

    private RoleAssignmentScope(
        IReadOnlyList<int> projectIds, IReadOnlyList<string> sheetCodes, PeriodKey? periodFrom, PeriodKey? periodTo,
        IReadOnlyDictionary<int, RoleScopePeriodBounds> projectPeriods)
    {
        ProjectIds = projectIds;
        SheetCodes = sheetCodes;
        PeriodFrom = periodFrom;
        PeriodTo = periodTo;
        ProjectPeriods = projectPeriods;
    }

    /// <summary>Проєкти, у яких діє призначення; впорядковані, без повторів, непорожні.</summary>
    public IReadOnlyList<int> ProjectIds { get; }

    /// <summary>Коди аркушів; порожньо — усі аркуші. Впорядковані ординально, без повторів.</summary>
    public IReadOnlyList<string> SheetCodes { get; }

    /// <summary>
    /// СПІЛЬНИЙ перший звітний період проміжку, включно; <c>null</c> — від початку. ⚠ Для рішення про доступ бери
    /// <see cref="PeriodsFor"/>: проєкт може мати власні межі (<see cref="ProjectPeriods"/>).
    /// </summary>
    public PeriodKey? PeriodFrom { get; }

    /// <summary>СПІЛЬНИЙ останній звітний період проміжку, включно; <c>null</c> — без кінця. Див. <see cref="PeriodFrom"/>.</summary>
    public PeriodKey? PeriodTo { get; }

    /// <summary>
    /// Власні межі періодів окремих проєктів області (варіант B переходу року); порожньо — усі проєкти беруть спільні
    /// межі. Ключі — лише проєкти області; кожен запис має хоч одну межу.
    /// </summary>
    public IReadOnlyDictionary<int, RoleScopePeriodBounds> ProjectPeriods { get; }

    /// <summary>Чи звужує область щось, крім проєктів.</summary>
    public bool IsNarrowed => SheetCodes.Count > 0 || HasPeriods;

    /// <summary>Чи обмежено період хоч в одному проєкті області (спільними чи власними межами).</summary>
    public bool HasPeriods => PeriodFrom is not null || PeriodTo is not null || ProjectPeriods.Count > 0;

    /// <summary>Межі періодів, що діють у проєкті: власні, а без них — спільні.</summary>
    /// <param name="projectId">Проєкт області.</param>
    public RoleScopePeriodBounds PeriodsFor(int projectId)
        => ProjectPeriods.TryGetValue(projectId, out var own) ? own : new RoleScopePeriodBounds(PeriodFrom, PeriodTo);

    /// <summary>Створює область.</summary>
    /// <param name="projectIds">Проєкти; непорожній перелік додатних ідентифікаторів без повторів.</param>
    /// <param name="sheetCodes">Коди аркушів; <c>null</c> чи порожньо — усі. Коди — за правилом <see cref="EcrCode"/>, без повторів.</param>
    /// <param name="periodFrom">Перший період, включно; <c>null</c> — відкрито.</param>
    /// <param name="periodTo">Останній період, включно; <c>null</c> — відкрито.</param>
    /// <param name="projectPeriods">
    /// Власні межі окремих проєктів; <c>null</c> чи порожньо — немає. Ключ — проєкт із <paramref name="projectIds"/>,
    /// запис — хоч одна межа, початок не пізніше кінця.
    /// </param>
    /// <returns>Область дії.</returns>
    /// <exception cref="DomainException">Будь-яке порушення — <c>ECR-REQ-0422</c>.</exception>
    /// <remarks>
    /// ⛔ Порожня область проєктів — не «без обмежень», а роль, що не дає нічого.
    /// Таку річ не записуємо зовсім: відсутність області й порожня область
    /// читалися б однаково тим, хто дивиться в базу, і діяли б протилежно.
    /// </remarks>
    public static RoleAssignmentScope Create(
        IEnumerable<int> projectIds,
        IEnumerable<string>? sheetCodes = null,
        PeriodKey? periodFrom = null,
        PeriodKey? periodTo = null,
        IEnumerable<KeyValuePair<int, RoleScopePeriodBounds>>? projectPeriods = null)
    {
        ArgumentNullException.ThrowIfNull(projectIds);

        var list = projectIds.ToList();
        if (list.Count == 0 || list.Exists(id => id <= 0) || list.Distinct().Count() != list.Count)
        {
            throw Invalid("Область дії ролі: потрібен непорожній перелік проєктів без повторів.");
        }

        var sheets = (sheetCodes ?? []).ToList();
        if (sheets.Exists(code => !EcrCode.TryCreate(code, out _))
            || sheets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sheets.Count)
        {
            throw Invalid("Область дії ролі: коди аркушів — без повторів і за правилом коду.");
        }

        if ((periodFrom is { IsValid: false }) || (periodTo is { IsValid: false })
            || (periodFrom is { } from && periodTo is { } to && from.Value > to.Value))
        {
            throw Invalid("Область дії ролі: межі періодів — ключі Рік*100+Номер, початок не пізніше кінця.");
        }

        // ⛔ Запис для проєкту поза областю або без жодної межі не записуємо: він читався б як обмеження, якого немає.
        var own = (projectPeriods ?? []).ToList();
        if (own.Exists(p => !list.Contains(p.Key) || !p.Value.HasBounds || !p.Value.IsValid)
            || own.Select(p => p.Key).Distinct().Count() != own.Count)
        {
            throw Invalid(
                "Область дії ролі: власні межі періодів — лише для проєктів області, хоч одна межа, початок не пізніше кінця.");
        }

        list.Sort();
        sheets.Sort(StringComparer.Ordinal);
        return new RoleAssignmentScope(
            list, sheets, periodFrom, periodTo,
            own.Count == 0 ? NoProjectPeriods : new SortedDictionary<int, RoleScopePeriodBounds>(own.ToDictionary(p => p.Key, p => p.Value)));
    }

    /// <summary>Та сама область, звужена до частини своїх проєктів; власні межі решти проєктів зберігаються.</summary>
    /// <param name="projectIds">Проєкти, що лишаються (ті, яких в області немає, ігноруються).</param>
    /// <returns>Область; <c>null</c> — не лишилось жодного проєкту (порожньої області не буває).</returns>
    public RoleAssignmentScope? RestrictedTo(IEnumerable<int> projectIds)
    {
        ArgumentNullException.ThrowIfNull(projectIds);

        var kept = ProjectIds.Intersect(projectIds).ToList();
        return kept.Count == 0
            ? null
            : kept.Count == ProjectIds.Count
                ? this
                : Create(kept, SheetCodes, PeriodFrom, PeriodTo, ProjectPeriods.Where(p => kept.Contains(p.Key)));
    }

    /// <summary>Та сама область без одного проєкту (і без його власних меж).</summary>
    /// <param name="projectId">Проєкт, що вибуває.</param>
    /// <returns>Область; <c>null</c> — це був її єдиний проєкт.</returns>
    public RoleAssignmentScope? Without(int projectId) => RestrictedTo(ProjectIds.Where(p => p != projectId));

    /// <summary>
    /// Область із проєктом наступного року (варіант B): наступник додається до переліку й дістає ВЛАСНІ межі — межі
    /// попередника, зсунуті на рік. Межі попередника й решти проєктів не змінюються; попередник без меж — наступник
    /// теж без меж.
    /// </summary>
    /// <param name="predecessorId">Проєкт-попередник (у складі області).</param>
    /// <param name="successorId">Проєкт наступного року (ще не в області).</param>
    /// <exception cref="DomainException">Попередника немає в області, наступник уже в ній або зсунута межа недійсна.</exception>
    public RoleAssignmentScope WithSuccessor(int predecessorId, int successorId)
    {
        if (!Includes(predecessorId) || Includes(successorId))
        {
            throw Invalid("Область дії ролі: наступник додається до області з попередником і лише раз.");
        }

        var bounds = PeriodsFor(predecessorId);
        var own = ProjectPeriods.ToList();
        if (bounds.HasBounds)
        {
            own.Add(new KeyValuePair<int, RoleScopePeriodBounds>(successorId, bounds.NextYear()));
        }

        return Create(ProjectIds.Append(successorId), SheetCodes, PeriodFrom, PeriodTo, own);
    }

    /// <summary>Чи входить проєкт в область.</summary>
    /// <param name="projectId">Проєкт.</param>
    public bool Includes(int projectId) => ProjectIds.Contains(projectId);

    /// <summary>Чи діє область на аркуші.</summary>
    /// <param name="sheetCode">Код аркуша; <c>null</c> — аркуш невідомий.</param>
    /// <remarks>⛔ Невідомий аркуш при звуженні за аркушами — поза областю (закрито за замовчуванням).</remarks>
    public bool IncludesSheet(string? sheetCode)
        => SheetCodes.Count == 0 || (sheetCode is not null && SheetCodes.Contains(sheetCode, StringComparer.Ordinal));

    /// <summary>Чи діє область у періоді проєкту (за межами САМЕ цього проєкту).</summary>
    /// <param name="projectId">Проєкт області.</param>
    /// <param name="period">Період; <c>null</c> — невідомий.</param>
    /// <remarks>⛔ Невідомий період при звуженні за періодами — поза областю (закрито за замовчуванням).</remarks>
    public bool IncludesPeriod(int projectId, PeriodKey? period) => PeriodsFor(projectId).Includes(period);

    /// <summary>Чи перетинає проміжок періодів області в проєкті проміжок <c>[first, last]</c>.</summary>
    /// <param name="projectId">Проєкт області.</param>
    /// <param name="first">Перший період проєкту.</param>
    /// <param name="last">Останній період проєкту.</param>
    public bool OverlapsPeriods(int projectId, PeriodKey first, PeriodKey last) => PeriodsFor(projectId).Overlaps(first, last);

    /// <summary>JSON для <c>sec.RoleAssignment.ScopeJson</c>.</summary>
    /// <remarks>
    /// ⚠ Незадані виміри в JSON не пишуться: область лише з проєктами лишається
    /// дослівно тим самим <c>{"projects":[…]}</c>, що й до D-214.
    /// </remarks>
    public string ToJson()
    {
        var root = new Dictionary<string, object> { [ProjectsKey] = ProjectIds };

        if (SheetCodes.Count > 0)
        {
            root[SheetsKey] = SheetCodes;
        }

        if (PeriodFrom is not null || PeriodTo is not null)
        {
            root[PeriodsKey] = new Dictionary<string, int?>
            {
                [FromKey] = PeriodFrom?.Value,
                [ToKey] = PeriodTo?.Value,
            };
        }

        if (ProjectPeriods.Count > 0)
        {
            root[ProjectPeriodsKey] = ProjectPeriods.ToDictionary(
                p => p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                p => new Dictionary<string, int?> { [FromKey] = p.Value.From?.Value, [ToKey] = p.Value.To?.Value });
        }

        return JsonSerializer.Serialize(root);
    }

    /// <summary>Розбирає збережену область.</summary>
    /// <param name="json">Вміст <c>ScopeJson</c>.</param>
    /// <returns>
    /// Область, або <c>null</c> — JSON зіпсований, несе невідомий ключ чи
    /// значення, що не проходить <see cref="Create"/>.
    /// </returns>
    /// <remarks>
    /// ⛔ Викликач трактує <c>null</c> тут як «область, що не містить нічого»
    /// (роль не діє), а НЕ як «області немає» (роль діє скрізь): зіпсований
    /// запис має відбирати права, а не роздавати їх.
    /// </remarks>
    public static RoleAssignmentScope? TryParse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            List<int>? projects = null;
            List<string>? sheets = null;
            PeriodKey? from = null;
            PeriodKey? to = null;
            List<KeyValuePair<int, RoleScopePeriodBounds>>? own = null;

            foreach (var property in root.EnumerateObject())
            {
                var ok = property.Name switch
                {
                    ProjectsKey => TryReadProjects(property.Value, out projects),
                    SheetsKey => TryReadSheets(property.Value, out sheets),
                    PeriodsKey => TryReadPeriods(property.Value, out from, out to),
                    ProjectPeriodsKey => TryReadProjectPeriods(property.Value, out own),
                    _ => false,
                };

                if (!ok)
                {
                    return null;
                }
            }

            return projects is null ? null : Create(projects, sheets, from, to, own);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (DomainException)
        {
            return null;
        }
    }

    private static bool TryReadProjects(JsonElement value, out List<int>? projects)
    {
        projects = null;
        if (value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var result = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var id))
            {
                return false;
            }

            result.Add(id);
        }

        projects = result;
        return true;
    }

    private static bool TryReadSheets(JsonElement value, out List<string>? sheets)
    {
        sheets = null;
        if (value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            result.Add(item.GetString()!);
        }

        sheets = result;
        return true;
    }

    private static bool TryReadPeriods(JsonElement value, out PeriodKey? from, out PeriodKey? to)
    {
        from = null;
        to = null;
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var bound in value.EnumerateObject())
        {
            PeriodKey? key;
            if (bound.Value.ValueKind == JsonValueKind.Null)
            {
                key = null;
            }
            else if (bound.Value.ValueKind == JsonValueKind.Number && bound.Value.TryGetInt32(out var raw))
            {
                key = new PeriodKey(raw);
            }
            else
            {
                return false;
            }

            switch (bound.Name)
            {
                case FromKey:
                    from = key;
                    break;
                case ToKey:
                    to = key;
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool TryReadProjectPeriods(JsonElement value, out List<KeyValuePair<int, RoleScopePeriodBounds>>? own)
    {
        own = null;
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var result = new List<KeyValuePair<int, RoleScopePeriodBounds>>();
        foreach (var entry in value.EnumerateObject())
        {
            if (!int.TryParse(
                    entry.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var projectId)
                || !TryReadPeriods(entry.Value, out var from, out var to))
            {
                return false;
            }

            result.Add(new KeyValuePair<int, RoleScopePeriodBounds>(projectId, new RoleScopePeriodBounds(from, to)));
        }

        own = result;
        return true;
    }

    private static DomainException Invalid(string message)
        => new(
            ErrorCodes.RequestInvalid,
            message,
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422" });
}

/// <summary>Межі звітних періодів області ролі в одному проєкті.</summary>
/// <param name="From">Перший період, включно; <c>null</c> — від початку.</param>
/// <param name="To">Останній період, включно; <c>null</c> — без кінця.</param>
public readonly record struct RoleScopePeriodBounds(PeriodKey? From, PeriodKey? To)
{
    /// <summary>Чи є хоч одна межа.</summary>
    public bool HasBounds => From is not null || To is not null;

    /// <summary>Чи межі — дійсні ключі періодів і початок не пізніше кінця.</summary>
    public bool IsValid
        => From is not { IsValid: false } && To is not { IsValid: false }
           && !(From is { } from && To is { } to && from.Value > to.Value);

    /// <summary>Чи входить період у межі; без меж — завжди, невідомий період при межах — ні.</summary>
    /// <param name="period">Період; <c>null</c> — невідомий.</param>
    public bool Includes(PeriodKey? period)
        => !HasBounds
           || (period is { } p
               && (From is not { } from || p.Value >= from.Value)
               && (To is not { } to || p.Value <= to.Value));

    /// <summary>Чи перетинають межі проміжок <c>[first, last]</c>.</summary>
    /// <param name="first">Перший період.</param>
    /// <param name="last">Останній період.</param>
    public bool Overlaps(PeriodKey first, PeriodKey last)
        => (From is not { } from || last.Value >= from.Value)
           && (To is not { } to || first.Value <= to.Value);

    /// <summary>Ті самі межі роком пізніше (ключ періоду — Рік*100+Номер, тож зсув на рік — це +100).</summary>
    public RoleScopePeriodBounds NextYear()
        => new(
            From is { } from ? new PeriodKey(from.Value + 100) : null,
            To is { } to ? new PeriodKey(to.Value + 100) : null);
}
