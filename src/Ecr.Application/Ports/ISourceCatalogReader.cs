// src/Ecr.Application/Ports/ISourceCatalogReader.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Каталог імен джерела для конфігуратора мапінгу (ФВ-13.13): імена обираються
/// зі списку, а не вводяться руками.
/// </summary>
/// <remarks>
/// Реалізація — <c>PiAfCatalogReader</c> в адаптері PI AF; порт існує, бо
/// застосунок не бачить збірки адаптерів. Тільки читання (D-44).
/// </remarks>
public interface ISourceCatalogReader
{
    /// <summary>Елементи під вузлом; <paramref name="parentPath"/> <c>null</c> — корінь.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct);

    /// <summary>Атрибути елемента разом з одиницею джерела.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct);
}

/// <summary>
/// Каталог, що вміє шукати на боці джерела (PI SQL Client: <c>LIKE ?</c> у запиті, огляд #1089): пошук бачить усі
/// позиції вузла, а не лише перші <c>MaxCatalogRows</c>. Окремий порт, а не перевантаження: підміни
/// <see cref="ISourceCatalogReader"/> у тестах лишаються чинними.
/// </summary>
public interface ISearchableSourceCatalogReader : ISourceCatalogReader
{
    /// <summary>Елементи під вузлом, відібрані за <paramref name="search"/> (<c>null</c> — без пошуку).</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, string? search, CancellationToken ct);

    /// <summary>Атрибути елемента, відібрані за <paramref name="search"/> (<c>null</c> — без пошуку).</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, string? search, CancellationToken ct);
}

/// <summary>
/// ✎ debts-1216 (огляд #1274 LOW): каталог, що знає, чи вміє перелічити вʼюхи кореня (PI SQL Client: метадані ODBC
/// <c>Views</c> або налаштований запит вʼюх). Драйвер без метаданих <c>Views</c> віддає корінь без вʼюх — і «вʼюхи немає»
/// тоді означає «не знаємо», а не «не вʼюха». Окремий порт: підміни <see cref="ISourceCatalogReader"/> у тестах чинні.
/// </summary>
public interface IViewListingSourceCatalogReader : ISourceCatalogReader
{
    /// <summary><c>true</c> — вʼюхи кореня перелічуються; <c>false</c> — драйвер їх не віддає (вʼюхи невідомі).</summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken ct);
}