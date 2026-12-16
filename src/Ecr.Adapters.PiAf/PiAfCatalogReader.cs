using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Читає каталог елементів і атрибутів PI AF для конфігуратора.
/// </summary>
/// <remarks>
/// Потрібен, щоб імена сутностей джерела **обиралися зі списку**, а не
/// вводилися руками: друкарська помилка в шляху AF виявляється не при
/// налаштуванні, а через місяць порожнім збором.
///
/// ⛔ Тільки читання. Методів, які створюють щось у базі джерела, тут немає і
/// не буде (<c>D-44</c>, ФВ-11.2: «адаптер не створює артефактів у базі джерела»).
/// </remarks>
public sealed class PiAfCatalogReader(IEnumerable<IExternalDataSource> sources, ICollectionStore store)
    : ISearchableSourceCatalogReader, IViewListingSourceCatalogReader
{
    /// <summary>Скільки вузлів одного рівня має сенс показати.</summary>
    /// <remarks>
    /// Рівень із тисячею вузлів людина не переглядає — вона шукає. Стеля тут
    /// існує, щоб конфігуратор не намагався намалювати те, чим не можна
    /// скористатися.
    /// </remarks>
    public const int MaxNodesPerLevel = 1_000;

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>Дерево елементів бази AF.</summary>
    /// <param name="dataSourceId">Джерело, з якого читаємо.</param>
    /// <param name="parentPath">Вузол; <c>null</c> — корінь.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Обхід **порівнями**, а не вглиб: база AF велика, і повний обхід у
    /// конфігураторі означав би хвилини очікування на дереві, у якому
    /// користувач відкриє два вузли.
    /// </remarks>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct)
        => BrowseAsync(dataSourceId, parentPath, null, ct);

    /// <summary>Дерево елементів бази AF з пошуком, який адаптер може виконати в самому запиті.</summary>
    /// <param name="dataSourceId">Джерело, з якого читаємо.</param>
    /// <param name="parentPath">Вузол; <c>null</c> — корінь.</param>
    /// <param name="search">Рядок пошуку; <c>null</c> — без пошуку.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Рівень понад <see cref="MaxNodesPerLevel"/> (чи обрізаний самим адаптером) закінчується однією позицією
    /// <see cref="SourceCatalogKinds.Truncated"/> — «список обрізано, уточніть пошук», а не мовчки зрізаним списком.
    /// </remarks>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, string? search, CancellationToken ct)
    {
        var adapter = await AdapterAsync(dataSourceId, ct).ConfigureAwait(false);
        var descriptors = adapter switch
        {
            ISearchableCatalogSource searchable
                => await searchable.BrowseAsync(dataSourceId, parentPath, search, ct).ConfigureAwait(false),
            IHierarchicalCatalogSource lazy => await lazy.BrowseAsync(dataSourceId, parentPath, ct).ConfigureAwait(false),
            _ => await adapter.DiscoverAsync(dataSourceId, ct).ConfigureAwait(false),
        };

        return Level(
            descriptors.Where(d => adapter is IHierarchicalCatalogSource || IsChildOf(d.EntityPath, parentPath)),

            // PI-FLOW-A: спершу шаблони, далі вʼюхи, шаблони подій, елементи — а не впереміш за абеткою.
            items => items
                .OrderBy(d => SourceCatalogKinds.Rank(d.Kind ?? (d.DataType is "Element" ? SourceCatalogKinds.Element : null)))
                .ThenBy(d => d.Code, StringComparer.Ordinal));
    }

    /// <summary>
    /// ✎ debts-1216: чи адаптер з'єднання перелічує вʼюхи кореня. Адаптер без поняття вʼюх (<see cref="IViewListingCatalogSource"/>
    /// не реалізує) — <c>true</c>: вʼюх у його каталозі не буває, «немає» тут правда.
    /// </summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken ct)
        => await AdapterAsync(dataSourceId, ct).ConfigureAwait(false) is not IViewListingCatalogSource views
           || await views.ListsViewsAsync(dataSourceId, ct).ConfigureAwait(false);
    /// <summary>Позначка «рівень обрізано» (<see cref="SourceCatalogKinds.Truncated"/>): підпис — скільки показано.</summary>
    /// <param name="shown">Скільки позицій рівня показано.</param>
    public static SourceEntityDescriptor TruncatedMarker(int shown)
        => new(
            SourceCatalogKinds.TruncatedCode,
            shown.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null,
            null,
            null,
            null,
            SourceCatalogKinds.Truncated);

    /// <summary>
    /// Рівень каталогу: впорядковані позиції, не більше <see cref="MaxNodesPerLevel"/>, і ОДНА позначка обрізання
    /// останньою — якщо обрізав адаптер або стеля тут.
    /// </summary>
    private static List<SourceEntityDescriptor> Level(
        IEnumerable<SourceEntityDescriptor> descriptors,
        Func<IEnumerable<SourceEntityDescriptor>, IEnumerable<SourceEntityDescriptor>> order)
    {
        var truncated = false;
        var items = new List<SourceEntityDescriptor>();

        foreach (var descriptor in descriptors)
        {
            if (descriptor.Kind == SourceCatalogKinds.Truncated)
            {
                truncated = true;
            }
            else
            {
                items.Add(descriptor);
            }
        }

        var shown = order(items).Take(MaxNodesPerLevel).ToList();

        if (truncated || items.Count > MaxNodesPerLevel)
        {
            shown.Add(TruncatedMarker(shown.Count));
        }

        return shown;
    }

    /// <summary>Атрибути елемента разом із їхнім UOM.</summary>
    /// <param name="dataSourceId">Джерело, з якого читаємо.</param>
    /// <param name="elementPath">Елемент, чиї атрибути потрібні.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// UOM обов'язковий у результаті: одиниця джерела — «найчастіше джерело
    /// мовчазних розбіжностей у числах» (ФВ-16.9), і побачити її треба вже
    /// при налаштуванні, а не при звірці.
    /// <para>
    /// ⚠ Атрибут без UOM віддається з <c>SourceUnitSymbol = null</c> —
    /// відсутність одиниці **видно**. Підставлена мовчки безрозмірність
    /// виглядала б як свідоме рішення того, хто налаштовував.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct)
        => AttributesAsync(dataSourceId, elementPath, null, ct);

    /// <summary>Атрибути елемента з пошуком, який адаптер може виконати в самому запиті.</summary>
    /// <param name="dataSourceId">Джерело, з якого читаємо.</param>
    /// <param name="elementPath">Елемент, чиї атрибути потрібні.</param>
    /// <param name="search">Рядок пошуку; <c>null</c> — без пошуку.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, string? search, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elementPath);

        var adapter = await AdapterAsync(dataSourceId, ct).ConfigureAwait(false);

        if (adapter is ISearchableCatalogSource searchable)
        {
            return Level(
                await searchable.AttributesAsync(dataSourceId, elementPath, search, ct).ConfigureAwait(false),
                items => items.OrderBy(d => d.Code, StringComparer.Ordinal));
        }

        if (adapter is IHierarchicalCatalogSource lazy)
        {
            return Level(
                await lazy.AttributesAsync(dataSourceId, elementPath, ct).ConfigureAwait(false),
                items => items.OrderBy(d => d.Code, StringComparer.Ordinal));
        }

        var descriptors = await adapter.DiscoverAsync(dataSourceId, ct).ConfigureAwait(false);

        return Level(
            descriptors
                .Where(d => d.DataType is not "Element")
                .Where(d => string.Equals(d.EntityPath, elementPath, StringComparison.OrdinalIgnoreCase)),
            items => items.OrderBy(d => d.Code, StringComparer.Ordinal));
    }

    /// <summary>Адаптер, обраний за транспортом джерела.</summary>
    private async Task<IExternalDataSource> AdapterAsync(
        int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw new BusinessRuleException(
                         SourceUnavailable,
                         $"Джерело {dataSourceId} не існує або вимкнене.",
                         new Dictionary<string, object?>
                         {
                             // Той самий ключ, що SqlDataSource.cs/CollectionRunner.cs:
                             // той самий факт «джерела немає або воно вимкнене».
                             ["messageKey"] = "err.ECR-INT-0503.sourceMissing",
                             ["dataSourceId"] = dataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                         });

        // Транспорт — налаштування, не гілка коду (ФВ-11.2): каталог читає той
        // самий адаптер, який потім збиратиме дані. Інакше конфігуратор
        // показував би список, з якого частина позицій не збирається.
        return sources.FirstOrDefault(s => s.Transport == source.Transport)
               ?? throw new BusinessRuleException(
                   SourceUnavailable,
                   $"Транспорт {source.Transport} не зареєстровано.",
                   new Dictionary<string, object?>
                   {
                       // Той самий ключ, що CollectionRunner.cs.
                       ["messageKey"] = "err.ECR-INT-0503.transportNotRegistered",
                       ["transport"] = source.Transport.ToString(),
                   });
    }

    /// <summary>Чи є вузол прямою дитиною батька (не онуком).</summary>
    /// <remarks>
    /// Корінь — без фільтра (плаский каталог адаптера вже кореневий). Порівняння
    /// без урахування регістру: AF регістру в іменах не розрізняє. Дитина —
    /// рівно один непорожній сегмент після <c>parent\</c>.
    /// </remarks>
    private static bool IsChildOf(string? path, string? parentPath)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return true;
        }

        var prefix = parentPath.TrimEnd('\\') + "\\";

        return path is not null
               && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
               && path.Length > prefix.Length
               && path.IndexOf('\\', prefix.Length) < 0;
    }
}

/// <summary>
/// Ієрархічний каталог, що виконує пошук у самому запиті до джерела (огляд #1089: вузол обрізався стелею ДО
/// фільтра в пам'яті, і шукане за стелею не знаходилося).
/// </summary>
public interface ISearchableCatalogSource : IHierarchicalCatalogSource
{
    /// <summary>Прямі дочірні вузла, відфільтровані пошуком; <c>null</c> — корінь.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, string? search, CancellationToken ct);

    /// <summary>Атрибути елемента, відфільтровані пошуком.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, string? search, CancellationToken ct);
}

/// <summary>
/// ✎ debts-1216 (огляд #1274 LOW): адаптер, чий корінь каталогу містить вʼюхи, лише якщо драйвер їх віддає (PI SQL Client:
/// метадані ODBC <c>Views</c>); <c>false</c> — вʼюхи невідомі, а не відсутні.
/// </summary>
public interface IViewListingCatalogSource
{
    /// <summary><c>true</c> — вʼюхи кореня перелічуються.</summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken ct);
}