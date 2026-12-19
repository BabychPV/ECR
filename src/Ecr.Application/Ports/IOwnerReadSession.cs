// src/Ecr.Application/Ports/IOwnerReadSession.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Q-17: сховище комірок, що вміє кешувати значення екземплярів-власників на ОДНУ задачу перерахунку.
/// </summary>
/// <remarks>
/// <para>
/// Перерахунок читає кілька періодів поспіль (поточний і зсуви <c>[Period:-N]</c>/<c>[Period:#k]</c>), і кожне читання
/// зрізу екземпляра перегляду підтягує введені комірки власників (≤ 13 партицій). Без сесії власники читалися б
/// заново для кожного періоду.
/// </para>
/// <para>
/// ⛔ The cache lives as long as the session (one job execution; a parked job continues in a new execution with a new
/// session). PR3: writes made through the same store during the session update the cache in place or evict the affected
/// slot (a calculated cell over a cached input address removes it), so a later period never reads a value the job has
/// already overwritten. Outside a session there is no cache and the store behaves as always.
/// </para>
/// </remarks>
public interface IOwnerReadSession
{
    /// <summary>Починає сесію; кеш скидається, коли закрито останню з вкладених сесій.</summary>
    /// <returns>Токен завершення сесії.</returns>
    public IDisposable BeginOwnerReadSession();
}
