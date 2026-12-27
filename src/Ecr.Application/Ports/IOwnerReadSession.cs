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
/// Input cells written OUTSIDE this store during the session (an edit, a raw SQL path) are not seen by it: the run takes the boundary
/// of its inputs before it reads them, so such a write brings a recalculation of its own or leaves a mark. A run that closes such a
/// recalculation as done must call <see cref="ForgetOwnerReads"/> first (C05).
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

    /// <summary>C05: the next read in the open session asks the database again; nothing outside a session.</summary>
    public void ForgetOwnerReads();
}
