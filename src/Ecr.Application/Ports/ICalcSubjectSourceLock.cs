// src/Ecr.Application/Ports/ICalcSubjectSourceLock.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-pi-sync-own-query (D-32): mutual exclusion of stream syncs of ONE source between application instances. Within a process
/// this is done by the queue <c>CalcSubjectSyncGate</c>; this lock is for a second instance (manual sync on one, schedule on another).
/// The implementation is a database applock (Infrastructure).
/// </summary>
public interface ICalcSubjectSourceLock
{
    /// <summary>Tries to take the source lock without waiting.</summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Lock (released via <see cref="IAsyncDisposable.DisposeAsync"/>); <c>null</c> — another instance is syncing the source.</returns>
    public Task<IAsyncDisposable?> TryEnterAsync(int dataSourceId, CancellationToken ct);
}
