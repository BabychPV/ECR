// src/Ecr.Application/Ports/IUiStringCatalog.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Область каталогу (<c>D-114</c>). Значення збігаються з
/// <c>sys_ecr.UiString.Scope</c>.
/// </summary>
public enum UiStringScope : byte
{
    /// <summary>Віддається **анонімно**: сторінка входу, chrome, помилки входу.</summary>
    Public = 0,

    /// <summary>Лише після входу: підписи адміністративних областей і назви прав.</summary>
    Private = 1,
}

/// <summary>
/// Каталог рядків інтерфейсу (<c>ФВ-14.9</c>, <c>D-95</c>). Тут живуть і підписи
/// UI, і тексти помилок під ключами <c>err.&lt;код&gt;</c> (<c>ФВ-14.9a</c>,
/// <c>D-111</c>) — механізм локалізації один, не два.
/// </summary>
public interface IUiStringCatalog
{
    /// <summary>
    /// Весь каталог мови плюс версія для <c>ETag</c>. Відсутній ключ у мові
    /// підмінюється мовою за замовчуванням; ключа немає ніде — повертається
    /// сам ключ. Одна забута локалізація не має ламати екран.
    /// </summary>
    public Task<UiStringCatalog> GetAsync(string languageCode, CancellationToken ct);

    /// <summary>
    /// Те саме, але лише одна область (<c>D-114</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий метод, а не параметр у контрактному <see cref="GetAsync(string, CancellationToken)"/>:
    /// підпис контракту лишається без змін, а поділ областей без нього
    /// невиразний — анонімний каталог із назвами адміністративних областей і
    /// прав розкрив би поверхню функціоналу тому, хто ще не увійшов (ФВ-14.2,
    /// <c>Q-073</c>).
    /// </remarks>
    public Task<UiStringCatalog> GetScopedAsync(string languageCode, UiStringScope scope, CancellationToken ct);

    /// <summary>Поточна версія каталогу. Змінюється будь-яким записом.</summary>
    public Task<int> GetRevisionAsync(CancellationToken ct);

    /// <summary>
    /// Мови, увімкнені в реєстрі (<c>sys_ecr.Language</c>), у порядку показу.
    /// </summary>
    /// <remarks>
    /// ⛔ Перелік мов — ДАНІ, а не константа клієнта (<c>ФВ-14.9</c>,
    /// <c>ФВ-2.2</c>): «додати мову = запис у реєстр, не збірка клієнта».
    /// Доки цього методу не було, обіцянка лишалася невиконуваною з іншого
    /// боку: сервер приймав переклад будь-якою мовою, а клієнт не мав де
    /// дізнатися, які мови існують, — тобто поле локалізованої назви і
    /// редактор перекладів довелося б зашити списком у бандл.
    /// </remarks>
    public Task<IReadOnlyList<LanguageDto>> ListLanguagesAsync(CancellationToken ct);

    /// <summary>
    /// Коди мов, у яких є хоч один власний рядок, що відрізняється від мови за замовчуванням (<c>R-16</c>);
    /// <c>null</c> — невідомо.
    /// </summary>
    /// <remarks>
    /// AN-40 / L9-13: перемикач мови вирішував це сам, тягнучи ПОВНИЙ приватний каталог кожної мови (~4000
    /// ключів, ~1 МБ на перше відкриття меню). Тепер ту саму ознаку рахує база одним запитом.
    ///
    /// Типова реалізація — для тестових підробок без реєстру: «невідомо», і клієнт повертається до порівняння
    /// каталогів.
    /// </remarks>
    public Task<IReadOnlySet<string>?> ListTranslatedLanguagesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlySet<string>?>(null);

    /// <summary>
    /// Код увімкненої мови реєстру, що відповідає <paramref name="languageCode"/>;
    /// невідома або вимкнена мова — мова за замовчуванням.
    /// </summary>
    /// <remarks>
    /// ⛔ L1-02 (аудит 2026-10-03): мова анонімного запиту — це сирий субтег
    /// <c>Accept-Language</c> або сегмент URL. Коли він ставав ключем кешу як є,
    /// кожна вигадана «мова» коштувала три SQL-запити й повний каталог у пам'яті
    /// на годину. Ключі кешу будуються лише з того, що повертає цей метод.
    ///
    /// Типова реалізація — для тестових підробок без реєстру.
    /// </remarks>
    public Task<string> ResolveLanguageAsync(string languageCode, CancellationToken ct)
        => Task.FromResult(languageCode);

    /// <summary>
    /// Записує рядок і **одним** statement піднімає версію каталогу.
    /// </summary>
    /// <remarks>
    /// Інкремент і читання нової версії розділити не можна: два адміністратори,
    /// що правлять переклад одночасно, отримали б однакову версію, і другий
    /// <c>ETag</c> збігся б із першим при різному вмісті (R-B7).
    /// </remarks>
    public Task<UiStringWriteResult> SetAsync(UiStringWrite write, CancellationToken ct);

    /// <summary>
    /// КАНОНІЧНИЙ ключ, який база зіставляє з <paramref name="key"/> (колація <c>CI_AS</c>: регістр і кінцеві
    /// пробіли ігноруються — саме так працює <c>UPDATE … WHERE [Key] = @key</c>); <c>null</c> — такого ключа немає.
    /// </summary>
    /// <remarks>⛔ S7: право на правку звіряється з ключем, який РЕАЛЬНО буде змінено, а не з тим, що ввів клієнт.</remarks>
    public Task<string?> FindKeyAsync(string key, CancellationToken ct);

    /// <summary>
    /// «Сирі» рядки мови для адміністрування (<c>BE-13</c>): по одному запису на
    /// кожен ключ мови за замовчуванням, переклад — **без fallback**.
    /// </summary>
    /// <remarks>
    /// ⛔ Окремий метод, а не прапорець у <see cref="GetAsync"/>: каталог для
    /// екрана зобов'язаний підміняти відсутній переклад, а перелік для
    /// термінолога зобов'язаний цього НЕ робити — інакше відсутній переклад
    /// невидимий. Порожній переклад дорівнює відсутньому: саме так його читає
    /// <c>UiStringResolver.Compose</c>, і два визначення «перекладено» розійшлися б.
    /// </remarks>
    public Task<IReadOnlyList<UiStringRawRow>> ListRawAsync(string languageCode, CancellationToken ct);

    /// <summary>Рядки мови для CSV (<c>BE-13</c> ч.2): ключі еталона, область, переклад без fallback і час зміни.</summary>
    public Task<IReadOnlyList<UiStringExportRow>> ListForExportAsync(string languageCode, CancellationToken ct);

    /// <summary>
    /// Записує набір рядків в ОДНІЙ транзакції й піднімає версію один раз;
    /// порожній набір версії не рухає.
    /// </summary>
    /// <returns>Версія каталогу після запису.</returns>
    public Task<int> SetManyAsync(IReadOnlyList<UiStringWrite> writes, CancellationToken ct);

    /// <summary>Чи є мова в реєстрі — зокрема вимкнена: переклад готують ДО увімкнення.</summary>
    public Task<bool> LanguageExistsAsync(string languageCode, CancellationToken ct);
}

/// <summary>Рядок експорту перекладу.</summary>
/// <param name="Key">Ключ.</param>
/// <param name="Scope">Область рядка еталона.</param>
/// <param name="Reference">Текст мовою за замовчуванням.</param>
/// <param name="Value">Переклад; <c>null</c> — перекладу немає.</param>
/// <param name="ModifiedAt">Час останньої зміни перекладу в UTC; <c>null</c> — перекладу немає.</param>
public sealed record UiStringExportRow(
    string Key, UiStringScope Scope, string Reference, string? Value, DateTime? ModifiedAt);

/// <summary>Рядок адміністративного переліку: оригінал і переклад як він є в базі.</summary>
/// <param name="Key">Ключ.</param>
/// <param name="Reference">Текст мовою за замовчуванням.</param>
/// <param name="Value">Переклад; <c>null</c> — перекладу немає (підміни тут не буває).</param>
/// <param name="Customized">
/// ✎ C-01: непорожній переклад, який записала людина (<c>ModifiedByUserId</c> не порожній) — на екрані «змінено» з дією
/// «Повернути стандартне». Рядок із сіду (автора немає) і мова за замовчуванням — завжди <c>false</c>: бази, з якої
/// відновлювати, у таблиці немає.
/// </param>
public sealed record UiStringRawRow(string Key, string Reference, string? Value, bool Customized = false);

/// <summary>Мова інтерфейсу з реєстру.</summary>
/// <param name="Code">Код мови, напр. <c>en</c>.</param>
/// <param name="NameNative">Назва мови нею самою: «Русский», «Қазақша».</param>
/// <param name="IsDefault">Чи це мова за замовчуванням; така рівно одна.</param>
/// <param name="HasTranslations">
/// Чи є в мові хоч один власний переклад (<c>R-16</c>, AN-40 / L9-13); <c>null</c> — сервер цього не рахував
/// (анонімний <c>bootstrap</c>, підробки), і клієнт вирішує сам за каталогом.
/// ⛔ <c>null</c> у JSON не пишеться: анонімний <c>GET /public/bootstrap</c> віддає рівно три поля мови
/// (<c>PublicBootstrapTests</c>), і нове поле туди не просочується.
/// </param>
public sealed record LanguageDto(
    string Code,
    string NameNative,
    bool IsDefault,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? HasTranslations = null);

/// <param name="LanguageCode">Мова зрізу.</param>
/// <param name="Revision">Версія каталогу; слугує <c>ETag</c>.</param>
/// <param name="Strings">Ключ → текст, уже з розгорнутим fallback.</param>
public sealed record UiStringCatalog(
    string LanguageCode,
    int Revision,
    IReadOnlyDictionary<string, string> Strings);

/// <summary>Запис рядка каталогу.</summary>
/// <param name="Key">Ключ, напр. <c>nav.templates</c> або <c>err.ECR-PWD-0428</c>.</param>
/// <param name="LanguageCode">Мова.</param>
/// <param name="Value">Текст.</param>
/// <param name="Scope">Область видимості.</param>
/// <param name="ModifiedByUserId">Автор.</param>
/// <param name="ModifiedAt">Момент зміни в UTC.</param>
public sealed record UiStringWrite(
    string Key,
    string LanguageCode,
    string Value,
    UiStringScope Scope,
    int? ModifiedByUserId,
    DateTime ModifiedAt);

/// <summary>Результат запису.</summary>
/// <param name="Revision">Нова версія каталогу.</param>
/// <param name="PreviousScope">Область до запису; <c>null</c> — рядка не було.</param>
public sealed record UiStringWriteResult(int Revision, UiStringScope? PreviousScope);
