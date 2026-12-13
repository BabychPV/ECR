// src/Ecr.Application/Ports/ICalcSubjectSourceLock.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-pi-sync-own-query (D-32): взаємне виключення синків потоків ОДНОГО джерела між інстансами застосунку. У межах процесу
/// це робить черга <c>CalcSubjectSyncGate</c>; цей лок — для другого інстансу (ручний синк на одному, розклад на іншому).
/// Реалізація — applock бази (Infrastructure).
/// </summary>
public interface ICalcSubjectSourceLock
{
    /// <summary>Пробує взяти лок джерела без очікування.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Лок (звільнення — <see cref="IAsyncDisposable.DisposeAsync"/>); <c>null</c> — джерело синхронізує інший інстанс.</returns>
    public Task<IAsyncDisposable?> TryEnterAsync(int dataSourceId, CancellationToken ct);
}
