// src/Ecr.Application/Ports/IPermitStore.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Читання, якого немає в порту реєстрів, для екземплярів дозволів (Permits, PM-04): підсумки по рядках таблиці дозволу.
/// </summary>
/// <remarks>
/// ⚠ Окремий порт від <see cref="IPermitTypeStore"/> (метадані типів) і <see cref="IRegistryStore"/> (ядро реєстрів про
/// дозволи не знає).
/// </remarks>
public interface IPermitStore
{
    /// <summary>
    /// Скільки живих рядків таблиці у кожного дозволу і Σ головного числового стовпця — одним запитом на таблицю.
    /// </summary>
    /// <param name="permitFieldDefId">Поле композиції <c>PERMIT</c> таблиці (посилання на дозвіл-батька).</param>
    /// <param name="totalFieldDefId">Головний числовий стовпець; <c>null</c> - підсумку немає.</param>
    /// <param name="permitIds">Лише ці дозволи; <c>null</c> - усі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Дозвіл → підсумок; дозвіл без рядків у словнику відсутній.</returns>
    public Task<IReadOnlyDictionary<long, PermitRowStat>> RowStatsAsync(
        int permitFieldDefId, int? totalFieldDefId, IReadOnlyCollection<long>? permitIds, CancellationToken ct);

    /// <summary>
    /// Бере транзакційний замок на номер дозволу типу: до коміту чи відкату транзакції інший запит із тим самим типом і
    /// номером чекає тут (PA-A-07, аудит, прохід A).
    /// </summary>
    /// <remarks>
    /// ⛔ Викликається ЛИШЕ всередині транзакції запису й ПЕРШИМ ділом, а перевірка «такий дозвіл уже є» - ПІСЛЯ замка: ключ
    /// (тип, номер, початок чинності) унікальним індексом не захищений (чернетка ключ не тримає, міграції немає), тож
    /// перевірка без замка бачить лише закомічене, і двадцять паралельних <c>POST /permits</c> створювали двадцять чернеток.
    /// Номер порівнюється без урахування регістру, як і перевірка дубля.
    /// </remarks>
    /// <param name="typeCode">Код типу.</param>
    /// <param name="number">Номер без крайніх пробілів.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">Замка не дочекалися (<c>ECR-DOC-4091</c>).</exception>
    public Task LockNumberAsync(string typeCode, string number, CancellationToken ct);

    /// <summary>
    /// Де дозвіл стоїть ЗНАЧЕННЯМ: поле шапки документа (<c>doc.DocumentHeaderValue</c>) чи комірка рядка
    /// (<c>doc.CellValue</c>) з посиланням на запис дозволу.
    /// </summary>
    /// <remarks>
    /// ⚠ Не плутати з <c>IRegistryStore.FindDefinitionUsageAsync</c>: той питає, ЯКІ КОЛОНКИ вказують на довідник; тут -
    /// В ЯКИХ ДОКУМЕНТАХ обрано конкретний запис. Прихований реєстр шапки типу дозволу тут не виключається (FEATURE-PERMITS R4
    /// ховає його лише з переліку «Довідники»).
    /// </remarks>
    /// <param name="permitId">Запис шапки дозволу.</param>
    /// <param name="projectIds">Лише документи цих проєктів; <c>null</c> - усіх (внутрішні виклики).</param>
    /// <param name="periodKey">Лише цей період: комірки періоду й шапки документів, що мають у ньому таблиці; <c>null</c> - усі.</param>
    /// <param name="take">Скільки місць повернути в переліку (рахуються всі).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="withPlaces">
    /// The reader may not see all of a document: a list longer than <paramref name="take"/> comes without its items, with
    /// <see cref="PermitUsagePage.AllPlaces"/> instead. The caller chooses from them what the reader sees and asks again with <paramref name="only"/>.
    /// </param>
    /// <param name="only">
    /// The items come only from these places of the table cells, the history of rows and the archive, and from every header field; the numbers are not
    /// counted. <c>null</c> - from all places. A place of the archive is found only with its <see cref="PermitPlace.InArchive"/>.
    /// </param>
    /// <returns>
    /// Відповідь і, для кожного рядка переліку (той самий порядок), періоди даних, за якими обробник перевіряє межі читання
    /// (B128c, S-4): для комірки й частини місяця — їхній період; для сегмента історії рядка — періоди, де рядок живий І сегмент
    /// чинний (з фільтром — лише період фільтра); для шапки й сегмента поля шапки — <c>null</c>.
    /// </returns>
    public Task<PermitUsagePage> FindUsagesAsync(
        long permitId, IReadOnlyCollection<int>? projectIds, int? periodKey, int take, CancellationToken ct, bool withPlaces = false,
        IReadOnlyCollection<PermitPlace>? only = null);

    /// <summary>У скількох різних документах кожен із дозволів обраний значенням (шапка або комірка); одним запитом.</summary>
    /// <param name="permitIds">Дозволи.</param>
    /// <param name="projectIds">Лише документи цих проєктів; <c>null</c> - усіх.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Дозвіл → кількість документів; дозвіл без посилань у словнику відсутній.</returns>
    public Task<IReadOnlyDictionary<long, int>> CountUsedInDocumentsAsync(
        IReadOnlyCollection<long> permitIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct);

    /// <summary>
    /// У скількох різних документах обраний значенням (шапка або комірка) БУДЬ-ЯКИЙ дозвіл типу; тип — реєстр його шапки.
    /// Один документ із кількома дозволами типу рахується один раз; логічно видалені дозволи й рядки не рахуються.
    /// </summary>
    /// <param name="headerRegistryDefIds">Реєстри шапок типів.</param>
    /// <param name="projectIds">Лише документи цих проєктів; <c>null</c> - усіх.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Реєстр шапки → кількість документів; тип без посилань у словнику відсутній.</returns>
    public Task<IReadOnlyDictionary<int, int>> CountTypeUsedInDocumentsAsync(
        IReadOnlyCollection<int> headerRegistryDefIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct);

    /// <summary>
    /// The places <see cref="CountUsedInDocumentsAsync"/> counts, for a reader who may not see all of a document. The same number of commands for any
    /// number of permits.
    /// </summary>
    /// <param name="permitIds">Permits.</param>
    /// <param name="projectIds">Only documents of these projects; <c>null</c> - of all.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The places; <see cref="PermitPlace.OwnerId"/> is the permit.</returns>
    public Task<PermitPlaces> FindPlacesAsync(IReadOnlyCollection<long> permitIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct);

    /// <summary>The places <see cref="CountTypeUsedInDocumentsAsync"/> counts, as <see cref="FindPlacesAsync"/>.</summary>
    /// <param name="headerRegistryDefIds">Header registries of the types.</param>
    /// <param name="projectIds">Only documents of these projects; <c>null</c> - of all.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The places; <see cref="PermitPlace.OwnerId"/> is the header registry.</returns>
    public Task<PermitPlaces> FindTypePlacesAsync(
        IReadOnlyCollection<int> headerRegistryDefIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct);
}

/// <summary>Where permits stand, without the rows: each document, month and column once (in <see cref="PermitUsagePage.AllPlaces"/> also by the kind of use).</summary>
/// <param name="Places">The places.</param>
/// <param name="Columns">The codes of the columns of the places.</param>
/// <param name="MonthColumns">As in <see cref="PermitUsagePage"/>.</param>
public sealed record PermitPlaces(
    IReadOnlyList<PermitPlace> Places, IReadOnlyDictionary<int, PermitPlaceColumn> Columns, IReadOnlyList<PermitMonthColumn> MonthColumns)
{
    /// <summary>No places.</summary>
    public static PermitPlaces None { get; } = new([], new Dictionary<int, PermitPlaceColumn>(), []);
}

/// <summary>A place of a permit.</summary>
/// <param name="OwnerId">The permit, or the header registry of its type.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month of the cell or of the record of the history; <c>null</c> - a header field.</param>
/// <param name="ColumnDefId">Column; <c>null</c> - a header field.</param>
/// <param name="IsHistory">A record of the history; this and what follows is told only in <see cref="PermitUsagePage.AllPlaces"/>.</param>
/// <param name="Uses">How many fields, rows or parts of a month it stands for.</param>
/// <param name="SegmentId">The later permit of a row, one place for each month it is in force in; all of them are one use.</param>
/// <param name="InArchive">
/// A cell or a part of a month that was found in the archive. Asked for again with <c>only</c>, the archive is read for these places alone, and not at all without them.
/// </param>
public sealed record PermitPlace(
    long OwnerId, long DocumentId, int? PeriodKey, int? ColumnDefId, bool IsHistory = false, int Uses = 1, int? SegmentId = null, bool InArchive = false);

/// <summary>The codes of a column of a place.</summary>
/// <param name="TableCode">Code of its table.</param>
/// <param name="Code">Its code.</param>
public sealed record PermitPlaceColumn(string TableCode, string Code);

/// <summary>Підсумок рядків однієї таблиці одного дозволу.</summary>
/// <param name="Count">Живих рядків.</param>
/// <param name="Total">Σ головного стовпця; <c>null</c> - стовпця немає.</param>
public sealed record PermitRowStat(int Count, decimal? Total);

/// <summary>
/// Сторінка «де використано» дозволу для обробника: відповідь і періоди перевірки меж читання кожного рядка переліку (B128c).
/// Періоди — внутрішні: у відповідь API не потрапляють.
/// </summary>
/// <param name="Usage">Відповідь (без фільтра меж читання).</param>
/// <param name="ItemPeriods">Періоди перевірки для <c>Usage.Items[i]</c>; <c>null</c> — рядок не залежить від періоду (шапка).</param>
/// <param name="ItemColumns">The column (id) of <c>Usage.Items[i]</c>, in the version its month is on (a record of the history: in the version it was written in); <c>null</c> - a header field.</param>
/// <param name="MonthColumns">
/// For the records of the history of rows: the document, a month of <c>ItemPeriods</c> and the column of the record to the same column in the version
/// that month is on. A month without a line has the column of the record.
/// </param>
/// <param name="AllPlaces">The places of the whole list instead of its items, asked for by <c>withPlaces</c>; <c>null</c> - not asked for, or the list is not cut.</param>
public sealed record PermitUsagePage(
    Permits.Dto.PermitUsageDto Usage, IReadOnlyList<IReadOnlyList<int>?> ItemPeriods, IReadOnlyList<int?> ItemColumns,
    IReadOnlyList<PermitMonthColumn> MonthColumns, PermitPlaces? AllPlaces = null);

/// <summary>The column <c>HeldColumnId</c> that holds the column of a record of the history in the version a month of the document is on.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="ColumnDefId">The column of the record.</param>
/// <param name="HeldColumnId">The same column in the version of the month.</param>
public sealed record PermitMonthColumn(long DocumentId, int PeriodKey, int ColumnDefId, int HeldColumnId);
