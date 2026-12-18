using Ecr.Application.Documents.CellSources;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603 (крок 5): читання прив'язок комірок до PI й останніх значень PI для доступу, запису й зрізу документа.
/// </summary>
/// <remarks>
/// ⚡ Вимога продуктивності (людина 18.12, тисячі документів): прив'язки версії — з кешу похідних версії (одне читання на
/// версію за вікно ревізії, таблиця без прив'язок не платить нічого); значення — ОДНИМ запитом на екземпляр × період за
/// ключем <c>PK_CellSourceValue (TableInstanceId, PeriodKey, BindingId)</c>.
/// </remarks>
public interface ICellSourceCatalog
{
    /// <summary>Діючі прив'язки версії шаблону (кеш похідних версії; «немає» живе не довше за вікно ревізії).</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Набір прив'язок; <see cref="CellSourceBindingSet.None"/> — немає.</returns>
    public Task<CellSourceBindingSet> ForVersionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Останні значення PI всіх прив'язок екземпляра таблиці за період — один запит.</summary>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Ключ періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Прив'язка → значення.</returns>
    public Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadValuesAsync(
        long tableInstanceId, int periodKey, CancellationToken ct);

    /// <summary>
    /// Значення PI прив'язок для повернення комірок до PI — у ПОТОЧНІЙ транзакції, з блокуванням рядків значень до
    /// коміту (<c>UPDLOCK, HOLDLOCK</c>): згортка синку, що оновлює те саме значення, чекає на коміт повернення й потім
    /// пише комірку сама (позначки вже немає) — комірка не лишається зі старим числом.
    /// </summary>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Ключ періоду.</param>
    /// <param name="bindingIds">Прив'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Прив'язка → значення; прив'язки без збереженого значення відсутні.</returns>
    public Task<IReadOnlyDictionary<int, decimal?>> LockValuesAsync(
        long tableInstanceId, int periodKey, IReadOnlyCollection<int> bindingIds, CancellationToken ct);

    /// <summary>
    /// Скидає кеш прив'язок версії, якій належить таблиця (разом зі знімком версії — <see cref="IMetadataCache.InvalidateAsync"/>):
    /// нова, змінена чи знята прив'язка діє на доступ і зріз одразу, а не через вікно ревізії. Викликають обробники
    /// прив'язок ПІСЛЯ коміту.
    /// </summary>
    /// <param name="tableDefId">Таблиця прив'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task InvalidateTableAsync(int tableDefId, CancellationToken ct);
}
