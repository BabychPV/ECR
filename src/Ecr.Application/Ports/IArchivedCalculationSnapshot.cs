// src/Ecr.Application/Ports/IArchivedCalculationSnapshot.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window етап 7, §10.4 (P6): знімок обчислених значень заархівованого періоду (<c>arc.CalcSnapshotPeriod</c>,
/// <c>arc.CalcSnapshotRun</c>, <c>arc.CalcSnapshotBinding</c>, <c>arc.CalculationResult</c>; пише його лише
/// <c>arc.usp_ArchiveYear</c>, P4) — джерело прив'язок і чисел накладення в зрізі API для періоду з маркером.
/// </summary>
/// <remarks>
/// ⛔ Read only on <c>arc.*</c> (owner decision: the archive changes only by an explicit transfer/restore).
/// ⚠ A period WITHOUT a marker (live or archived before P4 — P6, without backfill) has no snapshot: the caller reads the live
/// <c>calc.*</c>/<c>cfg.*</c>, as before.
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
    /// <param name="periodKey">Period with a marker.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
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

    /// <summary>
    /// ✎ P6b: скидає кеш маркерів знімка цього процесу. Викликати ПІСЛЯ зафіксованого перенесення року в архів чи
    /// повернення з нього (диригент P7/P8): інакше до <c>MarkerLifetime</c> (30 с) період читався б за старим маркером —
    /// після повернення зі знімка, якого вже немає (порожньо), після перенесення — наживо (числа ще однакові).
    /// </summary>
    /// <remarks>Other processes (several nodes) pick up the change within <c>MarkerLifetime</c> at most.</remarks>
    public void InvalidatePeriodMarkers();
}
