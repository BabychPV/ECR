using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Ports;

/// <summary>Import from <c>.xlsx</c> — always via a diff preview (FR-4.3).</summary>
public interface IExcelImporter
{
    /// <summary>
    /// Розбирає файл і будує diff **без застосування**. Показує, що зміниться,
    /// що конфліктує і що буде відхилено правами або станом періоду.
    /// </summary>
    public Task<ImportPreview> PreviewAsync(long documentId, Stream file, CancellationToken ct);

    /// <summary>Застосовує раніше побудований diff після підтвердження користувачем.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="previewToken">Токен перегляду.</param>
    /// <param name="overwriteRows">
    /// ✎ AN-114 (D-338). Рядки, для яких людина свідомо перезаписує чужі правки,
    /// зроблені після експорту книги; <c>null</c>/порожньо — поведінка AN-103
    /// (конфліктні рядки не застосовуються, решта — так). Рядок, що не був
    /// конфліктом «змінено після експорту» в цьому перегляді, — відмова
    /// <c>ECR-IMP-0422</c> (<c>overwriteNotConflict</c>).
    /// </param>
    /// <param name="ct">Скасування.</param>
    public Task<PatchCellsResponse> ApplyAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct);

    /// <summary>
    /// How many cells a previously built diff will change — WITHOUT applying it
    /// (directive No. 11, T10 #45).
    /// </summary>
    /// <remarks>
    /// ⚠ Потрібен ДО рішення «синхронно чи в чергу»: щоб не запускати
    /// застосування заради виміру його ж розміру, обробник питає ЦЕ
    /// напередодні, беручи вже підрахований <c>ImportPlan</c> (той самий,
    /// що збережено при <see cref="PreviewAsync"/>), а не рахує наново з файлу.
    /// </remarks>
    /// <para>
    /// ⛔ L1-20: <paramref name="documentId"/> — документ ЗАПИТУ; перегляд іншого документа відмовляє
    /// <c>ECR-IMP-0422</c> (<c>previewOtherDocument</c>) ще ДО постановки в чергу, а не лише всередині задачі.
    /// </para>
    /// <para>
    /// ✎ AN-114: also counts the overwritable rows (<paramref name="overwriteRows"/>) — their
    /// application writes too.
    /// </para>
    public Task<int> CountPendingChangesAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct);
}

/// <summary>
/// Рядок книги, для якого людина свідомо перезаписує чужу правку, зроблену
/// після експорту (AN-114, D-338).
/// </summary>
/// <param name="TableCode">Таблиця (як <c>tableCode</c> відмови-конфлікту перегляду).</param>
/// <param name="RowKey">Рядок (як <c>rowKey</c> відмови-конфлікту перегляду).</param>
/// <param name="TableInstanceId">
/// ✎ B27: екземпляр таблиці (як <c>tableInstanceId</c> відмови-конфлікту перегляду) — ЯКИЙ аркуш-копія
/// перезаписується. Та сама таблиця з тим самим ключем рядка стоїть на «Vessel 1» і «Vessel 2», і без екземпляра
/// позначка одного рядка перезаписувала всі копії. <c>null</c> — клієнт до B27: колишня поведінка (усі екземпляри
/// з цими таблицею й рядком), щоб застосування не ламалося посеред оновлення.
/// </param>
/// <remarks>
/// ⚠ Перелік рядків, а не прапорець на весь імпорт: згода дається на ТЕ, що
/// людина бачила й позначила, а не «на все, що там буде». Рядок, а не комірка:
/// конфлікт визначає версія рядка, тож усі його змінені комірки — один конфлікт.
/// </remarks>
public sealed record ImportOverwriteRow(string TableCode, string RowKey, long? TableInstanceId = null);

/// <summary>Результат попереднього перегляду імпорту.</summary>
/// <param name="PreviewToken">Токен для застосування; діє обмежений час.</param>
/// <param name="Changes">Комірки, які зміняться.</param>
/// <param name="Rejected">Комірки, які буде відхилено, із причиною.</param>
/// <param name="Conflicts">Комірки, змінені іншим користувачем після відкриття.</param>
/// <param name="Overwritable">
/// ✎ AN-114 (D-338). Комірки рядків, змінених кимось після експорту книги
/// (у <paramref name="Rejected"/> вони ж — відмовою
/// <c>err.ECR-CELL-0409.importRowChangedSinceExport</c>): <c>OldValue</c> — чинне
/// (чуже) значення, <c>NewValue</c> — значення з книги. Застосовуються лише для
/// рядків, названих у <c>ImportApplyRequest.OverwriteRows</c>. ⛔ AN-118: лише
/// комірки, які людина в книзі змінила відносно експорту; ті, що лишились як
/// були при вивантаженні, сюди не потрапляють — чуже новіше значення в них
/// лишається.
/// </param>
/// <param name="Warnings">
/// ✎ AN-118 (R1-02). Ключі попереджень про книгу загалом (каталог D-95), які
/// не забороняють застосування, але людина має їх бачити до нього:
/// <c>import.outdatedWorkbook</c> — книгу вивантажено до того, як карта почала
/// нести версії рядків і відбитки комірок, тож значення, яких у ній не
/// чіпали, можуть повернути новіші чужі. <c>null</c> — попереджень немає.
/// </param>
public sealed record ImportPreview(
    string PreviewToken,
    IReadOnlyList<ImportChange> Changes,
    IReadOnlyList<ImportRejection> Rejected,
    IReadOnlyList<CellConflictDto> Conflicts,
    IReadOnlyList<ImportChange> Overwritable,
    IReadOnlyList<string>? Warnings = null);

/// <summary>Зміна, яку принесе імпорт.</summary>
/// <param name="RowKey">Рядок.</param>
/// <param name="ColumnCode">Колонка.</param>
/// <param name="OldValue">Поточне значення; <c>null</c> — порожньо.</param>
/// <param name="NewValue">Значення з файлу; <c>null</c> — порожньо.</param>
/// <param name="TableCode">
/// Таблиця зміни. ⛔ `V-10`: у 91 таблиці шаблону ключі рядків і коди колонок
/// ОДНАКОВІ (<c>R1</c>/<c>C1</c>), тож без таблиці рядок переліку не каже,
/// ДЕ саме зміниться число. <c>null</c> лише в плані, збереженому до цієї
/// правки.
/// </param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу — для показу.</param>
/// <param name="RoundedFrom">
/// Число з файлу ДО округлення до `Scale` колонки (ФВ-9.16b); <c>null</c> — не
/// округлювалось. <c>NewValue</c> — вже округлене: саме воно буде записано.
/// </param>
public sealed record ImportChange(
    string RowKey,
    string ColumnCode,
    object? OldValue,
    object? NewValue,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    object? RoundedFrom = null)
{
    /// <summary>
    /// ✎ D-461: «буде замінено формулу» — значення ляже як РУЧНЕ ЗНАЧЕННЯ ЗАМІСТЬ ФОРМУЛИ (формула дозволяє, у
    /// користувача є право <c>Document.OverrideFormula</c>); причина журналу — «Excel import». <c>NewValue = null</c> у
    /// такій комірці — повернення формули.
    /// </summary>
    public bool ReplacesFormula { get; init; }

    /// <summary>
    /// ✎ B20 (F13 #829, C-3): показувана назва аркуша-копії мовами каталогу («Vessel 1», «Vessel 2» —
    /// <c>SheetCopyNaming</c>), коли в групі аркуша є копії: та сама таблиця лежить на кожній копії, і назва таблиці
    /// сама не каже, ЯКИЙ аркуш зміниться. <c>null</c> — аркуш без копій (досить назви таблиці).
    /// </summary>
    public Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n { get; init; }

    /// <summary>
    /// ✎ B27: екземпляр таблиці рядка — його клієнт повертає в <see cref="ImportOverwriteRow.TableInstanceId"/>, щоб
    /// перезапис зачепив лише позначений аркуш-копію. <c>null</c> — план до цієї правки.
    /// </summary>
    public long? TableInstanceId { get; init; }
}

/// <summary>Відхилена комірка з причиною — користувач має бачити, які саме (ФВ-4.4).</summary>
/// <param name="RowKey">Рядок; <c>—</c> — причина не про рядок.</param>
/// <param name="ColumnCode">Колонка; для відмови цілої таблиці — її код.</param>
/// <param name="ReasonCode">Код причини (<c>ECR-…</c>).</param>
/// <param name="Message">Діагностичний текст для журналу — НЕ для показу людині.</param>
/// <param name="TableCode">Таблиця відмови (`V-10`, як і в <see cref="ImportChange"/>).</param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу — для показу.</param>
/// <param name="MessageKey">
/// Ключ тексту причини в каталозі (D-95). ⛔ `V-10`: інтерфейс показує текст
/// за цим ключем мовою користувача, а не <see cref="Message"/> — доти відмови
/// приходили готовими українськими реченнями («Правило доступу: лише читання.»).
/// Для відмови правами — <c>deny.&lt;EditDenyReason&gt;</c>, ті самі тексти, що
/// в підказці сірої комірки сітки.
/// </param>
/// <param name="ExcelCell">
/// Адреса комірки книги (<c>B3</c>), у якій стоїть відхилене значення (P3);
/// для значення поза рядками таблиці (`V-10`) — єдиний її орієнтир.
/// <c>null</c> — відмова цілої таблиці.
/// </param>
public sealed record ImportRejection(
    string RowKey,
    string ColumnCode,
    string ReasonCode,
    string Message,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    string? MessageKey = null,
    string? ExcelCell = null)
{
    /// <summary>
    /// ✎ B20 (F13 #829, C-3): показувана назва аркуша-копії, як у <see cref="ImportChange.SheetNameL10n"/> — людина
    /// бачить, ЯКИЙ аркуш відхилено («Vessel 2» поданий, «Vessel 1» — ні). <c>null</c> — аркуш без копій.
    /// </summary>
    public Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n { get; init; }

    /// <summary>
    /// ✎ B27: екземпляр таблиці відмови; для конфлікту «змінено після експорту» клієнт повертає його в
    /// <see cref="ImportOverwriteRow.TableInstanceId"/>. <c>null</c> — відмова поза таблицею книги (екземпляра немає).
    /// </summary>
    public long? TableInstanceId { get; init; }
}
