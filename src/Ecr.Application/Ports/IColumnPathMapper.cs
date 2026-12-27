// src/Ecr.Application/Ports/IColumnPathMapper.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Переклад <c>ColumnDefId</c> однієї версії шаблону в Id тієї самої колонки в іншій версії — за шляхом
/// «код аркуша → код таблиці → код колонки» (C1, клон версії шаблону і ключі методологій).
/// </summary>
/// <remarks>
/// ⚠ Правила й обов'язкові входи опублікованої версії методології ключуються <c>ColumnDefId</c> тієї версії шаблону,
/// у якій їх писали, а сама версія методології незмінна й обирається ЧАСОМ, а не версією шаблону. Тому Id у сховищі
/// лишаються, а при ЧИТАННІ перекладаються на колонки версії документа. Ідентичність за кодами — та сама, що в
/// перенесенні проєкту між версіями (<c>VersionMigrationPlanner</c>) і в клоні версії.
/// </remarks>
public interface IColumnPathMapper
{
    /// <summary>Finds in the target version the columns with the same paths as the named columns.</summary>
    /// <param name="sourceColumnIds">Ids of columns from methodology rules/requirements (of any template version).</param>
    /// <param name="targetTemplateVersionId">Template version the document lives in.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// For each column that has a counterpart in the target version (not deleted) — its Id; a column of the target version
    /// maps to itself. Columns without a counterpart (the path changed or was deleted, unknown Id) are
    /// ABSENT from the result — the caller must handle this explicitly, not silently.
    /// </returns>
    public Task<IReadOnlyDictionary<int, int>> MapToVersionAsync(
        IReadOnlyCollection<int> sourceColumnIds, int targetTemplateVersionId, CancellationToken ct);

    /// <summary>Template versions that the named tables belong to (via the sheet).</summary>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Table → template version; an unknown table is absent from the result.</returns>
    public Task<IReadOnlyDictionary<int, int>> GetTemplateVersionsOfTablesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// V-4: «родовід» колонок — Id ТІЄЇ САМОЇ колонки (шлях «аркуш → таблиця → колонка») в усіх версіях її шаблону
    /// плюс джерела пар <c>cfg.ColumnRename</c>, що ведуть у будь-який із них (транзитивно). Для читачів журналу
    /// <c>aud.CellChange</c>, який після переносу проєкту лишається на Id старої версії (журнал незмінний).
    /// </summary>
    /// <param name="columnIds">Колонки (зазвичай — видимі колонки поточної версії документа).</param>
    /// <param name="documentId">
    /// ✎ B127: the document the lineage is read for — only renames applied by the transfer of ITS project are taken
    /// (plus stale global ones written before B127). <c>null</c> — all template pairs (without a document).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// For each named column — a non-empty list that includes the column itself (an unknown Id — only itself).
    /// A column with the same code in ANOTHER table or sheet is not part of the lineage.
    /// </returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> LineageAsync(
        IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct);

    /// <summary><see cref="LineageAsync"/> that also names the ids of which the moves of the project leave it open, for the log of changes.</summary>
    /// <param name="columnIds">Columns.</param>
    /// <param name="documentId">Document; <c>null</c> - the renames of all projects.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>For each column the certain ids as there, and those in doubt; a column without a doubt may be absent from the second.</returns>
    /// <remarks>The default implementation knows no doubt; the real one is <c>ColumnPathMapper</c>. The same commands as <see cref="LineageAsync"/>.</remarks>
    public async Task<(IReadOnlyDictionary<int, IReadOnlyList<int>> Certain, IReadOnlyDictionary<int, IReadOnlyList<int>> InDoubt)> LineageWithDoubtAsync(
        IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct)
        => (await LineageAsync(columnIds, documentId, ct).ConfigureAwait(false), new Dictionary<int, IReadOnlyList<int>>());

    /// <summary>
    /// ✎ B102: «родовід» таблиць — Id ТІЄЇ САМОЇ таблиці (шлях «аркуш → таблиця») в усіх версіях її шаблону плюс
    /// таблиці, з яких пари <c>cfg.ColumnRename</c> ведуть у колонки будь-якої з них (перейменування таблиці при
    /// переносі, транзитивно) — те саме джерело, що й у <see cref="LineageAsync"/>. Для журналу рядків
    /// <c>aud.RowChange</c>, який після переносу лишається на <c>TableDefId</c> старої версії.
    /// </summary>
    /// <param name="tableIds">Таблиці (зазвичай — видимі таблиці аркуша поточної версії документа).</param>
    /// <param name="documentId">✎ B127: як у <see cref="LineageAsync"/> — лише перейменування проєкту документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// For each named table — a non-empty list that includes the table itself (an unknown Id — only itself).
    /// A table with the same code on ANOTHER sheet is not part of the lineage.
    /// </returns>
    /// <remarks>The default implementation — without lineage (each table only itself); the real one — <c>ColumnPathMapper</c>.</remarks>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> TableLineageAsync(
        IReadOnlyCollection<int> tableIds, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableIds);
        return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(
            tableIds.Distinct().ToDictionary(id => id, id => (IReadOnlyList<int>)[id]));
    }
}
