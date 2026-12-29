// src/Ecr.Application/Ports/IFormulaErrorStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>✎ C-1 / D-475: current state of formula errors (<c>calc.FormulaError</c>).</summary>
public interface IFormulaErrorStore
{
    /// <summary>Стан комірок екземплярів одного періоду — ОДНИМ запитом; порожній набір — без запиту.</summary>
    /// <param name="tableInstanceIds">Екземпляри таблиць.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<FormulaErrorRow>> ReadInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// State of the cells of one table (sheet originals) in several months, in ONE command: a page of a year sheet shows cells that are kept in
    /// other months, and their state lies there too, with the row ids of that month - the caller matches by the key of the row.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<FormulaErrorRow>> ReadTableAsync(
        long documentId, int tableDefId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// Замінює стан комірок: <paramref name="upserts"/> пишуться (попередній рядок тієї ж комірки видаляється),
    /// <paramref name="deletes"/> — видаляються. Видалення — одразу, у транзакції викликача; нові рядки — в контекст
    /// (їх зберігає викликач своїм <c>SaveChanges</c>, як <c>ICalculationIssueStore.ReplaceAsync</c>).
    /// </summary>
    /// <param name="upserts">New cell states.</param>
    /// <param name="deletes">Addresses of cells whose state is cleared.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ApplyAsync(
        IReadOnlyCollection<FormulaErrorRow> upserts, IReadOnlyCollection<CellAddress> deletes, CancellationToken ct);

    /// <summary>Стан документа за період і копію (панель проблем, «Перевірити») — ОДНИМ запитом, лише живі рядки.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінали.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<FormulaErrorView>> ListAsync(
        long documentId, int periodKey, long? sheetCopyId, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: state of several periods in ONE query (the "per year" answer). For each period — the same list and
    /// order as <see cref="ListAsync"/>; a period without errors — an empty list.
    /// </summary>
    /// <remarks>The default implementation is one query per period (test doubles).</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<FormulaErrorView>>> ListForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, long? sheetCopyId, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<FormulaErrorView>>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            result[periodKey] = await ListAsync(documentId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// ✎ B78: names of reference entries for the error inputs that are values of reference columns ("Diesel", not "37") —
    /// in ONE query. A pair not from a reference column or an unknown entry — absent from the response.
    /// </summary>
    /// <param name="refs">Pairs (input column, reference entry Id).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default implementation (test doubles) — without names: the panel shows the value as is.</remarks>
    public Task<IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText>> LookupNamesAsync(
        IReadOnlyCollection<(int ColumnDefId, long EntryId)> refs, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText>>(
            new Dictionary<(int ColumnDefId, long EntryId), LocalizedText>());
}

/// <summary>✎ C-1: рядок стану помилки формули (для читання й запису).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="TableDefId">Таблиця шаблону.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="TableRowId">Рядок.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="FormulaDefId">Формула комірки; <c>0</c> - none: a mark of a number that a relation writes.</param>
/// <param name="Kind"><c>Error</c> або <c>Blocked</c>.</param>
/// <param name="ErrorCode">Код помилки (для Blocked — код джерела).</param>
/// <param name="InputsJson">Вхідні значення помилки (JSON); лише для Error.</param>
/// <param name="SourcePeriodKey">Період джерела (Blocked).</param>
/// <param name="SourceTableDefId">Таблиця джерела (Blocked).</param>
/// <param name="SourceRowKey">Рядок джерела (Blocked).</param>
/// <param name="SourceColumnDefId">Колонка джерела (Blocked).</param>
/// <param name="Since">Відколи (UTC).</param>
public sealed record FormulaErrorRow(
    long DocumentId, int PeriodKey, long TableInstanceId, int TableDefId, long? SheetCopyId,
    long TableRowId, string RowKey, int ColumnDefId, int FormulaDefId, string Kind, string ErrorCode,
    string? InputsJson, int? SourcePeriodKey, int? SourceTableDefId, string? SourceRowKey, int? SourceColumnDefId,
    DateTime Since)
{
    /// <summary>Адреса комірки.</summary>
    public CellAddress Address => new(new PeriodKey(PeriodKey), TableRowId, ColumnDefId);
}

/// <summary>✎ C-1: рядок стану з кодами для показу (з'єднання з cfg.* і живим doc.TableRow).</summary>
/// <param name="Row">Стан.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="ColumnHeaderL10n">Заголовок колонки.</param>
/// <param name="RowOrdinal">
/// Номер рядка, як його бачить сітка: позиція з 1 у порядку зрізу (Ordinal опису рядка шаблону, далі
/// <c>TableRow.Id</c>). ✎ B78: не <c>doc.TableRow.Ordinal</c> — у динамічних таблицях він однаковий (0) у всіх рядків.
/// </param>
/// <param name="Formula">Вираз формули; <c>null</c> — формули вже немає.</param>
/// <param name="SourceTableCode">Код таблиці джерела (Blocked).</param>
/// <param name="SourceColumnCode">Код колонки джерела (Blocked).</param>
/// <param name="RowLabelL10n">Назва фіксованого рядка шаблону; <c>null</c> — динамічний рядок.</param>
/// <param name="SourceTemplateCode">
/// ✎ no-hardcode-templates PR9d: код шаблону, документ якого формула читає напряму (ребро DOCVALUE
/// <c>cfg.FormulaDependency</c>, вид 6; кілька — найменший Id шаблону); <c>null</c> — формула документа-джерела не читає.
/// </param>
public sealed record FormulaErrorView(
    FormulaErrorRow Row, string TableCode, string ColumnCode, LocalizedText ColumnHeaderL10n,
    int RowOrdinal, string? Formula, string? SourceTableCode, string? SourceColumnCode,
    LocalizedText? RowLabelL10n = null, string? SourceTemplateCode = null);
