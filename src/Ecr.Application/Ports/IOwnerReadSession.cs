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
/// <para>
/// Input cells written OUTSIDE this store during the session (another request, a raw SQL path) are not seen by it. A session
/// under ONE document lock is safe: edits wait for the lock. A session that spans several lock holds (a press over months: the
/// lock is taken per month, and a cell edit takes no lock) is NOT safe by itself: its owner calls <see cref="ForgetOwnerCache"/>
/// whenever <c>doc.Document.ModifiedAt</c> differs from what it read before the cache was filled (RecalculationJob).
/// </para>
/// <para>
/// PR3 review: a plain session (the formula pass after one edit) loads only the (owner period, table) pairs it needs. A
/// multi-period pass (chain step, <c>RecalculationSharedLoad</c>) opens a year session that prefetches the document's owner
/// year in one read, up to a cell ceiling from configuration.
/// </para>
/// </remarks>
public interface IOwnerReadSession
{
    /// <summary>Починає сесію; кеш скидається, коли закрито останню з вкладених сесій.</summary>
    /// <returns>Токен завершення сесії.</returns>
    public IDisposable BeginOwnerReadSession();

    /// <summary>Starts a session; <paramref name="prefetchYear"/> — a multi-period pass that prefetches the owner year.</summary>
    /// <param name="prefetchYear">Prefetch the document's owner year on the first miss (chain step, shared load).</param>
    /// <returns>Session end token.</returns>
    public IDisposable BeginOwnerReadSession(bool prefetchYear) => BeginOwnerReadSession();

    /// <summary>
    /// Drops what the open session has cached (the session stays open and refills on the next read). A session that outlives one
    /// document lock (a press over several months: the lock is taken per month, and a cell edit does not take it) calls this
    /// when the document was changed by someone else since the cache was filled. No session open: nothing to do.
    /// </summary>
    public void ForgetOwnerCache()
    {
    }
}
