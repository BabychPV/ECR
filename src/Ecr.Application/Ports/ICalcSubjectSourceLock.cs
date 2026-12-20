// src/Ecr.Application/Ports/ICalcSubjectSourceLock.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-pi-sync-own-query (D-32): mutual exclusion of stream syncs of ONE source between application instances. Within a process
/// this is done by the queue <c>CalcSubjectSyncGate</c>; this lock is for a second instance (manual sync on one, schedule on another).
/// The implementation is a database applock (Infrastructure).
/// </summary>
public interface ICalcSubjectSourceLock
{
    /// <summary>Пробує взяти лок джерела без очікування.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Лок (звільнення — <see cref="IAsyncDisposable.DisposeAsync"/>); <c>null</c> — джерело синхронізує інший інстанс.</returns>
    public Task<IAsyncDisposable?> TryEnterAsync(int dataSourceId, CancellationToken ct);
}
