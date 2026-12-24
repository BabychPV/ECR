// src/Ecr.Application/Ports/IPermitBindingStore.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>Прив'язка з тим, чого їй бракує для показу: коди таблиць, колонок, типу (читання, без відстеження).</summary>
/// <param name="Binding">Прив'язка.</param>
/// <param name="Columns">Її колонки.</param>
/// <param name="SheetTableCode">Код таблиці аркуша.</param>
/// <param name="PermitTypeCode">Код типу дозволу.</param>
/// <param name="PermitTableCode">Код таблиці типу.</param>
/// <param name="HeaderFieldCode">Код поля шапки; <c>null</c> - поля шапки немає.</param>
/// <param name="SheetColumnCodes">Коди колонок аркуша за ідентифікатором.</param>
/// <param name="FacilityFieldCode">Code of the header field of the same version with the document facility role; <c>null</c> - there is none.</param>
public sealed record PermitBindingView(
    PermitSheetBinding Binding,
    IReadOnlyList<PermitSheetBindingColumn> Columns,
    string SheetTableCode,
    string PermitTypeCode,
    string PermitTableCode,
    string? HeaderFieldCode,
    IReadOnlyDictionary<int, string> SheetColumnCodes,
    string? FacilityFieldCode = null);

/// <summary>Легка ознака прив'язки для екрана документа (PM-11b): лише наявність, режим і коди - без даних дозволу.</summary>
/// <param name="SheetTableDefId">Таблиця аркуша.</param>
/// <param name="Code">Код прив'язки.</param>
/// <param name="Mode">Режим: <c>Rows</c> або <c>Formulas</c>.</param>
/// <param name="PermitTypeCode">Код типу дозволу.</param>
public sealed record PermitBindingSummary(int SheetTableDefId, string Code, string Mode, string PermitTypeCode);

/// <summary>Прив'язка (чинна чи вимкнена), що тримає таблицю аркуша: лише таблиця й код - для відмови охоронця (PM-09b2).</summary>
/// <param name="SheetTableDefId">Таблиця аркуша, яку тримає прив'язка.</param>
/// <param name="Code">Код прив'язки.</param>
public sealed record PermitBindingHold(int SheetTableDefId, string Code);

/// <summary>Режим рядків і стеля таблиці аркуша, прочитані з бази (без відстеження) - «старе» значення для охоронця.</summary>
/// <param name="RowMode">Режим рядків.</param>
/// <param name="MaxDynamicRows">Стеля рядків; <c>null</c> - без стелі.</param>
public sealed record PermitSheetTableState(Domain.Enums.TableRowMode RowMode, int? MaxDynamicRows);

/// <summary>Доступ до прив'язок таблиць аркуша до дозволів (Permits, PM-09).</summary>
/// <remarks>
/// ⚠ Каскаду від прив'язки до колонок у схемі немає (усі FK - Restrict): колонки видаляє той, хто видаляє прив'язку,
/// явно (<see cref="RemoveColumns"/>).
/// </remarks>
public interface IPermitBindingStore
{
    /// <summary>Прив'язки версії в порядку коду (без відстеження).</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitBindingView>> ListAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Чи є ЧИННА (<c>IsActive</c>) прив'язка в режимі «рядки» до якоїсь із таблиць аркуша (без відстеження). Один дешевий
    /// запит: охоронець рантайму PM-10 на шляху створення екземплярів.
    /// </summary>
    /// <param name="sheetTableDefIds">Таблиці аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> AnyActiveRowsAsync(IReadOnlyCollection<int> sheetTableDefIds, CancellationToken ct);

    /// <summary>Чинні прив'язки в режимі «рядки» до таблиць аркуша, з колонками (без відстеження).</summary>
    /// <param name="sheetTableDefIds">Таблиці аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitBindingView>> ListActiveRowsAsync(IReadOnlyCollection<int> sheetTableDefIds, CancellationToken ct);

    /// <summary>
    /// Чинні (<c>IsActive</c>) прив'язки версії в порядку коду, без колонок і довідників - ОДИН запит (з'єднання з типом
    /// дозволу заради його коду). Для переліку таблиць документа: версія - власна версія документа, не поточна версія проєкту.
    /// </summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitBindingSummary>> ListActiveSummariesAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Перша (за кодом) прив'язка - ЧИННА АБО ВИМКНЕНА, у будь-якому режимі - до якоїсь із таблиць аркуша; <c>null</c> - жодної.
    /// ОДИН дешевий запит без колонок і довідників (охоронець видалення таблиці й аркуша, PM-09b2): версія без прив'язок
    /// (Land) платить за нього одним індексним запитом, а порожній перелік таблиць - нічим.
    /// </summary>
    /// <param name="sheetTableDefIds">Таблиці аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PermitBindingHold?> FindHoldAsync(IReadOnlyCollection<int> sheetTableDefIds, CancellationToken ct);

    /// <summary>Поточні режим рядків і стеля таблиці аркуша З БАЗИ (без відстеження); <c>null</c> - таблиці немає.</summary>
    /// <param name="sheetTableDefId">Таблиця аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PermitSheetTableState?> FindTableStateAsync(int sheetTableDefId, CancellationToken ct);

    /// <summary>Прив'язка версії за кодом (без відстеження); <c>null</c> - немає.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="code">Код прив'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PermitBindingView?> GetAsync(int templateVersionId, string code, CancellationToken ct);

    /// <summary>Прив'язка версії за кодом ВІДСТЕЖУВАНА, колонки не завантажені; <c>null</c> - немає.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="code">Код прив'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PermitSheetBinding?> FindForUpdateAsync(int templateVersionId, string code, CancellationToken ct);

    /// <summary>Колонки прив'язки ВІДСТЕЖУВАНІ (для видалення).</summary>
    /// <param name="bindingId">Прив'язка.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitSheetBindingColumn>> ListColumnsForUpdateAsync(int bindingId, CancellationToken ct);

    /// <summary>Код прив'язки, що вже зайняла таблицю аркуша версії (без відстеження); <c>null</c> - таблиця вільна.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="sheetTableDefId">Таблиця аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<string?> FindCodeBySheetTableAsync(int templateVersionId, int sheetTableDefId, CancellationToken ct);

    /// <summary>Чи є прив'язка з таким кодом у будь-якій версії (<c>UQ_PermitSheetBinding_Code</c> - по всій системі).</summary>
    /// <param name="code">Код.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> CodeExistsAsync(string code, CancellationToken ct);

    /// <summary>
    /// Найбільше рядків таблиці в одному живому дозволі; <c>null</c> - рядків ще немає ніде (кількість невідома).
    /// </summary>
    /// <param name="tableRegistryDefId">Реєстр таблиці дозволу.</param>
    /// <param name="compositionFieldDefId">Поле композиції (посилання на дозвіл-батька).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> MaxPermitRowsAsync(int tableRegistryDefId, int compositionFieldDefId, CancellationToken ct);

    /// <summary>Ставить прив'язку (з колонками) у чергу на вставку.</summary>
    /// <param name="binding">Прив'язка.</param>
    public void Add(PermitSheetBinding binding);

    /// <summary>Ставить прив'язку в чергу на видалення (колонки - окремо).</summary>
    /// <param name="binding">Прив'язка.</param>
    public void Remove(PermitSheetBinding binding);

    /// <summary>Ставить колонки в чергу на видалення.</summary>
    /// <param name="columns">Колонки.</param>
    public void RemoveColumns(IEnumerable<PermitSheetBindingColumn> columns);
}
