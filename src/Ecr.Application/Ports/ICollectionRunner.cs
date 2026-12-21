// src/Ecr.Application/Ports/ICollectionRunner.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Executor of collection from an external source.
/// </summary>
/// <remarks>
/// ⚠ The port exists for a composition reason, not out of love for abstractions:
/// <c>CollectionJob</c> lives in <c>Ecr.Infrastructure</c>, and
/// <c>CollectionRunner</c> in <c>Ecr.Adapters.PiAf</c>, and these are <b>sibling</b>
/// projects (05-skeleton §4). Without the port the job could not call the collector
/// at all — or infrastructure would have to be linked to the adapter by a reference
/// that the architecture test catches immediately.
/// </remarks>
public interface ICollectionRunner
{
    /// <summary>Збирає дані сутності за діапазон.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="fromUtc">Початок діапазону, включно.</param>
    /// <param name="toUtc">Кінець діапазону, виключно.</param>
    /// <param name="progress">Прогрес для фонової задачі.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Відмова джерела <b>не</b> кидає виняток: діапазон лишається
    /// непокритим і потрапляє в наздоганяння. Виняток тут означає, що збирати
    /// не можна взагалі — зламана конфігурація або змінена одиниця джерела.
    /// </remarks>
    /// <returns>
    /// What the run actually changed: catch-up also reads gaps BEFORE
    /// <paramref name="fromUtc"/>, and the job must know for which range
    /// to carry the collected data into cells (audit I1-01).
    /// </returns>
    public Task<CollectionRunSummary> RunAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc, IJobProgress progress, CancellationToken ct);
}

/// <summary>Підсумок прогону збору.</summary>
/// <param name="ReadFromUtc">
/// From which moment the raw layer data could have changed: the requested start or,
/// if catch-up wrote older points, the timestamp of the earliest of them.
/// </param>
/// <param name="PointsWritten">Скільки точок записано.</param>
/// <param name="Degraded">
/// Прогін закрито <c>Degraded</c>: джерело відмовило чи не вклалося в час, частину діапазону не прочитано (піде
/// в наздоганяння). Точки, що встигли записатися, - записані; але це НЕ успішний прогін розкладу (I1-06).
/// </param>
/// <param name="NothingRead">
/// Review #1092: the entity has no address to read at all (a template without mappings, a template attribute without
/// elements). The schedule run is recorded (<c>LastRunAt</c>, dependents do not wait), but the watermark does NOT move:
/// there is no "collected up to" moment.
/// </param>
/// <param name="ResumeFromUtc">
/// D-462: прогін обірвав годинник (Q-250) посеред ЗАПИТАНОГО діапазону — момент, з якого його продовжити;
/// <c>null</c> — запитаний діапазон пройдено до кінця або прогін обірвано не годинником.
/// </param>
/// <remarks>
/// ⛔ Audit I1-01: without this, materialization was enqueued only for the requested window, and
/// points that catch-up added for last month never
/// reached its cells — the report went out with an understated number.
/// </remarks>
public sealed record CollectionRunSummary(
    DateTime ReadFromUtc, int PointsWritten, bool Degraded = false, DateTime? ResumeFromUtc = null,
    bool NothingRead = false);
