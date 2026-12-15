// src/Ecr.Application/Ports/IArchivedCalculationSnapshot.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window етап 7, §10.4 (P6): знімок обчислених значень заархівованого періоду (<c>arc.CalcSnapshotPeriod</c>,
/// <c>arc.CalcSnapshotRun</c>, <c>arc.CalcSnapshotBinding</c>, <c>arc.CalculationResult</c>; пише його лише
/// <c>arc.usp_ArchiveYear</c>, P4) — джерело прив'язок і чисел накладення в зрізі API для періоду з маркером.
/// </summary>
/// <remarks>
/// ⛔ Лише читання <c>arc.*</c> (рішення власника: архів змінює тільки явне перенесення/повернення).
/// ⚠ Період БЕЗ маркера (живий або заархівований до P4 — П6, без дозаповнення) знімка не має: викликач читає живі
/// <c>calc.*</c>/<c>cfg.*</c>, як і досі.
/// </remarks>
public interface IArchivedCalculationSnapshot
{
    /// <summary>Чи має період маркер знімка (<c>arc.CalcSnapshotPeriod</c>).</summary>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> IsSnapshotPeriodAsync(int periodKey, CancellationToken ct);

    /// <summary>
    /// Активні прив'язки знімка періоду для названих таблиць — у тій самій формі, що й
    /// <see cref="IMethodologyStore.GetColumnResultBindingsAsync"/> (за зростанням <c>Id</c>; версії методології — усі).
    /// </summary>
    /// <param name="periodKey">Період із маркером.</param>
    /// <param name="tableDefIds">Таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ColumnResultBinding>> GetColumnResultBindingsAsync(
        int periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Числа знімка документа за період — тим самим правилом вибору прогону, що й
    /// <see cref="ICalculationResultStore.ReadCurrentAsync"/> (власний документний прогін має перевагу над проєктним).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період із маркером.</param>
    /// <param name="filter">Звуження (як <see cref="ICurrentResultFilterReader"/>); <c>null</c> — усі числа документа.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CurrentResultFilter? filter, CancellationToken ct);
}
