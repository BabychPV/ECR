using Ecr.Application.Documents.CellSources;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603 (step 5): reading cell bindings to PI and the latest PI values for access, writing and the document slice.
/// </summary>
/// <remarks>
/// ⚡ Performance requirement (human 18.12, thousands of documents): version bindings come from the version-derived cache (one read per
/// version per revision window, a table without bindings pays nothing); values — in ONE query per instance × period by
/// the key <c>PK_CellSourceValue (TableInstanceId, PeriodKey, BindingId)</c>.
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
    /// PI values of bindings for returning cells to PI — in the CURRENT transaction, with the value rows locked until
    /// the commit (<c>UPDLOCK, HOLDLOCK</c>): a sync collapse that updates the same value waits for the return's commit and then
    /// writes the cell itself (the mark is already gone) — the cell does not stay with the old number.
    /// </summary>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Ключ періоду.</param>
    /// <param name="bindingIds">Прив'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Прив'язка → значення; прив'язки без збереженого значення відсутні.</returns>
    public Task<IReadOnlyDictionary<int, decimal?>> LockValuesAsync(
        long tableInstanceId, int periodKey, IReadOnlyCollection<int> bindingIds, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="ReadValuesAsync"/> for a sheet of the whole year: the value of a cell lies in the month that owns the cell.
    /// One query, at most the twelve instances of the original sheet.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table of the template.</param>
    /// <param name="ownerPeriods">Binding to the period that keeps its cell.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Binding to its value in that period.</returns>
    public Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadRoutedValuesAsync(
        long documentId, int tableDefId, IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct);

    /// <summary>The same as <see cref="LockValuesAsync"/> for values that lie in the months that own the cells; one command.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table of the template.</param>
    /// <param name="ownerPeriods">Binding to the period that keeps its cell.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Binding to its value; bindings without a stored value are left out.</returns>
    public Task<IReadOnlyDictionary<int, decimal?>> LockRoutedValuesAsync(
        long documentId, int tableDefId, IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct);

    /// <summary>
    /// Скидає кеш прив'язок версії, якій належить таблиця (разом зі знімком версії — <see cref="IMetadataCache.InvalidateAsync"/>):
    /// нова, змінена чи знята прив'язка діє на доступ і зріз одразу, а не через вікно ревізії. Викликають обробники
    /// прив'язок ПІСЛЯ коміту.
    /// </summary>
    /// <param name="tableDefId">Binding table.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task InvalidateTableAsync(int tableDefId, CancellationToken ct);
}
